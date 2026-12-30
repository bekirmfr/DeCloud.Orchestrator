using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>
/// What a VM got when its owner last ran "Check this VM" (<see cref="Services.VmChecks"/>). The
/// owner of the VM can cause a low result, so it only tells people to look, and costs nobody anything.
/// </summary>
[BsonIgnoreExtraElements]
public class VmCheck
{
    /// <summary>Below this share of what was rented, it is worth a look. Less is just noise.</summary>
    private const int LowPercent = 80;
    /// <summary>Real memory reads at gigabytes per second, even on a small share of a core; memory on the host's disk doesn't.</summary>
    private const double SlowMemory = 200_000_000;

    public DateTime CheckedAt { get; set; }
    /// <summary>Where the VM was running then.</summary>
    public string NodeId { get; set; } = "";

    /// <summary>The processor time it got, as a share of what its compute points stand for. Often more than 100.</summary>
    public int ProcessorPercent { get; set; }

    /// <summary>What the VM sees. The kernel keeps a few percent of the rented memory to itself.</summary>
    public long MemoryBytes { get; set; }
    public long MemoryTestedBytes { get; set; }
    public double? MemoryBytesPerSecond { get; set; }
    /// <summary>It read something else than it had written.</summary>
    public bool MemoryDifferent { get; set; }

    public long DiskBytes { get; set; }
    public double? DiskWriteBytesPerSecond { get; set; }
    public double? DiskReadBytesPerSecond { get; set; }

    public long RentedMemoryBytes { get; set; }

    [BsonIgnore]
    public bool ProcessorLow => ProcessorPercent < LowPercent;
    [BsonIgnore]
    public bool MemoryLow => MemoryBytes < RentedMemoryBytes / 100 * LowPercent || MemoryDifferent || MemoryBytesPerSecond < SlowMemory;
    [BsonIgnore]
    public bool IsLow => ProcessorLow || MemoryLow;
}
