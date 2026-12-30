using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>
/// User/tenant in the system
/// </summary>
[BsonIgnoreExtraElements] // stored ones may still have fields of an earlier release
public class User
{
    /// <summary>
    /// Wallet address serves as the primary ID (checksum format)
    /// This ensures deterministic user IDs that survive database resets
    /// </summary>
    public string Id { get; set; } = string.Empty;
    /// <summary>
    /// Wallet address (same as Id, kept for clarity in queries)
    /// Always stored in checksum format
    /// </summary>
    public string WalletAddress
    {
        get => Id;
        set => Id = value;
    }
    public string? Username { get; set; }
    public string? DisplayName { get; set; }

    public UserStatus Status { get; set; } = UserStatus.Active;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime LastLoginAt { get; set; } = DateTime.UtcNow;

    // Roles (Admin, User, etc.)
    public List<string> Roles { get; set; } = new() { "User" };

    // SSH Keys for VMs
    public List<SshKey> SshKeys { get; set; } = new();

    /// <summary>
    /// What nodes lock the keys of this owner's encrypted copies with. The other half comes from
    /// a signature of the wallet and is known to no server. Null until the owner signed once.
    /// </summary>
    public byte[]? CopyPublicKey { get; set; }

    /// <summary>Notices up to this moment are read (<see cref="Services.NoticeService"/>).</summary>
    public DateTime? NoticesReadAt { get; set; }

    // Preferences
    public Dictionary<string, string> Preferences { get; set; } = new();
}

public class SshKey
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string PublicKey { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum UserStatus
{
    Active,
    Suspended,
    Deleted
}

/// <summary>
/// Request to authenticate with crypto wallet signature
/// </summary>
public record WalletAuthRequest(
    string WalletAddress,
    string Signature,
    string Message,
    long Timestamp
);

// DTOs for API
public record AuthRequest(
    string WalletAddress,
    string? Signature = null,
    string? Message = null
);

public record AuthResponse(
    string AccessToken,
    string RefreshToken,
    DateTime ExpiresAt,
    User User
);

public record AddSshKeyRequest(
    string Name,
    string PublicKey
);
