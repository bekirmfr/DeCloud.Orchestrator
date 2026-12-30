using System.Security.Cryptography;
using System.Text.RegularExpressions;
using MongoDB.Driver;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Credits for telling others about DeCloud: a post or content, which an administrator approves,
/// and friends, who count by themselves once they connected an account and ran a VM. All of it is
/// open only to customers who got the welcome credits, because those come once per person.
/// </summary>
public sealed partial class Rewards : BackgroundService
{
    private readonly IMongoCollection<RewardClaim>? _claims;
    private readonly IMongoCollection<InviteCode>? _codes;
    private readonly IMongoCollection<Invitation>? _invitations;
    private readonly CreditLedger _credits;
    private readonly EarnedCredits _earned;
    private readonly ConnectedAccounts _accounts;
    private readonly IWalletBlocklistService _blocklist;
    private readonly NoticeService _notices;
    private readonly ILogger<Rewards> _logger;
    private readonly int _maximumFriends;
    private readonly TimeSpan _interval;

    public Rewards(
        IMongoDatabase? database, CreditLedger credits, EarnedCredits earned, ConnectedAccounts accounts,
        IWalletBlocklistService blocklist, NoticeService notices, IConfiguration configuration, ILogger<Rewards> logger)
    {
        _claims = database?.GetCollection<RewardClaim>("rewardClaims");
        _codes = database?.GetCollection<InviteCode>("inviteCodes");
        _invitations = database?.GetCollection<Invitation>("invitations");
        (_credits, _earned, _accounts, _blocklist, _notices, _logger) = (credits, earned, accounts, blocklist, notices, logger);
        _maximumFriends = configuration.GetValue("EarnedCredits:MaximumFriends", 10);
        _interval = TimeSpan.FromSeconds(configuration.GetValue("EarnedCredits:CheckSeconds", 300));

        _codes?.Indexes.CreateOne(new CreateIndexModel<InviteCode>(
            Builders<InviteCode>.IndexKeys.Ascending(c => c.Code), new CreateIndexOptions { Unique = true }));
        _invitations?.Indexes.CreateOne(new CreateIndexModel<Invitation>(
            Builders<Invitation>.IndexKeys.Ascending(i => i.InvitedBy).Ascending(i => i.RewardedAt)));
    }

    public async Task<EarnResponse> GetAsync(string wallet)
    {
        if (_claims == null) return new EarnResponse(0, null, [], null);
        var earned = (await _credits.GetEntriesAsync(wallet)).Where(e => e.Kind == CreditEntryKind.Earned).Sum(e => e.Amount);
        var sent = await _claims.Find(c => c.Wallet == wallet).ToListAsync();
        var claims = Enum.GetValues<ClaimKind>().Where(k => _earned.For($"{k}") > 0).Select(kind =>
        {
            var claim = sent.Find(c => c.Kind == kind);
            return new ClaimView(kind, _earned.For($"{kind}"), claim?.Url, claim?.Status, claim?.Reason);
        }).ToList();
        var code = await _accounts.IsWelcomedAsync(wallet) ? await CodeAsync(wallet) : null;
        var invite = _earned.For("Invite") is > 0 and var each
            ? new InviteView(each, await FriendsAsync(wallet), _maximumFriends)
            : null;
        return new EarnResponse(earned, code, claims, invite);
    }

    // ── Posts and content ───────────────────────────────────────────────────

    /// <summary>Returns why not, in words for the customer, or null.</summary>
    public async Task<string?> SendAsync(string wallet, ClaimKind kind, string? url)
    {
        if (_claims == null || _earned.For($"{kind}") <= 0) return "There are no credits for this at the moment.";
        if (!await _accounts.IsWelcomedAsync(wallet)) return "Connect a Google or GitHub account first.";
        if (Address(kind, url) is not { } address)
            return kind == ClaimKind.Share
                ? "This is not the address of a post on X. It looks like https://x.com/name/status/123."
                : "This is not a web address. It begins with https://.";

        var claim = new RewardClaim { Id = $"{kind.ToString().ToLowerInvariant()}:{wallet}", Wallet = wallet, Kind = kind, Url = address };
        if (await _claims.Find(c => c.Url == address && c.Id != claim.Id).AnyAsync()) return "This was already sent in.";
        try
        {
            // Finds nothing if one waits or was approved, and then can't insert it a second time.
            await _claims.ReplaceOneAsync(
                c => c.Id == claim.Id && c.Status == ClaimStatus.Refused, claim, new ReplaceOptions { IsUpsert = true });
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return "You already sent one in.";
        }
        await _notices.AddForAdminsAsync($"claim:{claim.Id}:{claim.SentAt.Ticks}", VmMessageLevel.Info,
            kind == ClaimKind.Share ? "A customer sent in a post for credits." : "A customer sent in content for credits.", "/admin/rewards");
        return null;
    }

    public async Task<List<ClaimToReview>> GetWaitingAsync()
    {
        if (_claims == null) return [];
        var waiting = await _claims.Find(c => c.Status == ClaimStatus.Waiting).SortBy(c => c.SentAt).Limit(200).ToListAsync();
        var list = new List<ClaimToReview>();
        foreach (var c in waiting)
            list.Add(new ClaimToReview(c.Id, c.Wallet, c.Kind, c.Url, c.SentAt, _earned.For($"{c.Kind}"), await CodeAsync(c.Wallet)));
        return list;
    }

    /// <summary>
    /// Gives the credits if there is no reason against it. The daily maximum doesn't hold for it,
    /// a person decided. Returns false if it no longer waits.
    /// </summary>
    public async Task<bool> DecideAsync(string id, string admin, string? reasonAgainst)
    {
        var claim = _claims == null ? null : await _claims.Find(c => c.Id == id && c.Status == ClaimStatus.Waiting).FirstOrDefaultAsync();
        if (claim == null) return false;
        var amount = _earned.For($"{claim.Kind}");
        if (reasonAgainst == null && amount <= 0) return false;

        // Before the credits, so that only one of two decisions at the same time counts.
        var decided = await _claims!.UpdateOneAsync(
            c => c.Id == id && c.Status == ClaimStatus.Waiting && c.SentAt == claim.SentAt,
            Builders<RewardClaim>.Update
                .Set(c => c.Status, reasonAgainst == null ? ClaimStatus.Approved : ClaimStatus.Refused)
                .Set(c => c.Reason, reasonAgainst).Set(c => c.DecidedBy, admin).Set(c => c.DecidedAt, DateTime.UtcNow));
        if (decided.ModifiedCount == 0) return false;

        var what = claim.Kind == ClaimKind.Share ? "post" : "content";
        if (reasonAgainst == null)
        {
            try
            {
                await _credits.AddEarnedAsync(claim.Wallet, $"earned:{claim.Id}", amount,
                    claim.Kind == ClaimKind.Share ? "Post about DeCloud" : "Content about DeCloud");
            }
            catch
            {
                // Back to the list, or the customer would never get them.
                await _claims.UpdateOneAsync(c => c.Id == id, Builders<RewardClaim>.Update.Set(c => c.Status, ClaimStatus.Waiting));
                throw;
            }
        }
        await _notices.AddAsync(claim.Wallet, $"claim-decided:{id}:{claim.SentAt.Ticks}", VmMessageLevel.Info,
            reasonAgainst == null
                ? $"{amount:0.##} credits added. Thanks for your {what} about DeCloud."
                : $"We could not accept your {what}: {reasonAgainst}", "/earn");
        _logger.LogInformation("{Admin} decided on {Claim}: {Decision}", admin, id, reasonAgainst == null ? "approved" : "refused");
        return true;
    }

    /// <summary>The address in one form, so that the same post can't be sent in twice. Null if it is none.</summary>
    internal static string? Address(ClaimKind kind, string? url)
    {
        if (url is not { Length: <= 500 } || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo != "" || !uri.IsDefaultPort || uri.HostNameType != UriHostNameType.Dns) return null;
        if (kind == ClaimKind.Content) return uri.Host.Contains('.') ? uri.GetLeftPart(UriPartial.Query) : null;
        var post = Post().Match(uri.AbsolutePath);
        return post.Success && uri.Host is "x.com" or "www.x.com" or "mobile.x.com" or "twitter.com" or "www.twitter.com" or "mobile.twitter.com"
            ? $"https://x.com/{post.Groups[1].Value.ToLowerInvariant()}/status/{post.Groups[2].Value}" : null;
    }

    [GeneratedRegex("^/([A-Za-z0-9_]{1,15})/status/([0-9]{1,20})(/.*)?$")]
    private static partial Regex Post();

    // ── Friends ─────────────────────────────────────────────────────────────

    private async Task<string> CodeAsync(string wallet)
    {
        var code = await _codes.FindOneAndUpdateAsync<InviteCode>(
            c => c.Wallet == wallet,
            Builders<InviteCode>.Update.SetOnInsert(c => c.Code, RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 10)),
            new FindOneAndUpdateOptions<InviteCode> { IsUpsert = true, ReturnDocument = ReturnDocument.After });
        return code.Code;
    }

    private Task<long> FriendsAsync(string wallet) =>
        _invitations.CountDocumentsAsync(i => i.InvitedBy == wallet && i.RewardedAt != null);

    /// <summary>
    /// A customer came with somebody's link. Only for new ones: no welcome credits yet, never a VM.
    /// </summary>
    public async Task<bool> InviteAsync(string friend, string? code)
    {
        if (_codes == null || _earned.For("Invite") is not (> 0 and var each)) return false;
        var by = await _codes.Find(c => c.Code == code).FirstOrDefaultAsync();
        if (by == null || by.Wallet == friend) return false;
        if (await _accounts.IsWelcomedAsync(friend) || await _credits.GetChargedAsync(friend) > 0) return false;
        try
        {
            await _invitations!.InsertOneAsync(new Invitation { Friend = friend, InvitedBy = by.Wallet });
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
        await _notices.AddAsync(friend, "invited", VmMessageLevel.Info,
            $"A friend invited you. Connect a Google or GitHub account and run a first VM, then you both get {each:0.##} credits.", "/earn");
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (_invitations == null) return;
        using var timer = new PeriodicTimer(_interval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await SettleInvitationsAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Could not settle invitations");
            }
        }
    }

    private async Task SettleInvitationsAsync(CancellationToken ct)
    {
        if (_earned.For("Invite") is not (> 0 and var each)) return;
        foreach (var i in await _invitations.Find(i => i.RewardedAt == null).ToListAsync(ct))
        {
            if (!await _accounts.IsWelcomedAsync(i.Friend) || await _credits.GetChargedAsync(i.Friend) <= 0) continue;
            if (await _blocklist.IsWalletBlockedAsync(i.Friend) || await _blocklist.IsWalletBlockedAsync(i.InvitedBy)) continue;

            var forFriend = (i.Friend, $"earned:invited:{i.Friend}", each, "Invited by a friend");
            var forInviter = (i.InvitedBy, $"earned:invite:{i.Friend}", each, "Friend invited");
            var both = await FriendsAsync(i.InvitedBy) < _maximumFriends;
            if (!await _earned.GiveAsync(both ? [forFriend, forInviter] : [forFriend])) return; // tomorrow
            await _invitations.UpdateOneAsync(x => x.Friend == i.Friend,
                Builders<Invitation>.Update.Set(x => x.RewardedAt, DateTime.UtcNow), cancellationToken: ct);

            await _notices.AddAsync(i.Friend, "earned:invited", VmMessageLevel.Info,
                $"{each:0.##} credits added, because a friend invited you.", "/earn");
            if (both)
                await _notices.AddAsync(i.InvitedBy, $"earned:invite:{i.Friend}", VmMessageLevel.Info,
                    $"{each:0.##} credits added. A friend you invited runs a first VM.", "/earn");
        }
    }
}
