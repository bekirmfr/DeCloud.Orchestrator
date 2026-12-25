using Orchestrator.Models;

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

    /// <summary>True when the available credit covers the amount. False when it cannot be read.</summary>
    Task<bool> HasSufficientBalanceAsync(string userId, decimal requiredAmount);

    /// <summary>The available credit only. Throws when it cannot be read.</summary>
    Task<decimal> GetAvailableBalanceAsync(string userId);
}
