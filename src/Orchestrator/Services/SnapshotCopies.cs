using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Json;
using DeCloud.Shared.Models;
using Microsoft.Extensions.Options;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services.Balance;
using Orchestrator.Services.Payment;
using Orchestrator.Services.Settlement;

namespace Orchestrator.Services;

/// <summary>
/// Which nodes really have a whole copy of each snapshot, and what that costs. The block stores
/// copy by themselves and say when they have all of it (<see cref="Claims"/>). At every check of
/// <see cref="LazysyncManager"/> they are asked for some blocks picked at random; only a node
/// whose store has them all is paid.
///
/// On each node, a block is charged for once: not again for a second snapshot of the same VM that
/// has it too, nor if it belongs to the VM's own copies there, which the VM pays for.
/// </summary>
public sealed class SnapshotCopies(
    DataStore dataStore, ISettlementService settlement, IBalanceService balance, PlatformNodes platformNodes, NoticeService notices,
    CreditLedger credits, PricingConfig pricing, IHttpClientFactory http, ILogger<SnapshotCopies> logger)
{
    /// <summary>A charge for less time waits for the next check: a line per check and node would be many.</summary>
    private static readonly TimeSpan ChargedPeriod = TimeSpan.FromHours(1);

    /// <summary>How long snapshots are kept without credit, and when their owner is told again.</summary>
    private static readonly TimeSpan UnpaidPatience = TimeSpan.FromDays(30);
    private static readonly TimeSpan LastWarning = TimeSpan.FromDays(7);

    // About a third of the text itself. A list never changes: its name follows from its content.
    private readonly ConcurrentDictionary<string, byte[][]> _lists = new();
    private readonly ConcurrentDictionary<string, HashSet<string>> _claims = new(); // node → snapshots
    private readonly HttpClient _http = http.CreateClient("snapshot-lists");

    /// <summary>What the dearest of these nodes asks for a block and hour; the default price if there is none.</summary>
    public decimal MostPerBlockHour(IEnumerable<Node> nodes) =>
        nodes.Select(n => CopyPricing.PerBlockHour(n, pricing)).DefaultIfEmpty(CopyPricing.PerBlockHour(null, pricing)).Max();

    private decimal PriceOf(VmSnapshot snapshot, string nodeId) =>
        snapshot.Prices.TryGetValue(nodeId, out var price) ? price : CopyPricing.PerBlockHour(null, pricing);

    public decimal PerHour(VmSnapshot snapshot) => snapshot.Holders.Sum(h => h.Value * PriceOf(snapshot, h.Key));

    /// <summary>The same once nothing else has any of its blocks, where it is kept now.</summary>
    public decimal MostPerHour(VmSnapshot snapshot) => snapshot.Holders.Keys.Sum(id => snapshot.Blocks * PriceOf(snapshot, id));

    /// <summary>What the owner's snapshots cost, and the part of it that others than DeCloud are paid.</summary>
    public async Task<(decimal All, decimal Elsewhere)> PerHourAsync(string ownerId)
    {
        var (all, elsewhere) = (0m, 0m);
        foreach (var snapshot in (await dataStore.GetLiveSnapshotsAsync(ownerId)).Where(s => s.UnpaidSince == null))
            foreach (var (nodeId, blocks) in snapshot.Holders)
            {
                all += blocks * PriceOf(snapshot, nodeId);
                if (!await platformNodes.IsOwnAsync(nodeId)) elsewhere += blocks * PriceOf(snapshot, nodeId);
            }
        return (all, elsewhere);
    }

    /// <summary>The snapshots that a node's block store signed for: it has all of each.</summary>
    public async Task ClaimAsync(string nodeId, Dictionary<string, SignedConfirmation> confirmations)
    {
        if (await dataStore.GetNodeAsync(nodeId) is not { } node ||
            BlockStoreService.IssuedPeerId(node, SystemVmRole.BlockStore) is not { } store) return;
        // Those that other stores signed for come from their own nodes.
        _claims[nodeId] = confirmations.Where(c => CopyConfirmation.Open(c.Value, c.Key, store) is { } said &&
            said.Holders.Count == 1 && said.Holders.ContainsKey(store)).Select(c => c.Key).ToHashSet();
    }

    /// <summary>For <see cref="LazysyncManager"/>, after it has checked the VMs.</summary>
    /// <param name="ask">Which of the blocks a store has, or null if it gave no answer.</param>
    internal async Task CheckAsync(
        List<LazysyncManager.BlockStore> stores, Func<LazysyncManager.BlockStore, List<string>, string, Task<HashSet<string>?>> ask,
        CancellationToken ct)
    {
        var snapshots = (await dataStore.GetLiveSnapshotsAsync()).Where(s => s.IsKept).ToList();
        foreach (var unused in _lists.Keys.Except(snapshots.SelectMany(s => s.Lists)).ToList()) _lists.TryRemove(unused, out _);

        foreach (var ofOneVm in snapshots.GroupBy(s => s.VmId))
            try
            {
                await CheckAsync(ofOneVm.Key, [.. ofOneVm], stores, ask, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "The snapshots of VM {VmId} could not be checked", ofOneVm.Key);
            }
    }

    private async Task CheckAsync(
        string vmId, List<VmSnapshot> snapshots, List<LazysyncManager.BlockStore> stores,
        Func<LazysyncManager.BlockStore, List<string>, string, Task<HashSet<string>?>> ask, CancellationToken ct)
    {
        var vm = await dataStore.GetVmAsync(vmId);
        var hostId = vm is { Status: not VmStatus.Deleted } ? vm.NodeId : null;
        var paidByVm = new Lazy<Task<HashSet<UInt128>>>(async () =>
            vm is { Status: not VmStatus.Deleted, ReplicaShares: not null }
                ? (await dataStore.GetManifestAsync(vmId))?.ConfirmedChunkMap.Values.Select(BlockLists.DigestOf)
                    .Where(d => d != null).Select(d => Key(d!)).ToHashSet() ?? []
                : []);
        var charged = new Dictionary<string, HashSet<UInt128>>(); // node → blocks that something older is charged for

        foreach (var snapshot in snapshots) // the oldest first
        {
            var blocks = await BlocksAsync(snapshot, stores, ct);
            // Without its lists nobody can say what it consists of. It stays as it was.
            if (blocks == null) continue;

            // Its own node's store goes down with the VM, so it only counts if there is no other.
            var holders = new List<string>();
            var others = stores.Where(s => s.NodeId != (hostId ?? (snapshot.State == VmSnapshotState.Copying ? snapshot.NodeId : null))).ToList();
            foreach (var part in new[] { others, stores.Except(others).Where(_ => snapshot.State == VmSnapshotState.Ready) })
            {
                var claimed = part.Where(s => snapshot.Holders.ContainsKey(s.NodeId) ||
                    _claims.TryGetValue(s.NodeId, out var claims) && claims.Contains(snapshot.Id)).ToList();
                var sample = Sample(snapshot, blocks);
                var answers = await Task.WhenAll(claimed.Select(async s => (s.NodeId, Has: await ask(s, sample, snapshot.Id))));
                // A store that gives no answer proves nothing. What it had, it still counts for.
                holders.AddRange(answers
                    .Where(a => a.Has?.IsSupersetOf(sample) ?? snapshot.Holders.ContainsKey(a.NodeId))
                    .OrderByDescending(a => snapshot.Holders.ContainsKey(a.NodeId)).Select(a => a.NodeId)
                    .Take(snapshot.Copies - holders.Count));
            }

            var now = DateTime.UtcNow;
            var counts = new Dictionary<string, int>();
            foreach (var nodeId in holders)
            {
                if (!charged.TryGetValue(nodeId, out var there))
                    charged[nodeId] = there = vm?.ReplicaShares?.ContainsKey(nodeId) == true ? [.. await paidByVm.Value] : [];
                counts[nodeId] = blocks.Count(b => there.Add(Key(b)));
            }

            var prices = await CopyPricing.SettleAsync(snapshot.Prices, counts.Keys, dataStore.GetNodeAsync, pricing);

            var wasReady = snapshot.State == VmSnapshotState.Ready;
            if (holders.Count == 0 && !wasReady)
                snapshot.Progress = await MeasureAsync(snapshot, blocks, others, ask, now);
            else if (!SameAs(snapshot.Holders, counts) || !SameAs(snapshot.Prices, prices))
            {
                // What it cost until now, by the old count and prices.
                await ChargeAsync(snapshot, now, final: true);
                if (snapshot.Holders.Count == 0) snapshot.ChargedUntil = now;
                snapshot.Holders = counts;
                snapshot.Prices = prices;
                snapshot.Progress = null;
                if (!wasReady)
                {
                    snapshot.State = VmSnapshotState.Ready;
                    snapshot.ReadyAt = now;
                }
                logger.LogInformation("Snapshot {SnapshotId} of VM {VmId}: whole copies on {Holders}",
                    snapshot.Id, vmId, string.Join(", ", counts.Select(c => $"{c.Key} ({c.Value} blocks charged)")));
            }
            else
                await ChargeAsync(snapshot, now, final: false);

            if (!await dataStore.SaveSnapshotAsync(snapshot)) continue;
            if (!wasReady && snapshot.State == VmSnapshotState.Ready)
                await notices.AddAsync(snapshot.OwnerId, $"snapshot-ready:{snapshot.Id}", VmMessageLevel.Info,
                    $"The snapshot {snapshot.Name} of your VM {snapshot.VmName} is ready.", $"/vms/{vmId}");
        }
    }

    private static bool SameAs<T>(Dictionary<string, T> a, Dictionary<string, T> b) where T : struct =>
        a.Count == b.Count && a.All(x => b.TryGetValue(x.Key, out var y) && x.Value.Equals(y));

    private static UInt128 Key(byte[] digest) => MemoryMarshal.Read<UInt128>(digest);

    private const int SampleSize = 50; // as many as for a VM's copies, see LazysyncManager

    private static List<string> Sample(VmSnapshot snapshot, List<byte[]> blocks)
    {
        var some = blocks.ToArray();
        Random.Shared.Shuffle(some);
        return [.. snapshot.Lists, .. some.Take(SampleSize).Select(b => BlockLists.NameOfDigest(b))];
    }

    /// <summary>How much of a new snapshot the other node has that has most of it.</summary>
    private static async Task<CopyProgress> MeasureAsync(
        VmSnapshot snapshot, List<byte[]> blocks, List<LazysyncManager.BlockStore> others,
        Func<LazysyncManager.BlockStore, List<string>, string, Task<HashSet<string>?>> ask, DateTime now)
    {
        var names = blocks.Select(b => BlockLists.NameOfDigest(b)).ToList();
        var answers = await Task.WhenAll(others.Select(async s => (s.NodeId, Has: await ask(s, names, snapshot.Id))));
        var best = answers.MaxBy(a => a.Has?.Count ?? -1);
        // From the store that was ahead last, or the speed would be that of two.
        var before = snapshot.Progress?.Holders?.SequenceEqual([best.NodeId]) == true ? snapshot.Progress : null;
        return CopyProgress.Measure(
            before, best.Has?.Count ?? 0, snapshot.Progress?.Copied ?? 0, blocks.Count, best.NodeId == null ? [] : [best.NodeId], best.Has == null, now);
    }

    /// <summary>The different blocks of a snapshot, by SHA-256. Null if no store that has the lists answers.</summary>
    private async Task<List<byte[]>?> BlocksAsync(VmSnapshot snapshot, List<LazysyncManager.BlockStore> stores, CancellationToken ct)
    {
        var likely = stores.Where(s => s.Url != null)
            .OrderByDescending(s => snapshot.Holders.ContainsKey(s.NodeId) || s.NodeId == snapshot.NodeId).ToList();
        foreach (var name in snapshot.Lists.Where(l => !_lists.ContainsKey(l)))
            foreach (var store in likely)
                if (await FetchAsync(store, name, ct) is { } list && BlockLists.Read([list], BlockSizeConstants.VmOverlayKb) is { } places)
                {
                    var digests = places.Values.Distinct().Select(BlockLists.DigestOf).ToList();
                    if (digests.Contains(null)) break;
                    _lists[name] = digests.ToArray()!;
                    break;
                }

        var blocks = new List<byte[]>();
        var seen = new HashSet<UInt128>();
        foreach (var name in snapshot.Lists)
        {
            if (!_lists.TryGetValue(name, out var list)) return null;
            blocks.AddRange(list.Where(b => seen.Add(Key(b))));
        }
        return blocks.Count > 0 ? blocks : null;
    }

    private async Task<byte[]?> FetchAsync(LazysyncManager.BlockStore store, string name, CancellationToken ct)
    {
        if ((await dataStore.GetNodeAsync(store.NodeId))?.SystemVmObligations
                .FirstOrDefault(o => o.Role == SystemVmRole.BlockStore)?.StateJson is not { Length: > 0 } state ||
            JsonSerializer.Deserialize<BlockStoreObligationState>(state, JsonOptions.Wire)?.AuthToken is not { Length: > 0 } token)
            return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{store.Url}/blocks/{name}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
            patience.CancelAfter(TimeSpan.FromSeconds(35)); // up to 1 MB over a slow home connection
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, patience.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > BlockLists.MaxBytes) return null;
            await response.Content.LoadIntoBufferAsync(BlockLists.MaxBytes);
            var list = await response.Content.ReadAsByteArrayAsync(patience.Token);
            return BlockLists.NameOf(list) == name ? list : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug("The block store of node {NodeId} gave no list {List}: {Error}", store.NodeId, name, ex.Message);
            return null;
        }
    }

    // ── What it costs ────────────────────────────────────────────────────────

    /// <summary>Charges for the time since the last charge. The caller saves the snapshot.</summary>
    /// <param name="final">Also for a short time, because the count changes or the snapshot is deleted.</param>
    public async Task ChargeAsync(VmSnapshot snapshot, DateTime now, bool final)
    {
        if (snapshot.Holders.Count == 0 || snapshot.ChargedUntil is not { } since) return;
        if (now - since < ChargedPeriod && !final && snapshot.UnpaidSince == null) return;

        var payable = new Dictionary<string, decimal>();
        var elsewhere = 0m; // what others than DeCloud are paid
        var kept = false;
        foreach (var (nodeId, blocks) in snapshot.Holders)
            if (await dataStore.GetNodeAsync(nodeId) is { Status: NodeStatus.Online } node && !await dataStore.LacksRelayAsync(node))
            {
                kept = true;
                if (blocks == 0) continue;
                payable[nodeId] = Math.Round(blocks * PriceOf(snapshot, nodeId) * (decimal)(now - since).TotalHours, 12);
                if (!platformNodes.IsOwn(node)) elsewhere += payable[nodeId];
            }
        var cost = payable.Values.Sum();

        // If it can't be read this throws, and the time stays open: "we don't know" must not count as "no credit".
        var credit = await balance.GetCreditAsync(snapshot.OwnerId);
        snapshot.ChargedUntil = now;
        if (!kept) return; // free of charge while no node has it; that says nothing about the credit
        if (!credit.Covers(cost, elsewhere) || credit.Total <= 0m)
        {
            await KeepUnpaidAsync(snapshot, now);
            return; // unpaid time is never charged for later
        }
        if (snapshot.UnpaidSince != null)
        {
            snapshot.UnpaidSince = null;
            return;
        }
        // Saved before it is recorded: after a crash in between, some time is free and none is charged twice.
        // Nor is it if somebody else charged for this time meanwhile, such as a second click on "Delete".
        if (cost == 0m || !await dataStore.SaveSnapshotAsync(snapshot, chargedUntil: since)) return;
        foreach (var (nodeId, amount) in payable)
            await settlement.RecordStorageRewardAsync(snapshot.OwnerId, snapshot.VmId, nodeId, amount, since, now, forSnapshot: true);
    }

    private async Task KeepUnpaidAsync(VmSnapshot snapshot, DateTime now)
    {
        snapshot.UnpaidSince ??= now;
        var deletedAt = snapshot.UnpaidSince.Value + UnpaidPatience;
        // Once for all of the owner's snapshots, until they buy credits again.
        var lastAdded = (await credits.GetEntriesAsync(snapshot.OwnerId)).FirstOrDefault()?.Id;
        if (now >= deletedAt && await dataStore.GetVmAsync(snapshot.VmId) is not { ComplianceHold: true })
        {
            snapshot.State = VmSnapshotState.Deleted;
            await notices.AddAsync(snapshot.OwnerId, $"snapshot-unpaid-deleted:{snapshot.Id}", VmMessageLevel.Error,
                $"The snapshot {snapshot.Name} of your VM {snapshot.VmName} was deleted, because there was no credit for it for 30 days.", "/wallet");
        }
        else if (now >= deletedAt - LastWarning)
            await notices.AddAsync(snapshot.OwnerId, $"snapshots-unpaid-last:{lastAdded}", VmMessageLevel.Error,
                $"There is no credit left that can pay for your snapshots. They are deleted on {deletedAt:d MMM yyyy}. Buy credits to keep them.", "/wallet");
        else
            await notices.AddAsync(snapshot.OwnerId, $"snapshots-unpaid:{lastAdded}", VmMessageLevel.Warning,
                $"There is no credit left that can pay for your snapshots. They are kept until {deletedAt:d MMM yyyy} and then deleted. Buy credits to keep them.", "/wallet");
    }
}
