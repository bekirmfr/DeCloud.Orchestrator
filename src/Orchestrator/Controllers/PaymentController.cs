using DeCloud.Shared.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Orchestrator.Services;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services.Balance;
using Orchestrator.Services.Payment;
using Orchestrator.Services.Settlement;
using System.Security.Claims;

namespace Orchestrator.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class PaymentController : ControllerBase
{
    private readonly DataStore _dataStore;
    private readonly UsageLedger _ledger;
    private readonly CreditLedger _credits;
    private readonly StatisticsService _statistics;
    private readonly LedgerCheckService _ledgerCheck;
    private readonly BooksCheckService _booksCheck;
    private readonly IBalanceService _balanceService;
    private readonly PaymentConfig _paymentConfig;
    private readonly BillingOptions _billingOptions;
    private readonly SnapshotCopies _snapshots;
    private readonly ILogger<PaymentController> _logger;

    public PaymentController(
        DataStore dataStore,
        UsageLedger ledger,
        CreditLedger credits,
        StatisticsService statistics,
        LedgerCheckService ledgerCheck,
        BooksCheckService booksCheck,
        IBalanceService balanceService,
        PaymentConfig paymentConfig,
        IOptions<BillingOptions> billingOptions,
        SnapshotCopies snapshots,
        ILogger<PaymentController> logger)
    {
        _dataStore = dataStore;
        _ledger = ledger;
        _credits = credits;
        _statistics = statistics;
        _ledgerCheck = ledgerCheck;
        _booksCheck = booksCheck;
        _balanceService = balanceService;
        _paymentConfig = paymentConfig;
        _billingOptions = billingOptions.Value;
        _snapshots = snapshots;
        _logger = logger;
    }

    private string GetUserId() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    // ═══════════════════════════════════════════════════════════════════
    // USER ENDPOINTS
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Deployment constants for the payment system: contract addresses, chain,
    /// explorer, minimum deposit, confirmation depth.
    ///
    /// Anonymous by design. Nothing here depends on the caller — this method
    /// never touches User — and every field is already public on-chain (the
    /// company wallet is the destination of every purchase). The
    /// class-level [Authorize] would only make the client's config load fail
    /// for an authentication reason it has no way to act on.
    /// </summary>
    [HttpGet("deposit-info")]
    [AllowAnonymous]
    public ActionResult<ApiResponse<DepositInfoResponse>> GetDepositInfo()
    {
        var response = new DepositInfoResponse
        {
            PayoutContractAddress = _paymentConfig.PayoutContractAddress,
            CompanyWalletAddress = _paymentConfig.CompanyWalletAddress,
            UsdcTokenAddress = _paymentConfig.UsdcTokenAddress,
            ChainId = _paymentConfig.ChainId,
            ChainName = GetChainName(_paymentConfig.ChainId),
            ExplorerUrl = GetExplorerUrl(_paymentConfig.ChainId),
            MinDeposit = 1.0m,
            RequiredConfirmations = _paymentConfig.RequiredConfirmations
        };

        return Ok(ApiResponse<DepositInfoResponse>.Ok(response));
    }

    /// <summary>
    /// Get user balance information
    /// Reads directly from blockchain - NO sync needed!
    /// </summary>
    [HttpGet("balance")]
    public async Task<ActionResult<ApiResponse<BalanceResponse>>> GetBalance()
    {
        try
        {
            var userId = GetUserId();

            // ✅ Read balance from blockchain + pending deposits
            var balanceInfo = await _balanceService.GetBalanceInfoAsync(userId);

            // Get recent usage for display
            var recentUsage = (await _ledger.GetHistoryAsync(userId, vmId: null, skip: 0, take: 10))
                .Select(UsageSummary.From)
                .ToList();

            // Current hourly burn — only VMs actually accruing cost. A VM paused
            // for insufficient balance or a stale heartbeat isn't being billed,
            // so counting it would overstate burn and understate runway.
            var userVms = await _dataStore.GetVmsByUserAsync(userId);
            var hourlyBurnRate = userVms
                .Where(v => v.Status == VmStatus.Running && v.BillingInfo?.IsPaused != true)
                .Sum(v => v.BillingInfo?.HourlyRateCrypto ?? 0m)
                + (await _snapshots.PerHourAsync(userId)).All;

            var response = new BalanceResponse
            {
                Balance = balanceInfo.AvailableBalance,
                OwnNodesOnly = balanceInfo.OwnNodesOnly,
                HourlyBurnRate = hourlyBurnRate,
                MinimumHours = _billingOptions.LowCreditWarning.TotalHours,
                ConfirmedBalance = balanceInfo.ConfirmedBalance,
                PendingDeposits = balanceInfo.PendingDeposits,
                UnpaidUsage = balanceInfo.UnpaidUsage,
                TotalBalance = balanceInfo.TotalBalance,
                TokenSymbol = balanceInfo.TokenSymbol,
                PendingDepositsList = balanceInfo.PendingDepositsList.Select(p => new PendingDepositSummary
                {
                    TxHash = p.TxHash,
                    Amount = p.Amount,
                    Confirmations = p.Confirmations,
                    RequiredConfirmations = p.RequiredConfirmations,
                    CreatedAt = p.CreatedAt
                }).ToList(),
                RecentUsage = recentUsage
            };

            return Ok(ApiResponse<BalanceResponse>.Ok(response));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get balance for user {UserId}", GetUserId());
            return StatusCode(500, ApiResponse<BalanceResponse>.Fail("BALANCE_FETCH_ERROR", "Failed to fetch balance"));
        }
    }

    /// <summary>
    /// Get usage history
    /// </summary>
    [HttpGet("usage")]
    public async Task<ActionResult<ApiResponse<List<UsageSummary>>>> GetUsageHistory(
        [FromQuery] string? vmId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        var userId = GetUserId();

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var usage = (await _ledger.GetHistoryAsync(userId, vmId, (page - 1) * pageSize, pageSize))
            .Select(UsageSummary.From)
            .ToList();

        return Ok(ApiResponse<List<UsageSummary>>.Ok(usage));
    }

    /// <summary>
    /// What each of the caller's VMs cost per day, week or month, and for what.
    /// </summary>
    /// <param name="period">Day, Week or Month.</param>
    /// <param name="from">Start of the range. Default: the last 30 days, 12 weeks or 12 months.</param>
    /// <param name="timeZone">IANA name, such as Europe/Istanbul: where a day begins. Default UTC.</param>
    [HttpGet("spending")]
    public async Task<ActionResult<ApiResponse<List<SpendingRow>>>> GetSpending(
        [FromQuery] StatsPeriod period = StatsPeriod.Day,
        [FromQuery] DateTime? from = null,
        [FromQuery] string timeZone = "UTC")
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone))
            return BadRequest(ApiResponse<List<SpendingRow>>.Fail("INVALID_TIME_ZONE", "Unknown time zone"));

        return Ok(ApiResponse<List<SpendingRow>>.Ok(
            await _statistics.GetSpendingAsync(GetUserId(), period, StartOfRange(period, from, zone), zone)));
    }

    /// <summary>
    /// What the caller's wallet earned per day, week or month from each of its
    /// nodes and templates, after the platform fee. Parameters as for spending.
    /// </summary>
    [HttpGet("earnings")]
    public async Task<ActionResult<ApiResponse<List<EarningsRow>>>> GetEarnings(
        [FromQuery] StatsPeriod period = StatsPeriod.Day,
        [FromQuery] DateTime? from = null,
        [FromQuery] string timeZone = "UTC")
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone))
            return BadRequest(ApiResponse<List<EarningsRow>>.Fail("INVALID_TIME_ZONE", "Unknown time zone"));

        var wallet = User.FindFirst("wallet")?.Value;
        if (string.IsNullOrEmpty(wallet))
            return Unauthorized(ApiResponse<List<EarningsRow>>.Fail("UNAUTHORIZED", "No wallet claim on token."));

        return Ok(ApiResponse<List<EarningsRow>>.Ok(
            await _statistics.GetEarningsAsync(wallet, period, StartOfRange(period, from, zone), zone)));
    }

    /// <summary>
    /// What the platform kept of all charges per day, week or month, by the node
    /// or template it came from. Parameters as for spending.
    /// </summary>
    [HttpGet("platform-earnings")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<ApiResponse<List<EarningsRow>>>> GetPlatformEarnings(
        [FromQuery] StatsPeriod period = StatsPeriod.Day,
        [FromQuery] DateTime? from = null,
        [FromQuery] string timeZone = "UTC")
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var zone))
            return BadRequest(ApiResponse<List<EarningsRow>>.Fail("INVALID_TIME_ZONE", "Unknown time zone"));

        return Ok(ApiResponse<List<EarningsRow>>.Ok(
            await _statistics.GetPlatformEarningsAsync(period, StartOfRange(period, from, zone), zone)));
    }

    /// <summary>Every time credits were added to the caller, newest first: purchases, rewards, and the balance carried over from the old contract.</summary>
    [HttpGet("purchases")]
    public async Task<ActionResult<ApiResponse<List<CreditRow>>>> GetPurchases() =>
        Ok(ApiResponse<List<CreditRow>>.Ok(
            (await _credits.GetEntriesAsync(GetUserId())).Select(CreditRow.From).ToList()));

    /// <summary>
    /// The on-chain transactions that added earnings for the caller's wallet, as a
    /// node operator or template author, newest first, and what each was for.
    /// </summary>
    [HttpGet("earnings/transactions")]
    public async Task<ActionResult<ApiResponse<List<TransactionRow>>>> GetEarningsTransactions(
        [FromQuery] DateTime? from = null)
    {
        var wallet = User.FindFirst("wallet")?.Value;
        if (string.IsNullOrEmpty(wallet))
            return Unauthorized(ApiResponse<List<TransactionRow>>.Fail("UNAUTHORIZED", "No wallet claim on token."));

        return Ok(ApiResponse<List<TransactionRow>>.Ok(
            await _statistics.GetEarningsTransactionsAsync(wallet, from?.ToUniversalTime() ?? DateTime.UtcNow.AddMonths(-12))));
    }

    /// <summary>
    /// The last comparison of our books with the payout contract, and of the company
    /// wallet with everything it owes. It is made before every settlement run; null
    /// when none has completed yet.
    /// </summary>
    [HttpGet("ledger-check")]
    [Authorize(Roles = "Admin")]
    public ActionResult<ApiResponse<LedgerCheck?>> GetLedgerCheck() =>
        Ok(ApiResponse<LedgerCheck?>.Ok(_ledgerCheck.Last));

    /// <summary>
    /// The last check of the books: credits added, charges, what is owed to
    /// payees, and anything that does not add up. It is made before every
    /// settlement run; null when none has completed yet.
    /// </summary>
    [HttpGet("books-check")]
    [Authorize(Roles = "Admin")]
    public ActionResult<ApiResponse<BooksCheck?>> GetBooksCheck() =>
        Ok(ApiResponse<BooksCheck?>.Ok(_booksCheck.Last));

    // ═══════════════════════════════════════════════════════════════════
    // HELPER METHODS
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Midnight that starts the first whole period of the range, so the oldest
    /// bar of a chart is never a partial one.
    /// </summary>
    private static DateTime StartOfRange(StatsPeriod period, DateTime? from, TimeZoneInfo zone)
    {
        var now = DateTime.UtcNow;
        var start = from?.ToUniversalTime() ?? period switch
        {
            StatsPeriod.Day => now.AddDays(-29),
            StatsPeriod.Week => now.AddDays(-7 * 11),
            _ => now.AddMonths(-11)
        };

        var day = TimeZoneInfo.ConvertTimeFromUtc(start, zone).Date;
        day = period switch
        {
            StatsPeriod.Day => day,
            StatsPeriod.Week => day.AddDays(-(((int)day.DayOfWeek + 6) % 7)), // back to Monday
            _ => day.AddDays(1 - day.Day)
        };
        // In a few zones clocks jump forward at midnight, so 00:00 does not exist that day.
        return TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(day) ? day.AddHours(1) : day, zone);
    }

    private static string GetChainName(string chainId) => chainId switch
    {
        "80002" => "Polygon Amoy Testnet",
        "137" => "Polygon Mainnet",
        _ => $"Chain {chainId}"
    };

    private static string GetExplorerUrl(string chainId) => chainId switch
    {
        "80002" => "https://amoy.polygonscan.com",
        "137" => "https://polygonscan.com",
        _ => "https://polygonscan.com"
    };
}

// ═══════════════════════════════════════════════════════════════════════════
// DTOs
// ═══════════════════════════════════════════════════════════════════════════

public record DepositInfoResponse
{
    /// <summary>Where payees withdraw their earnings. Empty while there is none.</summary>
    public string PayoutContractAddress { get; init; } = string.Empty;
    /// <summary>Where USDC is sent to buy credits. Empty when credits cannot be bought.</summary>
    public string CompanyWalletAddress { get; init; } = string.Empty;
    public string UsdcTokenAddress { get; init; } = string.Empty;
    public string ChainId { get; init; } = string.Empty;
    public string ChainName { get; init; } = string.Empty;
    public string ExplorerUrl { get; init; } = string.Empty;
    public decimal MinDeposit { get; init; }
    public int RequiredConfirmations { get; init; }
}

public record BalanceResponse
{
    /// <summary>
    /// Available balance for VM usage (confirmed - unpaid usage)
    /// </summary>
    public decimal Balance { get; init; }

    /// <summary>The part of <see cref="Balance"/> that was earned: it only pays for VMs on DeCloud's own nodes.</summary>
    public decimal OwnNodesOnly { get; init; }

    /// <summary>
    /// Current hourly burn: the sum of HourlyRateCrypto across this user's
    /// Running, non-paused VMs, and what their snapshots cost. Runway = Balance / HourlyBurnRate.
    ///
    /// Computed server-side because VmSummaryDto carries no billing info — a
    /// client could only re-derive it from specs, which would produce a
    /// DIFFERENT number than billing actually charges (platform-default rates
    /// instead of the host node's, and no knowledge of paused billing).
    /// </summary>
    public decimal HourlyBurnRate { get; init; }

    /// <summary>
    /// How many hours the credit must last, at the price of everything the user runs,
    /// before another VM is created (<see cref="Services.CreditLimit"/>).
    /// </summary>
    public double MinimumHours { get; init; }

    /// <summary>
    /// Confirmed balance from blockchain
    /// </summary>
    public decimal ConfirmedBalance { get; init; }

    /// <summary>
    /// Deposits awaiting confirmation
    /// </summary>
    public decimal PendingDeposits { get; init; }

    /// <summary>
    /// Usage not yet settled on-chain
    /// </summary>
    public decimal UnpaidUsage { get; init; }

    /// <summary>
    /// Total balance including pending
    /// </summary>
    public decimal TotalBalance { get; init; }

    public string TokenSymbol { get; init; } = "USDC";

    /// <summary>
    /// List of pending deposits
    /// </summary>
    public List<PendingDepositSummary> PendingDepositsList { get; init; } = new();

    public List<UsageSummary> RecentUsage { get; init; } = new();
}

public record PendingDepositSummary
{
    public string TxHash { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public int Confirmations { get; init; }
    public int RequiredConfirmations { get; init; }
    public DateTime CreatedAt { get; init; }
}

public record UsageSummary
{
    public string VmId { get; init; } = string.Empty;
    /// <summary>What the charge is for: "Compute", "TemplateFee", ...</summary>
    public string Kind { get; init; } = string.Empty;
    public decimal Cost { get; init; }
    /// <summary>What <see cref="Cost"/> is made of. Absent when it was not recorded.</summary>
    public CostSplit? Split { get; init; }
    public TimeSpan Duration { get; init; }
    public DateTime CreatedAt { get; init; }
    /// <summary>True once the charge is paid on-chain, by <see cref="SettlementTxHash"/>.</summary>
    public bool Settled { get; init; }
    public string? SettlementTxHash { get; init; }

    public static UsageSummary From(UsageRecord u) => new()
    {
        VmId = u.VmId,
        Kind = u.Kind.ToString(),
        Cost = u.TotalCost,
        Split = u.CpuCost is null ? null : new CostSplit
        {
            Cpu = u.CpuCost.Value,
            Memory = u.MemoryCost ?? 0m,
            Storage = u.StorageCost ?? 0m,
            Bandwidth = u.BandwidthCost ?? 0m,
            Gpu = u.GpuCost ?? 0m,
            Replication = u.ReplicationCost ?? 0m
        },
        Duration = u.Duration,
        CreatedAt = u.CreatedAt,
        Settled = u.SettledOnChain,
        SettlementTxHash = u.SettledOnChain ? u.SettlementTxHash : null
    };
}