using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Extensions;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.Settlement;
//using static Orchestrator.Services.Settlement.ISettlementService;

namespace Orchestrator.Controllers;

[ApiController]
[Authorize]
[Route("api/[controller]")]
public class NodesController : ControllerBase
{
    private readonly INodeService _nodeService;
    private readonly DataStore _dataStore;
    private readonly ISettlementService _settlement;
    private readonly IVmService _vmService;
    private readonly ILogger<NodesController> _logger;

    public NodesController(
        INodeService nodeService,
        DataStore dataStore,
        ISettlementService settlementService,
        IVmService vmService,
        ILogger<NodesController> logger)
    {
        _nodeService = nodeService;
        _dataStore = dataStore;
        _settlement = settlementService;
        _vmService = vmService;
        _logger = logger;
    }

    /// <summary>
    /// Per-node earnings for the caller's OWN nodes: { nodeId: { pending, settled, total } }.
    /// Node earnings live in the settlement ledger (NodeShare of usage), not on the
    /// node document (whose PendingPayout/TotalEarned are never written) — this is the
    /// only place the frontend can read a real number.
    /// </summary>
    [HttpGet("my/earnings")]
    public async Task<ActionResult<ApiResponse<Dictionary<string, NodeEarnings>>>> GetMyNodeEarnings()
    {
        var wallet = User.FindFirst("wallet")?.Value;
        if (string.IsNullOrEmpty(wallet))
            return Unauthorized(ApiResponse<Dictionary<string, NodeEarnings>>.Fail("UNAUTHORIZED", "No wallet claim on token."));

        var mine = _dataStore.ActiveNodes.Values
            .Where(n => string.Equals(n.WalletAddress, wallet, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var result = new Dictionary<string, NodeEarnings>();
        foreach (var n in mine)
            result[n.Id] = await _settlement.GetNodeEarningsAsync(n.Id);

        return Ok(ApiResponse<Dictionary<string, NodeEarnings>>.Ok(result));
    }

    // --- Owner-aware response projection ---------------------------------
    // GET /api/nodes and GET /api/nodes/{id} project the internal Node model to
    // NodeView, a fail-closed DTO. The Node model embeds secrets (system-VM auth
    // tokens + ed25519/WireGuard private keys, the CGNAT relay token + WireGuard
    // config, the relay private key, the API-key hash) that must never reach a
    // browser — NodeView never carries them, for anyone. The node's operator
    // (wallet match) or an admin additionally gets the operational tier (network,
    // resource pools, role health, earnings); see NodeView.From.
    private bool CallerOwnsOrAdmin(Node node)
    {
        return User.IsInRole("Admin") || CallerOwns(node);
    }

    private bool CallerOwns(Node node)
    {
        var wallet = User.FindFirst("wallet")?.Value;
        return !string.IsNullOrEmpty(wallet)
            && string.Equals(wallet, node.WalletAddress, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Update resource allocation percentages for this node.
    /// JWT-authenticated — no wallet signature required.
    /// Stores allocation percentages; concrete capacity is computed at login.
    /// </summary>
    [HttpPost("{nodeId}/allocate")]
    public async Task<ActionResult<ApiResponse<NodeAllocateResponse>>> Allocate(
        string nodeId,
        [FromBody] NodeAllocateRequest request)
    {
        var claimNodeId = User.FindFirst("node_id")?.Value;

        if (claimNodeId != nodeId)
        {
            return Unauthorized(ApiResponse<NodeAllocateResponse>.Fail(
                "NODE_MISMATCH",
                "Node ID in URL doesn't match authenticated node"));
        }

        try
        {
            var response = await _nodeService.AllocateNodeAsync(nodeId, request);

            if (!response.Success)
            {
                return BadRequest(ApiResponse<NodeAllocateResponse>.Fail(
                    "ALLOCATION_INVALID", response.Error ?? "Invalid allocation"));
            }

            return Ok(ApiResponse<NodeAllocateResponse>.Ok(response));
        }
        catch (KeyNotFoundException)
        {
            return NotFound(ApiResponse<NodeAllocateResponse>.Fail(
                "NODE_NOT_FOUND", "Node not registered"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled exception in AllocateNodeAsync for node {NodeId}", nodeId);
            return StatusCode(500, ApiResponse<NodeAllocateResponse>.Fail(
                "INTERNAL_ERROR", ex.Message));
        }
    }


    /// <summary>
    /// Register a new node in the network
    /// </summary>
    [HttpPost("register")]
    [AllowAnonymous]
    public async Task<ActionResult<ApiResponse<NodeRegistrationResponse>>> Register(
        [FromBody] NodeRegistrationRequest request)
    {
        try
        {
            var response = await _nodeService.RegisterNodeAsync(request, HttpContext.ClientAddress());

            // ✅ NO TOKEN RETURNED! Just acknowledgment
            // Node will authenticate future requests with wallet signatures
            return Ok(ApiResponse<NodeRegistrationResponse>.Ok(response));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error registering node");
            return BadRequest(ApiResponse<NodeRegistrationResponse>.Fail("REGISTRATION_ERROR", ex.Message));
        }
    }

    /// <summary>
    /// Deregister a node. Called by uninstall.sh.
    /// Refuses if tenant VMs are running unless force=true.
    /// Revokes the node's JWT on success.
    /// </summary>
    [HttpPost("{nodeId}/deregister")]
    public async Task<ActionResult<ApiResponse<NodeDeregisterResponse>>> Deregister(
        string nodeId,
        [FromBody] NodeDeregisterRequest request)
    {
        var claimNodeId = User.FindFirst("node_id")?.Value;

        if (claimNodeId != nodeId)
        {
            return Unauthorized(ApiResponse<NodeDeregisterResponse>.Fail(
                "NODE_MISMATCH",
                "Node ID in URL doesn't match authenticated node"));
        }

        try
        {
            var response = await _nodeService.DeregisterNodeAsync(
                nodeId, request.Force, request.Reason);
            return Ok(ApiResponse<NodeDeregisterResponse>.Ok(response));
        }
        catch (KeyNotFoundException)
        {
            return NotFound(ApiResponse<NodeDeregisterResponse>.Fail(
                "NODE_NOT_FOUND", "Node not registered"));
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(ApiResponse<NodeDeregisterResponse>.Fail(
                "TENANT_VMS_RUNNING", ex.Message));
        }
    }

    /// <summary>
    /// Signal that this node is ready for VM scheduling.
    /// Lightweight — JWT-authenticated, no wallet signature required.
    /// Sets Node.SchedulingReady = true.
    /// </summary>
    [HttpPost("{nodeId}/login")]
    public async Task<ActionResult<ApiResponse<NodeLoginResponse>>> Login(string nodeId)
    {
        var claimNodeId = User.FindFirst("node_id")?.Value;

        if (claimNodeId != nodeId)
        {
            return Unauthorized(ApiResponse<NodeLoginResponse>.Fail(
                "NODE_MISMATCH",
                "Node ID in URL doesn't match authenticated node"));
        }

        try
        {
            var response = await _nodeService.LoginNodeAsync(nodeId);
            return Ok(ApiResponse<NodeLoginResponse>.Ok(response));
        }
        catch (KeyNotFoundException)
        {
            return NotFound(ApiResponse<NodeLoginResponse>.Fail(
                "NODE_NOT_FOUND", "Node not registered"));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ApiResponse<NodeLoginResponse>.Fail(
                "LOGIN_REJECTED", ex.Message));
        }
    }

    /// <summary>
    /// Pause VM scheduling for this node.
    /// Node continues heartbeating and hosting existing VMs.
    /// Sets Node.SchedulingReady = false.
    /// </summary>
    [HttpPost("{nodeId}/logout")]
    public async Task<ActionResult<ApiResponse<NodeLogoutResponse>>> Logout(string nodeId)
    {
        var claimNodeId = User.FindFirst("node_id")?.Value;

        if (claimNodeId != nodeId)
        {
            return Unauthorized(ApiResponse<NodeLogoutResponse>.Fail(
                "NODE_MISMATCH",
                "Node ID in URL doesn't match authenticated node"));
        }

        try
        {
            var response = await _nodeService.LogoutNodeAsync(nodeId);
            return Ok(ApiResponse<NodeLogoutResponse>.Ok(response));
        }
        catch (KeyNotFoundException)
        {
            return NotFound(ApiResponse<NodeLogoutResponse>.Fail(
                "NODE_NOT_FOUND", "Node not registered"));
        }
    }

    /// <summary>
    /// Node heartbeat - sent periodically by node agents.
    /// Authenticated via wallet signature (stateless!)
    /// </summary>
    [HttpPost("{nodeId}/heartbeat")]
    public async Task<ActionResult<ApiResponse<NodeHeartbeatResponse>>> Heartbeat(
    string nodeId,
    [FromBody] NodeHeartbeat heartbeat)
    {
        // Get node_id from JWT claims (already validated by middleware!)
        var claimNodeId = User.FindFirst("node_id")?.Value;

        if (claimNodeId != nodeId)
        {
            return Unauthorized(ApiResponse<NodeHeartbeatResponse>.Fail(
                "NODE_MISMATCH",
                "Node ID in URL doesn't match authenticated node"));
        }

        // Process heartbeat
        var response = await _nodeService.ProcessHeartbeatAsync(nodeId, heartbeat, HttpContext.ClientAddress());

        if (!response.Acknowledged)
        {
            return NotFound(ApiResponse<NodeHeartbeatResponse>.Fail(
                "NODE_NOT_FOUND",
                "Node not registered"));
        }

        return Ok(ApiResponse<NodeHeartbeatResponse>.Ok(response));
    }

    /// <summary>
    /// Get pending commands for this node.
    /// Commands are cleared from queue upon retrieval (atomic).
    /// Part of hybrid push-pull command delivery system.
    /// Authenticated via wallet signature (stateless).
    /// </summary>
    [HttpGet("{nodeId}/commands")]
    [ProducesResponseType(typeof(ApiResponse<List<NodeCommand>>), 200)]
    [ProducesResponseType(401)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<ApiResponse<List<NodeCommand>>>> GetPendingCommands(
        string nodeId)
    {
        // Get node_id from JWT claims (already validated by middleware!)
        var claimNodeId = User.FindFirst("node_id")?.Value;

        if (claimNodeId != nodeId)
        {
            return Unauthorized(ApiResponse<List<NodeCommand>>.Fail(
                "NODE_MISMATCH",
                "Node ID in URL doesn't match authenticated node"));
        }

        // Get node
        var node = await _dataStore.GetNodeAsync(nodeId);
        if (node == null)
        {
            return NotFound(ApiResponse<List<NodeCommand>>.Fail(
                "NODE_NOT_FOUND",
                "Node not registered"));
        }

        // Update last seen
        node.LastSeenAt = DateTime.UtcNow;
        await _dataStore.SaveNodeAsync(node);

        // Get and clear pending commands (atomic operation)
        var commands = _dataStore.GetAndClearPendingCommands(nodeId);

        if (commands.Count > 0)
        {
            _logger.LogInformation(
                "Node {NodeId} retrieved {Count} pending command(s) via pull",
                nodeId, commands.Count);
        }

        return Ok(ApiResponse<List<NodeCommand>>.Ok(commands));
    }

    /// <summary>
    /// Node acknowledges command completion.
    /// Authenticated via wallet signature (stateless!)
    /// </summary>
    [HttpPost("{nodeId}/commands/{commandId}/acknowledge")]
    public async Task<ActionResult<ApiResponse<bool>>> AcknowledgeCommand(
        string nodeId,
        string commandId,
        [FromBody] CommandAcknowledgment ack,
        [FromHeader(Name = "Authorization")] string? authorization)
    {
        // =====================================================
        // Validate API Key (same as heartbeat)
        // =====================================================
        if (string.IsNullOrEmpty(authorization) || !authorization.StartsWith("Bearer "))
        {
            return Unauthorized(ApiResponse<bool>.Fail(
                "MISSING_API_KEY", "API key required in Authorization header"));
        }

        var apiKey = authorization.Substring(7); // Remove "Bearer "

        // Hash the API key
        var keyHash = Convert.ToBase64String(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(apiKey)));

        // Get node
        var node = await _dataStore.GetNodeAsync(nodeId);

        if (node == null || node.ApiKeyHash != keyHash)
        {
            return Unauthorized(ApiResponse<bool>.Fail(
                "INVALID_API_KEY", "Invalid API key"));
        }

        // Update last used
        node.ApiKeyLastUsedAt = DateTime.UtcNow;
        await _dataStore.SaveNodeAsync(node);

        // =====================================================
        // Process Command Acknowledgment
        // =====================================================
        try
        {
            var result = await _nodeService.ProcessCommandAcknowledgmentAsync(
                nodeId, commandId, ack);

            if (!result)
            {
                return NotFound(ApiResponse<bool>.Fail(
                    "COMMAND_NOT_FOUND",
                    "Command not found or already processed"));
            }

            return Ok(ApiResponse<bool>.Ok(true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Error processing acknowledgment for command {CommandId} from node {NodeId}",
                commandId, nodeId);

            return StatusCode(500, ApiResponse<bool>.Fail(
                "PROCESSING_ERROR",
                "Failed to process acknowledgment"));
        }
    }

    /// <summary>
    /// List all nodes (admin/authenticated - full details)
    /// </summary>
    [HttpGet]
    [Authorize]
    public async Task<ActionResult<ApiResponse<List<NodeView>>>> GetAll([FromQuery] string? status)
    {
        NodeStatus? statusFilter = null;
        if (!string.IsNullOrEmpty(status) && Enum.TryParse<NodeStatus>(status, true, out var parsedStatus))
        {
            statusFilter = parsedStatus;
        }

        var nodes = await _dataStore.GetAllNodesAsync(statusFilter);
        var running = await _dataStore.CountRunningVmsAsync();
        var views = nodes.Select(n => NodeView.From(n, CallerOwnsOrAdmin(n), running.GetValueOrDefault(n.Id))).ToList();
        if (User.IsInRole("Admin"))
        {
            var low = await _dataStore.CountLowChecksAsync();
            foreach (var view in views) view.LowVmChecks = low.GetValueOrDefault(view.Id);
        }
        return Ok(ApiResponse<List<NodeView>>.Ok(views));
    }

    /// <summary>
    /// Search available compute nodes (public marketplace view)
    /// </summary>
    [HttpGet("search")]
    [AllowAnonymous]
    public async Task<ActionResult<ApiResponse<List<NodeAdvertisement>>>> SearchNodes(
        [FromQuery] string? tags = null,
        [FromQuery] string? region = null,
        [FromQuery] bool? requiresGpu = null,
        [FromQuery] bool onlineOnly = false,
        [FromQuery] string sortBy = "uptime",
        [FromQuery] bool sortDescending = true,
        [FromQuery] double? minUptime = null,
        [FromQuery] decimal? maxPrice = null)
    {
        try
        {
            var criteria = new NodeSearchCriteria
            {
                Tags = tags?.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList(),
                Region = region,
                RequiresGpu = requiresGpu,
                OnlineOnly = onlineOnly,
                SortBy = sortBy,
                SortDescending = sortDescending,
                MinUptimePercent = minUptime,
                MaxPricePerPoint = maxPrice
            };

            var nodes = await _nodeService.SearchNodesAsync(criteria);

            _logger.LogInformation(
                "Searched nodes: found {Count} (region: {Region}, gpu: {Gpu}, onlineOnly: {OnlineOnly}, sortBy: {SortBy})",
                nodes.Count, region ?? "all", requiresGpu?.ToString() ?? "any", onlineOnly, sortBy);

            return Ok(ApiResponse<List<NodeAdvertisement>>.Ok(nodes));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to search nodes");
            return StatusCode(500, ApiResponse<List<NodeAdvertisement>>.Fail("NODE_SEARCH_FAILED", "Failed to search nodes"));
        }
    }

    /// <summary>
    /// Get featured compute nodes (high uptime, good capacity, curated)
    /// </summary>
    [HttpGet("featured")]
    [AllowAnonymous]
    public async Task<ActionResult<ApiResponse<List<NodeAdvertisement>>>> GetFeaturedNodes()
    {
        try
        {
            var nodes = await _nodeService.GetFeaturedNodesAsync();

            _logger.LogInformation("Retrieved {Count} featured nodes", nodes.Count);

            return Ok(ApiResponse<List<NodeAdvertisement>>.Ok(nodes));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get featured nodes");
            return StatusCode(500, ApiResponse<List<NodeAdvertisement>>.Fail("FEATURED_NODES_FAILED", "Failed to retrieve featured nodes"));
        }
    }

    /// <summary>
    /// Get a specific node
    /// </summary>
    [HttpGet("{nodeId}")]
    [Authorize]
    public async Task<ActionResult<ApiResponse<NodeView>>> Get(string nodeId)
    {
        var node = await _dataStore.GetNodeAsync(nodeId);

        if (node == null)
        {
            return NotFound(ApiResponse<NodeView>.Fail("NOT_FOUND", "Node not found"));
        }

        return Ok(ApiResponse<NodeView>.Ok(await ViewAsync(node)));
    }

    private async Task<NodeView> ViewAsync(Node node)
    {
        var view = NodeView.From(node, CallerOwnsOrAdmin(node), (await _dataStore.CountRunningVmsAsync()).GetValueOrDefault(node.Id));
        if (CallerOwnsOrAdmin(node)) view.VmsWithoutTerms = await _dataStore.CountVmsWithoutTermsAsync(node);
        return view;
    }

    /// <summary>
    /// The owner says what customers must accept to run on their node. It counts for every VM
    /// that is placed there from now on; the owners of those that run there get time to accept.
    /// </summary>
    [HttpPut("{nodeId}/terms")]
    public async Task<ActionResult<ApiResponse<NodeView>>> SetTerms(string nodeId, [FromBody] SetTermsRequest request)
    {
        if (await _dataStore.GetNodeAsync(nodeId) is not { } node)
            return NotFound(ApiResponse<NodeView>.Fail("NOT_FOUND", "Node not found"));
        if (!CallerOwns(node))
            return Forbid();

        if (await _nodeService.SetTermsAsync(node, request) is { } error)
            return BadRequest(ApiResponse<NodeView>.Fail("INVALID_TERMS", error));
        return Ok(ApiResponse<NodeView>.Ok(await ViewAsync(node)));
    }

    /// <summary>
    /// Remove a node from the network
    /// </summary>
    [HttpDelete("{nodeId}")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<ApiResponse<bool>>> Remove(string nodeId)
    {
        if (await _dataStore.GetNodeAsync(nodeId) == null)
            return NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "Node not found"));

        await _dataStore.DeleteNodeAsync(nodeId);
        return Ok(ApiResponse<bool>.Ok(true));
    }

    /// <summary>
    /// Get available regions from online nodes
    /// </summary>
    [HttpGet("regions")]
    [AllowAnonymous]
    public async Task<ActionResult<ApiResponse<List<RegionInfo>>>> GetAvailableRegions(
        [FromQuery] bool onlineOnly = true)
    {
        try
        {
            var nodes = await _dataStore.GetAllNodesAsync();

            if (onlineOnly)
            {
                nodes = nodes.Where(n => n.Status == NodeStatus.Online).ToList();
            }

            // Group nodes by region and count
            var regions = nodes
                .GroupBy(n => n.Locality.Region)
                .Select(g => new RegionInfo
                {
                    Region = g.Key,
                    NodeCount = g.Count(),
                    AvailableComputePoints = g.Sum(n => n.AllocatedResources.ComputePoints - n.ReservedResources.ComputePoints - n.UsedResources.ComputePoints),
                    HasGpu = g.Any(n => n.HardwareInventory.SupportsGpu)
                })
                .OrderByDescending(r => r.NodeCount)
                .ToList();

            _logger.LogInformation("Retrieved {Count} available regions", regions.Count);

            return Ok(ApiResponse<List<RegionInfo>>.Ok(regions));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get available regions");
            return StatusCode(500, ApiResponse<List<RegionInfo>>.Fail("REGIONS_FAILED", "Failed to retrieve available regions"));
        }
    }

    /// <summary>
    /// Get available zones for a specific region
    /// </summary>
    [HttpGet("regions/{region}/zones")]
    [AllowAnonymous]
    public async Task<ActionResult<ApiResponse<List<ZoneInfo>>>> GetAvailableZones(
        string region,
        [FromQuery] bool onlineOnly = true)
    {
        try
        {
            var nodes = await _dataStore.GetAllNodesAsync();

            if (onlineOnly)
            {
                nodes = nodes.Where(n => n.Status == NodeStatus.Online).ToList();
            }

            // Filter by region and group by zone
            var zones = nodes
                .Where(n => n.Locality.Region == region)
                .GroupBy(n => n.Locality.Zone ?? "default")
                .Select(g => new ZoneInfo
                {
                    Zone = g.Key,
                    NodeCount = g.Count(),
                    AvailableComputePoints = g.Sum(n => n.TotalResources.ComputePoints - n.ReservedResources.ComputePoints),
                    HasGpu = g.Any(n => n.HardwareInventory.SupportsGpu)
                })
                .OrderByDescending(z => z.NodeCount)
                .ToList();

            _logger.LogInformation(
                "Retrieved {Count} available zones for region {Region}",
                zones.Count, region);

            return Ok(ApiResponse<List<ZoneInfo>>.Ok(zones));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get available zones for region {Region}", region);
            return StatusCode(500, ApiResponse<List<ZoneInfo>>.Fail("ZONES_FAILED", "Failed to retrieve available zones"));
        }
    }
}

// ════════════════════════════════════════════════════════════════════════
// Response Models for Region/Zone APIs
// ════════════════════════════════════════════════════════════════════════

public class RegionInfo
{
    public string Region { get; set; } = string.Empty;
    public int NodeCount { get; set; }
    public int AvailableComputePoints { get; set; }
    public bool HasGpu { get; set; }
}

public class ZoneInfo
{
    public string Zone { get; set; } = string.Empty;
    public int NodeCount { get; set; }
    public int AvailableComputePoints { get; set; }
    public bool HasGpu { get; set; }
}