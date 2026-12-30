using DeCloud.Shared.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>
/// REST API for block store VMs to register, announce blocks, and query the network.
///
/// Authentication, block store VMs (join, announce): HMAC-SHA256(authToken, nodeId:vmId)
/// via X-BlockStore-Token header. The authToken is generated at deploy time and stored on
/// the node's BlockStore obligation. This is the same pattern as DhtController.
/// Authentication, node agents (manifest): the node's bearer token.
///
/// Endpoints:
///   POST /api/blockstore/join      — register peer ID, get bootstrap peers (REAL)
///   GET  /api/blockstore/guests  — whom block stores may connect to, and what they keep
///   POST /api/blockstore/deleted-vms — which of these VMs were deleted
///   POST /api/blockstore/announce  — batch announce/withdraw CIDs (REAL)
///   GET  /api/blockstore/locate/{cid}  — find nodes with a block (STUB — Phase D: DHT query)
///   POST /api/blockstore/manifest      — register VM manifest from lazysync (STUB — Phase D)
///   GET  /api/blockstore/audit/{vmId}  — replication health for a VM (STUB — Phase D)
///   GET  /api/blockstore/stats         — network-wide storage metrics (REAL)
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class BlockStoreController : ControllerBase
{
    private readonly IBlockStoreService _blockStoreService;
    private readonly CopyConfirmations _confirmations;
    private readonly SnapshotCopies _snapshotCopies;
    private readonly DataStore _dataStore;
    private readonly ILogger<BlockStoreController> _logger;

    public BlockStoreController(
        IBlockStoreService blockStoreService,
        CopyConfirmations confirmations,
        SnapshotCopies snapshotCopies,
        DataStore dataStore,
        ILogger<BlockStoreController> logger)
    {
        _blockStoreService = blockStoreService;
        _confirmations = confirmations;
        _snapshotCopies = snapshotCopies;
        _dataStore = dataStore;
        _logger = logger;
    }

    // ════════════════════════════════════════════════════════════════════════
    // POST /api/blockstore/join (REAL)
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Called by block store VMs on boot to register their peer ID and receive
    /// bootstrap peers for DHT/bitswap network discovery.
    /// </summary>
    [HttpPost("join")]
    public async Task<IActionResult> Join(
        [FromBody] BlockStoreJoinRequest request,
        [FromHeader(Name = "X-BlockStore-Token")] string? token)
    {
        if (string.IsNullOrEmpty(request.NodeId) ||
            string.IsNullOrEmpty(request.VmId) ||
            string.IsNullOrEmpty(request.PeerId))
        {
            return BadRequest("Missing required fields: nodeId, vmId, peerId");
        }

        if (string.IsNullOrEmpty(token))
        {
            _logger.LogWarning(
                "Block store join rejected: missing X-BlockStore-Token from {NodeId}/{VmId}",
                request.NodeId, request.VmId);
            return Unauthorized("Missing authentication token");
        }

        var node = await _dataStore.GetNodeAsync(request.NodeId);
        if (node == null)
        {
            _logger.LogWarning("Block store join rejected: node {NodeId} not found", request.NodeId);
            return NotFound("Node not found");
        }

        // Look up the BlockStore obligation. The orchestrator pre-assigns a VmId at
        // obligation creation (NodeService.ReconcileNodeAsync) but the node-agent
        // generates the actual deployed VmId. Mirrors the adoption pattern in
        // DhtController.DhtJoin and RelayController.RegisterCallback.
        //
        // First attempt: strict VmId match (fast path for already-stamped obligations,
        // e.g., heartbeat retries after a successful join).
        var obligation = node.SystemVmObligations
            .FirstOrDefault(o => o.Role == SystemVmRole.BlockStore && o.VmId == request.VmId);

        // Self-heal: obligation has a stale VmId from pre-assignment or from a
        // replaced VM. The orchestrator learns the new VmId here via the join
        // callback. HMAC validation in the next step confirms the VM holds the
        // correct AuthToken — without that match, this self-heal does nothing
        // dangerous (the token check rejects unauthorized adoption attempts).
        if (obligation == null)
        {
            obligation = node.SystemVmObligations
                .FirstOrDefault(o => o.Role == SystemVmRole.BlockStore
                                  && !string.IsNullOrEmpty(o.AuthToken));

            if (obligation != null)
            {
                _logger.LogInformation(
                    "BlockStore join self-heal: replacing stale VmId {OldVmId} with {NewVmId} on node {NodeId}",
                    obligation.VmId, request.VmId, request.NodeId);
                obligation.VmId = request.VmId;
                obligation.Status = SystemVmStatus.Deploying;
            }
        }

        if (obligation == null)
        {
            _logger.LogWarning(
                "BlockStore join rejected: no BlockStore obligation found on node {NodeId}",
                request.NodeId);
            return NotFound("Block store VM not found on this node");
        }

        var storedToken = obligation.AuthToken;
        if (string.IsNullOrEmpty(storedToken))
        {
            _logger.LogError(
                "Block store join rejected: auth token not set on obligation for node {NodeId}",
                request.NodeId);
            return StatusCode(500, "Auth token not configured");
        }

        if (!BlockStoreService.VerifyJoinToken(token, storedToken, request.NodeId, request.VmId))
        {
            _logger.LogWarning(
                "Block store join rejected: invalid token from {NodeId}/{VmId}",
                request.NodeId, request.VmId);
            return Forbid();
        }

        // Register peer ID and update block store info
        node.BlockStoreInfo ??= new BlockStoreInfo
        {
            BlockStoreVmId = request.VmId,
            // Prefer request IP; fall back to the VM label baked at deploy time.
            // Never produce ":5001" with an empty IP — that breaks bootstrap peer generation.
            ListenAddress = !string.IsNullOrEmpty(request.AdvertiseIp)
                ? $"{request.AdvertiseIp}:{BlockStoreVmSpec.BitswapPort}"
                : (await _dataStore.GetVmAsync(request.VmId))
                      ?.Labels?.GetValueOrDefault("blockstore-advertise-ip") is { } labelIp
                      && !string.IsNullOrEmpty(labelIp)
                  ? $"{labelIp}:{BlockStoreVmSpec.BitswapPort}"
                  : string.Empty,
            ApiPort = BlockStoreVmSpec.ApiPort,
            CapacityBytes = request.CapacityBytes,
        };

        // Stamp obligation Active — mirrors DhtController.DhtJoin / RelayController.RegisterCallback.
        // Without this, the scheduler's hard-filter rejects the node for tenant VM placement
        // because it sees an unmet BlockStore obligation.
        obligation.Status = SystemVmStatus.Active;
        obligation.ActiveAt ??= DateTime.UtcNow;

        node.BlockStoreInfo.BlockStoreVmId = request.VmId; // always overwrite
        node.BlockStoreInfo.PeerId = request.PeerId;
        node.BlockStoreInfo.CapacityBytes = request.CapacityBytes;
        node.BlockStoreInfo.UsedBytes = request.UsedBytes;
        node.BlockStoreInfo.Status = BlockStoreStatus.Active;
        node.BlockStoreInfo.LastHealthCheck = DateTime.UtcNow;

        if (string.IsNullOrEmpty(node.BlockStoreInfo.ListenAddress))
        {
            _logger.LogWarning(
                "Block store join from {NodeId}/{VmId}: could not resolve advertise IP " +
                "— ListenAddress not set. Peer will not appear in bootstrap lists.",
                request.NodeId, request.VmId);
        }

        // Only store a WireGuard mesh IP (10.20.x.x) as the blockstore listen address.
        // Same guard as DhtController — GetAdvertiseIp fallbacks are unreachable as multiaddrs.
        if (request.AdvertiseIp?.StartsWith("10.20.") == true)
            node.BlockStoreInfo.ListenAddress = $"{request.AdvertiseIp}:{BlockStoreVmSpec.BitswapPort}";

        await _dataStore.SaveNodeAsync(node);

        var bootstrapPeers = await _blockStoreService.GetBootstrapPeersAsync(
            excludeNodeId: request.NodeId);

        // NOTE: local DHT discovery is the NodeAgent's responsibility — see
        // /api/system-vms/dht/peer-info. The orchestrator only knows about
        // remote blockstore peers (the global federation mesh). Co-located
        // DHT/blockstore connectivity must not depend on orchestrator
        // reachability or on system VM records being present in the data store.

        _logger.LogInformation(
            "Block store VM {VmId} joined on node {NodeId}: peerId={PeerId}, capacity={GB} GB, bootstrap peers={Count}",
            request.VmId, request.NodeId,
            request.PeerId.Length > 12 ? request.PeerId[..12] + "..." : request.PeerId,
            request.CapacityBytes / (1024 * 1024 * 1024),
            bootstrapPeers.Count);

        // The confirmed copies of the VMs hosted here stay as they are, even if this block
        // store lost its data: the audit only counts copies on other nodes. Whether a copy
        // can still be fetched is checked right before a VM is rebuilt from it
        // (VmSchedulerService.MigrationPreflightAsync).

        return Ok(new
        {
            success = true,
            bootstrapPeers,
            peerIdRegistered = request.PeerId,
        });
    }

    // ════════════════════════════════════════════════════════════════════════
    // GET /api/blockstore/guests
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Tells a block store whom it may connect to, which VMs have copies, on which node each
    /// of them runs and where its copies may be. Same proof as for joining.
    /// </summary>
    [HttpGet("guests")]
    public async Task<IActionResult> Guests(
        [FromQuery] string? nodeId,
        [FromQuery] string? vmId,
        [FromHeader(Name = "X-BlockStore-Token")] string? token) =>
        await IsBlockStoreAsync(nodeId, vmId, token)
            ? Ok(await _blockStoreService.GetGuestsAsync())
            : Unauthorized();

    // ════════════════════════════════════════════════════════════════════════
    // POST /api/blockstore/deleted-vms
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// A block store holds blocks of VMs that are missing from the guest list, and asks which
    /// of them were deleted. It must not delete copies only because a VM is not listed.
    /// </summary>
    [HttpPost("deleted-vms")]
    public async Task<IActionResult> DeletedVms(
        [FromQuery] string? nodeId,
        [FromQuery] string? vmId,
        [FromBody] List<string> vmIds,
        [FromHeader(Name = "X-BlockStore-Token")] string? token) =>
        await IsBlockStoreAsync(nodeId, vmId, token)
            ? Ok(new { vmIds = await _blockStoreService.GetDeletedVmsAsync(vmIds) })
            : Unauthorized();

    /// <summary>One answer for every reason, so nobody learns which nodes exist.</summary>
    private async Task<bool> IsBlockStoreAsync(string? nodeId, string? vmId, string? token)
    {
        var secret = string.IsNullOrEmpty(nodeId)
            ? null
            : (await _dataStore.GetNodeAsync(nodeId))?.SystemVmObligations
                .FirstOrDefault(o => o.Role == SystemVmRole.BlockStore)?.AuthToken;

        return !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(secret) &&
            BlockStoreService.VerifyJoinToken(token, secret, nodeId!, vmId ?? string.Empty);
    }

    // ════════════════════════════════════════════════════════════════════════
    // POST /api/blockstore/announce (REAL)
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Called by block store VMs to batch announce or withdraw CIDs they hold.
    /// Updates the orchestrator's secondary CID index.
    /// The DHT itself remains the primary source of truth for provider records.
    /// </summary>
    [HttpPost("announce")]
    public async Task<IActionResult> Announce(
        [FromBody] BlockStoreAnnounceRequest request,
        [FromHeader(Name = "X-BlockStore-Token")] string? token)
    {
        if (string.IsNullOrEmpty(request.NodeId) ||
            string.IsNullOrEmpty(request.VmId) ||
            request.Cids == null || request.Cids.Count == 0)
        {
            return BadRequest("Missing required fields: nodeId, vmId, cids");
        }

        if (string.IsNullOrEmpty(token))
            return Unauthorized("Missing authentication token");

        // Auth: reuse the join token verification (same HMAC pattern)
        var node = await _dataStore.GetNodeAsync(request.NodeId);
        if (node == null)
            return NotFound("Node not found");

        var obligation = node.SystemVmObligations
            .FirstOrDefault(o => o.Role == SystemVmRole.BlockStore && o.VmId == request.VmId);

        if (obligation?.AuthToken == null)
            return Unauthorized("Invalid VM credentials");

        if (!BlockStoreService.VerifyJoinToken(token, obligation.AuthToken, request.NodeId, request.VmId))
            return Forbid();

        // Update secondary index
        var action = request.Action?.ToLowerInvariant() ?? "add";
        if (action == "add")
        {
            _blockStoreService.IndexCids(request.NodeId, request.Cids);

            // Update block count on node info
            if (node.BlockStoreInfo != null)
            {
                node.BlockStoreInfo.BlockCount += request.Cids.Count;
                node.BlockStoreInfo.UsedBytes = request.UsedBytes ?? node.BlockStoreInfo.UsedBytes;
                node.BlockStoreInfo.LastHealthCheck = DateTime.UtcNow;
                await _dataStore.SaveNodeAsync(node);
            }
        }
        else if (action == "remove")
        {
            _blockStoreService.UnindexCids(request.NodeId, request.Cids);

            if (node.BlockStoreInfo != null)
            {
                node.BlockStoreInfo.BlockCount = Math.Max(0,
                    node.BlockStoreInfo.BlockCount - request.Cids.Count);
                await _dataStore.SaveNodeAsync(node);
            }
        }
        else
        {
            return BadRequest($"Unknown action '{action}': expected 'add' or 'remove'");
        }

        _logger.LogDebug(
            "Block store announce from node {NodeId}: {Action} {Count} CIDs",
            request.NodeId, action, request.Cids.Count);

        return Ok(new { success = true, recorded = request.Cids.Count });
    }

    // ════════════════════════════════════════════════════════════════════════
    // GET /api/blockstore/locate/{cid} (STUB — Phase D: DHT query)
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Find which nodes have a specific block.
    /// Phase A: queries the in-memory secondary index only.
    /// Phase D: queries the DHT's provider records for authoritative results.
    /// </summary>
    [HttpGet("locate/{cid}")]
    public async Task<IActionResult> Locate(string cid)
    {
        if (string.IsNullOrEmpty(cid))
            return BadRequest("CID is required");

        var nodeIds = _blockStoreService.LocateCid(cid);

        // Resolve node info for each provider
        var providers = new List<object>();
        foreach (var nodeId in nodeIds)
        {
            var node = await _dataStore.GetNodeAsync(nodeId);
            if (node?.BlockStoreInfo != null)
            {
                providers.Add(new
                {
                    nodeId = node.Id,
                    peerId = node.BlockStoreInfo.PeerId,
                    multiaddr = string.IsNullOrEmpty(node.BlockStoreInfo.PeerId)
                        ? null
                        : $"/ip4/{node.BlockStoreInfo.ListenAddress.Split(':')[0]}" +
                          $"/tcp/{BlockStoreVmSpec.BitswapPort}" +
                          $"/p2p/{node.BlockStoreInfo.PeerId}",
                });
            }
        }

        return Ok(new
        {
            cid,
            providers,
            replication = providers.Count,
            note = "Phase A: secondary index only. Phase D: DHT FindProviders.",
        });
    }

    // ════════════════════════════════════════════════════════════════════════
    // POST /api/blockstore/manifest (STUB — Phase D: lazysync)
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Register an updated VM overlay manifest from a lazysync cycle.
    /// Phase A: stores in-memory. Phase D: persists to MongoDB, triggers audit loop.
    /// Recovery and replication billing both rely on the manifest, so only the VM's
    /// current host may write it. The sender is taken from its token, never from the body.
    /// </summary>
    [HttpPost("manifest")]
    [Authorize(Roles = "node")]
    public async Task<IActionResult> RegisterManifest(
        [FromBody] BlockStoreManifestRequest request)
    {
        if (string.IsNullOrEmpty(request.VmId) || string.IsNullOrEmpty(request.RootCid))
            return BadRequest("Missing required fields: vmId, rootCid");

        // Phase E item 38 — reject manifest pushes from non-authoritative nodes.
        // Prevents a zombie (source node that came back online after migration) from
        // overwriting the receiving node's manifest with stale pre-migration data.
        var authorityVm = await _dataStore.GetVmAsync(request.VmId);
        if (authorityVm == null)
            return NotFound(new { error = "VM not found" });
        var senderNodeId = User.FindFirst("node_id")?.Value;
        if (string.IsNullOrEmpty(senderNodeId) || authorityVm.NodeId != senderNodeId)
        {
            _logger.LogWarning(
                "Rejecting manifest for VM {VmId} from node {Sender} — authorized node is {Owner}",
                request.VmId, senderNodeId, authorityVm.NodeId);
            return StatusCode(403, new { error = "Not the authorized host for this VM" });
        }

        var manifest = await _blockStoreService.RegisterManifestAsync(
            request.VmId,
            request.RootCid,
            request.Version,
            request.ChangedBlockCids ?? [],
            request.BlockCount,
            request.BlockSizeKb,
            request.ManifestType,
            request.TotalBytes,
            request.ReplicationFactor,
            request.ChunkMap,
            request.Readers);

        // Update VM lazysync status: Seeding during initial push, Replicating once
        // the first full manifest is registered and awaiting DHT confirmation.
        if (request.IsSeeding == true)
        {
            var vm = await _dataStore.GetVmAsync(request.VmId);
            if (vm != null && vm.LazysyncStatus == LazysyncStatus.Pending)
            {
                vm.LazysyncStatus = LazysyncStatus.Seeding;
                await _dataStore.SaveVmAsync(vm);
            }
        }
        else if (manifest.Version >= 1)
        {
            var vm = await _dataStore.GetVmAsync(request.VmId);
            // Do not overwrite Migrating status on Error VMs.
            // A VM in Status=Error with LazysyncStatus=Migrating is awaiting
            // scheduler-driven migration. A late manifest push from a dying
            // node's lazysync daemon must not reset it to Replicating, as that
            // removes it from the scheduler's migration candidate filter.
            if (vm != null &&
                vm.Status != VmStatus.Error &&
                vm.LazysyncStatus is LazysyncStatus.Pending or LazysyncStatus.Seeding or LazysyncStatus.Migrating)
            {
                vm.LazysyncStatus = LazysyncStatus.Replicating;
                await _dataStore.SaveVmAsync(vm);
            }
        }

        // The block stores delete older blocks that the confirmed version doesn't use.
        return Ok(new
        {
            success = true,
            manifestVersion = manifest.Version,
            confirmedVersion = manifest.ConfirmedVersion
        });
    }

    // ════════════════════════════════════════════════════════════════════════
    // POST /api/blockstore/confirmations, POST /api/blockstore/lists
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// What the block store of a node knows about complete copies, passed on by the node every
    /// few minutes. Any node may report about any VM: only what the VM's own block store signed
    /// counts. The answer names the block lists that are needed to rebuild a VM and aren't here.
    /// </summary>
    [HttpPost("confirmations")]
    [Authorize(Roles = "node")]
    public async Task<IActionResult> TakeConfirmations([FromBody] CopyConfirmationsRequest request, CancellationToken ct)
    {
        if (User.FindFirst("node_id")?.Value is not { Length: > 0 } nodeId) return Forbid();
        await _snapshotCopies.ClaimAsync(nodeId, request.Confirmations);
        return Ok(new { missingLists = await _confirmations.TakeAsync(nodeId, request.Confirmations, ct) });
    }

    /// <summary>One of those lists, as raw bytes. Its name follows from its content.</summary>
    [HttpPost("lists")]
    [Authorize(Roles = "node")]
    [RequestSizeLimit(BlockLists.MaxBytes)]
    public async Task<IActionResult> TakeList(CancellationToken ct)
    {
        using var list = new MemoryStream();
        await Request.Body.CopyToAsync(list, ct);
        await _confirmations.TakeListAsync(list.ToArray(), ct);
        return Ok(new { success = true });
    }

    // ════════════════════════════════════════════════════════════════════════
    // GET /api/blockstore/audit/{vmId} (STUB — Phase D: DHT provider query)
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Replication health for a specific VM's manifest.
    /// Phase A: stub. Phase D: queries DHT FindProviders for each chunk CID.
    /// </summary>
    [HttpGet("audit/{vmId}")]
    public async Task<IActionResult> AuditVm(string vmId)
    {
        if (string.IsNullOrEmpty(vmId))
            return BadRequest("vmId is required");

        var audit = await _blockStoreService.AuditManifestReplicationAsync(vmId);
        return Ok(audit);
    }

    // ════════════════════════════════════════════════════════════════════════
    // GET /api/blockstore/stats (REAL)
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>Network-wide block store statistics.</summary>
    [HttpGet("stats")]
    public async Task<IActionResult> Stats()
    {
        var stats = await _blockStoreService.GetNetworkStatsAsync();
        return Ok(stats);
    }
}

// ════════════════════════════════════════════════════════════════════════════
// Request DTOs
// ════════════════════════════════════════════════════════════════════════════

public class BlockStoreJoinRequest
{
    public string NodeId { get; set; } = string.Empty;
    public string VmId { get; set; } = string.Empty;

    /// <summary>libp2p peer ID (e.g., "12D3Koo..." or "QmXyz...")</summary>
    public string PeerId { get; set; } = string.Empty;

    /// <summary>IP address the block store VM advertises for bitswap connections.</summary>
    public string? AdvertiseIp { get; set; }

    public long CapacityBytes { get; set; }
    public long UsedBytes { get; set; }
}

/// <param name="Confirmations">VM → what its block store signed.</param>
public record CopyConfirmationsRequest(Dictionary<string, SignedConfirmation> Confirmations);

public class BlockStoreAnnounceRequest
{
    public string NodeId { get; set; } = string.Empty;
    public string VmId { get; set; } = string.Empty;

    /// <summary>CIDs being announced or withdrawn.</summary>
    public List<string> Cids { get; set; } = [];

    /// <summary>"add" or "remove"</summary>
    public string Action { get; set; } = "add";

    /// <summary>Current storage used (optional — updates BlockStoreInfo).</summary>
    public long? UsedBytes { get; set; }
}