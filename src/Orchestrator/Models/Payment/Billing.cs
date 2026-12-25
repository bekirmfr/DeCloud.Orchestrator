namespace Orchestrator.Models.Payment;

/// <summary>
/// Per-VM billing state: rate, accumulated cost, runtime, and pause status.
/// </summary>
public class VmBillingInfo
{
    // =====================================================
    // EXISTING PROPERTIES (you already have these)
    // =====================================================

    /// <summary>
    /// Hourly rate in cryptocurrency
    /// </summary>
    public decimal HourlyRateCrypto { get; set; }

    /// <summary>
    /// What <see cref="HourlyRateCrypto"/> is made of. Set together with it when the
    /// VM is scheduled; after that only the replication part changes, with the
    /// amount of data stored. Null for VMs scheduled before this existed: their
    /// charges carry no split and their rate stays as it was.
    /// </summary>
    public CostSplit? HourlyRateSplit { get; set; }

    /// <summary>
    /// Cryptocurrency symbol (e.g., "USDC")
    /// </summary>
    public string CryptoSymbol { get; set; } = "USDC";

    /// <summary>
    /// Total amount billed to user
    /// </summary>
    public decimal TotalBilled { get; set; }

    /// <summary>
    /// Total runtime duration
    /// </summary>
    public TimeSpan TotalRuntime { get; set; }

    /// <summary>
    /// Last time billing was processed
    /// </summary>
    public DateTime? LastBillingAt { get; set; }
    public DateTime? CurrentPeriodStart { get; set; }
    public bool IsPaused { get; set; }
    public DateTime? PausedAt { get; set; }
    public string? PauseReason { get; set; }

    /// <summary>
    /// When the VM was told to stop because its owner's credit ran out. Null
    /// while the VM is paid for.
    /// </summary>
    public DateTime? UnpaidStopAt { get; set; }

    /// <summary>
    /// When the owner was warned that their credit is running low. Null while
    /// it lasts longer than <see cref="BillingOptions.LowCreditWarning"/>, so
    /// the warning is given once each time it gets low.
    /// </summary>
    public DateTime? LowCreditWarnedAt { get; set; }

    // =====================================================
    // PROPERTIES FOR ATTESTATION TRACKING
    // =====================================================

    /// <summary>
    /// Total runtime — accrued every billing cycle while the node heartbeat
    /// is fresh. Renamed conceptually from "VerifiedRuntime" but the field
    /// name is preserved for MongoDB document compatibility.
    /// </summary>
    public TimeSpan VerifiedRuntime { get; set; }
}

/// <summary>
/// An amount of money split by resource. <see cref="Total"/> is always the sum
/// of the parts, so a split can never disagree with its total.
/// </summary>
public sealed class CostSplit
{
    // Far below the 6 decimals USDC settles in; keeps the stored numbers short.
    private const int Decimals = 12;

    public decimal Cpu { get; set; }
    public decimal Memory { get; set; }
    public decimal Storage { get; set; }
    public decimal Bandwidth { get; set; }
    public decimal Gpu { get; set; }
    public decimal Replication { get; set; }

    [MongoDB.Bson.Serialization.Attributes.BsonIgnore]
    public decimal Total => Cpu + Memory + Storage + Bandwidth + Gpu + Replication;

    /// <summary>This hourly rate charged for <paramref name="hours"/>.</summary>
    public CostSplit ForHours(decimal hours) => Times(hours);

    /// <summary>Every part multiplied by <paramref name="factor"/>.</summary>
    public CostSplit Times(decimal factor) => new()
    {
        Cpu = Math.Round(Cpu * factor, Decimals),
        Memory = Math.Round(Memory * factor, Decimals),
        Storage = Math.Round(Storage * factor, Decimals),
        Bandwidth = Math.Round(Bandwidth * factor, Decimals),
        Gpu = Math.Round(Gpu * factor, Decimals),
        Replication = Math.Round(Replication * factor, Decimals)
    };
}

public class BillingEvent
{
    public string VmId { get; set; } = string.Empty;
    public BillingTrigger Trigger { get; set; }
    public string? Reason { get; set; }
    public DateTime Timestamp { get; set; }
}

public enum BillingTrigger
{
    Periodic,           // Periodic timer (every 5 min)
    VmStop,             // VM stopped - bill final usage
    VmStart,   // VM entered Running — open a fresh billing period, bill nothing
    Manual,             // Admin trigger
    HeartbeatResumed    // Node heartbeat returned after staleness - bill now
}