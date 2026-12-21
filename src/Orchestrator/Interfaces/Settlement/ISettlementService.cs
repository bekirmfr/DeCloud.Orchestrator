// src/Orchestrator/Services/Settlement/ISettlementService.cs
// Interface for settlement and usage tracking operations

using Orchestrator.Models;
using Orchestrator.Models.Payment;

namespace Orchestrator.Services.Settlement;

/// <summary>
/// Service for managing VM usage tracking and on-chain settlements
/// Handles the lifecycle: usage recording → accumulation → settlement to blockchain
/// </summary>
public interface ISettlementService
{
    // ═══════════════════════════════════════════════════════════════════════════
    // USAGE RECORDING
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Record a charge for running a VM, owed to the host node's operator.
    /// Creates an unpaid ledger row that is settled on-chain later.
    /// </summary>
    /// <param name="userId">User ID</param>
    /// <param name="vmId">VM ID</param>
    /// <param name="nodeId">Host node ID</param>
    /// <param name="amount">Cost in USDC</param>
    /// <param name="split">What <paramref name="amount"/> is made of; must add up to it. Null when unknown.</param>
    /// <param name="periodStart">Usage period start</param>
    /// <param name="periodEnd">Usage period end</param>
    /// <returns>True if usage was recorded.</returns>
    Task<bool> RecordComputeUsageAsync(
        string userId,
        string vmId,
        string nodeId,
        decimal amount,
        CostSplit? split,
        DateTime periodStart,
        DateTime periodEnd);

    /// <summary>
    /// Record the one-time fee for deploying a paid template, owed to the
    /// template author's revenue wallet.
    /// </summary>
    Task<bool> RecordTemplateFeeAsync(
        string userId,
        string vmId,
        string authorWallet,
        decimal amount);

    // ═══════════════════════════════════════════════════════════════════════════
    // USAGE QUERIES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Get total unpaid usage for a user
    /// This is usage that has been recorded but not yet settled on-chain
    /// </summary>
    Task<decimal> GetUnpaidUsageAsync(string userId);

    /// <summary>
    /// Get unpaid usage records for a user
    /// </summary>
    Task<List<UsageRecord>> GetUnpaidUsageRecordsAsync(string userId);

    /// <summary>
    /// Get all usage records for a user (paid and unpaid)
    /// </summary>
    Task<List<UsageRecord>> GetUsageHistoryAsync(
        string userId,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int skip = 0,
        int take = 100);

    /// <summary>
    /// Get unpaid usage for a specific VM
    /// </summary>
    Task<decimal> GetVmUnpaidUsageAsync(string vmId);

    // ═══════════════════════════════════════════════════════════════════════════
    // SETTLEMENT OPERATIONS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Mark usage records as settled on-chain
    /// Called after successful on-chain settlement transaction
    /// </summary>
    /// <param name="usageRecordIds">Usage record IDs that were settled</param>
    /// <param name="settlementTxHash">Blockchain transaction hash</param>
    Task MarkUsageAsSettledAsync(IEnumerable<string> usageRecordIds, string settlementTxHash);

    /// <summary>
    /// Get usage records ready for settlement
    /// Returns unpaid usage grouped by user/node for batch settlement
    /// </summary>
    /// <param name="minAmount">Minimum amount to settle (default: 1 USDC)</param>
    Task<List<SettlementBatch>> GetPendingSettlementsAsync(decimal minAmount = 1.0m);

    // ═══════════════════════════════════════════════════════════════════════════
    // NODE PAYOUTS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Get total pending payout for a node operator
    /// This is their share of usage that has been settled but not yet withdrawn
    /// </summary>
    Task<decimal> GetNodePendingPayoutAsync(string nodeId);

    /// <summary>
    /// Node earnings split by settlement state (NodeShare of usage): Pending
    /// (not yet settled on-chain) and Settled. Total = Pending + Settled.
    /// </summary>
    Task<NodeEarnings> GetNodeEarningsAsync(string nodeId);


    /// <summary>
    /// Get settlement history for a node
    /// </summary>
    Task<List<UsageRecord>> GetNodeSettlementHistoryAsync(
        string nodeId,
        DateTime? fromDate = null,
        DateTime? toDate = null);
}

/// <summary>
/// A node operator's earnings, split by settlement state. Total = Pending + Settled.
/// </summary>
public record NodeEarnings(decimal Pending, decimal Settled)
{
    public decimal Total => Pending + Settled;
}