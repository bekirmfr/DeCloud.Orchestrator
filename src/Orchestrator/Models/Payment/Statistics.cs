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
    /// <summary>For keeping snapshots of it. Not in <see cref="Resources"/>.</summary>
    public decimal Snapshots { get; init; }
    /// <summary>Charged before the split was recorded, so it is not known what for.</summary>
    public decimal Unspecified { get; init; }
}

/// <summary>What one source earned a wallet in one period, after the platform fee, or what it earned the platform.</summary>
public sealed record EarningsRow
{
    /// <summary>When the period began, in UTC (midnight in the requested time zone).</summary>
    public DateTime Start { get; init; }
    /// <summary>"Node" or "Template".</summary>
    public string Source { get; init; } = string.Empty;
    public string SourceId { get; init; } = string.Empty;
    public string? SourceName { get; init; }
    public decimal Total { get; init; }
    /// <summary>The part of <see cref="Total"/> that is already paid on-chain. Zero for the platform.</summary>
    public decimal Settled { get; init; }
    /// <summary>For a node: what tenants paid for. Zero for a template.</summary>
    public CostSplit Resources { get; init; } = new();
    /// <summary>For a node: what it earned as the relay of other nodes. Not in <see cref="Resources"/>.</summary>
    public decimal Relay { get; init; }
    /// <summary>Earned before the split was recorded, so it is not known what for.</summary>
    public decimal Unspecified { get; init; }
}

/// <summary>The charges of one kind that one transaction settled, added up.</summary>
public sealed record KindTotal(UsageKind Kind, decimal Cost, decimal NodeShare, CostSplit Split);

/// <summary>
/// One settlement transaction, as far as it concerns one payee.
/// <paramref name="SentAt"/> is null for transactions older than the stored settlements.
/// </summary>
public sealed record TransactionTotal(string TxHash, DateTime? SentAt, DateTime LastChargeAt, List<KindTotal> Kinds);

/// <summary>What one on-chain transaction added to the caller's earnings, and for what.</summary>
public sealed record TransactionRow
{
    public string TxHash { get; init; } = string.Empty;
    /// <summary>Null when it was not recorded; it is then some time after <see cref="LastChargeAt"/>.</summary>
    public DateTime? SentAt { get; init; }
    /// <summary>When the newest charge in it was made.</summary>
    public DateTime LastChargeAt { get; init; }
    /// <summary>
    /// The parts below added up, after the platform fee. The chain cuts each
    /// amount to 6 decimals, so it can differ from this by a millionth.
    /// </summary>
    public decimal Total { get; init; }
    /// <summary>What the platform kept, on top of the total.</summary>
    public decimal PlatformFee { get; init; }
    public CostSplit Resources { get; init; } = new();
    public decimal TemplateFees { get; init; }
    public decimal Relay { get; init; }
    /// <summary>Charged before the split was recorded, so it is not known what for.</summary>
    public decimal Unspecified { get; init; }
}
