using DeCloud.Shared.Enums;
using Orchestrator.Models;

namespace Orchestrator.Models;

/// <summary>
/// Resource specification for Block Store system VMs.
///
/// Every eligible node contributes 5% of the storage allocated to DeCloud as a network
/// duty, at least 10 GB. The share is fixed — not configurable per node.
///
/// The share is a data disk of its own, which the node keeps when it replaces the VM.
/// Burstable tier is appropriate: spikes when peers request blocks, long idle periods.
/// </summary>
public static class BlockStoreVmSpec
{
    /// <summary>Share of the node's allocated storage that goes to the block store duty.</summary>
    public const double StorageDutyFraction = 0.05;

    /// <summary>The duty is never smaller than this.</summary>
    public const long MinStorageBytes = 10L * 1024 * 1024 * 1024;  // 10 GB

    /// <summary>Minimum node storage to be eligible for the block store obligation.</summary>
    public const long MinNodeStorageBytes = 100L * 1024 * 1024 * 1024;  // 100 GB

    /// <summary>Minimum node RAM to be eligible for the block store obligation.</summary>
    public const long MinNodeRamBytes = 2L * 1024 * 1024 * 1024;  // 2 GB

    /// <summary>libp2p bitswap port (exposed on the WireGuard mesh interface).</summary>
    public const int BitswapPort = 5001;

    /// <summary>Localhost HTTP API port (node agent → block store VM queries, internal only).</summary>
    public const int ApiPort = 5090;

    /// <summary>
    /// The VM itself, without its data disk. 192 MB, because at least 40 MB must stay
    /// free with 50,000 blocks and 100 connected stores. GOMEMLIMIT (96 MiB, in
    /// SystemVmTemplateSeeder) keeps the program inside this limit.
    /// </summary>
    public static VmSpec Standard => new()
    {
        VirtualCpuCores = 1,
        MemoryBytes = 192L * 1024 * 1024,         // 192 MB
        DiskBytes = 2L * 1024 * 1024 * 1024,      // 2 GB
        QualityTier = QualityTier.Burstable,
        ImageId = "system-vm-1.1.0",
        ComputePointCost = 1,
    };
}
