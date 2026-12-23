using System.Net.Http.Json;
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
