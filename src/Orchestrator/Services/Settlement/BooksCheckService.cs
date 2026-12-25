using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services.Settlement;

/// <summary>
/// Checks the books: every charge must be split completely between its payee
/// and the platform fee, and nobody may have been charged more than the credits
/// they were given. It only reports. Correcting a difference means crediting or
/// charging somebody, which a person must decide.
/// </summary>
public class BooksCheckService
{
    private readonly CreditLedger _credits;
    private readonly ILogger<BooksCheckService> _logger;

    public BooksCheckService(CreditLedger credits, ILogger<BooksCheckService> logger)
    {
        _credits = credits;
        _logger = logger;
    }

    /// <summary>The last completed check, or null when none has completed since startup.</summary>
    public BooksCheck? Last { get; private set; }

    /// <summary>Run the check. A failure here must not stop settlement.</summary>
    public async Task RunAsync()
    {
        try
        {
            var check = await _credits.CheckAsync();
            var previous = Last;
            Last = check;

            // Only a change is worth reporting.
            if (previous != null
                && previous.SplitDifference == check.SplitDifference
                && previous.Overdrawn.SequenceEqual(check.Overdrawn))
                return;

            if (check.Balanced)
            {
                _logger.LogInformation(
                    "Books are in order: {Outstanding} USDC of credits outstanding, {Owed} USDC owed to payees",
                    check.CreditsOutstanding, check.OwedToPayees);
                return;
            }

            if (check.SplitDifference != 0m)
                _logger.LogError(
                    "Books do not add up: {Charged} USDC charged, but {PayeeShare} to payees plus {Fee} fee leaves {Difference}",
                    check.Charged, check.PayeeShare, check.PlatformFee, check.SplitDifference);
            foreach (var (userId, shortfall) in check.Overdrawn)
                _logger.LogError("User {UserId} was charged {Shortfall} USDC more than their credits", userId, shortfall);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check the books; trying again at the next run");
        }
    }
}
