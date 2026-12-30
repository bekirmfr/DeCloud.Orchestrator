using DeCloud.Shared.Enums;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.VmScheduling;

namespace Orchestrator.Services;

/// <summary>
/// VM scheduling service. All hard-filter logic lives in
/// <see cref="ApplyHardFiltersAsync"/>; all scheduling requirements
/// are expressed via <c>spec.Constraints</c> (FILTER 10).
///
/// Soft locality preferences are neutral (0.5) until a soft-preference
/// mechanism is designed. Hard locality requirements (region, zone,
/// country, jurisdiction) are expressed as constraints.
/// </summary>
public class VmSchedulingService : IVmSchedulingService
{
    private readonly DataStore _dataStore;
    private readonly ISchedulingConfigService _configService;
    private readonly IConstraintEvaluator _constraintEvaluator;
    private readonly NodeCapacityCalculator _capacityCalculator;
    private readonly ILogger<VmSchedulingService> _logger;

    /// <summary>One placement at a time, see <see cref="ReserveNodeForVmAsync"/>.</summary>
    private readonly SemaphoreSlim _placement = new(1, 1);

    public VmSchedulingService(
        DataStore dataStore,
        ISchedulingConfigService configService,
        IConstraintEvaluator constraintEvaluator,
        NodeCapacityCalculator capacityCalculator,
        ILogger<VmSchedulingService> logger)
    {
        _dataStore = dataStore;
        _configService = configService;
        _constraintEvaluator = constraintEvaluator;
        _capacityCalculator = capacityCalculator;
        _logger = logger;
    }

    // ============================================================================
    // PUBLIC API - Node Selection
    // ============================================================================

    /// <summary>
    /// Select best node for VM with optional preferences
    /// </summary>
    public async Task<Node?> SelectBestNodeForVmAsync(
            VmSpec spec,
            CancellationToken ct = default)
    {
        _logger.LogInformation(
            "Selecting node for VM: {VCpus} vCPUs, {MemoryMB}MB RAM, {DiskGB}GB, " +
            "tier: {Tier}, constraints: {ConstraintCount}",
            spec.VirtualCpuCores,
            spec.MemoryBytes / 1024 / 1024,
            spec.DiskBytes / 1024 / 1024 / 1024,
            spec.QualityTier,
            spec.Constraints?.Count ?? 0);

        var scoredNodes = await GetScoredNodesForVmAsync(spec, ct);

        var eligibleNodes = scoredNodes
            .Where(sn => sn.RejectionReason == null)
            .ToList();

        if (!eligibleNodes.Any())
        {
            _logger.LogWarning(
                "No eligible nodes found for VM (tier: {Tier}, constraints: {ConstraintCount})",
                spec.QualityTier, spec.Constraints?.Count ?? 0);
            return null;
        }

        var bestNode = eligibleNodes
            .OrderByDescending(sn => sn.TotalScore)
            .First();

        _logger.LogInformation(
            "Selected node {NodeId} ({Architecture}, {Region}/{Zone}) " +
            "with score {Score:F2} for {Tier} tier VM",
            bestNode.Node.Id,
            bestNode.Node.Architecture,
            bestNode.Node.Locality.Region,
            bestNode.Node.Locality.Zone,
            bestNode.TotalScore,
            spec.QualityTier);

        return bestNode.Node;
    }

    /// <summary>
    /// Get all available nodes for VM with filtering
    /// </summary>
    public async Task<List<Node>> GetAvailableNodesForVmAsync(
            VmSpec spec,
            CancellationToken ct = default)
    {
        var scoredNodes = await GetScoredNodesForVmAsync(spec, ct);

        return scoredNodes
            .Where(sn => sn.RejectionReason == null)
            .Select(sn => sn.Node)
            .ToList();
    }

    /// <summary>
    /// Get scored nodes with detailed information
    /// </summary>
    public async Task<List<ScoredNode>> GetScoredNodesForVmAsync(
        VmSpec spec,
        CancellationToken ct = default)
    {
        var allNodes = await _dataStore.GetAllNodesAsync(NodeStatus.Online);

        _logger.LogInformation("Scoring {Count} online nodes", allNodes.Count);

        var scoredNodes = new List<ScoredNode>();

        foreach (var node in allNodes)
        {
            var scored = await ScoreNodeForVmAsync(node, spec, ct);

            _logger.LogInformation(
                "Node {NodeId} ({Architecture}, {Region}/{Zone}) - " +
                "Score: {TotalScore:F2}, Capacity: {CapacityScore:F2}, " +
                "Load: {LoadScore:F2}, Reputation: {ReputationScore:F2}, " +
                "Locality: {LocalityScore:F2}, Rejection: {RejectionReason}",
                node.Id,
                node.Architecture,
                node.Locality.Region,
                node.Locality.Zone,
                scored.TotalScore,
                scored.Scores.CapacityScore,
                scored.Scores.LoadScore,
                scored.Scores.ReputationScore,
                scored.Scores.LocalityScore,
                scored.RejectionReason ?? "None");

            scoredNodes.Add(scored);
        }

        return scoredNodes
            .OrderByDescending(sn => sn.TotalScore)
            .ToList();
    }

    // ============================================================================
    // PRIVATE - Core Scoring Logic
    // ============================================================================

    /// <summary>
    /// Score a node for VM placement with all filters and scoring
    /// </summary>
    /// <param name="alongside">What other VMs, not placed yet, are to take on this node.</param>
    private async Task<ScoredNode> ScoreNodeForVmAsync(
            Node node,
            VmSpec spec,
            CancellationToken ct = default,
            VmSpec? alongside = null)
    {
        try
        {
            var scored = new ScoredNode { Node = node };

            var config = await _configService.GetConfigAsync(ct);

            // =====================================================
            // STEP 1: CAN THE NODE HOST IT? (filters and capacity)
            // =====================================================

            var (rejectionReason, availability) = await CheckNodeForVmAsync(node, spec, config, ct, alongside);
            scored.Availability = availability;

            if (rejectionReason != null)
            {
                _logger.LogDebug("Node {NodeId} rejected: {Reason}", node.Id, rejectionReason);
                scored.RejectionReason = rejectionReason;
                scored.TotalScore = 0;
                return scored;
            }

            // =====================================================
            // STEP 2: CALCULATE WEIGHTED SCORES
            // =====================================================

            scored.Scores = CalculateNodeScores(node, availability!, spec, config.Weights);
            scored.TotalScore = CalculateTotalScore(scored.Scores, config.Weights);

            return scored;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error scoring node {NodeId}", node.Id);
            return new ScoredNode
            {
                Node = node,
                RejectionReason = $"Scoring error: {ex.Message}",
                TotalScore = 0
            };
        }
    }

    /// <inheritdoc />
    public async Task<string?> ValidateNodeForVmAsync(
            Node node,
            VmSpec spec,
            CancellationToken ct = default)
    {
        var config = await _configService.GetConfigAsync(ct);
        return (await CheckNodeForVmAsync(node, spec, config, ct)).Rejection;
    }

    /// <inheritdoc />
    public async Task<JointPlacement> PlaceTogetherAsync(
        IReadOnlyList<PlacementPart> parts, IReadOnlyList<SolutionRule> rules, CancellationToken ct = default) =>
        await new JointPlacementSearch(
            parts, rules, await _dataStore.GetAllNodesAsync(NodeStatus.Online),
            (node, spec, alongside) => ScoreNodeForVmAsync(node, spec, ct, alongside)).RunAsync(ct);

    /// <inheritdoc />
    public async Task<(Node? Node, string? Rejection)> ReserveNodeForVmAsync(
            VmSpec spec,
            string? targetNodeId = null,
            bool bypassChecks = false,
            CancellationToken ct = default)
    {
        await _placement.WaitAsync(ct);
        try
        {
            Node? node;
            if (string.IsNullOrEmpty(targetNodeId))
            {
                node = await SelectBestNodeForVmAsync(spec, ct);
                if (node == null)
                    return (null, spec.Constraints?.Any(c => c.Target == ConstraintTargets.Node.PlatformOwned) == true
                        ? "None of DeCloud's own nodes can take this now, and earned credits only pay there. With bought credits it can run on other nodes too."
                        : "No suitable node available for the specified requirements.");
            }
            else
            {
                node = await _dataStore.GetNodeAsync(targetNodeId);
                if (node == null)
                    return (null, "Target node not found.");

                if (!bypassChecks &&
                    await ValidateNodeForVmAsync(node, spec, ct) is { } rejection)
                    return (null, $"Target node does not meet requirements: {rejection}");
            }

            node.ReservedResources.ComputePoints += spec.ComputePointCost;
            node.ReservedResources.MemoryBytes += spec.MemoryBytes;
            node.ReservedResources.StorageBytes += spec.DiskBytes;
            // Reserve VRAM for Proxied GPU VMs so FILTER 5 sees the hold before the
            // heartbeat confirms the VM as running.
            if (spec.GpuMode == GpuMode.Proxied && spec.GpuVramBytes > 0)
                node.ReservedResources.GpuVramBytes += spec.GpuVramBytes.Value;

            await _dataStore.SaveNodeAsync(node);
            return (node, null);
        }
        finally
        {
            _placement.Release();
        }
    }

    /// <inheritdoc />
    public async Task ReleaseNodeAsync(VmSpec spec, string nodeId)
    {
        await _placement.WaitAsync();
        try
        {
            if (await _dataStore.GetNodeAsync(nodeId) is not { } node) return;
            node.ReleaseHold(spec);
            await _dataStore.SaveNodeAsync(node);
        }
        finally
        {
            _placement.Release();
        }
    }

    // ============================================================================
    // PRIVATE - The one check of a node for a VM
    // ============================================================================

    /// <summary>
    /// Can this node host this VM: hard filters first, then capacity. Automatic
    /// placement, hand-picked nodes and rebuilds from copies all go through here.
    /// </summary>
    private async Task<(string? Rejection, NodeResourceAvailability? Availability)> CheckNodeForVmAsync(
            Node node,
            VmSpec spec,
            SchedulingConfig config,
            CancellationToken ct,
            VmSpec? alongside = null)
    {
        if (!config.Tiers.TryGetValue(spec.QualityTier, out var tierConfig))
            return ($"No tier configuration found for tier {spec.QualityTier}", null);

        var rejection = await ApplyHardFiltersAsync(node, spec, tierConfig, config, alongside, ct);
        if (rejection != null)
            return (rejection, null);

        var availability = await CalculateResourceAvailabilityAsync(node, spec.QualityTier, ct);
        availability.RequiredComputePoints = spec.ComputePointCost;
        availability.AllocatedComputePoints += alongside?.ComputePointCost ?? 0;
        availability.AllocatedMemoryBytes += alongside?.MemoryBytes ?? 0;
        availability.AllocatedStorageBytes += alongside?.DiskBytes ?? 0;

        if (!availability.CanFit(spec))
        {
            const double gb = 1024.0 * 1024 * 1024;
            var reason = FormattableString.Invariant(
                $"Not enough room on the node (free / needed: CPU points {Math.Max(0, availability.RemainingComputePoints)} / {spec.ComputePointCost}, memory {Math.Max(0, availability.RemainingMemoryBytes) / gb:F1} / {spec.MemoryBytes / gb:F1} GB, disk {Math.Max(0, availability.RemainingStorageBytes) / gb:F0} / {spec.DiskBytes / gb:F0} GB)");
            return (reason, availability);
        }

        var projectedCpuUtil = availability.ProjectedCpuUtilization(spec);
        var projectedMemUtil = availability.ProjectedMemoryUtilization(spec);

        if (projectedCpuUtil > config.Limits.MaxUtilizationPercent ||
            projectedMemUtil > config.Limits.MaxUtilizationPercent)
        {
            return ($"Would exceed max utilization " +
                $"(CPU: {projectedCpuUtil:F1}%, MEM: {projectedMemUtil:F1}%, " +
                $"Limit: {config.Limits.MaxUtilizationPercent}%)", availability);
        }

        // Last, so that this reason means: accept the terms, and the VM can go there.
        if (node.Terms?.AcceptedBy(spec.AcceptedTerms) == false)
            return (NodeTerms.NotAccepted, availability);

        return (null, availability);
    }

    // ============================================================================
    // PRIVATE - Hard Filters
    // ============================================================================

    /// <summary>
    /// Apply hard filters — return rejection reason if any filter fails.
    ///
    /// Node-situational and capacity checks are hardcoded (FILTERs 1–9);
    /// every selection predicate — tenant-authored or derived from
    /// first-class spec fields — is evaluated in FILTER 10 through the
    /// one IConstraintEvaluator.
    /// </summary>
    private async Task<string?> ApplyHardFiltersAsync(
            Node node,
            VmSpec spec,
            TierConfiguration tierConfig,
            SchedulingConfig config,
            VmSpec? alongside,
            CancellationToken ct = default)
    {
        // =====================================================
        // FILTER 1: Node Status
        // =====================================================
        if (node.Status != NodeStatus.Online)
            return $"Node not online (status: {node.Status})";

        // =====================================================
        // FILTER 1.5: Scheduling Readiness
        //
        // Operator-controlled pause. A logged-out node is online and
        // heartbeating but has explicitly opted out of new VM placement.
        // This is the natural boundary for the logout → configure →
        // register → login settings-change flow.
        // =====================================================
        if (!node.IsSchedulingReady)
            return "Node not scheduling-ready (operator logged out)";

        // =====================================================
        // FILTER 1.6: Reachable
        //
        // A node behind CGNAT is Online by its own heartbeat, but its VMs can
        // only be reached through a relay.
        // =====================================================
        if (await _dataStore.LacksRelayAsync(node))
            return "Node can't be reached: no relay works for it";

        // =====================================================
        // FILTER 2: Tier eligibility
        //
        // Tier is an execution parameter (it sets CPU quota on the node and
        // the price the tenant pays), gated here at scheduling time. It is
        // NOT a tenant-authorable constraint — a tenant cannot ask for a
        // tier other than the one they are paying for (spec.QualityTier).
        //
        // Reads spec.QualityTier directly (single source of truth). The
        // enum Contains matches the node's downward-closed EligibleTiers:
        // a node eligible for Standard is also eligible for every cheaper
        // tier, so contains(requested) means "node can deliver this tier".
        // A node with no performance evaluation has an empty list and is
        // rejected — it is not yet ready to host tiered workloads.
        // =====================================================
        var evaluation = node.PerformanceEvaluation;
        if (evaluation == null)
            return "Node has no performance evaluation";

        if (!evaluation.EligibleTiers.Contains(spec.QualityTier))
            return $"Node not eligible for tier {spec.QualityTier} " +
                   $"(eligible: [{string.Join(", ", evaluation.EligibleTiers)}])";

        // FILTER 3 (architecture) and FILTER 4 (locality, reputation) have
        // been fully removed. All such requirements are expressed in
        // spec.Constraints and evaluated in FILTER 10 below.
        // =====================================================
        // FILTER 5: GPU VRAM headroom (capacity)
        //
        // Capability (can this node host this GpuMode at all?) is derived
        // from spec.GpuMode into node.gpu.* constraints and evaluated in
        // FILTER 10. What remains here is capacity — how much proxied VRAM
        // is left right now — which belongs with the other live capacity
        // filters (6/7), not in the constraint vocabulary.
        // The former duplicate HasPassthroughCapableGpu check (dead code —
        // identical condition, unreachable message) is gone with the rest.
        // =====================================================
        if (spec.GpuMode == GpuMode.Proxied && spec.GpuVramBytes is > 0)
        {
            // Use operator ceiling when set; fall back to physical for nodes
            // evaluated before GpuVramPercent support was deployed.
            var totalProxiedVram = node.AllocatedResources.GpuVramBytes > 0
                ? node.AllocatedResources.GpuVramBytes
                : node.HardwareInventory.Gpus
                    .Where(g => g.IsAvailableForProxiedSharing)
                    .Sum(g => g.MemoryBytes);
            var committedVram = node.UsedResources.GpuVramBytes
                              + node.ReservedResources.GpuVramBytes
                              + (alongside?.GpuVramBytes ?? 0);
            var availableVram = totalProxiedVram - committedVram;

            if (availableVram < spec.GpuVramBytes.Value)
                return $"Not enough free graphics card memory: " +
                       $"{availableVram / (1024.0 * 1024 * 1024):F1} GB available, " +
                       $"{spec.GpuVramBytes.Value / (1024.0 * 1024 * 1024):F1} GB required";
        }
        // GpuMode.None — no GPU filter applied

        // =====================================================
        // FILTER 6: Load Average
        // =====================================================
        if (node.LatestMetrics?.LoadAverage > config.Limits.MaxLoadAverage)
            return $"Load too high ({node.LatestMetrics.LoadAverage:F2} > {config.Limits.MaxLoadAverage})";

        // =====================================================
        // FILTER 7: Memory that is really free
        //
        // The capacity check adds up what was promised to VMs. This looks at the
        // machine itself, as its last heartbeat reported it: other programs of the
        // operator use memory too. The node checks the same once more right before
        // it creates the VM. No report, no new VMs.
        // =====================================================
        if (node.LatestMetrics?.HostFreeMemoryBytes is not { } hostFreeMemory)
            return "Node does not report its free memory (update the node)";

        var neededMemory = spec.MemoryBytes + (alongside?.MemoryBytes ?? 0) + config.Limits.MinFreeMemoryMb * 1024 * 1024;
        if (hostFreeMemory < neededMemory)
            return FormattableString.Invariant(
                $"Not enough free memory on the node ({hostFreeMemory / (1024.0 * 1024 * 1024):F1} GB free, {neededMemory / (1024.0 * 1024 * 1024):F1} GB needed)");

        // =====================================================
        // FILTER 8: All node obligations must be Active
        //
        // A node that hasn't completed its platform obligations (DHT, Relay,
        // BlockStore, Ingress) is not fully onboarded and must not host user VMs.
        // Obligations are seeded at registration and converged to Active by
        // SystemVmReconciliationService. Any obligation still Pending, Deploying,
        // or Failed means the node's infrastructure is not ready.
        //
        // This supersedes the previous per-obligation BlockStore check:
        // SystemVmReconciliationService sets BlockStoreInfo.Status = Active
        // atomically when the BlockStore obligation becomes Active, so an
        // all-obligations-Active check implies BlockStore is Active too.
        //
        // Nodes with no obligations (hardware below DHT/Relay/BlockStore thresholds)
        // have an empty list and pass this filter — they have nothing to fulfill.
        // =====================================================
        var unmetObligation = node.SystemVmObligations
            .FirstOrDefault(o => o.Status != SystemVmStatus.Active);

        if (unmetObligation != null)
            return $"Node has unmet {unmetObligation.Role} obligation " +
                   $"({unmetObligation.Status}) — node infrastructure not ready";

        // FILTER 8.1 (BlockStore for replicated VMs) has been removed. The
        // requirement is derived from spec.ReplicationFactor
        // (node.hasActiveBlockStore eq true) and evaluated in FILTER 10.

        // The disk of a VM with copies may have to be built from encrypted ones there. Checked
        // here and not as a derived constraint: a VM that already runs on such a node may stay.
        if (spec.ReplicationFactor > 0 && !node.CanOpenCopies)
            return "The node's program is too old for VMs with copies. Its operator has to update it";

        // =====================================================
        // FILTER 9: KVM Required for User VMs
        //
        // Nodes without KVM run QEMU TCG (software emulation) — 10-50x slower
        // than native KVM. User workloads must not
        // be scheduled on non-KVM nodes.
        // TO-DO: In the future, we can consider allowing low-tier, non-latency-sensitive VMs to run on non-KVM light nodes with a warning about performance implications. For now, we enforce KVM for all user VMs.
        // =====================================================
        if (!node.HardwareInventory.KvmAvailable)
            return "Node does not support KVM hardware virtualization. " +
                   "QEMU TCG software emulation is not suitable for any VM workload.";

        // =====================================================
        // FILTER 10: Unified constraint evaluation
        //
        // Derived constraints (from first-class spec fields) and
        // tenant-authored constraints, all through the one
        // IConstraintEvaluator. Each runs in order; first failure
        // short-circuits with a structured rejection — origin-labeled
        // for derived ("Derived from GpuMode=Proxied: ..."),
        // index-labeled for authored ("Constraint #i failed: ...").
        //
        // Constraints are validated at VM creation time
        // (VmService.CreateVmAsync), so malformed entries should never
        // reach this point. The evaluator's belt-and-suspenders validation
        // catches anything that does and rejects with a clear message.
        //
        // See docs/SCHEDULING.md §7 for the constraint vocabulary and
        // design rationale.
        // =====================================================
        // Derived constraints first — preserves the old precedence where the
        // tier / GPU-capability / BlockStore hard filters ran before tenant
        // constraints, so multi-failure nodes keep reporting the same class of
        // reason. Derive() is called here (not hoisted to the callers) so that
        // EVERY entry into the filter chain — including ValidateNodeForVmAsync
        // for targeted marketplace deploys — gets derivation by construction.
        foreach (var derived in DerivedConstraints.Derive(spec))
        {
            var result = _constraintEvaluator.Evaluate(derived.Constraint, node);
            if (!result.Passed)
            {
                return $"Derived from {derived.Origin}: {result.RejectionReason}";
            }
        }

        if (spec.Constraints is { Count: > 0 })
        {
            for (var i = 0; i < spec.Constraints.Count; i++)
            {
                var result = _constraintEvaluator.Evaluate(spec.Constraints[i], node);
                if (!result.Passed)
                {
                    return $"Constraint #{i} failed: {result.RejectionReason}";
                }
            }

            _logger.LogDebug(
                "Node {NodeId} passed all {Count} tenant constraints",
                node.Id, spec.Constraints.Count);
        }

        return null; // All filters passed
    }

    // ============================================================================
    // PRIVATE - Resource Availability Calculation
    // ============================================================================

    /// <summary>
    /// Calculate available resources on node for specific tier
    /// </summary>
    private async Task<NodeResourceAvailability> CalculateResourceAvailabilityAsync(
        Node node,
        QualityTier tier,
        CancellationToken ct = default)
    {
        var tierCapacity = await _capacityCalculator.CalculateTierCapacityAsync(node, tier, ct);

        return new NodeResourceAvailability
        {
            NodeId = node.Id,
            Tier = tier,
            TotalComputePoints = tierCapacity.TierComputePoints,
            TotalMemoryBytes = tierCapacity.TierMemoryBytes,
            TotalStorageBytes = tierCapacity.TierStorageBytes,
            // Used (heartbeat ground truth) + Reserved (transient scheduling holds)
            // See docs/RESOURCE-ALLOCATION.md §8.4
            AllocatedComputePoints = node.UsedResources.ComputePoints + node.ReservedResources.ComputePoints,
            AllocatedMemoryBytes = node.UsedResources.MemoryBytes + node.ReservedResources.MemoryBytes,
            AllocatedStorageBytes = node.UsedResources.StorageBytes + node.ReservedResources.StorageBytes
        };
    }

    // ============================================================================
    // PRIVATE - Scoring Components
    // ============================================================================

    /// <summary>
    /// Calculate multi-dimensional node scores
    /// </summary>
    private NodeScores CalculateNodeScores(
            Node node,
            NodeResourceAvailability availability,
            VmSpec spec,
            ScoringWeightsConfig weights)
    {
        // =====================================================
        // CAPACITY SCORE (0.0 - 1.0)
        // Higher remaining capacity = better score
        // =====================================================
        var capacityScore = availability.RemainingComputePoints > 0
            ? (double)availability.RemainingComputePoints / availability.TotalComputePoints
            : 0.0;

        // =====================================================
        // LOAD SCORE (0.0 - 1.0)
        // Lower load = better score
        // =====================================================
        var loadScore = node.LatestMetrics?.LoadAverage != null
            ? Math.Max(0, 1.0 - (node.LatestMetrics.LoadAverage / 16.0))
            : 0.5; // Neutral score if metrics unavailable

        // =====================================================
        // REPUTATION SCORE (0.0 - 1.0)
        // Based on uptime and successful VM completions.
        // Single source of truth: NodeReputation.Compute.
        // =====================================================
        var reputationScore = NodeReputation.Compute(node);

        // =====================================================
        // LOCALITY SCORE (0.0 - 1.0)
        // Neutral (0.5) — soft locality preferences are deferred.
        // Hard region/zone/country/jurisdiction requirements are
        // expressed as constraints in spec.Constraints (FILTER 10).
        // =====================================================
        const double localityScore = 0.5;

        return new NodeScores
        {
            CapacityScore = capacityScore,
            LoadScore = loadScore,
            ReputationScore = reputationScore,
            LocalityScore = localityScore
        };
    }

    /// <summary>
    /// Calculate final weighted total score
    /// </summary>
    private double CalculateTotalScore(NodeScores scores, ScoringWeightsConfig weights)
    {
        return (scores.CapacityScore * weights.Capacity) +
               (scores.LoadScore * weights.Load) +
               (scores.ReputationScore * weights.Reputation) +
               (scores.LocalityScore * weights.Locality);
    }
}