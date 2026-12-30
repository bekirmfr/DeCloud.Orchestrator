using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>
/// The Google or GitHub account a customer connected to their wallet (Mongo collection
/// "connectedAccounts"), one per wallet. It is no way to sign in: the account stays the wallet.
/// Kept apart from <see cref="User"/>, which is sent to browsers as it is.
/// </summary>
[BsonIgnoreExtraElements]
public class ConnectedAccount
{
    [BsonId]
    public string Wallet { get; set; } = string.Empty;

    /// <summary>"google" or "github".</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Fingerprint of the provider's own id of the account, which never changes.</summary>
    public string AccountKey { get; set; } = string.Empty;

    /// <summary>Confirmed by the provider.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Since when the account exists. Google doesn't say.</summary>
    public DateTime? AccountCreatedAt { get; set; }

    public DateTime ConnectedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Whom the welcome credits of a Google or GitHub account, or of its address, belong to (Mongo
/// collection "welcomeClaims"). It stays when the account is disconnected and holds fingerprints only.
/// </summary>
public class WelcomeClaim
{
    [BsonId]
    public string Key { get; set; } = string.Empty;
    public string Wallet { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <param name="Providers">What can be connected; empty if this server isn't registered anywhere.</param>
/// <param name="Credits">What connecting gives, or still gives. Null once received, or if it gives nothing.</param>
public record ConnectedAccountResponse(
    List<string> Providers, string? Provider, string? Email, DateTime? ConnectedAt, decimal? Credits);

/// <param name="Url">The provider's page, where the customer agrees.</param>
public record ConnectResponse(string Url);
