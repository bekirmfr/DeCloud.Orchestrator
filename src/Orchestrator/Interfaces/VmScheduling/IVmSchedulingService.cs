using DeCloud.Shared.Enums;
using Orchestrator.Models;
using Orchestrator.Services.VmScheduling;

namespace Orchestrator.Interfaces.VmScheduling;

/// <summary>
/// Scheduling interface for VM node selection and eligibility checking.
///
/// All scheduling requirements are evaluated through FILTER 10 in
/// <c>ApplyHardFiltersAsync</c>: tenant-authored constraints from
/// <c>spec.Constraints</c> (architecture, locality, reputation,
/// jurisdiction, country, zone, ...) plus constraints derived from
/// first-class spec fields (<c>QualityTier</c>, <c>GpuMode</c>,
/// <c>ReplicationFactor</c>) by <c>DerivedConstraints.Derive</c>.
/// No legacy per-parameter overrides exist — the constraint vocabulary
/// is the single mechanism.
/// </summary>
public interface IVmSchedulingService
{
    /// <summary>
    /// Select the best eligible node for a VM.
    /// Tenant-expressible requirements go in <c>spec.Constraints</c>;
    /// field-carried requirements (tier, GPU mode, replication) are
    /// derived automatically at evaluation time.
    /// See <c>docs/SCHEDULING.md</c> §2 for entry paths, including the
    /// template marketplace merge policy (Path D).
    /// </summary>
    Task<Node?> SelectBestNodeForVmAsync(
        VmSpec spec,
        CancellationToken ct = default);

    /// <summary>
    /// Return all nodes that pass the hard filter chain for this spec.
    /// </summary>
    Task<List<Node>> GetAvailableNodesForVmAsync(
        VmSpec spec,
        CancellationToken ct = default);

    /// <summary>
    /// Return all online nodes scored against this spec, including rejected
    /// ones with their rejection reason. Used for diagnostics and dashboards.
    /// </summary>
    Task<List<ScoredNode>> GetScoredNodesForVmAsync(
        VmSpec spec,
        CancellationToken ct = default);

    /// <summary>
    /// Validate that a specific node can host the given VM spec.
    /// Returns null when the node is eligible, or a human-readable rejection
    /// reason when any hard filter fails or the VM doesn't fit.
    /// The same check as normal scheduling, capacity included.
    /// </summary>
    Task<string?> ValidateNodeForVmAsync(
        Node node,
        VmSpec spec,
        CancellationToken ct = default);

    /// <summary>
    /// Finds nodes for several VMs at once, so that they fit next to each other and the rules
    /// between them hold. Only looks: nothing is held.
    /// </summary>
    Task<JointPlacement> PlaceTogetherAsync(
        IReadOnlyList<PlacementPart> parts,
        IReadOnlyList<SolutionRule> rules,
        CancellationToken ct = default);

    /// <summary>
    /// Choose the node for a VM and hold the VM's resources on it, as one step:
    /// two VMs placed at the same moment can't both get the same free room.
    /// With <paramref name="targetNodeId"/>, only that node is considered.
    ///
    /// The hold lasts until the next heartbeat, which recomputes the holds from
    /// the VMs that are in Provisioning. So put the VM in Provisioning on the
    /// returned node right after this call.
    /// </summary>
    /// <param name="bypassChecks">Only for system VMs: they go to their target
    /// node by design, whatever room it has.</param>
    /// <returns>The node, or null and the reason why there is none.</returns>
    Task<(Node? Node, string? Rejection)> ReserveNodeForVmAsync(
        VmSpec spec,
        string? targetNodeId = null,
        bool bypassChecks = false,
        CancellationToken ct = default);

    /// <summary>
    /// Give back what <see cref="ReserveNodeForVmAsync"/> held, for a VM that is not
    /// placed after all.
    /// </summary>
    Task ReleaseNodeAsync(VmSpec spec, string nodeId);
}