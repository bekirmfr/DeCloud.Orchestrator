using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Orchestrator.Models;

namespace Orchestrator.Services;

/// <summary>
/// Each node's key for its agent API (port 5100). The orchestrator sends it in
/// <see cref="Header"/> on every call to a node, and its Caddy on the tenant web
/// traffic it forwards; the agent accepts calls from the network only with the
/// right key. A node learns its key from every heartbeat response.
///
/// The key is derived, not stored: HMAC-SHA256 over the node id and its current
/// registration (Node.CurrentJti) with the orchestrator's JWT signing key. So it
/// is different for every node, changes when the node registers again, and a
/// database leak alone does not reveal it.
/// </summary>
public sealed class NodeAgentKeys
{
    public const string Header = "X-DeCloud-Agent-Key";

    private readonly byte[] _secret;

    public NodeAgentKeys(IConfiguration configuration)
    {
        var jwtKey = configuration["Jwt:Key"]
            ?? throw new InvalidOperationException("JWT key not configured. Set Jwt:Key (environment variable Jwt__Key).");
        _secret = Encoding.UTF8.GetBytes(jwtKey);
    }

    /// <summary>The node's key, or null for a node with no registration yet.</summary>
    public string? For(Node? node)
    {
        if (node == null || string.IsNullOrEmpty(node.CurrentJti)) return null;
        var message = Encoding.UTF8.GetBytes($"decloud-node-agent-key|{node.Id}|{node.CurrentJti}");
        return Convert.ToHexString(HMACSHA256.HashData(_secret, message)).ToLowerInvariant();
    }

    /// <summary>Adds the node's key to a request to its agent.</summary>
    public void Apply(HttpRequestHeaders headers, Node? node)
    {
        var key = For(node);
        headers.Remove(Header);
        if (key != null) headers.TryAddWithoutValidation(Header, key);
    }

    /// <summary>Adds the node's key to a WebSocket connection to its agent.</summary>
    public void Apply(ClientWebSocketOptions options, Node? node)
    {
        var key = For(node);
        if (key != null) options.SetRequestHeader(Header, key);
    }
}
