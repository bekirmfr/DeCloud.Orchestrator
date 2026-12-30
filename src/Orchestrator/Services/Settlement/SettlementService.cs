using Nethereum.Util;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services.Settlement;

/// <summary>
/// Records charges in the ledger and works out what can be settled on-chain.
/// The settling itself is done by <see cref="OnChainSettlementService"/>.
/// </summary>
public class SettlementService : ISettlementService
{
    private readonly ILogger<SettlementService> _logger;
    private readonly DataStore _dataStore;
    private readonly PaymentConfig _config;
    private readonly IWalletBlocklistService _blocklist;
    private readonly UsageLedger _ledger;
    private readonly PlatformNodes _platformNodes;

    public SettlementService(
        ILogger<SettlementService> logger,
        DataStore dataStore,
        PaymentConfig config,
        IWalletBlocklistService blocklist,
        UsageLedger ledger,
        PlatformNodes platformNodes)
    {
        _logger = logger;
        _dataStore = dataStore;
        _config = config;
        _blocklist = blocklist;
        _ledger = ledger;
        _platformNodes = platformNodes;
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
    public Task<bool> RecordStorageRewardAsync(
        string userId,
        string vmId,
        string nodeId,
        decimal amount,
        DateTime periodStart,
        DateTime periodEnd,
        bool forSnapshot = false) =>
        SaveChargeAsync(new UsageRecord
        {
            Kind = forSnapshot ? UsageKind.Snapshot : UsageKind.StorageReward,
            UserId = userId,
            VmId = vmId,
            NodeId = nodeId,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            TotalCost = amount,
            CpuCost = 0m,
            MemoryCost = 0m,
            StorageCost = 0m,
            BandwidthCost = 0m,
            GpuCost = 0m,
            ReplicationCost = amount
        });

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

    /// <summary>Split the charge between payee, relay and platform, and store it as unpaid.</summary>
    private async Task<bool> SaveChargeAsync(UsageRecord charge)
    {
        if (charge.TotalCost < 0)
            throw new ArgumentException("Amount must be non-negative", nameof(charge));

        List<UsageRecord> charges = [charge];
        if (await RelayOfAsync(charge) is { } relayNodeId)
            charges.Add(charge.TakeOutForRelay(relayNodeId, _config.RelayShareRatio));

        // The fee is taken from each part, so the relay gets its ratio of what the node earns.
        foreach (var c in charges)
        {
            c.PlatformFee = c.TotalCost * _config.PlatformFeeRatio;
            c.NodeShare = c.TotalCost - c.PlatformFee;
            c.ByOwnNode = await _platformNodes.IsOwnAsync(c.NodeId); // a template fee has no node
        }

        await _ledger.AddAsync(charges);

        foreach (var c in charges)
            _logger.LogInformation(
                "Recorded {Kind} charge: VM={VmId}, Amount={Amount}, RecordId={RecordId}",
                c.Kind, c.VmId, c.TotalCost, c.Id);

        return true;
    }

    /// <summary>
    /// The relay that the earning node is behind, or null: a node with its own public
    /// address needs none, and a relay that is down does nothing to be paid for.
    /// </summary>
    private async Task<string?> RelayOfAsync(UsageRecord charge)
    {
        if (charge.Kind is not (UsageKind.Compute or UsageKind.StorageReward or UsageKind.Snapshot) || charge.TotalCost == 0m || _config.RelayShareRatio == 0m)
            return null;
        if ((await _dataStore.GetNodeAsync(charge.NodeId))?.CgnatInfo?.AssignedRelayNodeId is not { Length: > 0 } relayNodeId)
            return null;
        return (await _dataStore.GetNodeAsync(relayNodeId))?.RelayInfo?.IsWorking == true
            ? relayNodeId
            : null;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // USAGE QUERIES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public Task<decimal> GetUnpaidUsageAsync(string userId) => _ledger.GetUnpaidAsync(userId);

    /// <inheritdoc />
    public Task<NodeEarnings> GetNodeEarningsAsync(string nodeId) => _ledger.GetNodeEarningsAsync(nodeId);

    // ═══════════════════════════════════════════════════════════════════════════
    // SETTLEMENT
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public async Task<List<SettlementLine>> GetPendingSettlementsAsync()
    {
        var owed = await _ledger.GetOwedAsync();

        // A charge is owed to the operator of the node on it (which ran the VM, holds
        // its copies or is the relay), or to the wallet named on it (a template's author).
        static bool IsOwedToNode(UsageRecord c) => c.Kind is UsageKind.Compute or UsageKind.StorageReward or UsageKind.Snapshot or UsageKind.Relay;
        var nodeWallets = new Dictionary<string, string?>();
        foreach (var nodeId in owed.Where(IsOwedToNode).Select(c => c.NodeId).Distinct())
            nodeWallets[nodeId] = await PayableWalletAsync((await _dataStore.GetNodeAsync(nodeId))?.WalletAddress, $"node {nodeId}");

        var authorWallets = new Dictionary<string, string?>();
        foreach (var wallet in owed.Where(c => !IsOwedToNode(c)).Select(c => c.PayeeWallet ?? "").Distinct())
            authorWallets[wallet] = await PayableWalletAsync(wallet, "template author");

        return owed
            .Select(c => (Charge: c, Payee: IsOwedToNode(c) ? nodeWallets[c.NodeId] : authorWallets[c.PayeeWallet ?? ""]))
            .Where(x => x.Payee != null)
            .GroupBy(x => x.Payee!, x => x.Charge)
            .Select(g =>
            {
                var amount = EarningParts.InUnits(g.Sum(c => c.NodeShare));
                return new SettlementLine
                {
                    PayeeWallet = g.Key,
                    UsageRecordIds = g.Select(c => c.Id).ToList(),
                    Amount = amount,
                    Parts = EarningParts.Of(g, amount)
                };
            })
            .Where(l => l.Amount >= _config.MinSettlementAmount && l.Amount > 0m)
            .ToList();
    }

    /// <summary>
    /// The wallet in one spelling, or null when it must not or cannot be paid.
    /// Charges owed to such a wallet stay owed, so they settle normally once the
    /// wallet is cleared or corrected.
    /// </summary>
    private async Task<string?> PayableWalletAsync(string? wallet, string payee)
    {
        // One bad address would make the contract refuse the whole list.
        if (!wallet.IsValidEthereumAddressHexFormat() || wallet.IsAnEmptyAddress())
        {
            _logger.LogWarning("Not settling charges owed to {Payee}: no valid wallet address", payee);
            return null;
        }

        // Compliance: never settle on-chain to a suspended or denylisted wallet.
        // This is the only path that adds earnings, so the gate lives here.
        if (await _blocklist.IsWalletBlockedAsync(wallet!))
        {
            _logger.LogWarning("Withholding settlement for {Payee}: wallet {Wallet} is blocked", payee, wallet);
            return null;
        }

        return wallet.ConvertToEthereumChecksumAddress();
    }
}
