using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Orchestrator.Services;

/// <summary>
/// The login for a VM's terminal or files on its way from the browser. A browser can't put it into
/// the headers of a WebSocket, and an address ends up in logs. So the browser sends it in the body
/// of a normal request and gets a ticket, which opens one connection. It is only kept in memory.
/// </summary>
public sealed class VmLogins
{
    private static readonly TimeSpan Lasts = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, (VmLogin Login, DateTime Until)> _waiting = new();

    public string Keep(VmLogin login)
    {
        var ticket = RandomNumberGenerator.GetHexString(32, lowercase: true);
        _waiting[ticket] = (login, DateTime.UtcNow + Lasts);
        // Forgotten on time, also when nobody comes for it.
        _ = Task.Delay(Lasts).ContinueWith(_ => _waiting.TryRemove(ticket, out var _));
        return ticket;
    }

    /// <summary>Null when there is none for this VM, or it was used before.</summary>
    public VmLogin? Take(string ticket, string vmId) =>
        _waiting.TryRemove(ticket, out var kept) && kept.Until > DateTime.UtcNow && kept.Login.VmId == vmId ? kept.Login : null;
}

/// <summary>Who may open a connection to which VM, checked when the ticket was given.</summary>
public sealed record VmLogin(string VmId, string User, string Password)
{
    // Never the password, wherever this may be printed.
    public override string ToString() => $"login for VM {VmId}";
}
