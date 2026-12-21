using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using static Orchestrator.Services.Settlement.ISettlementService;

namespace Orchestrator.Services.Settlement;

/// <summary>
/// Service for managing VM usage tracking and on-chain settlements
/// CLEAN: No circular dependencies - only depends on DataStore and BlockchainService
/// </summary>
public class SettlementService : ISettlementService
{
    private readonly ILogger<SettlementService> _logger;
    private readonly DataStore _dataStore;
    private readonly IUserService _userService;
    private readonly IWalletBlocklistService _blocklist;
    private readonly PaymentConfig _paymentConfig;

    public SettlementService(
        ILogger<SettlementService> logger,
        DataStore dataStore,
        IUserService userService,
        IWalletBlocklistService blocklist,
        PaymentConfig paymentConfig)
    {
        _logger = logger;
        _dataStore = dataStore;
        _userService = userService;
        _blocklist = blocklist;
        _paymentConfig = paymentConfig;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // USAGE RECORDING
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc />
    /// <remarks>
    /// Balance validation is handled by the caller (BillingService via BalanceService).
    /// </remarks>
    public Task<bool> RecordComputeUsageAsync(
        string userId,
        string vmId,
        string nodeId,
        decimal amount,
        CostSplit? split,
        DateTime periodStart,
        DateTime periodEnd)
    {
        if (periodEnd < periodStart) throw new ArgumentException("periodEnd must be >= periodStart");
        if (split != null && split.Total != amount)
            throw new ArgumentException($"Cost split adds up to {split.Total}, not {amount}", nameof(split));

        return SaveChargeAsync(new UsageRecord
        {
            Kind = UsageKind.Compute,
            UserId = userId,
            VmId = vmId,
            NodeId = nodeId,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            TotalCost = amount,
            CpuCost = split?.Cpu,
            MemoryCost = split?.Memory,
            StorageCost = split?.Storage,
            BandwidthCost = split?.Bandwidth,
            GpuCost = split?.Gpu,
            ReplicationCost = split?.Replication
        });
    }

    /// <inheritdoc />
    public Task<bool> RecordTemplateFeeAsync(
        string userId,
        string vmId,
        string authorWallet,
        decimal amount)
    {
        if (string.IsNullOrWhiteSpace(authorWallet))
            throw new ArgumentException("Author wallet is required", nameof(authorWallet));

        var now = DateTime.UtcNow;
        return SaveChargeAsync(new UsageRecord
        {
            Kind = UsageKind.TemplateFee,
            UserId = userId,
            VmId = vmId,
            PayeeWallet = authorWallet,
            PeriodStart = now,
            PeriodEnd = now,
            TotalCost = amount
        });
    }

    /// <summary>Split the charge between payee and platform, and store it as unpaid.</summary>
    private async Task<bool> SaveChargeAsync(UsageRecord charge)
    {
        if (charge.TotalCost < 0)
            throw new ArgumentException("Amount must be non-negative", nameof(charge));

        charge.PlatformFee = charge.TotalCost * (_paymentConfig.PlatformFeePercent / 100m);
        charge.NodeShare = charge.TotalCost - charge.PlatformFee;

        await _dataStore.SaveUsageRecordAsync(charge);

        _logger.LogInformation(
            "Recorded {Kind} charge: VM={VmId}, Amount={Amount}, RecordId={RecordId}",
            charge.Kind, charge.VmId, charge.TotalCost, charge.Id);

        return true;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // USAGE QUERIES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Get total unpaid usage for a user
    /// </summary>
    public Task<decimal> GetUnpaidUsageAsync(string userId)
    {
        var unpaidUsage = _dataStore.UnsettledUsage.Values
            .Where(u => u.UserId == userId && !u.SettledOnChain)
            .Sum(u => u.TotalCost);

        return Task.FromResult(unpaidUsage);
    }

    /// <summary>
    /// Get unpaid usage records for a user
    /// </summary>
    public Task<List<UsageRecord>> GetUnpaidUsageRecordsAsync(string userId)
    {
        var records = _dataStore.UnsettledUsage.Values
            .Where(u => u.UserId == userId && !u.SettledOnChain)
            .OrderByDescending(u => u.CreatedAt)
            .ToList();

        return Task.FromResult(records);
    }

    /// <summary>
    /// Get all usage records for a user
    /// </summary>
    public Task<List<UsageRecord>> GetUsageHistoryAsync(
        string userId,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        int skip = 0,
        int take = 100)
    {
        var query = _dataStore.UnsettledUsage.Values
            .Where(u => u.UserId == userId);

        if (fromDate.HasValue)
            query = query.Where(u => u.CreatedAt >= fromDate.Value);

        if (toDate.HasValue)
            query = query.Where(u => u.CreatedAt <= toDate.Value);

        var records = query
            .OrderByDescending(u => u.CreatedAt)
            .Skip(skip)
            .Take(take)
            .ToList();

        return Task.FromResult(records);
    }

    /// <summary>
    /// Get unpaid usage for a specific VM
    /// </summary>
    public Task<decimal> GetVmUnpaidUsageAsync(string vmId)
    {
        var unpaidUsage = _dataStore.UnsettledUsage.Values
            .Where(u => u.VmId == vmId && !u.SettledOnChain)
            .Sum(u => u.TotalCost);

        return Task.FromResult(unpaidUsage);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // SETTLEMENT OPERATIONS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Mark usage records as settled on-chain
    /// </summary>
    public async Task MarkUsageAsSettledAsync(IEnumerable<string> usageRecordIds, string settlementTxHash)
    {
        var ids = usageRecordIds.ToList();
        int markedCount = 0;

        foreach (var usageRecordId in ids)
        {
            if (_dataStore.UnsettledUsage.TryGetValue(usageRecordId, out var usageRecord))
            {
                usageRecord.SettledOnChain = true;
                usageRecord.SettlementTxHash = settlementTxHash;
                await _dataStore.SaveUsageRecordAsync(usageRecord);
                markedCount++;
            }
        }

        _logger.LogInformation(
            "Marked {Count} usage records as settled, tx={TxHash}",
            markedCount, settlementTxHash[..16] + "...");
    }

    /// <summary>
    /// Get usage records ready for settlement
    /// Groups by user/node for batch settlement
    /// </summary>
    public async Task<List<SettlementBatch>> GetPendingSettlementsAsync(decimal minAmount = 1.0m)
    {
        // Get all unpaid usage records
        var unpaidRecords = _dataStore.UnsettledUsage.Values
            .Where(u => !u.SettledOnChain)
            .ToList();

        // Group by user + node
        var grouped = unpaidRecords
            .GroupBy(u => new { u.UserId, u.NodeId, u.VmId })
            .Select(g => new
            {
                g.Key.UserId,
                g.Key.NodeId,
                g.Key.VmId,
                Records = g.ToList(),
                TotalAmount = g.Sum(r => r.TotalCost),
                NodeShare = g.Sum(r => r.NodeShare),
                PlatformFee = g.Sum(r => r.PlatformFee)
            })
            .Where(g => g.TotalAmount >= minAmount)
            .ToList();

        // Build settlement batches
        var batches = new List<SettlementBatch>();

        foreach (var group in grouped)
        {
            // Get user and node wallets
            var user = await _userService.GetUserByIdAsync(group.UserId);
            var node = await _dataStore.GetNodeAsync(group.NodeId);

            if (user == null || node == null)
            {
                _logger.LogWarning(
                    "Skipping settlement: user {UserId} or node {NodeId} not found",
                    group.UserId, group.NodeId);
                continue;
            }

            // Compliance: never settle on-chain to a suspended or denylisted operator.
            // This is the only path that pays node wallets, so the gate lives here.
            // Records stay unsettled (not dropped) — reversible: pre-block earnings
            // settle normally once the wallet is cleared. Withhold-of-service only.
            if (await _blocklist.IsWalletBlockedAsync(node.WalletAddress))
            {
                _logger.LogWarning(
                    "Withholding settlement for node {NodeId}: operator {Wallet} is blocked",
                    group.NodeId, node.WalletAddress);
                continue;
            }

            batches.Add(new SettlementBatch
            {
                UserId = group.UserId,
                UserWallet = user.WalletAddress,
                NodeId = group.NodeId,
                NodeWallet = node.WalletAddress,
                VmId = group.VmId,
                UsageRecordIds = group.Records.Select(r => r.Id).ToList(),
                TotalAmount = group.TotalAmount,
                NodeShare = group.NodeShare,
                PlatformFee = group.PlatformFee,
                OldestUsage = group.Records.Min(r => r.CreatedAt),
                LatestUsage = group.Records.Max(r => r.CreatedAt)
            });
        }

        _logger.LogInformation(
            "Found {Count} settlement batches totaling {Total} USDC",
            batches.Count, batches.Sum(b => b.TotalAmount));

        return batches;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // NODE PAYOUTS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Get total pending payout for a node operator.
    /// Returns the node's share of usage that has been recorded but not yet
    /// settled on-chain. Once settled, the amount moves to settlement history.
    /// </summary>
    public Task<decimal> GetNodePendingPayoutAsync(string nodeId)
    {
        var pendingPayout = _dataStore.UnsettledUsage.Values
            .Where(u => u.NodeId == nodeId && !u.SettledOnChain)
            .Sum(u => u.NodeShare);

        return Task.FromResult(pendingPayout);
    }

    /// <summary>
    /// Node earnings split by settlement state (the node's NodeShare of usage):
    /// pending (recorded, not yet settled on-chain) and settled. Total is the
    /// sum. Computed from the in-memory usage cache — no Mongo scan.
    /// </summary>
    public Task<NodeEarnings> GetNodeEarningsAsync(string nodeId)
    {
        var forNode = _dataStore.UnsettledUsage.Values.Where(u => u.NodeId == nodeId).ToList();
        var pending = forNode.Where(u => !u.SettledOnChain).Sum(u => u.NodeShare);
        var settled = forNode.Where(u => u.SettledOnChain).Sum(u => u.NodeShare);
        return Task.FromResult(new NodeEarnings(pending, settled));
    }


    /// <summary>
    /// Get settlement history for a node
    /// </summary>
    public Task<List<UsageRecord>> GetNodeSettlementHistoryAsync(
        string nodeId,
        DateTime? fromDate = null,
        DateTime? toDate = null)
    {
        var query = _dataStore.UnsettledUsage.Values
            .Where(u => u.NodeId == nodeId && u.SettledOnChain);

        if (fromDate.HasValue)
            query = query.Where(u => u.CreatedAt >= fromDate.Value);

        if (toDate.HasValue)
            query = query.Where(u => u.CreatedAt <= toDate.Value);

        var records = query
            .OrderByDescending(u => u.CreatedAt)
            .ToList();

        return Task.FromResult(records);
    }
}