namespace Orchestrator.Models.Payment;

public enum StatsPeriod { Day, Week, Month }

/// <summary>
/// The charges of one VM of one kind in one period, added up. What the ledger
/// returns; the controller turns it into what a tenant or a payee may see.
/// </summary>
public sealed record ChargeTotal(
    DateTime Start,
    UsageKind Kind,
    string VmId,
    string NodeId,
    decimal Cost,
    decimal NodeShare,
    decimal SettledNodeShare,
    CostSplit Split);

/// <summary>What one VM cost its tenant in one period.</summary>
public sealed record SpendingRow
{
    /// <summary>When the period began, in UTC (midnight in the requested time zone).</summary>
    public DateTime Start { get; init; }
    public string VmId { get; init; } = string.Empty;
    public string? VmName { get; init; }
    /// <summary>The parts below added up.</summary>
    public decimal Total { get; init; }
    public CostSplit Resources { get; init; } = new();
    public decimal TemplateFees { get; init; }
    /// <summary>Charged before the split was recorded, so it is not known what for.</summary>
    public decimal Unspecified { get; init; }
}

/// <summary>What one source earned a wallet in one period, after the platform fee.</summary>
public sealed record EarningsRow
{
    /// <summary>When the period began, in UTC (midnight in the requested time zone).</summary>
    public DateTime Start { get; init; }
    /// <summary>"Node" or "Template".</summary>
    public string Source { get; init; } = string.Empty;
    public string SourceId { get; init; } = string.Empty;
    public string? SourceName { get; init; }
    public decimal Total { get; init; }
    /// <summary>The part of <see cref="Total"/> that is already paid on-chain.</summary>
    public decimal Settled { get; init; }
    /// <summary>For a node: what tenants paid for. Zero for a template.</summary>
    public CostSplit Resources { get; init; } = new();
    /// <summary>Earned before the split was recorded, so it is not known what for.</summary>
    public decimal Unspecified { get; init; }
}
