using System.Net;

namespace Orchestrator.Extensions;

public static class ClientAddressExtensions
{
    /// <summary>
    /// The internet address that a request really comes from. X-Forwarded-For counts only when
    /// the direct peer is loopback (Caddy reverse-proxies from the same host), and only its last
    /// entry: the one that Caddy added, which a client cannot forge. Otherwise it is the address
    /// of the direct connection. (Assumes a single same-host Caddy hop.)
    /// </summary>
    public static IPAddress? ClientAddress(this HttpContext context)
    {
        var peer = context.Connection.RemoteIpAddress;
        if (peer?.IsIPv4MappedToIPv6 == true) peer = peer.MapToIPv4();
        if (peer == null || !IPAddress.IsLoopback(peer)) return peer;

        var last = context.Request.Headers["X-Forwarded-For"].ToString().Split(',')[^1].Trim();
        return last.Length == 0 ? peer : IPAddress.TryParse(last, out var client) ? client : null;
    }
}
