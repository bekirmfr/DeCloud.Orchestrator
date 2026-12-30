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
/// </summary>
public class CreditPurchaseService : BackgroundService
{
    private readonly CreditLedger _credits;
    private readonly IBlockchainService _blockchain;
    private readonly PaymentConfig _config;
    private readonly BillingOptions _options;
    private readonly ILogger<CreditPurchaseService> _logger;

    public CreditPurchaseService(
        CreditLedger credits,
        IBlockchainService blockchain,
        PaymentConfig config,
        IOptions<BillingOptions> options,
        ILogger<CreditPurchaseService> logger)
    {
        _credits = credits;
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

        while (!stoppingToken.IsCancellationRequested)
        {
            var caughtUp = true;
            try
            {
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

    /// <summary>Record the purchases of the next final blocks. False when more blocks are waiting.</summary>
    private async Task<bool> ScanAsync()
    {
        var final = await _blockchain.GetCurrentBlockAsync() - _config.RequiredConfirmations;
        if (final < 0) return true;

        if (await _credits.GetScannedBlockAsync() is not { } scanned)
        {
            // First run. Nobody could buy credits before, so there is nothing older to read.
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
}
