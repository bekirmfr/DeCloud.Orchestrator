using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Models;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A node's block store offers 5% of the storage the operator allocated to DeCloud,
/// at least 10 GB, and follows a later change of the allocation. Its identity must
/// survive that change. Played by a throwaway node, so the simulated ones are untouched.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class BlockStoreShareTests
{
    private const long Gb = 1024L * 1024 * 1024;

    private readonly Stack _stack;
    public BlockStoreShareTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task The_block_store_gets_5_percent_of_the_allocation_and_at_least_10_GB()
    {
        var (nodeId, token) = await new Operator(_stack).RegisterAsync();
        using var api = _stack.NewClient(token);

        (await api.PostAsJsonAsync("/api/nodes/me/evaluate", new HardwareInventory
        {
            Cpu = new CpuInfo { PhysicalCores = 4, LogicalCores = 8, BenchmarkScore = 2000 },
            Memory = new MemoryInfo { TotalBytes = 16 * Gb },
            Storage = [new StorageInfo { DevicePath = "/dev/sda", MountPoint = "/", TotalBytes = 1000 * Gb }],
        })).EnsureSuccessStatusCode();

        // Nothing allocated explicitly: 90% of the disk is.
        var first = await StateAsync(api);
        Assert.Equal(45, first.StorageQuotaBytes / (double)Gb, precision: 3);

        await AllocateStorageAsync(api, nodeId, 0.5);
        var half = await StateAsync(api);
        Assert.Equal(25, half.StorageQuotaBytes / (double)Gb, precision: 3);
        Assert.True(half.Version > first.Version, "the node fetches a state only if its version is higher");
        Assert.Equal(first.PeerId, half.PeerId);
        Assert.Equal(first.Ed25519PrivateKeyBase64, half.Ed25519PrivateKeyBase64);

        await AllocateStorageAsync(api, nodeId, 0.1);
        var small = await StateAsync(api);
        Assert.Equal(10, small.StorageQuotaBytes / (double)Gb, precision: 3);

        // Nothing changed: the node must not fetch the state on every heartbeat.
        await HeartbeatAsync(api, nodeId);
        Assert.Equal(small.Version, (await StateAsync(api)).Version);

        await Tenant.ReadAsync(
            await api.PostAsJsonAsync($"/api/nodes/{nodeId}/deregister", new { reason = "scenario test" }),
            "deregister");
    }

    /// <summary>
    /// Block stores connect only to identities on this list, so it must hold those of every
    /// registered node, and go only to a store that proves it is one.
    /// </summary>
    [Fact]
    public async Task Only_block_stores_get_the_guest_list_and_only_registered_nodes_are_on_it()
    {
        var inventory = new HardwareInventory
        {
            Cpu = new CpuInfo { PhysicalCores = 4, LogicalCores = 8, BenchmarkScore = 2000 },
            Memory = new MemoryInfo { TotalBytes = 16 * Gb },
            Storage = [new StorageInfo { DevicePath = "/dev/sda", MountPoint = "/", TotalBytes = 1000 * Gb }],
        };
        var (first, firstToken) = await new Operator(_stack).RegisterAsync();
        var (second, secondToken) = await new Operator(_stack).RegisterAsync();
        using var firstApi = _stack.NewClient(firstToken);
        using var secondApi = _stack.NewClient(secondToken);
        (await firstApi.PostAsJsonAsync("/api/nodes/me/evaluate", inventory)).EnsureSuccessStatusCode();
        (await secondApi.PostAsJsonAsync("/api/nodes/me/evaluate", inventory)).EnsureSuccessStatusCode();
        var store = await StateAsync(firstApi);
        var other = await StateAsync(secondApi);
        var otherDht = (await secondApi.GetFromJsonAsync<DhtObligationState>(
            "/api/nodes/me/obligations/dht/state", Stack.Json))!;

        var guests = await GuestsAsync(first, Proof(store.AuthToken, first));
        Assert.Contains(store.PeerId, guests!);
        Assert.Contains(other.PeerId, guests!);
        Assert.Contains(otherDht.PeerId, guests!);

        Assert.Null(await GuestsAsync(first, null));
        Assert.Null(await GuestsAsync(first, Proof(other.AuthToken, first)));
        Assert.Null(await GuestsAsync(second, Proof(store.AuthToken, first)));
        Assert.Null(await GuestsAsync("no-such-node", Proof(store.AuthToken, "no-such-node")));

        await Tenant.ReadAsync(
            await secondApi.PostAsJsonAsync($"/api/nodes/{second}/deregister", new { reason = "scenario test" }), "deregister");
        guests = await GuestsAsync(first, Proof(store.AuthToken, first));
        Assert.Contains(store.PeerId, guests!);
        Assert.DoesNotContain(other.PeerId, guests!);
        Assert.DoesNotContain(otherDht.PeerId, guests!);

        await Tenant.ReadAsync(
            await firstApi.PostAsJsonAsync($"/api/nodes/{first}/deregister", new { reason = "scenario test" }), "deregister");
    }

    private static string Proof(string secret, string nodeId) => Convert.ToBase64String(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{nodeId}:vm-of-the-store")));

    /// <summary>The list, or null if it was refused.</summary>
    private async Task<List<string>?> GuestsAsync(string nodeId, string? proof)
    {
        using var api = _stack.NewClient();
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"/api/blockstore/guests?nodeId={nodeId}&vmId=vm-of-the-store");
        if (proof != null) request.Headers.Add("X-BlockStore-Token", proof);
        using var response = await api.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("peerIds").EnumerateArray().Select(id => id.GetString()!).ToList();
    }

    private static async Task AllocateStorageAsync(HttpClient api, string nodeId, double share)
    {
        await Tenant.ReadAsync(
            await api.PostAsJsonAsync($"/api/nodes/{nodeId}/allocate", new { storagePercent = share }), "allocation");
        await HeartbeatAsync(api, nodeId);
    }

    private static async Task HeartbeatAsync(HttpClient api, string nodeId) =>
        await Tenant.ReadAsync(
            await api.PostAsJsonAsync($"/api/nodes/{nodeId}/heartbeat",
                new { nodeId, metrics = new { timestamp = DateTime.UtcNow }, schedulingConfigVersion = 0 }),
            "heartbeat");

    private static async Task<BlockStoreObligationState> StateAsync(HttpClient api) =>
        (await api.GetFromJsonAsync<BlockStoreObligationState>("/api/nodes/me/obligations/blockstore/state", Stack.Json))!;
}
