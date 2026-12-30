using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>What a customer can send in for credits. An administrator looks at it.</summary>
public enum ClaimKind { Share, Content }

public enum ClaimStatus { Waiting, Approved, Refused }

/// <summary>
/// A post or a piece of content that a customer made about DeCloud (Mongo collection
/// "rewardClaims"). One of each kind per customer; a refused one can be replaced.
/// </summary>
[BsonIgnoreExtraElements]
public class RewardClaim
{
    /// <summary>"{kind}:{wallet}", also the end of the id of its credit entry.</summary>
    [BsonId]
    public string Id { get; set; } = string.Empty;
    public string Wallet { get; set; } = string.Empty;
    [BsonRepresentation(BsonType.String)]
    public ClaimKind Kind { get; set; }
    public string Url { get; set; } = string.Empty;
    [BsonRepresentation(BsonType.String)]
    public ClaimStatus Status { get; set; } = ClaimStatus.Waiting;

    /// <summary>Why it was refused, in words for the customer.</summary>
    public string? Reason { get; set; }
    public DateTime SentAt { get; set; } = DateTime.UtcNow;
    public string? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
}

/// <summary>The code in a customer's invitation link (Mongo collection "inviteCodes"). It doesn't tell the wallet.</summary>
[BsonIgnoreExtraElements]
public class InviteCode
{
    [BsonId]
    public string Wallet { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}

/// <summary>Who invited a new customer (Mongo collection "invitations").</summary>
[BsonIgnoreExtraElements]
public class Invitation
{
    /// <summary>The new customer: everybody can be invited once.</summary>
    [BsonId]
    public string Friend { get; set; } = string.Empty;
    public string InvitedBy { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When it was settled: the friend connected an account and ran a VM.</summary>
    public DateTime? RewardedAt { get; set; }
}

/// <param name="Credits">What it gives.</param>
/// <param name="Status">Null if nothing was sent in.</param>
public record ClaimView(ClaimKind Kind, decimal Credits, string? Url, ClaimStatus? Status, string? Reason);

/// <param name="Credits">What each of the two gets.</param>
/// <param name="Friends">For how many friends the customer got credits.</param>
public record InviteView(decimal Credits, long Friends, int MaximumFriends);

/// <param name="Earned">All credits this customer got for something so far.</param>
/// <param name="Code">
/// For the customer's own link, which also goes into their post. Null until they got the credits
/// for connecting an account: the rest needs that.
/// </param>
/// <param name="Claims">Only what gives credits on this server.</param>
public record EarnResponse(decimal Earned, string? Code, List<ClaimView> Claims, InviteView? Invite);

/// <summary>For the administrator. The code shows whether a post holds the customer's own link.</summary>
public record ClaimToReview(string Id, string Wallet, ClaimKind Kind, string Url, DateTime SentAt, decimal Credits, string Code);

public record SendClaimRequest(string Url);
public record InvitedRequest(string Code);
public record RefuseClaimRequest(string Reason);
