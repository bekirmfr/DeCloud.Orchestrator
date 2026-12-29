using Microsoft.IdentityModel.Tokens;
using Nethereum.Signer;
using Nethereum.Siwe.Core;
using Nethereum.Util;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Persistence;
using System.Buffers.Binary;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Orchestrator.Services;

public class UserService : IUserService
{
    private readonly DataStore _dataStore;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly INonceStore _nonceStore;
    private readonly IRefreshTokenStore _refreshTokenStore;
    private readonly ILogger<UserService> _logger;

    // Configuration constants
    private const int AccessTokenExpiryMinutes = 60; // 1 hour
    private const int RefreshTokenExpiryDays = 7;

    public UserService(
        DataStore dataStore,
        IConfiguration configuration,
        IHostEnvironment environment,
        INonceStore nonceStore,
        IRefreshTokenStore refreshTokenStore,
        ILogger<UserService> logger)
    {
        _dataStore = dataStore;
        _configuration = configuration;
        _environment = environment;
        _nonceStore = nonceStore;
        _refreshTokenStore = refreshTokenStore;
        _logger = logger;
    }

    // =====================================================
    // USER MANAGEMENT
    // =====================================================

    public Task<User?> GetUserByIdAsync(string userId)
    {
        _dataStore.Users.TryGetValue(userId, out var user);
        return Task.FromResult(user);
    }

    public Task<User?> GetUserByWalletAsync(string walletAddress)
    {
        // Normalize to checksum format for lookup
        var normalizedAddress = new AddressUtil().ConvertToChecksumAddress(walletAddress);

        // Since wallet address IS the ID, this is just a direct lookup
        _dataStore.Users.TryGetValue(normalizedAddress, out var user);
        return Task.FromResult(user);
    }

    public async Task<User> CreateUserAsync(string walletAddress)
    {
        // Normalize wallet address to checksum format
        var normalizedAddress = new AddressUtil().ConvertToChecksumAddress(walletAddress);

        var user = new User
        {
            Id = normalizedAddress, // Wallet address IS the user ID
            DisplayName = null,
            Status = UserStatus.Active,
            CreatedAt = DateTime.UtcNow,
            LastLoginAt = DateTime.UtcNow
        };

        await _dataStore.SaveUserAsync(user);
        _logger.LogInformation("User created with wallet ID: {WalletAddress}", normalizedAddress);

        return user;
    }

    public async Task UpdateUserAsync(User user)
    {
        await _dataStore.SaveUserAsync(user);
        _logger.LogDebug("User updated: {UserId}", user.Id);
    }

    public async Task<bool> DeleteUserAsync(string userId)
    {
        if (!_dataStore.Users.TryGetValue(userId, out var user))
            return false;

        user.Status = UserStatus.Deleted;
        await _dataStore.SaveUserAsync(user);

        _logger.LogInformation("User deleted: {UserId}", userId);
        return true;
    }

    // =====================================================
    // SSH KEY MANAGEMENT
    // =====================================================

    public async Task<(SshKey? Key, string? Error)> AddSshKeyAsync(string userId, AddSshKeyRequest request)
    {
        if (!_dataStore.Users.TryGetValue(userId, out var user))
            return (null, "No such account.");
        if (ReadSshKey(request.PublicKey) is not { } key)
            return (null, "This is not a public SSH key. Paste one line that starts with ssh-ed25519 or ssh-rsa, for example.");
        if (user.SshKeys.Any(k => k.PublicKey == key.PublicKey || k.Fingerprint == key.Fingerprint))
            return (null, "This key is in your list already.");
        if (user.SshKeys.Count >= MaxSshKeys)
            return (null, $"You can have {MaxSshKeys} keys. Remove one first.");

        var name = new string((request.Name ?? "").Where(c => !char.IsControl(c)).Take(60).ToArray()).Trim();
        var sshKey = new SshKey
        {
            Name = name.Length > 0 ? name : "SSH key",
            PublicKey = key.PublicKey,
            Fingerprint = key.Fingerprint,
        };
        user.SshKeys.Add(sshKey);
        await _dataStore.SaveUserAsync(user);

        _logger.LogInformation("SSH key added for user {UserId}: {Fingerprint}", userId, key.Fingerprint);
        return (sshKey, null);
    }

    public async Task<bool> RemoveSshKeyAsync(string userId, string keyId)
    {
        if (!_dataStore.Users.TryGetValue(userId, out var user))
            return false;

        var key = user.SshKeys.FirstOrDefault(k => k.Id == keyId);
        if (key == null)
            return false;

        user.SshKeys.Remove(key);
        await _dataStore.SaveUserAsync(user);

        _logger.LogInformation("SSH key removed for user {UserId}: {KeyId}", userId, keyId);
        return true;
    }

    public Task<List<SshKey>> GetSshKeysAsync(string userId)
    {
        if (!_dataStore.Users.TryGetValue(userId, out var user))
            return Task.FromResult(new List<SshKey>());

        return Task.FromResult(user.SshKeys);
    }

    // =====================================================
    // AUTHENTICATION
    // =====================================================

    public async Task<AuthResponse?> AuthenticateWithWalletAsync(WalletAuthRequest request)
    {
        try
        {
            if (string.IsNullOrEmpty(request.Message) || string.IsNullOrEmpty(request.Signature))
            {
                _logger.LogWarning("Auth request missing message or signature");
                return null;
            }

            string walletAddress;

            // Dev-only mock bypass (unchanged, explicit opt-in).
            if (_environment.IsDevelopment() &&
                IsMockSignature(request.Signature) &&
                Environment.GetEnvironmentVariable("DECLOUD_ALLOW_MOCK_AUTH") == "true")
            {
                _logger.LogWarning("DEV MODE: Accepting mock signature for wallet {Wallet}", request.WalletAddress);
                walletAddress = request.WalletAddress ?? string.Empty;
                if (string.IsNullOrEmpty(walletAddress)) return null;
            }
            else
            {
                // 1. Recover the signer from the EIP-4361 message + signature.
                var recovered = RecoverAddressFromSignature(request.Message, request.Signature);
                if (string.IsNullOrEmpty(recovered))
                {
                    _logger.LogWarning("Failed to recover address from signature");
                    return null;
                }

                // 2. Parse the EIP-4361 message and check it was written for this
                //    service, this chain and this moment. Without this, a message a
                //    user signed on another site (carrying a nonce that site fetched
                //    from us) would log them in here.
                var siwe = ParseSiweMessage(request.Message);
                var problem = CheckSiweMessage(siwe, recovered, DateTime.UtcNow);
                if (problem is not null)
                {
                    _logger.LogWarning("Wallet sign-in rejected: {Problem}", problem);
                    return null;
                }

                // 3. Consume the single-use nonce. This is the replay defense:
                //    a captured (message, signature) pair cannot be reused.
                if (!await _nonceStore.ConsumeAsync(siwe!.Nonce))
                {
                    _logger.LogWarning("Nonce missing, expired, or already used (possible replay)");
                    return null;
                }

                walletAddress = recovered;
            }

            // 4. Wallet address is the identity.
            var user = await GetUserByWalletAsync(walletAddress) ?? await CreateUserAsync(walletAddress);
            user.LastLoginAt = DateTime.UtcNow;
            await UpdateUserAsync(user);

            // 5. Issue tokens. Refresh token persists in the durable store.
            var accessToken = GenerateJwtToken(user);
            var refreshToken = GenerateRefreshToken();
            await _refreshTokenStore.StoreAsync(
                refreshToken, user.Id, DateTime.UtcNow.AddDays(RefreshTokenExpiryDays));

            var expiresAt = DateTime.UtcNow.AddMinutes(AccessTokenExpiryMinutes);
            _logger.LogInformation("Wallet auth successful for: {Wallet}", walletAddress);
            return new AuthResponse(accessToken, refreshToken, expiresAt, user);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during wallet authentication");
            return null;
        }
    }

    /// <summary>
    /// Refresh access token using refresh token
    /// </summary>
    public async Task<AuthResponse?> RefreshTokenAsync(string refreshToken)
    {
        try
        {
            // Atomic single-use consume. Concurrent refreshes race here; one wins,
            // the rest get null — without invalidating a legitimately-rotated token.
            var userId = await _refreshTokenStore.ConsumeAsync(refreshToken);
            if (userId == null)
            {
                _logger.LogWarning("Refresh token not found / expired / already used");
                return null;
            }

            var user = await GetUserByIdAsync(userId);
            // A suspended customer may look, so the login is renewed. What they may not do is checked where they do it.
            if (user == null || user.Status == UserStatus.Deleted)
            {
                _logger.LogWarning("User not found or deleted: {UserId}", userId);
                return null;
            }

            var newAccessToken = GenerateJwtToken(user);
            var newRefreshToken = GenerateRefreshToken();
            await _refreshTokenStore.StoreAsync(
                newRefreshToken, user.Id, DateTime.UtcNow.AddDays(RefreshTokenExpiryDays));

            var expiresAt = DateTime.UtcNow.AddMinutes(AccessTokenExpiryMinutes);
            _logger.LogInformation("Token refreshed for user: {UserId}", user.Id);
            return new AuthResponse(newAccessToken, newRefreshToken, expiresAt, user);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error refreshing token");
            return null;
        }
    }

    public async Task<string?> GetSessionWalletAsync(string refreshToken)
    {
        var userId = await _refreshTokenStore.PeekAsync(refreshToken);
        if (userId == null) return null;
        var user = await GetUserByIdAsync(userId);
        return user?.WalletAddress;
    }

    public Task LogoutAsync(string refreshToken, CancellationToken ct = default)
        => _refreshTokenStore.RevokeAsync(refreshToken, ct);

    /// <summary>
    /// Verify that an EIP-191 signature over <paramref name="message"/> recovers to
    /// <paramref name="walletAddress"/>. Reuses RecoverAddressFromSignature so there
    /// is a single signature-verification path across the platform.
    /// </summary>
    public bool VerifyWalletSignature(string walletAddress, string message, string signature)
    {
        var recovered = RecoverAddressFromSignature(message, signature);
        return !string.IsNullOrEmpty(recovered)
            && string.Equals(recovered, walletAddress, StringComparison.OrdinalIgnoreCase);
    }

    // =====================================================
    // PRIVATE HELPERS
    // =====================================================

    /// <summary>How far a SIWE "Issued At" may be from the server clock.</summary>
    private static readonly TimeSpan SiweClockSkew = TimeSpan.FromMinutes(5);

    private static SiweMessage? ParseSiweMessage(string message)
    {
        try { return SiweMessageParser.Parse(message); }
        catch { return null; }
    }

    /// <summary>
    /// EIP-4361 checks: returns null when the message is acceptable, otherwise the
    /// reason. Domains come from Auth:SiweDomains (the hosts the web app is served
    /// from, e.g. "decloud.stackfi.tech"); none configured means no wallet sign-in.
    /// </summary>
    private string? CheckSiweMessage(SiweMessage? siwe, string recovered, DateTime nowUtc)
    {
        if (siwe is null || !siwe.HasRequiredFields())
            return "not a valid EIP-4361 message";

        if (!string.Equals(siwe.Address, recovered, StringComparison.OrdinalIgnoreCase))
            return "message address is not the signer";

        if (siwe.Version != "1")
            return $"unsupported SIWE version '{siwe.Version}'";

        var allowedDomains = _configuration.GetSection("Auth:SiweDomains").Get<string[]>() ?? [];
        if (allowedDomains.Length == 0)
            return "no Auth:SiweDomains configured";
        if (!allowedDomains.Contains(siwe.Domain, StringComparer.OrdinalIgnoreCase))
            return $"message was signed for domain '{siwe.Domain}'";

        if (!System.Uri.TryCreate(siwe.Uri, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Authority, siwe.Domain, StringComparison.OrdinalIgnoreCase))
            return $"URI '{siwe.Uri}' does not belong to domain '{siwe.Domain}'";

        var chainId = _configuration.GetValue<long>("Payment:ChainId");
        if (siwe.ChainId != chainId.ToString())
            return $"message is for chain {siwe.ChainId}, this service uses {chainId}";

        if (!DateTime.TryParse(siwe.IssuedAt, null,
                System.Globalization.DateTimeStyles.AdjustToUniversal, out var issuedAt) ||
            issuedAt > nowUtc + SiweClockSkew || issuedAt < nowUtc - SiweClockSkew)
            return $"Issued At '{siwe.IssuedAt}' is not current";

        if (!string.IsNullOrEmpty(siwe.ExpirationTime) &&
            (!DateTime.TryParse(siwe.ExpirationTime, null,
                System.Globalization.DateTimeStyles.AdjustToUniversal, out var expires) ||
             expires <= nowUtc))
            return "message has expired";

        if (!string.IsNullOrEmpty(siwe.NotBefore) &&
            (!DateTime.TryParse(siwe.NotBefore, null,
                System.Globalization.DateTimeStyles.AdjustToUniversal, out var notBefore) ||
             notBefore > nowUtc))
            return "message is not valid yet";

        return null;
    }

    /// <summary>
    /// Check if signature is a mock/test signature (dev mode only)
    /// </summary>
    private bool IsMockSignature(string signature)
    {
        if (string.IsNullOrEmpty(signature))
            return false;

        // Common mock signatures used in testing
        var mockSignatures = new[] { "0xmocksig", "0xmocksignature", "0xtest", "mock" };
        return mockSignatures.Any(m => signature.StartsWith(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Recover Ethereum address from signed message using Nethereum
    /// </summary>
    private string? RecoverAddressFromSignature(string message, string signature)
    {
        try
        {
            // Nethereum's EthereumMessageSigner handles EIP-191 prefix automatically
            var signer = new EthereumMessageSigner();
            var recoveredAddress = signer.EncodeUTF8AndEcRecover(message, signature);

            // Normalize to checksum address
            return new AddressUtil().ConvertToChecksumAddress(recoveredAddress);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to recover address from signature");
            return null;
        }
    }

    /// <summary>
    /// Generate JWT access token with wallet address as both 'sub' and 'wallet' claims
    /// </summary>
    private string GenerateJwtToken(User user)
    {
        var jwtKey = _configuration["Jwt:Key"]
            ?? throw new InvalidOperationException("JWT key not configured. Set Jwt:Key in appsettings or via environment variable Jwt__Key.");
        var jwtIssuer = _configuration["Jwt:Issuer"] ?? "orchestrator";
        var jwtAudience = _configuration["Jwt:Audience"] ?? "decloud";

        var claims = new List<Claim>
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id), // User ID (wallet address)
            new Claim("wallet", user.WalletAddress), // Explicit wallet claim
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim("user_status", user.Status.ToString())
        };

        // Add role claims
        foreach (var role in user.Roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            issuer: jwtIssuer,
            audience: jwtAudience,
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(AccessTokenExpiryMinutes),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    /// <summary>
    /// Generate refresh token
    /// </summary>
    private static string GenerateRefreshToken()
    {
        var randomBytes = new byte[32];
        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(randomBytes);
        return Convert.ToBase64String(randomBytes);
    }

    private const int MaxSshKeys = 20;

    // The sk- types are keys on a security key (FIDO2).
    private static readonly string[] SshKeyTypes =
    [
        "ssh-rsa", "ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521",
        "sk-ssh-ed25519@openssh.com", "sk-ecdsa-sha2-nistp256@openssh.com"
    ];

    /// <summary>
    /// A public key as it goes into the setup file of VMs: only its type and content, never the text
    /// around them. Null if it isn't one line with a key whose content is of the type it says.
    /// The fingerprint is the one that ssh-keygen shows.
    /// </summary>
    private static (string PublicKey, string Fingerprint)? ReadSshKey(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length > 8192 || text.Any(c => c is '\r' or '\n')) return null;
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !SshKeyTypes.Contains(parts[0])) return null;

        var content = new byte[parts[1].Length];
        if (!Convert.TryFromBase64String(parts[1], content, out var length)) return null;
        // It is a row of fields, each after its length, and the first one is the type. One that was
        // cut off while copying doesn't add up.
        ReadOnlySpan<byte> rest = content.AsSpan(0, length), first = default;
        for (var fields = 0; rest.Length > 0 || fields < 2; fields++)
        {
            if (!BinaryPrimitives.TryReadUInt32BigEndian(rest, out var size) || size > rest.Length - 4) return null;
            if (fields == 0) first = rest.Slice(4, (int)size);
            rest = rest[(4 + (int)size)..];
        }
        if (!first.SequenceEqual(Encoding.ASCII.GetBytes(parts[0]))) return null;

        var hash = Convert.ToBase64String(SHA256.HashData(content.AsSpan(0, length))).TrimEnd('=');
        return ($"{parts[0]} {parts[1]}", $"SHA256:{hash}");
    }
}