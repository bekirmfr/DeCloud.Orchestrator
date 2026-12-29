using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Orchestrator.Models;

namespace Orchestrator.Services;

/// <summary>
/// How the orchestrator connects to a node's agent. A node that reported its
/// HTTPS port and certificate in a heartbeat is called over HTTPS, and only a
/// server presenting exactly that certificate is accepted (pinning). Nothing
/// else is trusted: not the system CAs, not the name in the certificate.
///
/// A node that has not reported one yet (an agent from before HTTPS) is called
/// over plain HTTP as before. Once a node has reported a certificate the
/// orchestrator never goes back to plain HTTP for it.
/// </summary>
public sealed class NodeAgentTls : IDisposable
{
    /// <summary>Name Caddy sends and checks; it is in every agent certificate.</summary>
    public const string ServerName = "decloud-node-agent";

    private readonly SocketsHttpHandler _plain = NewHandler();
    private readonly ConcurrentDictionary<string, SocketsHttpHandler> _pinned = new();

    /// <summary>True once the node has reported an HTTPS port and a certificate.</summary>
    public static bool UsesTls(Node? node) =>
        node is { AgentTlsPort: > 0 } && !string.IsNullOrEmpty(node.AgentTlsCertificate);

    /// <summary>
    /// The agent's base URL at <paramref name="host"/>: HTTPS on the node's TLS
    /// port if it has one, else plain HTTP on <paramref name="httpPort"/>.
    /// </summary>
    public static string BaseUrl(Node? node, string host, int httpPort, bool webSocket = false) =>
        UsesTls(node)
            ? $"{(webSocket ? "wss" : "https")}://{host}:{node!.AgentTlsPort}"
            : $"{(webSocket ? "ws" : "http")}://{host}:{httpPort}";

    /// <summary>
    /// The base URL of the node's agent, behind CGNAT through the tunnel. Null while the node
    /// has no address.
    /// </summary>
    public static string? AddressOf(Node node)
    {
        if (string.IsNullOrEmpty(node.PublicIp)) return null;
        var host = node.CgnatInfo?.TunnelIp is { Length: > 0 } tunnelIp ? tunnelIp : node.PublicIp;
        return BaseUrl(node, host, node.AgentPort > 0 ? node.AgentPort : 5100);
    }

    /// <summary>
    /// A client for calls to this node's agent. Cheap to create; the connection
    /// pool behind it is shared per certificate. Dispose it after use.
    /// </summary>
    public HttpClient Client(Node? node, TimeSpan? timeout = null)
    {
        var handler = UsesTls(node)
            ? _pinned.GetOrAdd(node!.AgentTlsCertificate!, PinnedHandler)
            : _plain;
        return new HttpClient(handler, disposeHandler: false)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(100)
        };
    }

    /// <summary>Pins the node's certificate on a WebSocket connection to its agent.</summary>
    public static void Apply(ClientWebSocketOptions options, Node? node)
    {
        if (!UsesTls(node)) return;
        var pinned = Convert.FromBase64String(node!.AgentTlsCertificate!);
        options.RemoteCertificateValidationCallback = (_, certificate, _, _) => Matches(certificate, pinned);
    }

    /// <summary>
    /// Checks a certificate a node reported: base64 DER that parses as X.509.
    /// Returns null if it is unusable.
    /// </summary>
    public static string? Normalize(string? base64Der)
    {
        if (string.IsNullOrWhiteSpace(base64Der)) return null;
        try
        {
            using var certificate = new X509Certificate2(Convert.FromBase64String(base64Der));
            return Convert.ToBase64String(certificate.RawData);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return null;
        }
    }

    private static bool Matches(X509Certificate? presented, byte[] pinned) =>
        presented != null &&
        CryptographicOperations.FixedTimeEquals(presented.GetRawCertData(), pinned);

    private static SocketsHttpHandler PinnedHandler(string base64Der)
    {
        var pinned = Convert.FromBase64String(base64Der);
        var handler = NewHandler();
        handler.SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, _, _) => Matches(certificate, pinned)
        };
        return handler;
    }

    private static SocketsHttpHandler NewHandler() => new()
    {
        // Node addresses change (re-registration, relay moves); don't hold a
        // connection to an old one for long.
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        // Shared by every call to every node, including tenant traffic the
        // subdomain proxy forwards: never keep cookies, never follow redirects
        // (they belong to the tenant's browser).
        UseCookies = false,
        AllowAutoRedirect = false,
        // Nodes are reached directly (public IP or relay tunnel), never through
        // a proxy from the environment.
        UseProxy = false
    };

    public void Dispose()
    {
        _plain.Dispose();
        foreach (var handler in _pinned.Values) handler.Dispose();
    }
}
