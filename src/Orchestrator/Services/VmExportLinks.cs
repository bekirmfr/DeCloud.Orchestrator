using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Orchestrator.Models;

namespace Orchestrator.Services;

/// <summary>
/// Links to the image of a VM. A browser can't send a login with a download, and one that
/// broke off must go on hours later, so the link itself says what it is good for: this image
/// (its SHA-256) of this VM, for its owner of today, until it expires. It is signed, not
/// stored, and so survives a restart.
/// </summary>
public sealed class VmExportLinks(IConfiguration configuration, TimeProvider? clock = null)
{
    public const string Parameter = "key";
    public static readonly TimeSpan GoodFor = TimeSpan.FromHours(24);

    private readonly byte[] _secret = Encoding.UTF8.GetBytes(configuration["Jwt:Key"]
        ?? throw new InvalidOperationException("JWT key not configured. Set Jwt:Key (environment variable Jwt__Key)."));

    public string For(VirtualMachine vm, string sha256)
    {
        var until = (Now + GoodFor).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return $"/api/vms/{vm.Id}/export/file?{Parameter}={until}.{sha256}.{Sign(vm, until, sha256)}";
    }

    /// <summary>The SHA-256 of the image that the key is for, or null if it isn't good (any more).</summary>
    public string? ImageOf(VirtualMachine vm, string? key)
    {
        if (key?.Split('.') is not [var until, var sha256, var signature]) return null;
        return CryptographicOperations.FixedTimeEquals(
                   Encoding.UTF8.GetBytes(signature), Encoding.UTF8.GetBytes(Sign(vm, until, sha256))) &&
               long.Parse(until, CultureInfo.InvariantCulture) > Now.ToUnixTimeSeconds()
            ? sha256 : null;
    }

    private string Sign(VirtualMachine vm, string until, string sha256) => Convert.ToHexString(HMACSHA256.HashData(
        _secret, Encoding.UTF8.GetBytes($"decloud-vm-export|{vm.Id}|{vm.OwnerId}|{sha256}|{until}"))).ToLowerInvariant();

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
}
