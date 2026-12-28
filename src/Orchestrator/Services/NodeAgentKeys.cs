using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Orchestrator.Models;

namespace Orchestrator.Services;

/// <summary>
/// Each node's key for its agent API. The orchestrator sends it in <see cref="Header"/>
/// on its own calls to a node; the agent accepts calls from the network only with the
/// right key. A node learns its key from every heartbeat response.
///
/// Visitors of a VM's web address never travel with this key. What Caddy adds to their
/// requests is a proof made from it for one VM and one port
/// (<see cref="ForTenantTraffic"/>), which the node accepts for that and nothing else.
///
/// The key is derived, not stored: HMAC-SHA256 over the node id and its current
/// registration (Node.CurrentJti) with the orchestrator's JWT signing key. So it
/// is different for every node, changes when the node registers again, and a
/// database leak alone does not reveal it.
/// </summary>
public sealed class NodeAgentKeys
{
    public const string Header = "X-DeCloud-Agent-Key";
    public const string TenantHeader = "X-DeCloud-Tenant-Key";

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

    /// <summary>
    /// The proof for visitors' requests to one port of one VM on this node, sent in
    /// <see cref="TenantHeader"/>. Null for a node with no registration yet. The node makes
    /// the same from its key and the VM and port a request was routed to, so a visitor who
    /// bends the path (".." in the address) ends up with a proof that fits nothing.
    /// Keep in step with the agent's TenantTraffic.
    /// </summary>
    public string? ForTenantTraffic(Node? node, string vmId, int port)
    {
        var key = For(node);
        if (key == null) return null;
        return Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(key),
            Encoding.UTF8.GetBytes($"decloud-tenant-traffic|{vmId}|{port}"))).ToLowerInvariant();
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
