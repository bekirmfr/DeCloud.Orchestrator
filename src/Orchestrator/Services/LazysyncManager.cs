using Microsoft.Extensions.Options;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Json;
using DeCloud.Shared.Models;
using Orchestrator.Models;
using Orchestrator.Persistence;
using System.Text.Json;

namespace Orchestrator.Services;

/// <summary>
/// Background service that checks which VM disks have full copies on other nodes.
///
/// The block stores count the copies by themselves, and the nodes report the result
/// (<see cref="CopyConfirmations"/>). Every cycle, for each replicated VM, the stores named in
/// it are asked for a few blocks picked at random (POST /blocks/has). A store that lost or
/// deleted blocks can't know which ones it will be asked for. If all have them, the copies are
/// billed. If anything is missing, or the stores have not confirmed the VM lately, all blocks
/// are checked at all other nodes:
///
///   Every block of the current version on at least ReplicationFactor nodes
///      -> that version is confirmed: a lost VM can be rebuilt from it, and its copies are billed.
///   A block of the confirmed version on no other node any more
///      -> the confirmation is withdrawn. The block stores copy the blocks again by themselves.
///
/// A store that gives no answer proves nothing: its copies count for no new confirmation, and
/// a confirmation that rests on them stays.
///
/// The stores' HTTP API is reached at their mesh address through the orchestrator's
/// wg-relay-client interface (10.20.0.1), as in VmSchedulerService's pre-flight check.
/// </summary>
public class LazysyncManager : BackgroundService
{
    // A store that lacks 5% of the blocks passes with a chance of 1 in 13, one that lacks 10%
    // with 1 in 194. It is asked again every cycle.
    private const int SampleSize = 50;

    private readonly IServiceProvider _serviceProvider;
    private readonly CopyConfirmations _confirmations;
    private readonly SnapshotCopies _snapshots;
    private readonly ILogger<LazysyncManager> _logger;
    private readonly HttpClient _httpClient;
    private readonly LazysyncOptions _options;

    public LazysyncManager(
        IServiceProvider serviceProvider,
        ILogger<LazysyncManager> logger,
        IHttpClientFactory httpClientFactory,
        CopyConfirmations confirmations,
        SnapshotCopies snapshots,
        IOptions<LazysyncOptions> options)
    {
        _options = options.Value;
        _confirmations = confirmations;
        _snapshots = snapshots;
        _serviceProvider = serviceProvider;
        _logger = logger;
        _httpClient = httpClientFactory.CreateClient("lazysync-audit");
        _httpClient.Timeout = TimeSpan.FromSeconds(35); // a list of blocks over a slow home connection
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("LazysyncManager started — first audit in {Delay}", _options.StartupDelay);
        await Task.Delay(_options.StartupDelay, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAuditCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "LazysyncManager audit cycle failed");
            }

            await Task.Delay(_options.AuditInterval, stoppingToken);
        }

        _logger.LogInformation("LazysyncManager stopped");
    }

    /// <summary>The block store of a node. Url is null when it can't be asked now.</summary>
    internal sealed record BlockStore(string NodeId, string? PeerId, string? Url);

    private async Task RunAuditCycleAsync(CancellationToken ct)
    {
        using var scope = _serviceProvider.CreateScope();
        var dataStore = scope.ServiceProvider.GetRequiredService<DataStore>();

        var vmIds = await dataStore.GetReplicatedManifestVmIdsAsync();
        var hasSnapshots = (await dataStore.GetLiveSnapshotsAsync()).Any(s => s.IsKept);
        if (vmIds.Count == 0 && !hasSnapshots) return;

        _logger.LogInformation("LazysyncManager: auditing {Count} manifest(s)", vmIds.Count);

        var stores = await FindBlockStoresAsync(dataStore, ct);
        foreach (var vmId in vmIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await AuditVmAsync(vmId, stores, dataStore, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "VM {VmId}: audit failed", vmId);
            }
        }
        if (hasSnapshots)
            await _snapshots.CheckAsync(stores, (store, cids, id) => AskForBlocksAsync(store, cids, id, ct), ct);
    }

    /// <summary>
    /// Every node that has, or should have, a block store. A store must answer with the
    /// identity we issued to its node: the address comes from the node itself, and one that
    /// names another node's store must not get that node's copies credited.
    /// </summary>
    private async Task<List<BlockStore>> FindBlockStoresAsync(DataStore dataStore, CancellationToken ct)
    {
        var nodes = (await dataStore.GetAllNodesAsync()).Where(n =>
            n.BlockStoreInfo != null || n.SystemVmObligations.Any(o => o.Role == SystemVmRole.BlockStore));

        return (await Task.WhenAll(nodes.Select(async node =>
        {
            var info = node.BlockStoreInfo;
            var peerId = BlockStoreService.IssuedPeerId(node, SystemVmRole.BlockStore) ?? info?.PeerId;
            if (string.IsNullOrEmpty(info?.ListenAddress) || string.IsNullOrEmpty(peerId))
                return new BlockStore(node.Id, peerId, null);

            var url = $"http://{info.ListenAddress.Split(':')[0]}:{(info.ApiPort > 0 ? info.ApiPort : 5090)}";
            try
            {
                var health = await _httpClient.GetFromJsonAsync<JsonElement>($"{url}/health", ct);
                if (health.GetProperty("peerId").GetString() == peerId)
                    return new BlockStore(node.Id, peerId, url);

                _logger.LogWarning("Block store at {Url} is not the one of node {NodeId} — ignoring it", url, node.Id);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("Block store of node {NodeId} at {Url} did not answer: {Error}", node.Id, url, ex.Message);
            }
            return new BlockStore(node.Id, peerId, null);
        }))).ToList();
    }

    private async Task AuditVmAsync(string vmId, List<BlockStore> stores, DataStore dataStore, CancellationToken ct)
    {
        var manifest = await dataStore.GetManifestAsync(vmId);
        var vm = await dataStore.GetVmAsync(vmId);
        // Version 0: the node was asked to send all blocks again and has not reported yet.
        if (manifest is not { Version: > 0 } || string.IsNullOrEmpty(vm?.NodeId)) return;

        // After a start, the nodes first have to say again what their stores confirmed.
        if (manifest.ConfirmedByStores && _confirmations.Newest(vmId) == null && !_confirmations.NodesHadTimeToReport()) return;
        if (await CheckSampleAsync(manifest, vm, stores, dataStore, ct)) return;

        // A VM is rebuilt from ALL blocks of a version, so all of them are checked.
        var current = Blocks(manifest.CurrentChunkMap);
        if (current.Count == 0) return;
        var confirmed = manifest.ConfirmedVersion > 0 ? Blocks(manifest.ConfirmedChunkMap) : [];

        // The store on the VM's own node goes down with it, so it is no copy.
        var others = stores.Where(s => s.NodeId != vm.NodeId).ToList();
        var asked = current.Union(confirmed).ToList();
        var answers = await Task.WhenAll(others.Select(async store =>
            (store.NodeId, Held: await AskForBlocksAsync(store, asked, vmId, ct))));
        var silent = answers.Where(a => a.Held == null).Select(a => a.NodeId).ToList();

        List<string> HoldersOf(string cid) =>
            answers.Where(a => a.Held?.Contains(cid) == true).Select(a => a.NodeId).ToList();

        // Per node: its part of the copies. A block on several nodes counts for an equal part at each.
        var parts = new Dictionary<string, decimal>();
        var covered = 0;
        foreach (var holders in current.Select(HoldersOf).Where(h => h.Count >= manifest.ReplicationFactor))
        {
            covered++;
            foreach (var nodeId in holders)
                parts[nodeId] = parts.GetValueOrDefault(nodeId) + 1m / holders.Count;
        }

        if (covered == current.Count)
        {
            var shares = parts.ToDictionary(p => p.Key, p => Math.Round(p.Value / covered, 6));
            await ConfirmAsync(manifest, current.Count, shares, dataStore, ct);
            return;
        }

        _logger.LogInformation(
            "VM {VmId} v{Version}: {Covered}/{Total} blocks ≥{N}x remote, {Silent} block store(s) silent — not yet migration-ready",
            vmId, manifest.Version, covered, current.Count, manifest.ReplicationFactor, silent.Count);

        // Who had the confirmed version, as found here or, before that, as the VM's store counted. Null: not known.
        var keepers = vm.ReplicaShares?.Keys.ToHashSet() ??
            (_confirmations.Newest(vmId)?.Confirmation is { } c && c.Version == manifest.ConfirmedVersion
                ? stores.Where(s => s.PeerId != null && c.Holders.ContainsKey(s.PeerId)).Select(s => s.NodeId).ToHashSet()
                : null);

        // Only while the VM exists: one that waits to be rebuilt would be given up for good.
        if (vm.Status is not (VmStatus.Running or VmStatus.Stopped)) return;

        if (await dataStore.GetVmAsync(vmId) is { } latest)
        {
            // Without a count yet, the confirmed version tells which blocks have copies, and where.
            var previous = latest.CopyProgress;
            var silentHolders = silent.Intersect(previous?.Holders ?? keepers?.ToList() ?? []).ToList();
            latest.CopyProgress = CopyProgress.Measure(
                previous, covered, previous?.Copied ?? current.Count(confirmed.Contains), current.Count,
                [.. answers.Where(a => a.Held?.Overlaps(current) == true).Select(a => a.NodeId), .. silentHolders],
                silentHolders.Count > 0, DateTime.UtcNow);
            await dataStore.SaveVmAsync(latest);
        }

        if (confirmed.Count == 0)
        {
            // Not all copies that the customer asked for, but the VM can be rebuilt from these.
            if (SharesOf(HoldersOfAll(current), manifest) is { Count: > 0 } first)
            {
                await ConfirmAsync(manifest, current.Count, first, dataStore, ct);
                return;
            }
            // After a move, or a confirmation dropped by an earlier release, the VM can
            // still name the holders of the copy it had. Nothing is confirmed, so nothing is billed.
            if (vm.ReplicaShares != null || vm.CurrentManifestBlockCount != null)
                await MarkUnprotectedAsync(vmId, dataStore);
            return;
        }

        // Is the version confirmed earlier still there? A silent store that held a part of it may
        // still do so; one that never did tells nothing, and must not hold up the answer.
        if (silent.Any(id => keepers?.Contains(id) != false)) return;
        var lost = confirmed.Count(cid => HoldersOf(cid).Count == 0);
        if (lost > 0)
            await WithdrawConfirmationAsync(manifest, lost, confirmed.Count, dataStore, ct);
        else if (vm.ReplicaShares != null && confirmed.Any(cid => HoldersOf(cid).Count < manifest.ReplicationFactor))
        {
            // Still there, but not as often as the customer asked for. The whole copies count.
            if (SharesOf(HoldersOfAll(confirmed), manifest) is { Count: > 0 } left)
                await MarkProtectedAsync(manifest, confirmed.Count, left, dataStore, stillCopying: true);
            else
                await MarkUnprotectedAsync(vmId, dataStore);
        }

        List<string> HoldersOfAll(HashSet<string> blocks) =>
            answers.Where(a => a.Held?.IsSupersetOf(blocks) == true).Select(a => a.NodeId).ToList();
    }

    /// <summary>
    /// The part of the copies on each node that has a whole one. If there are fewer nodes than
    /// copies, the parts add up to less than 1: only what is there is billed.
    /// </summary>
    private static Dictionary<string, decimal> SharesOf(List<string> holders, ManifestRecord manifest) =>
        holders.ToDictionary(id => id, _ => Math.Round(1m / Math.Max(holders.Count, manifest.ReplicationFactor), 6));

    /// <summary>
    /// Asks the stores that keep a VM, as its own store counted them, for some of its blocks.
    /// False if that doesn't prove that they all have it. They can be fewer than the customer asked
    /// for: a store confirms fewer only if there are no more nodes that may keep a copy.
    /// </summary>
    private async Task<bool> CheckSampleAsync(
        ManifestRecord manifest, VirtualMachine vm, List<BlockStore> stores, DataStore dataStore, CancellationToken ct)
    {
        if (_confirmations.Newest(vm.Id) is not var (c, takenAt) || c.Version != manifest.ConfirmedVersion ||
            c.Host != stores.FirstOrDefault(s => s.NodeId == vm.NodeId)?.PeerId)
            return false;

        // The newest version is usually still being copied. Only if that takes long is it
        // worth counting how far it is.
        if (c.Version < manifest.Version && DateTime.UtcNow - takenAt > _options.ReportPatience) return false;

        var holders = stores.Where(s => s.PeerId != null && s.NodeId != vm.NodeId &&
            c.Holders.GetValueOrDefault(s.PeerId) >= c.Blocks + c.Lists.Count).ToList();
        if (holders.Count == 0 || holders.Count < Math.Min(c.Copies, manifest.ReplicationFactor)) return false;

        var sample = Blocks(manifest.ConfirmedChunkMap).ToArray();
        Random.Shared.Shuffle(sample);
        sample = sample[..Math.Min(SampleSize, sample.Length)];
        var answers = await Task.WhenAll(holders.Select(s => AskForBlocksAsync(s, [.. sample], vm.Id, ct)));
        if (sample.Length == 0 || answers.Any(held => held == null || !held.IsSupersetOf(sample))) return false;

        await MarkProtectedAsync(manifest, c.Blocks,
            SharesOf([.. holders.Select(s => s.NodeId)], manifest), dataStore);
        return true;
    }

    private static HashSet<string> Blocks(Dictionary<long, string>? chunkMap) =>
        (chunkMap ?? []).Values.Where(c => !string.IsNullOrEmpty(c)).ToHashSet();

    /// <summary>Which of these blocks the store holds, or null if it gave no answer.</summary>
    private async Task<HashSet<string>?> AskForBlocksAsync(
        BlockStore store, List<string> cids, string vmId, CancellationToken ct)
    {
        if (store.Url == null) return null;
        try
        {
            using var response = await _httpClient.PostAsJsonAsync($"{store.Url}/blocks/has", new { cids }, ct);
            response.EnsureSuccessStatusCode();
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            return answer.GetProperty("present").EnumerateArray().Select(c => c.GetString()!).ToHashSet();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(
                "VM {VmId}: block store of node {NodeId} did not say which blocks it holds: {Error}",
                vmId, store.NodeId, ex.Message);
            return null;
        }
    }

    /// <summary>Every block of <paramref name="checkedManifest"/>'s version has enough copies.</summary>
    private async Task ConfirmAsync(
        ManifestRecord checkedManifest, int blockCount, Dictionary<string, decimal> shares, DataStore dataStore, CancellationToken ct)
    {
        // The node may have reported a newer version while the stores were asked. Keep it.
        var manifest = await dataStore.GetManifestAsync(checkedManifest.VmId);
        if (manifest == null) return;

        var isNew = manifest.ConfirmedVersion != checkedManifest.Version;
        if (isNew)
        {
            manifest.ConfirmedVersion = checkedManifest.Version;
            manifest.ConfirmedRootCid = checkedManifest.RootCid;
            manifest.ConfirmedChunkMap = checkedManifest.CurrentChunkMap;
            await dataStore.SaveManifestConfirmationAsync(manifest);
            _logger.LogInformation(
                "VM {VmId} ConfirmedVersion → {Version} ({Blocks} × {BlockSizeKb} KB, replication={Factor}x confirmed)",
                manifest.VmId, manifest.ConfirmedVersion, blockCount, manifest.BlockSizeKb, manifest.ReplicationFactor);
        }

        var vm = await MarkProtectedAsync(manifest, blockCount, shares, dataStore);

        // Fire-and-forget: tell the hosting node's block store which blocks are safe elsewhere,
        // so it evicts those first when it runs out of space. Without it, it evicts the oldest.
        if (isNew && await dataStore.GetNodeAsync(vm?.NodeId ?? "") is { } hostNode)
            _ = PushConfirmedBlocksAsync(hostNode, manifest.VmId, manifest.ConfirmedChunkMap.Values.ToList(), ct);
    }

    /// <summary>Whole copies of the confirmed version were found, so they are billed.</summary>
    private static async Task<VirtualMachine?> MarkProtectedAsync(
        ManifestRecord manifest, int blockCount, Dictionary<string, decimal> shares, DataStore dataStore, bool stillCopying = false)
    {
        var vm = await dataStore.GetVmAsync(manifest.VmId);

        // Replication is billed on what was just found, not on what the node reported.
        // A VM that is being rebuilt keeps its status: the scheduler goes by it.
        if (vm?.Status is VmStatus.Running or VmStatus.Stopped)
        {
            vm.CurrentManifestBlockCount = blockCount;
            vm.ReplicaShares = shares;
            vm.CurrentManifestBlockSizeKb = manifest.BlockSizeKb;
            vm.LastLazysyncAt = DateTime.UtcNow;
            if (manifest.ConfirmedVersion >= manifest.ReadersSince) vm.CopyReaders = manifest.Readers;
            vm.LazysyncStatus = LazysyncStatus.Protected;
            if (!stillCopying) vm.CopyProgress = null;
            await dataStore.SaveVmAsync(vm);
        }
        return vm;
    }

    /// <summary>Blocks of the confirmed version are on no other node any more: no rebuild from it is possible.</summary>
    private async Task WithdrawConfirmationAsync(
        ManifestRecord checkedManifest, int lost, int total, DataStore dataStore, CancellationToken ct)
    {
        _logger.LogWarning(
            "VM {VmId}: {Lost}/{Total} blocks of confirmed v{Version} are on no other node any more — confirmation withdrawn",
            checkedManifest.VmId, lost, total, checkedManifest.ConfirmedVersion);

        if (lost == total)
        {
            await TriggerReseedAsync(checkedManifest, dataStore, ct);
            return;
        }

        var manifest = await dataStore.GetManifestAsync(checkedManifest.VmId);
        if (manifest == null) return;
        manifest.ConfirmedVersion = 0;
        manifest.ConfirmedRootCid = null;
        manifest.ConfirmedChunkMap = [];
        await dataStore.SaveManifestConfirmationAsync(manifest);
        await MarkUnprotectedAsync(manifest.VmId, dataStore);
    }

    /// <summary>No full copy, so nothing to bill until there is one again.</summary>
    private static async Task<VirtualMachine?> MarkUnprotectedAsync(string vmId, DataStore dataStore)
    {
        var vm = await dataStore.GetVmAsync(vmId);
        if (vm == null) return null;
        vm.LazysyncStatus = LazysyncStatus.Replicating;
        vm.CurrentManifestBlockCount = null;
        vm.ReplicaShares = null;
        await dataStore.SaveVmAsync(vm);
        return vm;
    }

    /// <summary>
    /// POST the confirmed CID list to the hosting NodeAgent → NodeAgent forwards
    /// to the local BlockStore VM → binary writes confirmed/{vmId}.cids.
    /// GC reads that file and evicts confirmed blocks before the LRU pass.
    /// Non-fatal: failure is logged at Debug and the binary falls back to LRU.
    /// </summary>
    private async Task PushConfirmedBlocksAsync(
        Node node, string vmId, List<string> confirmedCids, CancellationToken ct)
    {
        try
        {
            var agentUrl = NodeAgentTls.AddressOf(node);
            if (agentUrl == null)
            {
                _logger.LogDebug(
                    "VM {VmId}: skipping confirmed-blocks push — node {NodeId} has no reachable URL",
                    vmId, node.Id);
                return;
            }

            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                vmId,
                cids = confirmedCids
            });

            using var request = new HttpRequestMessage(HttpMethod.Post, $"{agentUrl}/api/blockstore/confirmed")
            {
                Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json")
            };
            _serviceProvider.GetRequiredService<NodeAgentKeys>().Apply(request.Headers, node);

            // Short timeout — this is best-effort, not on the critical path.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var agentClient = _serviceProvider.GetRequiredService<NodeAgentTls>().Client(node, _httpClient.Timeout);
            var response = await agentClient.SendAsync(request, cts.Token);

            if (response.IsSuccessStatusCode)
                _logger.LogDebug(
                    "VM {VmId}: pushed {Count} confirmed CIDs to node {NodeId}",
                    vmId, confirmedCids.Count, node.Id);
            else
                _logger.LogDebug(
                    "VM {VmId}: confirmed-blocks push returned {Status} from node {NodeId}",
                    vmId, response.StatusCode, node.Id);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex,
                "VM {VmId}: confirmed-blocks push to node {NodeId} failed (non-fatal)",
                vmId, node.Id);
        }
    }

    private async Task TriggerReseedAsync(
        ManifestRecord manifest, DataStore dataStore, CancellationToken ct)
    {
        // The audit loop confirms again once the daemon has pushed all blocks again. The
        // version stays: it only ever goes up, and block stores go by it to tell which
        // blocks are outdated. The daemon continues from it.
        manifest.ConfirmedVersion = 0;
        manifest.ConfirmedRootCid = null;
        manifest.ConfirmedChunkMap = [];
        manifest.ChangedBlockCids.Clear();
        manifest.CumulativeBlockCids.Clear();
        await dataStore.SaveManifestAsync(manifest);

        var vm = await MarkUnprotectedAsync(manifest.VmId, dataStore);

        // Push ReseedVm command to the hosting NodeAgent.
        // NodeAgent deletes lazysync.json; LazysyncDaemon reseeds on next cycle.
        if (vm?.NodeId == null) return;
        var node = await dataStore.GetNodeAsync(vm.NodeId);
        if (node == null) return;

        try
        {
            var commandService = _serviceProvider.GetRequiredService<INodeCommandService>();
            // Register before dispatch so ProcessCommandAcknowledgmentAsync can
            // match the ack to a tracked command. Aligns this path with the other
            // two ReseedVm dispatch sites (MaybeTriggerReannounceAsync and the
            // post-migration reseed in NodeService) — every RequiresAck command
            // must call RegisterCommand first or the ack arrives orphaned.
            var reseedId = Guid.NewGuid().ToString();
            dataStore.RegisterCommand(reseedId, manifest.VmId, node.Id, NodeCommandType.ReseedVm);
            var command = new NodeCommand(
                reseedId,
                NodeCommandType.ReseedVm,
                JsonSerializer.Serialize(new { vmId = manifest.VmId }),
                RequiresAck: true,
                TargetResourceId: manifest.VmId
            );
            await commandService.DeliverCommandAsync(node.Id, command, ct);
            _logger.LogInformation(
                "VM {VmId}: ReseedVm command {CommandId} delivered to node {NodeId}",
                manifest.VmId, reseedId, node.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "VM {VmId}: failed to deliver ReseedVm to node {NodeId}",
                manifest.VmId, vm.NodeId);
        }
    }
}
