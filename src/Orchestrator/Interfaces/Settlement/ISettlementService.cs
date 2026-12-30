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
    /// Record a charge for keeping copies of a VM's disk, owed to the operator of
    /// the node that holds them.
    /// </summary>
    /// <param name="forSnapshot">For keeping a snapshot of it: a line of its own on the bill.</param>
    Task<bool> RecordStorageRewardAsync(
        string userId,
        string vmId,
        string nodeId,
        decimal amount,
        DateTime periodStart,
        DateTime periodEnd,
        bool forSnapshot = false);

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
    /// Node earnings split by settlement state (NodeShare of usage): Pending
    /// (not yet settled on-chain) and Settled. Total = Pending + Settled.
    /// </summary>
    Task<NodeEarnings> GetNodeEarningsAsync(string nodeId);

    // ═══════════════════════════════════════════════════════════════════════════
    // SETTLEMENT
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// What is owed now and can be settled: one line per payee who is owed at
    /// least MinSettlementAmount and may be paid. EarnedBefore is not filled in.
    /// </summary>
    Task<List<SettlementLine>> GetPendingSettlementsAsync();
}

/// <summary>
/// A node operator's earnings, split by settlement state. Total = Pending + Settled.
/// </summary>
public record NodeEarnings(decimal Pending, decimal Settled)
{
    public decimal Total => Pending + Settled;
}