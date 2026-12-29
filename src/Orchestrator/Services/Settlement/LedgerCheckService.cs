using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services.Settlement;

/// <summary>
/// Compares our books with the payout contract: everything we ever added must be
/// everything that was ever added there. If it is not, somebody else used the
/// server key, or our database is not the one that made the payments. It also
/// compares the company wallet with everything it owes. It only reports:
/// correcting a difference is for a person.
/// </summary>
public class LedgerCheckService
{
    private readonly UsageLedger _ledger;
    private readonly IBlockchainService _blockchain;
    private readonly NoticeService _notices;
    private readonly ILogger<LedgerCheckService> _logger;

    public LedgerCheckService(
        UsageLedger ledger, IBlockchainService blockchain, NoticeService notices, ILogger<LedgerCheckService> logger)
    {
        _ledger = ledger;
        _blockchain = blockchain;
        _notices = notices;
        _logger = logger;
    }

    /// <summary>The last completed check, or null when none has completed since startup.</summary>
    public LedgerCheck? Last { get; private set; }

    /// <summary>
    /// Run the check. Skipped while a settlement is not final, because the two
    /// sides may then rightly differ. A failure here must not stop settlement.
    /// </summary>
    public async Task RunAsync(PayoutContractState state, Dictionary<string, PayeeBooks> books)
    {
        try
        {
            if ((await _ledger.GetOpenSettlementsAsync()).Any(s => s.Contract != null)) return;

            var check = new LedgerCheck(
                CheckedAt: DateTime.UtcNow,
                InLedger: books.Values.Sum(b => b.EverAdded),
                InContract: state.TotalAdded,
                Mismatches: [],
                Owed: books.Values.Sum(b => b.Earned) - state.TotalWithdrawn + await _ledger.GetUnsettledShareAsync(),
                CompanyBalance: state.CompanyBalance,
                CompanyApproval: state.CompanyApproval);

            // Only a new difference is worth looking into and reporting.
            var previous = Last;
            if (check.Difference == (previous?.Difference ?? 0m))
                check = check with { Mismatches = previous?.Mismatches ?? [] };
            else if (check.Difference != 0m)
                check = check with { Mismatches = await FindMismatchesAsync(state, books) };

            Last = check;
            await ReportAsync(check, previous);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not compare the ledger with the payout contract; trying again at the next run");
        }
    }

    /// <summary>Which of the payees we know have other earnings in the contract. Wallets we don't know can't be listed.</summary>
    private async Task<List<PayeeMismatch>> FindMismatchesAsync(
        PayoutContractState state, Dictionary<string, PayeeBooks> books)
    {
        var mismatches = new List<PayeeMismatch>();
        foreach (var payee in books.Values)
        {
            var inContract = await _blockchain.GetEarnedAsync(payee.PayeeWallet, state.Block);
            if (inContract != payee.Earned)
                mismatches.Add(new PayeeMismatch(payee.PayeeWallet, payee.Earned, inContract));
        }
        return mismatches;
    }

    private async Task ReportAsync(LedgerCheck check, LedgerCheck? previous)
    {
        if (check.Difference != (previous?.Difference ?? 0m))
        {
            if (check.Difference == 0m)
                _logger.LogInformation("Ledger and payout contract agree again: {Total} USDC added", check.InLedger);
            else
            {
                _logger.LogError(
                    "Ledger and payout contract disagree: we added {InLedger} USDC, the contract says {InContract}, difference {Difference}. "
                    + "If the server key may be stolen, the company wallet must call emergencyStop within 24 hours",
                    check.InLedger, check.InContract, check.Difference);
                // Once a day at most, so an open difference is told again only by a restart on a later day.
                await _notices.AddForAdminsAsync(
                    $"books:{check.CheckedAt:yyyy-MM-dd}:{check.Difference}", VmMessageLevel.Error,
                    $"Our books and the payout contract differ by {Math.Abs(check.Difference)} USDC. If somebody else may have the server's key, " +
                    "call emergencyStop from the company wallet within 24 hours.", "/admin/earnings");
            }
            foreach (var m in check.Mismatches)
                _logger.LogError("Payee {Payee} earned {InLedger} USDC according to our books, {InContract} according to the contract",
                    m.PayeeWallet, m.InLedger, m.InContract);
        }

        var wasShort = previous?.Shortfall > 0m;
        if (check.Shortfall > 0m && !wasShort)
        {
            _logger.LogWarning(
                "The company wallet can not pay everybody: {Owed} USDC owed, {Balance} in the wallet, {Approval} approved for the payout contract",
                check.Owed, check.CompanyBalance, check.CompanyApproval);
            await _notices.AddForAdminsAsync($"shortfall:{check.CheckedAt:yyyy-MM-dd}", VmMessageLevel.Warning,
                $"The company wallet can't pay everybody: {check.Shortfall:0.######} USDC are missing in it or in its approval.",
                "/admin/earnings");
        }
        else if (check.Shortfall == 0m && wasShort)
            _logger.LogInformation("The company wallet can pay everybody again: {Owed} USDC owed", check.Owed);
    }
}
