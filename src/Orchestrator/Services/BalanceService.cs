using Nethereum.Util;
using Orchestrator.Interfaces;
using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services.Balance;

/// <summary>
/// A user's credit: what they bought minus what they were charged. Nothing is
/// stored here; both sides are read from the ledgers each time.
///
/// The credit itself needs only the database. The chain is asked just for
/// purchases that are not final yet, which are shown but cannot be spent.
/// </summary>
public class BalanceService : IBalanceService
{
    private readonly ILogger<BalanceService> _logger;
    private readonly IBlockchainService _blockchain;
    private readonly CreditLedger _credits;
    private readonly IUserService _userService;
    private readonly PaymentConfig _config;

    public BalanceService(
        ILogger<BalanceService> logger,
        IBlockchainService blockchain,
        CreditLedger credits,
        IUserService userService,
        PaymentConfig config)
    {
        _logger = logger;
        _blockchain = blockchain;
        _credits = credits;
        _userService = userService;
        _config = config;
    }

    /// <inheritdoc />
    public async Task<BalanceInfo> GetBalanceInfoAsync(string userId)
    {
        var user = await _userService.GetUserByIdAsync(userId)
            ?? throw new Exception($"User {userId} not found");

        var credit = await _credits.GetCreditAsync(userId);
        var pending = await GetPendingPurchasesAsync(user.WalletAddress);
        var pendingAmount = pending.Sum(p => p.Amount);

        return new BalanceInfo
        {
            ConfirmedBalance = credit.Total,
            PendingDeposits = pendingAmount,
            // Charges come straight out of the credit: nothing is owed afterwards.
            UnpaidUsage = 0m,
            AvailableBalance = Math.Max(0m, credit.Total),
            OwnNodesOnly = credit.OwnNodesOnly,
            TotalBalance = credit.Total + pendingAmount,
            TokenSymbol = "USDC",
            PendingDepositsList = pending
        };
    }

    /// <inheritdoc />
    public Task<Credit> GetCreditAsync(string userId) => _credits.GetCreditAsync(userId);

    /// <summary>
    /// Purchases of this wallet in blocks that are not final yet. Only for
    /// display, so a chain that cannot be read shows none instead of failing.
    /// </summary>
    private async Task<List<PendingDepositInfo>> GetPendingPurchasesAsync(string wallet)
    {
        if (!_config.CompanyWalletAddress.IsValidEthereumAddressHexFormat()) return [];

        try
        {
            var current = await _blockchain.GetCurrentBlockAsync();
            var final = Math.Max(0, current - _config.RequiredConfirmations);
            if (final >= current) return [];

            return (await _blockchain.GetCreditPurchasesAsync(final + 1, current))
                .Where(t => t.From.Equals(wallet, StringComparison.OrdinalIgnoreCase))
                .Select(t => new PendingDepositInfo
                {
                    TxHash = t.TxHash,
                    Amount = t.Amount,
                    Confirmations = (int)(current - t.BlockNumber),
                    RequiredConfirmations = _config.RequiredConfirmations,
                    CreatedAt = DateTime.UtcNow // a Transfer record carries no time
                })
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read purchases that are not final yet for {Wallet}", wallet);
            return [];
        }
    }
}
