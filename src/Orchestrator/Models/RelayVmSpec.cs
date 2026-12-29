using DeCloud.Shared.Enums;

namespace Orchestrator.Models;

/// <summary>
/// Standard specification for relay system VMs.
/// </summary>
public static class RelayVmSpec
{
    /// <summary>The most nodes one relay serves.</summary>
    public const int MaxNodes = 50;

    /// <summary>
    /// With 50 nodes and their 100 system VMs connected, about 80 of the 128 MB
    /// stay free. GOMEMLIMIT (64 MiB, in SystemVmTemplateSeeder) keeps the program
    /// inside this limit.
    /// </summary>
    public static VmSpec Standard => new()
    {
        VirtualCpuCores = 1,
        MemoryBytes = 128L * 1024 * 1024,         // 128 MB
        DiskBytes = 2L * 1024 * 1024 * 1024,      // 2 GB
        QualityTier = QualityTier.Burstable,
        ImageId = "system-vm-1.2.2",
        ComputePointCost = 1,
    };
}
