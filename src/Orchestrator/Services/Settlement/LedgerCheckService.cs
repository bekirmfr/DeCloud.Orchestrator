using Nethereum.Web3;
using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services.Settlement;

/// <summary>
/// Compares the ledger with the escrow contract: everything we call settled must
/// add up to everything the contract ever settled. It only reports. Correcting a
/// difference means charging or crediting somebody, which a person must decide.
/// </summary>
public class LedgerCheckService
{
    // USDC has 6 decimals. Before the settlements collection existed amounts were
    // rounded slightly differently, so one unit is not a mismatch.
    private const decimal SmallestUnit = 0.000001m;

    private readonly UsageLedger _ledger;
    private readonly IBlockchainService _blockchain;
    private readonly ILogger<LedgerCheckService> _logger;

    public LedgerCheckService(UsageLedger ledger, IBlockchainService blockchain, ILogger<LedgerCheckService> logger)
    {
        _ledger = ledger;
        _blockchain = blockchain;
        _logger = logger;
    }

    /// <summary>The last completed check, or null when none has completed since startup.</summary>
    public LedgerCheck? Last { get; private set; }

    /// <summary>
    /// Run the check. Skipped while a settlement is not final, because the two
    /// sides may then rightly differ. A failure here must not stop settlement.
    /// </summary>
    public async Task RunAsync()
    {
        try
        {
            if ((await _ledger.GetOpenSettlementsAsync()).Count > 0) return;

            var inLedger = (await _ledger.GetSettledLinesAsync(onlyWithoutSettlement: false)).Sum(l => l.Amount);
            var check = new LedgerCheck(DateTime.UtcNow, inLedger, await _blockchain.GetTotalSettledAsync(), []);

            // Only a new difference is worth looking into and reporting.
            var previous = Last;
            if (check.Difference == (previous?.Difference ?? 0m))
            {
                Last = check with { Mismatches = previous?.Mismatches ?? [] };
                return;
            }

            if (check.Difference != 0m)
                check = check with { Mismatches = await FindMismatchesAsync() };
            Last = check;
            Report(check);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not compare the ledger with the escrow contract; trying again at the next run");
        }
    }

    /// <summary>
    /// Look up what each transaction really paid. Needed only for those without a
    /// stored settlement: charges of the others were marked from the receipt.
    /// </summary>
    private async Task<List<SettlementMismatch>> FindMismatchesAsync()
    {
        var mismatches = new List<SettlementMismatch>();

        foreach (var tx in (await _ledger.GetSettledLinesAsync(onlyWithoutSettlement: true)).GroupBy(l => l.TxHash))
        {
            var receipt = tx.Key == "" ? null : await _blockchain.GetSettlementReceiptAsync(tx.Key);
            foreach (var line in tx)
            {
                var paid = receipt?.Payments.Where(p => p.VmId == line.VmId)
                    .Sum(p => Web3.Convert.FromWei(p.Amount, 6)) ?? 0m;
                if (Math.Abs(line.Amount - paid) > SmallestUnit)
                    mismatches.Add(new SettlementMismatch(line.TxHash, line.VmId, line.Amount, paid));
            }
        }
        return mismatches;
    }

    private void Report(LedgerCheck check)
    {
        if (check.Difference == 0m)
        {
            _logger.LogInformation("Ledger and escrow contract agree again: {Total} USDC settled", check.InLedger);
            return;
        }

        _logger.LogError(
            "Ledger and escrow contract disagree: {InLedger} USDC marked settled, {InContract} USDC settled by the contract, difference {Difference}",
            check.InLedger, check.InContract, check.Difference);
        foreach (var m in check.Mismatches)
            _logger.LogError("Transaction {TxHash}, VM {VmId}: {InLedger} USDC marked settled, {InContract} USDC paid",
                m.TxHash, m.VmId, m.InLedger, m.InContract);
    }
}
