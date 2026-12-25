using Nethereum.Util;
using Orchestrator.Interfaces;
using Orchestrator.Interfaces.Blockchain;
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
    private readonly IBlockchainService _blockchain;
    private readonly UsageLedger _ledger;

    public SettlementService(
        ILogger<SettlementService> logger,
        DataStore dataStore,
        PaymentConfig config,
        IWalletBlocklistService blocklist,
        IBlockchainService blockchain,
        UsageLedger ledger)
    {
        _logger = logger;
        _dataStore = dataStore;
        _config = config;
        _blocklist = blocklist;
        _blockchain = blockchain;
        _ledger = ledger;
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
        DateTime periodEnd) =>
        SaveChargeAsync(new UsageRecord
        {
            Kind = UsageKind.StorageReward,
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

    /// <summary>Split the charge between payee and platform, and store it as unpaid.</summary>
    private async Task<bool> SaveChargeAsync(UsageRecord charge)
    {
        if (charge.TotalCost < 0)
            throw new ArgumentException("Amount must be non-negative", nameof(charge));

        // What the contract would take today; replaced by what it did take once settled.
        charge.PlatformFee = charge.TotalCost * await _blockchain.GetPlatformFeeRatioAsync();
        charge.NodeShare = charge.TotalCost - charge.PlatformFee;

        await _ledger.AddAsync(charge);

        _logger.LogInformation(
            "Recorded {Kind} charge: VM={VmId}, Amount={Amount}, RecordId={RecordId}",
            charge.Kind, charge.VmId, charge.TotalCost, charge.Id);

        return true;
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
    public async Task<List<SettlementBatch>> GetPendingSettlementsAsync()
    {
        var owed = await _ledger.GetOwedAsync();

        // A charge is owed to the operator of the node on it (which ran the VM or
        // holds its copies), or to the wallet named on it (a template's author).
        static bool IsOwedToNode(UsageRecord c) => c.Kind is UsageKind.Compute or UsageKind.StorageReward;
        var nodeWallets = new Dictionary<string, string?>();
        foreach (var nodeId in owed.Where(IsOwedToNode).Select(c => c.NodeId).Distinct())
            nodeWallets[nodeId] = await PayableWalletAsync((await _dataStore.GetNodeAsync(nodeId))?.WalletAddress, $"node {nodeId}");

        var authorWallets = new Dictionary<string, string?>();
        foreach (var wallet in owed.Where(c => !IsOwedToNode(c)).Select(c => c.PayeeWallet ?? "").Distinct())
            authorWallets[wallet] = await PayableWalletAsync(wallet, "template author");

        // The company pays: users paid for their credits before, and payees are
        // paid from the company's own balance in the contract. A line the balance
        // does not cover would be skipped by the contract, so ask only for what
        // is there, oldest first; the rest stays owed.
        if (!_config.CompanyWalletAddress.IsValidEthereumAddressHexFormat())
        {
            _logger.LogError("Payment:CompanyWalletAddress is not set: nobody can be paid out");
            return [];
        }
        var payer = _config.CompanyWalletAddress.ConvertToEthereumChecksumAddress();
        var available = await _blockchain.GetEscrowBalanceAsync(payer);

        var batches = new List<SettlementBatch>();
        foreach (var ofUser in owed.GroupBy(c => c.UserId))
        {
            var covered = new List<(UsageRecord Charge, string Payee)>();
            foreach (var charge in ofUser)
            {
                var payee = IsOwedToNode(charge) ? nodeWallets[charge.NodeId] : authorWallets[charge.PayeeWallet ?? ""];
                if (payee == null || charge.TotalCost > available) continue;
                available -= charge.TotalCost;
                covered.Add((charge, payee));
            }

            batches.AddRange(covered
                .GroupBy(x => (x.Payee, x.Charge.VmId))
                .Select(g => new SettlementBatch
                {
                    UserId = ofUser.Key,
                    UserWallet = payer,
                    PayeeWallet = g.Key.Payee,
                    VmId = g.Key.VmId,
                    UsageRecordIds = g.Select(x => x.Charge.Id).ToList(),
                    Amount = Math.Round(g.Sum(x => x.Charge.TotalCost), 6, MidpointRounding.ToZero)
                })
                .Where(b => b.Amount > 0m));
        }

        return batches;
    }

    /// <summary>
    /// The wallet in one spelling, or null when it must not or cannot be paid.
    /// Charges owed to such a wallet stay owed, so they settle normally once the
    /// wallet is cleared or corrected.
    /// </summary>
    private async Task<string?> PayableWalletAsync(string? wallet, string payee)
    {
        // One bad address would make the contract call for the whole batch fail.
        if (!wallet.IsValidEthereumAddressHexFormat() || wallet.IsAnEmptyAddress())
        {
            _logger.LogWarning("Not settling charges owed to {Payee}: no valid wallet address", payee);
            return null;
        }

        // Compliance: never settle on-chain to a suspended or denylisted wallet.
        // This is the only path that pays them, so the gate lives here.
        if (await _blocklist.IsWalletBlockedAsync(wallet!))
        {
            _logger.LogWarning("Withholding settlement for {Payee}: wallet {Wallet} is blocked", payee, wallet);
            return null;
        }

        return wallet.ConvertToEthereumChecksumAddress();
    }
}
