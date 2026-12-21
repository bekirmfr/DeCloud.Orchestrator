// src/Orchestrator/Models/Payment.cs
// Payment-related models for DeCloud

using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

public enum DepositStatus
{
    Pending,      // Detected, waiting for confirmations
    Confirming,   // Has some confirmations
    Confirmed,    // Fully confirmed, balance credited
    Failed        // Transaction failed or reverted
}

/// <summary>
/// Tracks pending payouts to node operators
/// </summary>
public class NodePayout
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string NodeId { get; set; } = string.Empty;
    public string WalletAddress { get; set; } = string.Empty;
    
    // Balances
    public decimal PendingAmount { get; set; }      // Accumulated, not yet settled
    public decimal SettledAmount { get; set; }      // Settled on-chain
    public decimal WithdrawnAmount { get; set; }    // Withdrawn by node
    
    // Last settlement
    public DateTime? LastSettlementAt { get; set; }
    public string? LastSettlementTxHash { get; set; }
    
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// What a ledger row charges for. Stored as a number: never renumber.
/// </summary>
public enum UsageKind
{
    /// <summary>Not classified. No writer produces this; it marks a row nobody tagged.</summary>
    Unknown = 0,
    /// <summary>Running a VM: paid to the host node's operator.</summary>
    Compute = 1,
    /// <summary>One-time fee for deploying a paid template: paid to its author.</summary>
    TemplateFee = 2,
    /// <summary>Reserved: storage reward paid to a storage node.</summary>
    StorageReward = 3,
    /// <summary>Reserved: donation to the platform.</summary>
    Donation = 4
}

/// <summary>
/// One charge in the ledger (Mongo collection "usageRecords").
/// Amounts are stored as Decimal128. The driver's default for decimal is a
/// string, which MongoDB's $sum silently counts as zero.
/// </summary>
[BsonIgnoreExtraElements]
public class UsageRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public UsageKind Kind { get; set; }

    // References
    public string VmId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;

    /// <summary>Host node of a compute charge. Empty when no node is paid (template fees).</summary>
    public string NodeId { get; set; } = string.Empty;

    /// <summary>
    /// Wallet that receives <see cref="NodeShare"/> when it is not a node's
    /// operator: the author's revenue wallet for a template fee. Null for
    /// compute, where the payee is the node's current wallet.
    /// </summary>
    public string? PayeeWallet { get; set; }
    
    // Time period
    public DateTime PeriodStart { get; set; }
    public DateTime PeriodEnd { get; set; }
    public TimeSpan Duration => PeriodEnd - PeriodStart;

    // Billing
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal TotalCost { get; set; }
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal NodeShare { get; set; }       // TotalCost - PlatformFee
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal PlatformFee { get; set; }     // PaymentConfig.PlatformFeePercent

    // What TotalCost is made of. For a compute charge the six parts add up to
    // TotalCost exactly. All null when the split is not known: template fees,
    // and compute recorded before the split existed.
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal? CpuCost { get; set; }
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal? MemoryCost { get; set; }
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal? StorageCost { get; set; }
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal? BandwidthCost { get; set; }
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal? GpuCost { get; set; }
    [BsonRepresentation(BsonType.Decimal128)]
    public decimal? ReplicationCost { get; set; }

    // Settlement status
    public bool SettledOnChain { get; set; }
    public string? SettlementTxHash { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Configuration for payment system
/// </summary>
public class PaymentConfig
{
    // Blockchain
    public string ChainId { get; set; } = "80002";  // Polygon Amoy
    public string RpcUrl { get; set; } = "https://rpc-amoy.polygon.technology";
    public string EscrowContractAddress { get; set; } = string.Empty;
    public string UsdcTokenAddress { get; set; } = string.Empty;
    
    // Orchestrator wallet (for signing settlement txs)
    public string OrchestratorWalletAddress { get; set; } = string.Empty;
    public string OrchestratorPrivateKey { get; set; } = string.Empty; // Store securely!
    
    // Confirmation requirements
    public int RequiredConfirmations { get; set; } = 12;
    
    // Settlement
    public decimal MinSettlementAmount { get; set; } = 10.0m; // Min $10 to settle
    public int MaxSettlementsPerBatch { get; set; } = 10; // // Max 10 per blockchain tx
    public TimeSpan SettlementInterval { get; set; } = TimeSpan.FromHours(24);
    
    // Fee structure
    public decimal PlatformFeePercent { get; set; } = 15.0m;
    public decimal NodeSharePercent => 100.0m - PlatformFeePercent;
}

/// <summary>
/// Extended billing info for VMs
/// </summary>
public class ExtendedBillingInfo
{
    // Rates
    public decimal HourlyRateCrypto { get; set; }
    public string CryptoSymbol { get; set; } = "USDC";
    
    // Totals
    public decimal TotalBilled { get; set; }
    public decimal TotalPaid { get; set; }
    public TimeSpan TotalRuntime { get; set; }
    public TimeSpan TotalBillableTime { get; set; }
    
    // Current billing period
    public DateTime? LastBillingAt { get; set; }
    public DateTime? CurrentPeriodStart { get; set; }
    
    // Reserved funds (soft lock)
    public decimal ReservedAmount { get; set; }
    
    // Billing state
    public bool IsPaused { get; set; }
    public DateTime? PausedAt { get; set; }
    public string? PauseReason { get; set; }
    
    // Attestation stats
    public int TotalAttestations { get; set; }
    public int SuccessfulAttestations { get; set; }
    public int FailedAttestations { get; set; }
    
    public decimal AttestationSuccessRate => 
        TotalAttestations > 0 
            ? (decimal)SuccessfulAttestations / TotalAttestations * 100 
            : 100m;
}

/// <summary>
/// Complete balance information for a user
/// </summary>
public class BalanceInfo
{
    /// <summary>
    /// Confirmed balance from blockchain (≥20 confirmations)
    /// Source of truth: escrow.userBalances(wallet)
    /// </summary>
    public decimal ConfirmedBalance { get; set; }

    /// <summary>
    /// Deposits awaiting confirmation (< 20 blocks)
    /// Temporary state, will be deleted once confirmed
    /// </summary>
    public decimal PendingDeposits { get; set; }

    /// <summary>
    /// Usage charges not yet settled on-chain
    /// These will be deducted from balance when settled
    /// </summary>
    public decimal UnpaidUsage { get; set; }

    /// <summary>
    /// Available balance for VM usage (confirmed - unpaid)
    /// This is what user can actually spend right now
    /// </summary>
    public decimal AvailableBalance { get; set; }

    /// <summary>
    /// Total balance including pending deposits
    /// = Confirmed + Pending - Unpaid
    /// </summary>
    public decimal TotalBalance { get; set; }

    /// <summary>
    /// Token symbol (USDC)
    /// </summary>
    public string TokenSymbol { get; set; } = "USDC";

    /// <summary>
    /// List of pending deposits (for UI display)
    /// </summary>
    public List<PendingDepositInfo> PendingDepositsList { get; set; } = new();
}

/// <summary>
/// Pending deposit info for UI display
/// </summary>
public class PendingDepositInfo
{
    public string TxHash { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public int Confirmations { get; set; }
    public int RequiredConfirmations { get; set; }
    public DateTime CreatedAt { get; set; }
}