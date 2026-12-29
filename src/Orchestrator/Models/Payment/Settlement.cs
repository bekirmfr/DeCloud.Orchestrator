using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models.Payment
{
    /// <summary>
    /// New earnings of one payee, after the platform fee: one line of a
    /// settlement transaction. A payee has at most one line in a transaction.
    /// </summary>
    [BsonIgnoreExtraElements]
    public class SettlementLine
    {
        public string PayeeWallet { get; set; } = string.Empty;
        /// <summary>Not stored: the charges themselves carry the transaction hash.</summary>
        [BsonIgnore]
        public List<string> UsageRecordIds { get; set; } = new();
        /// <summary>USDC, cut to the 6 decimals the token has.</summary>
        [BsonRepresentation(BsonType.Decimal128)]
        public decimal Amount { get; set; }
        /// <summary>What <see cref="Amount"/> is made of. Adds up to it exactly.</summary>
        public EarningParts Parts { get; set; } = new();
        /// <summary>What our books say the payee earned in the contract before this. The contract skips the line if it disagrees.</summary>
        [BsonRepresentation(BsonType.Decimal128)]
        public decimal EarnedBefore { get; set; }
        /// <summary>The contract added this line, according to the receipt.</summary>
        public bool Accepted { get; set; }
    }

    /// <summary>What a payee's earnings are made of, in USDC.</summary>
    [BsonIgnoreExtraElements]
    public class EarningParts
    {
        [BsonRepresentation(BsonType.Decimal128)] public decimal Cpu { get; set; }
        [BsonRepresentation(BsonType.Decimal128)] public decimal Memory { get; set; }
        [BsonRepresentation(BsonType.Decimal128)] public decimal Storage { get; set; }
        [BsonRepresentation(BsonType.Decimal128)] public decimal Bandwidth { get; set; }
        [BsonRepresentation(BsonType.Decimal128)] public decimal Gpu { get; set; }
        [BsonRepresentation(BsonType.Decimal128)] public decimal Replication { get; set; }
        [BsonRepresentation(BsonType.Decimal128)] public decimal TemplateFees { get; set; }
        /// <summary>For being the relay of other nodes: a part of what those earn.</summary>
        [BsonRepresentation(BsonType.Decimal128)] public decimal Relay { get; set; }
        /// <summary>From before we recorded what a charge was made of.</summary>
        [BsonRepresentation(BsonType.Decimal128)] public decimal Unspecified { get; set; }

        /// <summary>In the order of the contract's Line.parts.</summary>
        public decimal[] ToArray() =>
            [Cpu, Memory, Storage, Bandwidth, Gpu, Replication, TemplateFees, Relay, Unspecified];

        private static EarningParts FromArray(decimal[] p) => new()
        {
            Cpu = p[0], Memory = p[1], Storage = p[2], Bandwidth = p[3], Gpu = p[4],
            Replication = p[5], TemplateFees = p[6], Relay = p[7], Unspecified = p[8]
        };

        /// <summary>
        /// What the payee's share of these charges is made of, in whole units of USDC (6
        /// decimals) that add up to <paramref name="amount"/>. Each part shrinks by the
        /// platform fee as its charge did. Cutting to whole units leaves a few millionths
        /// over; they go to the largest part.
        /// </summary>
        public static EarningParts Of(IEnumerable<UsageRecord> charges, decimal amount)
        {
            var sums = new decimal[9];
            foreach (var c in charges)
            {
                if (c.Kind == UsageKind.TemplateFee)
                {
                    sums[6] += c.NodeShare;
                    continue;
                }
                if (c.Kind == UsageKind.Relay)
                {
                    sums[7] += c.NodeShare;
                    continue;
                }
                var share = c.TotalCost == 0m ? 0m : c.NodeShare / c.TotalCost;
                decimal?[] costs = [c.CpuCost, c.MemoryCost, c.StorageCost, c.BandwidthCost, c.GpuCost, c.ReplicationCost];
                for (var i = 0; i < costs.Length; i++) sums[i] += (costs[i] ?? 0m) * share;
                sums[8] += (c.TotalCost - costs.Sum(x => x ?? 0m)) * share;
            }

            var parts = sums.Select(InUnits).ToArray();
            parts[Array.IndexOf(parts, parts.Max())] += amount - parts.Sum();
            return FromArray(parts);
        }

        /// <summary>Cut to the 6 decimals of USDC.</summary>
        public static decimal InUnits(decimal usdc) => Math.Round(usdc, 6, MidpointRounding.ToZero);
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
        /// <summary>The contract rejected the whole transaction; nothing was added.</summary>
        Reverted = 3,
        /// <summary>Can never be mined: another transaction used its nonce. Nothing was added.</summary>
        Dropped = 4,
        /// <summary>An emergency stop of the contract called it off within the 24 hours. Its charges are owed again.</summary>
        CalledOff = 5
    }

    /// <summary>
    /// One settlement transaction (Mongo collection "settlements"), stored
    /// before it is sent. Sending the same signed bytes again is harmless: the
    /// chain accepts a nonce once. So after a crash or a lost reply we repeat
    /// or look up this transaction, and never add the earnings with a new one.
    /// </summary>
    [BsonIgnoreExtraElements]
    public class OnChainSettlement
    {
        [BsonId]
        public string TxHash { get; set; } = string.Empty;
        public string RawTransaction { get; set; } = string.Empty;
        public long Nonce { get; set; }
        /// <summary>The payout contract, lower case. Null for settlements in the old escrow contract.</summary>
        public string? Contract { get; set; }
        public OnChainSettlementStatus Status { get; set; }
        /// <summary>The block whose outcome is recorded on the charges.</summary>
        public string? BlockHash { get; set; }
        /// <summary>When the earnings were added, in the chain's time. Null when none were.</summary>
        public DateTime? AddedAt { get; set; }
        /// <summary>The contract's round they were added in. It goes up with every emergency stop.</summary>
        public long Round { get; set; }
        /// <summary>The lines the transaction asks the contract to add.</summary>
        [BsonElement("Batches")] // their name when a line was one VM's charges
        public List<SettlementLine> Lines { get; set; } = new();
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>A signed transaction that has not been sent.</summary>
    public record SignedSettlement(string TxHash, string RawTransaction, long Nonce);

    /// <summary>What the chain did with a settlement transaction.</summary>
    public record SettlementReceipt(
        bool Succeeded, string BlockHash, long Confirmations, List<AddedEarnings> Added);

    /// <summary>One line the contract really added.</summary>
    public record AddedEarnings(string PayeeWallet, decimal Amount, long Round, DateTime AddedAt);

    /// <summary>
    /// The payout contract and the company wallet at one block, which is
    /// RequiredConfirmations deep. <paramref name="Time"/> is that block's time.
    /// </summary>
    public record PayoutContractState(
        ulong Block,
        DateTime Time,
        string ServerKey,
        long Round,
        decimal TotalAdded,
        decimal TotalWithdrawn,
        decimal CompanyBalance,
        decimal CompanyApproval);

    // ── Checking the ledger against the contract ────────────────────────────

    /// <summary>
    /// What our settlements say about a payee in the payout contract: what they earned
    /// there, everything ever added (called off included), and when the last of what
    /// still counts was added.
    /// </summary>
    public record PayeeBooks(string PayeeWallet, decimal Earned, decimal EverAdded, DateTime? LastAddedAt);

    public record PayeeMismatch(string PayeeWallet, decimal InLedger, decimal InContract);

    /// <summary>
    /// The outcome of comparing our books with the payout contract, and the
    /// company wallet with everything it owes.
    /// </summary>
    public record LedgerCheck(
        DateTime CheckedAt,
        /// <summary>Everything we ever added to the contract, called off or not.</summary>
        decimal InLedger,
        /// <summary>The same, according to the contract.</summary>
        decimal InContract,
        /// <summary>Payees whose earnings differ. Looked up only when the totals do.</summary>
        List<PayeeMismatch> Mismatches,
        /// <summary>Owed to payees: in the contract and not withdrawn, or not added to it yet.</summary>
        decimal Owed,
        /// <summary>USDC in the company wallet.</summary>
        decimal CompanyBalance,
        /// <summary>USDC the company wallet lets the contract pay out.</summary>
        decimal CompanyApproval)
    {
        /// <summary>
        /// 0 when they agree. Above 0: charges are marked settled that the contract
        /// did not add. Below 0: somebody added earnings the ledger does not know about.
        /// </summary>
        public decimal Difference => InLedger - InContract;

        /// <summary>What is missing in the company wallet, or in its approval, to pay everybody. 0 when nothing is.</summary>
        public decimal Shortfall => Math.Max(0m, Owed - Math.Min(CompanyBalance, CompanyApproval));
    }
}
