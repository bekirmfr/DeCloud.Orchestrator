using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using Nethereum.ABI.FunctionEncoding.Attributes;
using Nethereum.Contracts;
using System.Numerics;

namespace Orchestrator.Models.Payment
{
    /// <summary>
    /// Input for settleCycle() — atomic compute + storage settlement.
    /// Per-VM arrays must be parallel (same index = same VM).
    /// Per-storage-node arrays are independent.
    /// </summary>
    public class SettleCycleRequest
    {
        // Per-VM arrays (parallel)
        public List<string> UserWallets { get; set; } = [];
        public List<string> ComputeNodeWallets { get; set; } = [];
        public List<decimal> ComputeAmounts { get; set; } = [];
        public List<int> BlockCounts { get; set; } = [];
        public List<int> BlockSizeKbs { get; set; } = [];
        public List<int> ReplicationFactors { get; set; } = [];
        public List<string> VmIds { get; set; } = [];

        // Per-storage-node arrays (parallel)
        public List<string> StorageNodeWallets { get; set; } = [];
        public List<long> StorageNodeUsedBytes { get; set; } = [];

        // Cycle identifier for on-chain auditability
        public string CycleId { get; set; } = DateTime.UtcNow.ToString("O");
    }

    /// <summary>
    /// Everything one user owes one payee for one VM: one line of a settlement
    /// transaction. (User, payee, VM) is unique within a transaction, which is
    /// how the contract's payment events are matched back to charges.
    /// </summary>
    [BsonIgnoreExtraElements]
    public class SettlementBatch
    {
        public string UserId { get; set; } = string.Empty;
        public string UserWallet { get; set; } = string.Empty;
        public string PayeeWallet { get; set; } = string.Empty;
        public string VmId { get; set; } = string.Empty;
        /// <summary>Not stored: the charges themselves carry the transaction hash.</summary>
        [BsonIgnore]
        public List<string> UsageRecordIds { get; set; } = new();
        /// <summary>USDC, cut to the 6 decimals the token has.</summary>
        [BsonRepresentation(BsonType.Decimal128)]
        public decimal Amount { get; set; }
        /// <summary>False when the batch holds only a template fee.</summary>
        public bool IncludesCompute { get; set; }
    }

    /// <summary>Stored as a number: never renumber.</summary>
    public enum OnChainSettlementStatus
    {
        /// <summary>Signed and stored; may or may not have reached the chain yet.</summary>
        Sent = 0,
        /// <summary>In a block; not yet deep enough to be final.</summary>
        Mined = 1,
        /// <summary>Final. Charges it skipped are owed again.</summary>
        Confirmed = 2,
        /// <summary>The contract rejected the whole transaction; nothing was paid.</summary>
        Reverted = 3,
        /// <summary>Can never be mined: another transaction used its nonce. Nothing was paid.</summary>
        Dropped = 4
    }

    /// <summary>
    /// One settlement transaction (Mongo collection "settlements"), stored
    /// before it is sent. Sending the same signed bytes again is harmless: the
    /// chain accepts a nonce once. So after a crash or a lost reply we repeat
    /// or look up this transaction, and never pay with a new one.
    /// </summary>
    [BsonIgnoreExtraElements]
    public class OnChainSettlement
    {
        [BsonId]
        public string TxHash { get; set; } = string.Empty;
        public string RawTransaction { get; set; } = string.Empty;
        public long Nonce { get; set; }
        public OnChainSettlementStatus Status { get; set; }
        /// <summary>The block whose outcome is recorded on the charges.</summary>
        public string? BlockHash { get; set; }
        /// <summary>The lines the transaction asks the contract to pay.</summary>
        public List<SettlementBatch> Batches { get; set; } = new();
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>A signed transaction that has not been sent.</summary>
    public record SignedSettlement(string TxHash, string RawTransaction, long Nonce);

    /// <summary>What the chain did with a settlement transaction.</summary>
    public record SettlementReceipt(
        bool Succeeded, string BlockHash, long Confirmations, List<UsageReportedEventDTO> Payments);

    /// <summary>One line the contract really paid, and the fee it took from it.</summary>
    public record SettlementPayment(SettlementBatch Batch, decimal PlatformFee);

    /// <summary>Emitted by the escrow for each line it paid. Skipped lines emit nothing.</summary>
    [Event("UsageReported")]
    public class UsageReportedEventDTO : IEventDTO
    {
        [Parameter("address", "user", 1, true)]
        public string User { get; set; } = string.Empty;

        [Parameter("address", "node", 2, true)]
        public string Node { get; set; } = string.Empty;

        [Parameter("uint256", "amount", 3, false)]
        public BigInteger Amount { get; set; }

        [Parameter("uint256", "nodeShare", 4, false)]
        public BigInteger NodeShare { get; set; }

        [Parameter("uint256", "platformFee", 5, false)]
        public BigInteger PlatformFee { get; set; }

        [Parameter("string", "vmId", 6, false)]
        public string VmId { get; set; } = string.Empty;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // settleCycle() FUNCTION MESSAGE DTOs
    // Strongly-typed Nethereum DTOs for correct ABI tuple encoding.
    // Anonymous C# objects are NOT reliably encoded as ABI tuples by GetFunction().
    // ═══════════════════════════════════════════════════════════════════════════

    [Function("settleCycle")]
    public class SettleCycleFunctionMessage : FunctionMessage
    {
        [Parameter("tuple", "vmData", 1)]
        public CycleVmDataDto VmData { get; set; } = new();

        [Parameter("tuple", "storageData", 2)]
        public CycleStorageDataDto StorageData { get; set; } = new();

        [Parameter("string", "cycleId", 3)]
        public string CycleId { get; set; } = string.Empty;
    }

    public class CycleVmDataDto
    {
        [Parameter("address[]", "users", 1)]
        public List<string> Users { get; set; } = [];

        [Parameter("address[]", "computeNodes", 2)]
        public List<string> ComputeNodes { get; set; } = [];

        [Parameter("uint256[]", "computeAmounts", 3)]
        public List<BigInteger> ComputeAmounts { get; set; } = [];

        [Parameter("uint256[]", "blockCounts", 4)]
        public List<BigInteger> BlockCounts { get; set; } = [];

        [Parameter("uint256[]", "blockSizeKbs", 5)]
        public List<BigInteger> BlockSizeKbs { get; set; } = [];

        [Parameter("uint256[]", "replicationFactors", 6)]
        public List<BigInteger> ReplicationFactors { get; set; } = [];

        [Parameter("string[]", "vmIds", 7)]
        public List<string> VmIds { get; set; } = [];
    }

    public class CycleStorageDataDto
    {
        [Parameter("address[]", "storageNodes", 1)]
        public List<string> StorageNodes { get; set; } = [];

        [Parameter("uint256[]", "storageBytes", 2)]
        public List<BigInteger> StorageBytes { get; set; } = [];
    }
}
