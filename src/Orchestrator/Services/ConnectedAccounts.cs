using System.Security.Cryptography;
using System.Text;
using MongoDB.Driver;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>What the customer reads after coming back. The page has the words.</summary>
public enum ConnectOutcome { Connected, ConnectedWithCredits, InUse, Unconfirmed }

/// <summary>
/// The Google or GitHub accounts of customers, and the welcome credits for connecting one:
/// once per wallet, per account and per address, also after disconnecting.
/// </summary>
public sealed class ConnectedAccounts
{
    private static readonly TimeSpan MinimumAge = TimeSpan.FromDays(30);

    private readonly IMongoCollection<ConnectedAccount>? _accounts;
    private readonly IMongoCollection<WelcomeClaim>? _claims;
    private readonly CreditLedger _credits;
    private readonly IWalletBlocklistService _blocklist;
    private readonly NoticeService _notices;
    private readonly ILogger<ConnectedAccounts> _logger;
    private readonly List<string> _providers;
    private readonly byte[] _fingerprintKey;
    private readonly decimal _amount, _dailyMaximum;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1); // so that two at once can't pass the daily maximum

    public ConnectedAccounts(
        IMongoDatabase? database, CreditLedger credits, IWalletBlocklistService blocklist, NoticeService notices,
        IConfiguration configuration, ILogger<ConnectedAccounts> logger)
    {
        _accounts = database?.GetCollection<ConnectedAccount>("connectedAccounts");
        _claims = database?.GetCollection<WelcomeClaim>("welcomeClaims");
        (_credits, _blocklist, _notices, _logger) = (credits, blocklist, notices, logger);
        _providers = database == null ? [] : SocialSignIn.Providers(configuration);
        _fingerprintKey = Encoding.UTF8.GetBytes(configuration["SocialSignIn:FingerprintKey"] ?? "");
        _amount = configuration.GetValue("EarnedCredits:Connect", 0m);
        _dailyMaximum = configuration.GetValue("EarnedCredits:DailyMaximum", 0m);

        // One account belongs to one wallet at a time.
        _accounts?.Indexes.CreateOne(new CreateIndexModel<ConnectedAccount>(
            Builders<ConnectedAccount>.IndexKeys.Ascending(a => a.AccountKey), new CreateIndexOptions { Unique = true }));
    }

    public bool Offers(string provider) => _providers.Contains(provider);

    public async Task<ConnectedAccountResponse> GetAsync(string wallet)
    {
        var account = _accounts == null ? null : await _accounts.Find(a => a.Wallet == wallet).FirstOrDefaultAsync();
        var credits = _providers.Count > 0 && _amount > 0 && !await _credits.HasEntryAsync(EntryId(wallet)) ? _amount : (decimal?)null;
        return new ConnectedAccountResponse(_providers, account?.Provider, account?.Email, account?.ConnectedAt, credits);
    }

    public async Task<ConnectOutcome> ConnectAsync(string wallet, string provider, string accountId, string email, DateTime? createdAt)
    {
        var account = new ConnectedAccount
        {
            Wallet = wallet, Provider = provider, AccountKey = Fingerprint(provider, accountId), Email = email, AccountCreatedAt = createdAt
        };
        try
        {
            await _accounts!.ReplaceOneAsync(a => a.Wallet == wallet, account, new ReplaceOptions { IsUpsert = true });
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return ConnectOutcome.InUse;
        }
        _logger.LogInformation("Wallet {Wallet} connected a {Provider} account", wallet, provider);
        return await CollectAsync(wallet) == null ? ConnectOutcome.ConnectedWithCredits : ConnectOutcome.Connected;
    }

    public Task DisconnectAsync(string wallet) => _accounts!.DeleteOneAsync(a => a.Wallet == wallet);

    /// <summary>Adds the welcome credits. Returns why not, in words for the customer, or null.</summary>
    public async Task<string?> CollectAsync(string wallet)
    {
        var account = _accounts == null ? null : await _accounts.Find(a => a.Wallet == wallet).FirstOrDefaultAsync();
        if (account == null) return "Connect a Google or GitHub account first.";
        if (_amount <= 0) return "There are no welcome credits at the moment.";
        if (await _credits.HasEntryAsync(EntryId(wallet))) return "You already got these credits.";
        if (await _blocklist.IsWalletBlockedAsync(wallet)) return "This account is suspended.";
        if (account.AccountCreatedAt is { } since && since + MinimumAge > DateTime.UtcNow)
            return $"Your {Name(account.Provider)} account is new. You can get the credits from {since + MinimumAge:d MMMM yyyy} on.";

        await _oneAtATime.WaitAsync();
        try
        {
            if (await _credits.GetEarnedSinceAsync(DateTime.UtcNow.Date) + _amount > _dailyMaximum)
            {
                await _notices.AddForAdminsAsync($"earned-credits-maximum:{DateTime.UtcNow:yyyy-MM-dd}", VmMessageLevel.Warning,
                    "Today's maximum of earned credits is reached. New customers get theirs tomorrow.", "/admin/earnings");
                return "Today's welcome credits are used up. Please try again tomorrow.";
            }
            if (!await ClaimAsync(account.AccountKey, wallet) || !await ClaimAsync(Fingerprint("email", SameAddress(account.Email)), wallet))
                return $"This {Name(account.Provider)} account was already used to get credits.";
            await _credits.AddEarnedAsync(wallet, EntryId(wallet), _amount, $"{Name(account.Provider)} account connected");
        }
        finally
        {
            _oneAtATime.Release();
        }

        await _notices.AddAsync(wallet, "earned:connect", VmMessageLevel.Info,
            $"{_amount:0.##} credits added. Thanks for connecting {Name(account.Provider)}.", "/wallet");
        return null;
    }

    private static string EntryId(string wallet) => $"earned:connect:{wallet}";
    public static string Name(string provider) => provider == SocialSignIn.Google ? "Google" : "GitHub";

    /// <summary>Whether it belongs to this wallet, now or since before.</summary>
    private async Task<bool> ClaimAsync(string key, string wallet)
    {
        try
        {
            await _claims!.InsertOneAsync(new WelcomeClaim { Key = key, Wallet = wallet });
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return await _claims!.Find(c => c.Key == key && c.Wallet == wallet).AnyAsync();
        }
    }

    /// <summary>With a key, because the fingerprint of a guessed address must not be computable.</summary>
    private string Fingerprint(string kind, string value) =>
        Convert.ToHexString(HMACSHA256.HashData(_fingerprintKey, Encoding.UTF8.GetBytes($"{kind}|{value}")));

    /// <summary>name+1@ reaches the same mailbox as name@, and Gmail ignores dots.</summary>
    internal static string SameAddress(string email)
    {
        var at = email.LastIndexOf('@');
        var (name, domain) = (email[..at].ToLowerInvariant().Split('+')[0], email[(at + 1)..].ToLowerInvariant());
        return domain is "gmail.com" or "googlemail.com" ? $"{name.Replace(".", "")}@gmail.com" : $"{name}@{domain}";
    }
}
