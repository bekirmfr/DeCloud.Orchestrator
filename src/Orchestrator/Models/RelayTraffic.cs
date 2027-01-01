using System.Text.Json;

namespace Orchestrator.Models;

/// <summary>
/// How much goes through a relay. Each byte comes in once and goes out once, so this compares
/// with the slower direction of its node's line (<see cref="NetworkSpeed.SlowerBitsPerSecond"/>).
/// </summary>
public sealed class RelayTraffic
{
    /// <summary>Since the check before, about a minute.</summary>
    public long BitsPerSecond { get; set; }
    public DateTime MeasuredAt { get; set; }

    /// <summary>The node that most of it was for or from, with its system VMs.</summary>
    public string? BusiestNodeId { get; set; }
    public long BusiestBitsPerSecond { get; set; }

    /// <summary>The busiest minute of each of the last 24 hours.</summary>
    public List<BusiestMinute> Hours { get; set; } = [];

    public sealed record BusiestMinute(DateTime Hour, long BitsPerSecond);

    public static RelayTraffic Between(RelayCounters before, RelayCounters now, RelayTraffic? last)
    {
        var seconds = Math.Max((now.At - before.At).TotalSeconds, 1);
        var moved = now.Peers.Select(p =>
        {
            var old = before.Peers.GetValueOrDefault(p.Key);
            return (p.Value.NodeId, In: Since(old?.In, p.Value.In), Out: Since(old?.Out, p.Value.Out));
        }).ToList();
        // A customer's own port leaves the relay outside its tunnels, so one direction alone can miss it.
        long Rate(IEnumerable<(string? NodeId, long In, long Out)> peers) =>
            (long)(Math.Max(peers.Sum(p => p.In), peers.Sum(p => p.Out)) * 8 / seconds);

        var busiest = moved.Where(p => p.NodeId != null).GroupBy(p => p.NodeId)
            .Select(g => (g.Key, Rate: Rate(g))).OrderByDescending(n => n.Rate).FirstOrDefault();
        var all = Rate(moved);
        var hour = now.At.Date.AddHours(now.At.Hour);
        var hours = last?.Hours ?? [];
        return new RelayTraffic
        {
            BitsPerSecond = all,
            MeasuredAt = now.At,
            BusiestNodeId = busiest.Rate > 0 ? busiest.Key : null,
            BusiestBitsPerSecond = busiest.Rate,
            Hours =
            [
                .. hours.Where(h => h.Hour > hour.AddHours(-24) && h.Hour < hour),
                new(hour, Math.Max(all, hours.Find(h => h.Hour == hour)?.BitsPerSecond ?? 0)),
            ],
        };

        // A relay that restarted, or a new connection, counts from zero.
        static long Since(long? old, long now) => old <= now ? now - old.Value : now;
    }
}

/// <summary>The bytes that a relay has counted for each connection (GET /api/relay/wireguard).</summary>
public sealed record RelayCounters(DateTime At, Dictionary<string, RelayCounters.Peer> Peers)
{
    /// <param name="NodeId">The node it belongs to. Null for the server and other relays.</param>
    public sealed record Peer(string? NodeId, long In, long Out);

    public static RelayCounters Read(JsonElement peers, DateTime at)
    {
        var read = new Dictionary<string, Peer>();
        foreach (var peer in peers.EnumerateArray())
            if (Value(peer, "public_key") is { ValueKind: JsonValueKind.String } key)
                read[key.GetString()!] = new Peer(
                    Value(peer, "parent_node_id") is { ValueKind: JsonValueKind.String } node ? node.GetString() : null,
                    Count(peer, "rx_bytes"), Count(peer, "tx_bytes"));
        return new RelayCounters(at, read);

        static JsonElement? Value(JsonElement of, string name) => of.TryGetProperty(name, out var value) ? value : null;
        static long Count(JsonElement peer, string name) =>
            Value(peer, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var bytes) ? bytes : 0;
    }
}
