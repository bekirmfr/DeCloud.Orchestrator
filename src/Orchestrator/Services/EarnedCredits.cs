using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>How much customers get for what, and the maximum that all of them together get in a day.</summary>
public sealed class EarnedCredits(CreditLedger ledger, NoticeService notices, IConfiguration configuration)
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1); // so that two at once can't pass the daily maximum

    /// <summary>0 if this server gives nothing for it.</summary>
    public decimal For(string what) => configuration.GetValue($"EarnedCredits:{what}", 0m);

    /// <summary>
    /// Adds credits that nobody approved by hand. False if today's maximum is reached: try again
    /// tomorrow. What was given before is not given again.
    /// </summary>
    public async Task<bool> GiveAsync(params (string Wallet, string RewardId, decimal Amount, string Text)[] rewards)
    {
        await _oneAtATime.WaitAsync();
        try
        {
            if (await ledger.GetEarnedSinceAsync(DateTime.UtcNow.Date) + rewards.Sum(r => r.Amount) > For("DailyMaximum"))
            {
                await notices.AddForAdminsAsync($"earned-credits-maximum:{DateTime.UtcNow:yyyy-MM-dd}", VmMessageLevel.Warning,
                    "Today's maximum of earned credits is reached. New customers get theirs tomorrow.", "/admin/earnings");
                return false;
            }
            foreach (var r in rewards) await ledger.AddEarnedAsync(r.Wallet, r.RewardId, r.Amount, r.Text);
            return true;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }
}
