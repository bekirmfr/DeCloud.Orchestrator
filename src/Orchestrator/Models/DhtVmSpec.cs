using DeCloud.Shared.Enums;

namespace Orchestrator.Models;

/// <summary>
/// Standard specification for DHT (Distributed Hash Table) system VMs.
/// DHT VMs run a libp2p-based Kademlia node that provides peer discovery,
/// key-value storage, and GossipSub event propagation over the WireGuard overlay.
/// Every node in the network runs a DHT VM — it is the root of the system VM dependency graph.
/// </summary>
public static class DhtVmSpec
{
    /// <summary>
    /// Standard DHT node — sufficient for networks up to thousands of peers.
    /// The program and its small Linux need about 40 MB; GOMEMLIMIT (64 MiB, in
    /// SystemVmTemplateSeeder) keeps the program inside this limit.
    /// </summary>
    public static VmSpec Standard => new()
    {
        VirtualCpuCores = 1,
        MemoryBytes = 128L * 1024 * 1024,         // 128 MB
        DiskBytes = 2L * 1024 * 1024 * 1024,      // 2 GB
        QualityTier = QualityTier.Burstable,
        ImageId = "system-vm-1.1.0",
        ComputePointCost = 1,
    };

}
