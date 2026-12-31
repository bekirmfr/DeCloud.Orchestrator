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
    /// <summary>Keeping copies of a VM's disk: paid to the operator of the node that holds them.</summary>
    StorageReward = 3,
    /// <summary>Reserved: donation to the platform.</summary>
    Donation = 4,
    /// <summary>The relay's part of a Compute or StorageReward charge: paid to the operator of the relay that the earning node is behind.</summary>
    Relay = 5,
    /// <summary>Keeping snapshots of a VM: paid like <see cref="StorageReward"/>.</summary>
    Snapshot = 6
}

/// <summary>
/// One charge in the ledger (Mongo collection "usageRecords").
/// Amounts are stored as Decimal128. The driver's default for decimal is a
/// string, which MongoDB's $sum silently counts as zero.
/// </summary>
public class UsageRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString();

    public UsageKind Kind { get; set; }

    // References
    public string VmId { get; set; } = string.Empty;
    public string UserId { get; set; } = string.Empty;

    /// <summary>The node that is paid: the host (compute), the holder of copies (storage reward) or the relay. Empty for template fees.</summary>
    public string NodeId { get; set; } = string.Empty;

    /// <summary>
    /// Wallet that receives <see cref="NodeShare"/>. For a template fee, the
    /// author's revenue wallet. For the other kinds it is the node operator's wallet,
    /// filled in when the charge is put into a settlement.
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
    public decimal PlatformFee { get; set; }     // PaymentConfig.PlatformFeeRatio when charged

    /// <summary>
    /// The payee is DeCloud itself (<see cref="Services.PlatformNodes"/>), so earned credits can
    /// pay this. False for all charges from before there were any.
    /// </summary>
    public bool ByOwnNode { get; set; }

    // What TotalCost is made of. For compute and storage rewards the six parts
    // add up to TotalCost exactly; for a relay they are its part of each. All null when the split is not known: template fees,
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
    /// <summary>
    /// The transaction that paid this, or, while <see cref="SettledOnChain"/> is
    /// false, the one in progress that may pay it.
    /// </summary>
    public string? SettlementTxHash { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Takes the relay's part out of this charge and returns it as a charge of its own.
    /// Together they cost the customer exactly what this one did, for the same resources.
    /// </summary>
    public UsageRecord TakeOutForRelay(string relayNodeId, decimal ratio)
    {
        // 12 decimals: far below USDC's 6, and still exact when it is subtracted.
        decimal? Part(decimal? cost) => cost is { } c ? Math.Round(c * ratio, 12, MidpointRounding.ToZero) : null;

        var relay = new UsageRecord
        {
            Kind = UsageKind.Relay,
            VmId = VmId,
            UserId = UserId,
            NodeId = relayNodeId,
            PeriodStart = PeriodStart,
            PeriodEnd = PeriodEnd,
            CreatedAt = CreatedAt,
            CpuCost = Part(CpuCost),
            MemoryCost = Part(MemoryCost),
            StorageCost = Part(StorageCost),
            BandwidthCost = Part(BandwidthCost),
            GpuCost = Part(GpuCost),
            ReplicationCost = Part(ReplicationCost)
        };
        relay.TotalCost = CpuCost == null
            ? Part(TotalCost)!.Value
            : (relay.CpuCost + relay.MemoryCost + relay.StorageCost
               + relay.BandwidthCost + relay.GpuCost + relay.ReplicationCost)!.Value;

        TotalCost -= relay.TotalCost;
        CpuCost -= relay.CpuCost;
        MemoryCost -= relay.MemoryCost;
        StorageCost -= relay.StorageCost;
        BandwidthCost -= relay.BandwidthCost;
        GpuCost -= relay.GpuCost;
        ReplicationCost -= relay.ReplicationCost;
        return relay;
    }
}

/// <summary>
/// Configuration for payment system
/// </summary>
public class PaymentConfig
{
    // Blockchain
    public string ChainId { get; set; } = "80002";  // Polygon Amoy
    public string RpcUrl { get; set; } = "https://rpc-amoy.polygon.technology";
    /// <summary>
    /// The contract used before credits, closed in December 2026. USDC that comes out
    /// of it is the company's own money, so it must not count as credits bought.
    /// </summary>
    public string EscrowContractAddress { get; set; } = string.Empty;

    /// <summary>
    /// The payout contract (contracts/DeCloudPayouts.sol), where payees' earnings
    /// are added and withdrawn. While it is empty nothing is settled: earnings
    /// stay owed and are added once it is set.
    /// </summary>
    public string PayoutContractAddress { get; set; } = string.Empty;
    public string UsdcTokenAddress { get; set; } = string.Empty;

    /// <summary>
    /// The company's own wallet. Users buy credits by sending USDC to it, and
    /// payees are paid from it. The orchestrator needs only the address:
    /// the key stays with the people who run the company.
    /// </summary>
    public string CompanyWalletAddress { get; set; } = string.Empty;

    /// <summary>
    /// Wallets the company used before, separated by commas. USDC that comes from one of them
    /// is the company's own money moving house, so it must not count as credits bought.
    /// </summary>
    public string FormerCompanyWallets { get; set; } = string.Empty;
    
    // Orchestrator wallet (for signing settlement txs)
    public string OrchestratorWalletAddress { get; set; } = string.Empty;
    public string OrchestratorPrivateKey { get; set; } = string.Empty; // Store securely!
    
    // Confirmation requirements
    public int RequiredConfirmations { get; set; } = 12;

    /// <summary>Most blocks read for credit purchases in one request. Public RPC servers limit this.</summary>
    public int PurchaseScanBlocks { get; set; } = 2000;
    
    // Settlement
    /// <summary>Least a payee must be owed before it is added to the payout contract, in USDC. Less stays owed.</summary>
    public decimal MinSettlementAmount { get; set; } = 1.0m;
    public int MaxSettlementsPerBatch { get; set; } = 10; // Payees per blockchain transaction
    public TimeSpan SettlementInterval { get; set; } = TimeSpan.FromHours(24);
    
    /// <summary>Wait after startup before the first settlement run.</summary>
    public TimeSpan SettlementInitialDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The part of every charge the platform keeps (0.15 = 15%). It simply stays in
    /// the company wallet. A change counts for new charges only.
    /// </summary>
    public decimal PlatformFeeRatio { get; set; } = 0.15m;

    /// <summary>
    /// The part of what a node behind a relay earns that goes to the relay's operator
    /// (0.05 = 5%). The customer pays the same. A change counts for new charges only.
    /// </summary>
    public decimal RelayShareRatio { get; set; } = 0.05m;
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

/// <summary>A user's credit.</summary>
public class BalanceInfo
{
    /// <summary>Credits added minus everything charged. Negative when overdrawn.</summary>
    public decimal ConfirmedBalance { get; set; }

    /// <summary>Purchases seen on the chain that are not final yet. They cannot be spent.</summary>
    public decimal PendingDeposits { get; set; }

    /// <summary>Always 0: a charge is taken out of the credit at once. Kept for the clients that read it.</summary>
    public decimal UnpaidUsage { get; set; }

    /// <summary>What the user can spend now: the credit, never below zero.</summary>
    public decimal AvailableBalance { get; set; }

    /// <summary>The part of <see cref="AvailableBalance"/> that was earned, and so only pays for VMs on DeCloud's own nodes.</summary>
    public decimal OwnNodesOnly { get; set; }

    /// <summary>The credit plus purchases that are not final yet.</summary>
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