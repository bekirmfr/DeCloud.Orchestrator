using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Json;
using Microsoft.Extensions.Options;
using NSec.Cryptography;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.SystemVm;

namespace Orchestrator.Services;

/// <summary>What a block store signed, as the exact bytes that it signed.</summary>
public sealed record SignedConfirmation(byte[] Statement, byte[] Signature);

/// <summary>
/// Says that every block of one version of a VM is on other nodes. Made by the block store on
/// the VM's own node, which asked the stores that keep the copies.
/// </summary>
/// <param name="Copies">Copies of each block. Fewer than the customer asked for where there aren't enough stores.</param>
/// <param name="Blocks">Different blocks of the disk, without <paramref name="Lists"/>.</param>
/// <param name="Lists">The blocks that say where on the disk each block belongs: see <see cref="BlockLists"/>.</param>
/// <param name="Holders">Block store → how many of the blocks and lists it has.</param>
/// <param name="Host">The block store that counted and signed.</param>
public sealed record CopyConfirmation(
    string VmId, int Version, int Copies, int Blocks, List<string> Lists,
    int BlockSizeKb, long TotalBytes, Dictionary<string, int> Holders, string Host, DateTime CountedAt)
{
    // The same key also proves the store's identity to others. The prefix makes sure that a
    // signature made for one can't be used as the other.
    private const string Prefix = "decloud: copies confirmed\n";

    /// <summary>What <paramref name="host"/> confirmed about a VM, or null if it didn't.</summary>
    public static CopyConfirmation? Open(SignedConfirmation? signed, string vmId, string host)
    {
        if (signed?.Statement == null || signed.Signature == null) return null;
        if (ObligationStateGenerator.PublicKeyOf(host) is not { } key) return null;
        if (!PublicKey.TryImport(SignatureAlgorithm.Ed25519, key, KeyBlobFormat.RawPublicKey, out var publicKey) ||
            !SignatureAlgorithm.Ed25519.Verify(
                publicKey!, [.. Encoding.UTF8.GetBytes(Prefix), .. signed.Statement], signed.Signature))
            return null;
        try
        {
            var c = JsonSerializer.Deserialize<CopyConfirmation>(signed.Statement, JsonOptions.Wire);
            return c is { Version: > 0, Copies: > 0, Blocks: > 0, Lists: not null, Holders: not null } &&
                   c.VmId == vmId && c.Host == host
                ? c
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Which block belongs where on a disk, written down in blocks of its own so that it is kept
/// with the copies. Each list covers a fixed part of the disk and has a line
/// "&lt;place in bytes&gt; &lt;block&gt;" for each block there that isn't all zeros. The block
/// stores write the same (blockstore/src/confirm.go).
/// </summary>
public static class BlockLists
{
    public const int MaxBytes = 1024 * 1024;
    private const int BlocksPerList = 8192;

    /// <summary>The lists of a disk, by name only.</summary>
    public static List<string> NamesOf(Dictionary<long, string> chunkMap, int blockSizeKb) =>
        chunkMap.GroupBy(b => b.Key / (BlocksPerList * blockSizeKb * 1024L)).OrderBy(part => part.Key)
            .Select(part => NameOf(Encoding.UTF8.GetBytes(
                string.Concat(part.OrderBy(b => b.Key).Select(b => $"{b.Key} {b.Value}\n")))))
            .ToList();

    /// <summary>The name of a block follows from its content: CIDv1, raw, SHA-256.</summary>
    public static string NameOf(ReadOnlySpan<byte> block) => NameOfDigest(SHA256.HashData(block));

    private const string Base32 = "abcdefghijklmnopqrstuvwxyz234567";

    /// <summary>The name of the block with this SHA-256.</summary>
    public static string NameOfDigest(ReadOnlySpan<byte> digest)
    {
        ReadOnlySpan<byte> cid = [0x01, 0x55, 0x12, 0x20, .. digest];

        var name = new StringBuilder("b");
        int buffer = 0, bits = 0;
        foreach (var b in cid)
        {
            buffer = (buffer << 8) | b;
            for (bits += 8; bits >= 5; bits -= 5)
                name.Append(Base32[(buffer >> (bits - 5)) & 31]);
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) name.Append(Base32[(buffer << (5 - bits)) & 31]);
        return name.ToString();
    }

    /// <summary>The SHA-256 in a block's name, or null if it isn't such a name.</summary>
    public static byte[]? DigestOf(string name)
    {
        var cid = new byte[36];
        int buffer = 0, bits = 0, length = 0;
        foreach (var letter in name.AsSpan(1))
        {
            var value = Base32.IndexOf(letter);
            if (value < 0) return null;
            buffer = (buffer << 5) | value;
            if ((bits += 5) < 8) continue;
            if (length == cid.Length) return null;
            cid[length++] = (byte)(buffer >> (bits -= 8));
            buffer &= (1 << bits) - 1;
        }
        return length == cid.Length && cid.AsSpan(0, 4).SequenceEqual<byte>([0x01, 0x55, 0x12, 0x20]) ? cid[4..] : null;
    }

    /// <summary>Where the blocks of a disk belong, or null if the lists don't say it properly.</summary>
    public static Dictionary<long, string>? Read(IEnumerable<byte[]> lists, int blockSizeKb)
    {
        var chunkMap = new Dictionary<long, string>();
        foreach (var line in lists.SelectMany(l => Encoding.UTF8.GetString(l).Split('\n', StringSplitOptions.RemoveEmptyEntries)))
        {
            var space = line.IndexOf(' ');
            if (space < 0 || !long.TryParse(line.AsSpan(0, space), NumberStyles.None, CultureInfo.InvariantCulture, out var place) ||
                place % (blockSizeKb * 1024L) != 0 || space + 1 == line.Length || !chunkMap.TryAdd(place, line[(space + 1)..]))
                return null;
        }
        return chunkMap;
    }
}

/// <summary>
/// Learns from the nodes which copies are complete. The block stores count by themselves, also
/// while the orchestrator is away; each node passes on what its store knows, about its own VMs
/// and about those it keeps copies of. So the orchestrator hears of the newest complete copy
/// even if the VM's own node is gone.
///
/// A confirmation says what a lost VM is rebuilt from. It pays nobody: for that,
/// <see cref="LazysyncManager"/> asks the stores.
/// </summary>
public sealed class CopyConfirmations
{
    // No manifest that fits into the database has more.
    private const int MaxLists = 64;

    /// <summary>A confirmation that can't be used before its lists are here.</summary>
    private sealed record Waiting(CopyConfirmation Confirmation, Dictionary<string, byte[]?> Lists, DateTime Since)
    {
        public IEnumerable<string> Missing => Lists.Where(l => l.Value == null).Select(l => l.Key);
    }

    /// <summary>What is known about a VM since this process started.</summary>
    private sealed class Known
    {
        public CopyConfirmation? Newest;
        public DateTime TakenAt;
        public Waiting? Waiting;
        public readonly ConcurrentDictionary<string, DateTime> ReportedBy = new(); // node → when
    }

    private readonly ConcurrentDictionary<string, Known> _vms = new();
    private readonly SemaphoreSlim _oneAtATime = new(1);
    private readonly DateTime _startedAt = DateTime.UtcNow;
    private readonly DataStore _dataStore;
    private readonly LazysyncOptions _options;
    private readonly ILogger<CopyConfirmations> _logger;

    public CopyConfirmations(DataStore dataStore, IOptions<LazysyncOptions> options, ILogger<CopyConfirmations> logger)
    {
        _dataStore = dataStore;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Takes what a node's block store knows. Returns the lists that are still needed for it.</summary>
    public async Task<List<string>> TakeAsync(
        string nodeId, Dictionary<string, SignedConfirmation> confirmations, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var (vmId, signed) in confirmations)
        {
            var vm = await _dataStore.GetVmAsync(vmId);
            if (vm is not { NodeId: not null, Spec.ReplicationFactor: > 0 } || vm.Status == VmStatus.Deleted)
            {
                _vms.TryRemove(vmId, out _);
                continue;
            }

            // Only the store on the VM's node may speak for it, not the one it was moved away from.
            var host = await _dataStore.GetNodeAsync(vm.NodeId) is { } node
                ? BlockStoreService.IssuedPeerId(node, SystemVmRole.BlockStore)
                : null;
            if (host == null || CopyConfirmation.Open(signed, vmId, host) is not { } c)
            {
                _logger.LogDebug("VM {VmId}: confirmation from node {NodeId} is not by the VM's block store", vmId, nodeId);
                continue;
            }
            if (c.Lists.Count is 0 or > MaxLists || c.Lists.Distinct().Count() != c.Lists.Count ||
                c.BlockSizeKb != BlockSizeConstants.VmOverlayKb)
            {
                _logger.LogDebug("VM {VmId}: v{Version} can't be rebuilt from this confirmation alone", vmId, c.Version);
                continue;
            }

            await _oneAtATime.WaitAsync(ct);
            try
            {
                var known = _vms.GetOrAdd(vmId, _ => new Known());
                if (known.Newest is not { } newest || newest.Host != c.Host ||
                    (c.Version, c.CountedAt).CompareTo((newest.Version, newest.CountedAt)) > 0)
                {
                    known.Newest = c;
                    known.TakenAt = DateTime.UtcNow;
                    known.Waiting = null;
                    await UseAsync(known, vm);
                }
                known.ReportedBy[nodeId] = DateTime.UtcNow;
                if (known.Waiting != null) missing.AddRange(known.Waiting.Missing);
            }
            finally
            {
                _oneAtATime.Release();
            }
        }
        return missing;
    }

    /// <summary>Takes a list that <see cref="TakeAsync"/> asked for. Any other block is ignored.</summary>
    public async Task TakeListAsync(byte[] list, CancellationToken ct)
    {
        var name = BlockLists.NameOf(list);
        await _oneAtATime.WaitAsync(ct);
        try
        {
            foreach (var (vmId, known) in _vms)
            {
                if (known.Waiting is not { } waiting || !waiting.Lists.ContainsKey(name)) continue;
                waiting.Lists[name] = list;
                if (!waiting.Missing.Any() && await _dataStore.GetVmAsync(vmId) is { } vm)
                    await UseAsync(known, vm);
            }
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>Makes the newest confirmation the version that the VM is rebuilt from, if its lists are here.</summary>
    private async Task UseAsync(Known known, VirtualMachine vm)
    {
        var c = known.Newest!;
        var manifest = await _dataStore.GetManifestAsync(vm.Id)
            ?? new ManifestRecord { VmId = vm.Id, ReplicationFactor = vm.Spec.ReplicationFactor };
        if (c.Version < manifest.ConfirmedVersion) return;

        if (c.Version > manifest.ConfirmedVersion)
        {
            Dictionary<long, string>? chunkMap;
            if (manifest.Version == c.Version && BlockLists.NamesOf(manifest.CurrentChunkMap, c.BlockSizeKb).SequenceEqual(c.Lists))
                chunkMap = manifest.CurrentChunkMap;
            else if (known.Waiting == null)
            {
                known.Waiting = new Waiting(c, c.Lists.ToDictionary(l => l, _ => (byte[]?)null), DateTime.UtcNow);
                return;
            }
            else
                chunkMap = BlockLists.Read(c.Lists.Select(l => known.Waiting.Lists[l]!), c.BlockSizeKb);
            known.Waiting = null;

            if (chunkMap == null || chunkMap.Values.Distinct().Count() != c.Blocks)
            {
                _logger.LogWarning("VM {VmId}: the lists of v{Version} don't fit its confirmation, ignoring it", vm.Id, c.Version);
                return;
            }

            var hadNone = manifest.ConfirmedVersion == 0;
            if (c.Version > manifest.Version) // the node made it while the orchestrator was away
            {
                manifest.Version = c.Version;
                manifest.RootCid = RootOf(chunkMap);
                manifest.CurrentChunkMap = chunkMap;
                manifest.BlockCount = chunkMap.Count;
                manifest.TotalBytes = c.TotalBytes;
                manifest.RegisteredAt = DateTime.UtcNow;
                await _dataStore.SaveManifestVersionAsync(manifest);
            }
            manifest.ConfirmedVersion = c.Version;
            manifest.ConfirmedRootCid = RootOf(chunkMap);
            manifest.ConfirmedChunkMap = chunkMap;
            _logger.LogInformation(
                "VM {VmId} ConfirmedVersion → {Version}, counted by the block stores: {Blocks} blocks, {Copies} copies",
                vm.Id, c.Version, c.Blocks, c.Copies);
            if (hadNone) await LetItBeRebuiltAsync(vm.Id, c.Version);
        }
        manifest.ConfirmedByStores = true;
        await _dataStore.SaveManifestConfirmationAsync(manifest);
    }

    /// <summary>A VM that was given up because nobody knew of a complete copy, and now there is one.</summary>
    private async Task LetItBeRebuiltAsync(string vmId, int version)
    {
        var vm = await _dataStore.GetVmAsync(vmId);
        if (vm is not { Status: VmStatus.Error, LazysyncStatus: LazysyncStatus.Unrecoverable }) return;
        vm.LazysyncStatus = LazysyncStatus.Recovering;
        vm.PushMessage($"A complete copy was found on another node (v{version}). The VM will be rebuilt from it.",
            VmMessageLevel.Info, "replication");
        vm.UpdatedAt = DateTime.UtcNow;
        await _dataStore.SaveVmAsync(vm);
    }

    /// <summary>The fingerprint of a version, as the node agent makes it.</summary>
    private static string RootOf(Dictionary<long, string> chunkMap) =>
        BlockLists.NameOf(Encoding.UTF8.GetBytes(string.Join("\n", chunkMap.OrderBy(b => b.Key).Select(b => b.Value))));

    /// <summary>The newest confirmation of a VM and when it came, or null while none did.</summary>
    public (CopyConfirmation Confirmation, DateTime TakenAt)? Newest(string vmId) =>
        _vms.TryGetValue(vmId, out var known) && known.Newest is { } c ? (c, known.TakenAt) : null;

    /// <summary>Whether the nodes had the time to report since this process started.</summary>
    public bool NodesHadTimeToReport(DateTime? since = null) =>
        DateTime.UtcNow - (since > _startedAt ? since.Value : _startedAt) > _options.ReportPatience;

    /// <summary>
    /// Whether the orchestrator knows the newest version that a lost VM can be rebuilt from.
    /// The stores delete older copies once they have a newer complete one, also while the
    /// orchestrator is away. So a node that keeps a copy must have reported after the VM's own
    /// node was heard last.
    /// </summary>
    public async Task<bool> KnowsNewestAsync(VirtualMachine vm, DateTime? hostLastSeen)
    {
        var known = _vms.GetValueOrDefault(vm.Id);
        if (known != null && known.ReportedBy.Any(r => r.Key != vm.NodeId && r.Value > (hostLastSeen ?? DateTime.MinValue)))
            return known.Waiting is not { } waiting || NodesHadTimeToReport(waiting.Since);

        // Nodes with an earlier release never report, and the orchestrator counted for them.
        return await _dataStore.GetManifestAsync(vm.Id) is not { ConfirmedByStores: true } && NodesHadTimeToReport(hostLastSeen);
    }
}
