using Orchestrator.Models;
using Orchestrator.Models.Payment;

namespace Orchestrator.Services.Balance;

/// <summary>
/// What a user can spend. Credits are bought with USDC sent to the company
/// wallet and used up by charges; nothing is stored, it is worked out from the
/// ledgers each time.
/// </summary>
public interface IBalanceService
{
    /// <summary>
    /// The user's credit, and purchases that are not final yet.
    /// Available = credits added - everything charged, never below zero.
    /// </summary>
    Task<BalanceInfo> GetBalanceInfoAsync(string userId);

    /// <summary>The credit only. Throws when it cannot be read.</summary>
    Task<Credit> GetCreditAsync(string userId);
}
