using Microsoft.Extensions.Options;
using Nethereum.Util;
using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services.Payment;

/// <summary>
/// Turns USDC sent to the company wallet into credits. The token contract's own
/// Transfer records say who paid how much, so there is nothing to trust but the
/// chain: this service reads them, block by block, once they are final, and
/// writes one credit entry per transfer. Reading a block twice adds nothing,
/// because an entry is named after its transfer.
///
/// On its first run it also carries over what every user had in the old escrow
/// contract, once.
/// </summary>
public class CreditPurchaseService : BackgroundService
{
    private readonly CreditLedger _credits;
    private readonly UsageLedger _ledger;
    private readonly DataStore _dataStore;
    private readonly IBlockchainService _blockchain;
    private readonly PaymentConfig _config;
    private readonly BillingOptions _options;
    private readonly ILogger<CreditPurchaseService> _logger;

    public CreditPurchaseService(
        CreditLedger credits,
        UsageLedger ledger,
        DataStore dataStore,
        IBlockchainService blockchain,
        PaymentConfig config,
        IOptions<BillingOptions> options,
        ILogger<CreditPurchaseService> logger)
    {
        _credits = credits;
        _ledger = ledger;
        _dataStore = dataStore;
        _blockchain = blockchain;
        _config = config;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.CompanyWalletAddress.IsValidEthereumAddressHexFormat())
        {
            // Fail closed: with nowhere to pay, nobody can buy credits.
            _logger.LogError(
                "Payment:CompanyWalletAddress is not set. Credits cannot be bought and nobody is paid out until it is.");
            return;
        }

        var corrected = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var caughtUp = true;
            try
            {
                if (!corrected)
                {
                    await RemoveEscrowPurchasesAsync();
                    corrected = true;
                }
                caughtUp = await ScanAsync();
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Could not read credit purchases from the chain; trying again");
            }

            if (caughtUp)
                await Task.Delay(_options.PurchaseScanInterval, stoppingToken);
        }
    }

    /// <summary>
    /// On 27 December 2026 the platform fees moved from the old escrow contract to the
    /// company wallet were recorded as credits bought by that contract.
    /// </summary>
    private async Task RemoveEscrowPurchasesAsync()
    {
        var removed = await _credits.RemovePurchasesOfAsync(_config.EscrowContractAddress);
        if (removed > 0)
            _logger.LogWarning("Removed {Count} credit purchases recorded for the old escrow contract by mistake", removed);
    }

    /// <summary>Record the purchases of the next final blocks. False when more blocks are waiting.</summary>
    private async Task<bool> ScanAsync()
    {
        var final = await _blockchain.GetCurrentBlockAsync() - _config.RequiredConfirmations;
        if (final < 0) return true;

        if (await _credits.GetScannedBlockAsync() is not { } scanned)
        {
            // First run. Nobody could buy credits before, so there is nothing
            // older to read. Balances from the old contract are carried over
            // first: once the mark below is stored this never runs again.
            await CarryOverEscrowBalancesAsync();
            await _credits.SetScannedBlockAsync(final);
            return true;
        }

        if (scanned >= final) return true;

        var to = Math.Min(final, scanned + _config.PurchaseScanBlocks);
        foreach (var transfer in await _blockchain.GetCreditPurchasesAsync(scanned + 1, to))
        {
            if (transfer.Amount <= 0m) continue;

            var entry = new CreditEntry
            {
                Id = $"{transfer.TxHash}:{transfer.LogIndex}",
                Kind = CreditEntryKind.Purchase,
                UserId = transfer.From.ConvertToEthereumChecksumAddress(),
                Wallet = transfer.From.ToLowerInvariant(),
                Amount = transfer.Amount,
                TxHash = transfer.TxHash,
                BlockNumber = transfer.BlockNumber
            };
            if (await _credits.AddAsync(entry))
                _logger.LogInformation("Credits bought: {Amount} USDC by {Wallet} in {TxHash}",
                    entry.Amount, entry.Wallet, entry.TxHash);
        }

        await _credits.SetScannedBlockAsync(to);
        return to >= final;
    }

    /// <summary>
    /// Give every user as credits what they could spend in the old escrow
    /// contract. The entry also covers all their earlier charges, so that
    /// "credits added minus everything charged" comes out as that amount.
    /// </summary>
    private async Task CarryOverEscrowBalancesAsync()
    {
        foreach (var user in _dataStore.Users.Values.ToList())
        {
            if (await _credits.HasOpeningAsync(user.Id)) continue;

            var charged = await _credits.GetChargedAsync(user.Id);
            var spendable = Math.Max(0m,
                await _blockchain.GetEscrowBalanceAsync(user.WalletAddress) - await _ledger.GetUnpaidAsync(user.Id));
            if (charged == 0m && spendable == 0m) continue;

            await _credits.AddAsync(new CreditEntry
            {
                Id = CreditLedger.OpeningId(user.Id),
                Kind = CreditEntryKind.Opening,
                UserId = user.Id,
                Wallet = user.WalletAddress.ToLowerInvariant(),
                Amount = spendable + charged
            });
            _logger.LogInformation("Carried over {Amount} USDC of escrow balance as credits for {UserId}", spendable, user.Id);
        }
    }
}
