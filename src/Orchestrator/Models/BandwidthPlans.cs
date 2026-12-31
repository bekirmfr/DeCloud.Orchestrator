using DeCloud.Shared.Contracts;
using DeCloud.Shared.Enums;

namespace Orchestrator.Models;

/// <summary>
/// What each network plan gives a VM. Not a promise: the most it gets, and its part of the node's
/// line when that is full. The nodes see to it (<see cref="NodeNetwork"/>).
/// </summary>
public static class BandwidthPlans
{
    public static VmNetworkPlan Of(BandwidthTier tier) => tier switch
    {
        BandwidthTier.Basic => new(10, 1),
        BandwidthTier.Standard => new(50, 5),
        BandwidthTier.Performance => new(200, 10),
        _ => new(null, 20),
    };

    /// <summary>For a node: how it is to share its line among the VMs on it.</summary>
    public static NodeNetwork ForNode(Node node, IEnumerable<VirtualMachine> vmsHere) => new(
        node.NetworkSpeed?.DownloadBitsPerSecond, node.NetworkSpeed?.UploadBitsPerSecond,
        vmsHere.Where(v => v.Category != VmCategory.System).ToDictionary(v => v.Id, v => Of(v.Spec.BandwidthTier)));
}
