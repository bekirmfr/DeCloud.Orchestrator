using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Nethereum.Signer;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A node's block store offers 5% of the storage the operator allocated to DeCloud,
/// at least 10 GB, and follows a later change of the allocation. Its identity must
/// survive that change. Played by a throwaway node, so the simulated ones are untouched.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "copies")]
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

        await EvaluateAsync(api);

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
        var (first, firstToken) = await new Operator(_stack).RegisterAsync();
        var (second, secondToken) = await new Operator(_stack).RegisterAsync();
        using var firstApi = _stack.NewClient(firstToken);
        using var secondApi = _stack.NewClient(secondToken);
        await EvaluateAsync(firstApi);
        await EvaluateAsync(secondApi);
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

    /// <summary>
    /// Each block store decides by itself which copies it keeps. This list tells it which VMs
    /// have copies, which store speaks for each, who shares an owner, and where a customer's
    /// rules on location and price allow copies.
    /// </summary>
    [Fact]
    public async Task Block_stores_learn_where_vms_run_and_where_their_copies_may_be()
    {
        // The simulated nodes are in the Netherlands. These two have the same owner and both call
        // from Germany (dev/countries.csv), so nobody knows where the second one is.
        var owner = EthECKey.GenerateKey();
        var (german, germanToken) = await new Operator(_stack, "DE", "eu-central", owner).RegisterAsync();
        var (french, frenchToken) = await new Operator(_stack, "FR", "eu-central", owner).RegisterAsync();
        using var germanApi = _stack.NewClient(germanToken);
        using var frenchApi = _stack.NewClient(frenchToken);
        await EvaluateAsync(germanApi);
        await EvaluateAsync(frenchApi);
        var germanStore = await StateAsync(germanApi);
        var frenchStore = await StateAsync(frenchApi);

        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var anywhere = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        var restricted = await tenant.CreateVmAsync(1, 1, 3,
            new { target = "node.country", @operator = "not_in", value = new[] { "DE" } },
            new { target = "node.locality.region", @operator = "neq", value = "eu-west" },
            new { target = "node.cpu.cores", @operator = "gte", value = 1 }); // says nothing about copies
        var onlyIn = await tenant.CreateVmAsync(1, 1, 1,
            new { target = "node.locality.country", @operator = "in", value = new[] { "DE", "FR", "NL" } });
        using (var dear = await germanApi.PatchAsJsonAsync("/api/nodes/me/pricing", new { storagePerGbPerHour = 0.002m }))
            dear.EnsureSuccessStatusCode();
        var notDear = await tenant.CreateVmAsync(1, 1, 1,
            new { target = "node.price.storage", @operator = "lte", value = 0.001 },
            new { target = "node.price.cpu", @operator = "lte", value = 1 }); // says nothing about copies
        var withoutCopies = await tenant.CreateSmallVmAsync();
        foreach (var vm in new[] { anywhere, restricted, onlyIn, notDear, withoutCopies })
            await tenant.WaitForVmAsync(vm, VmStatus.Running, TimeSpan.FromMinutes(3));

        var proof = Proof(germanStore.AuthToken, german);
        var list = await GuestListAsync(german, proof);
        Assert.True(list.GetProperty("storesConfirm").GetBoolean());
        var stores = list.GetProperty("stores").EnumerateArray().ToDictionary(s => s.GetProperty("peerId").GetString()!);
        int Of(string peerId, string what) => stores[peerId].GetProperty(what).GetInt32();
        JsonElement? Vm(string id) => list.GetProperty("vms").EnumerateArray()
            .Where(v => v.GetProperty("vmId").GetString() == id).Cast<JsonElement?>().SingleOrDefault();

        // The store of the node that runs the VM.
        var host = Vm(anywhere)!.Value.GetProperty("host").GetString()!;
        Assert.DoesNotContain(host, new[] { germanStore.PeerId, frenchStore.PeerId });
        Assert.Contains(host, stores.Keys);
        Assert.Equal(1, Vm(anywhere)!.Value.GetProperty("copies").GetInt32());
        Assert.Equal(3, Vm(restricted)!.Value.GetProperty("copies").GetInt32());
        Assert.Null(Vm(withoutCopies));

        Assert.Equal(Of(germanStore.PeerId, "owner"), Of(frenchStore.PeerId, "owner"));
        Assert.NotEqual(Of(germanStore.PeerId, "owner"), Of(host, "owner"));

        Assert.False(Vm(anywhere)!.Value.TryGetProperty("places", out _));
        List<int> Places(string id) => Vm(id)!.Value.GetProperty("places").EnumerateArray().Select(p => p.GetInt32()).ToList();
        var places = Places(restricted);
        Assert.DoesNotContain(Of(germanStore.PeerId, "place"), places);
        Assert.DoesNotContain(Of(frenchStore.PeerId, "place"), places);
        Assert.Contains(Of(host, "place"), places);
        places = Places(onlyIn);
        Assert.Contains(Of(germanStore.PeerId, "place"), places);
        Assert.DoesNotContain(Of(frenchStore.PeerId, "place"), places); // allowed there, but not confirmed
        Assert.Contains(Of(host, "place"), places);

        places = Places(notDear);
        Assert.DoesNotContain(Of(germanStore.PeerId, "place"), places);
        Assert.Contains(Of(frenchStore.PeerId, "place"), places);
        Assert.Contains(Of(host, "place"), places);

        // Only a VM that was really deleted is named as such.
        var asked = new[] { anywhere, restricted, "no-such-vm" };
        Assert.Empty((await DeletedAsync(german, proof, asked))!);
        await tenant.DeleteVmAsync(anywhere);
        await Stack.Eventually("the deletion to be reported", TimeSpan.FromMinutes(2),
            async () => (await DeletedAsync(german, proof, asked))!.SequenceEqual([anywhere]));
        list = await GuestListAsync(german, proof);
        Assert.Null(Vm(anywhere));
        Assert.NotNull(Vm(restricted));
        Assert.Null(await DeletedAsync(german, null, asked));
        Assert.Null(await DeletedAsync(french, proof, asked));

        await tenant.DeleteVmAsync(restricted);
        await tenant.DeleteVmAsync(onlyIn);
        await tenant.DeleteVmAsync(notDear);
        await tenant.DeleteVmAsync(withoutCopies);
        await Tenant.ReadAsync(
            await germanApi.PostAsJsonAsync($"/api/nodes/{german}/deregister", new { reason = "scenario test" }), "deregister");
        await Tenant.ReadAsync(
            await frenchApi.PostAsJsonAsync($"/api/nodes/{french}/deregister", new { reason = "scenario test" }), "deregister");
    }

    internal static async Task EvaluateAsync(HttpClient api)
    {
        await ProcessorTests.MeasureAsync(api, 4);
        (await api.PostAsJsonAsync("/api/nodes/me/evaluate", new HardwareInventory
        {
            Cpu = new CpuInfo { PhysicalCores = 4, LogicalCores = 8 },
            Memory = new MemoryInfo { TotalBytes = 16 * Gb },
            Storage = [new StorageInfo { DevicePath = "/dev/sda", MountPoint = "/", TotalBytes = 1000 * Gb }],
        })).EnsureSuccessStatusCode();
    }

    internal static string Proof(string secret, string nodeId) => Convert.ToBase64String(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{nodeId}:vm-of-the-store")));

    /// <summary>Whom the store may connect to, or null if it was refused.</summary>
    private async Task<List<string>?> GuestsAsync(string nodeId, string? proof) =>
        Strings(await AskAsync(HttpMethod.Get, "guests", nodeId, proof), "peerIds");

    internal async Task<JsonElement> GuestListAsync(string nodeId, string proof) =>
        (await AskAsync(HttpMethod.Get, "guests", nodeId, proof))!.Value;

    /// <summary>Those of the VMs that were deleted, or null if it was refused.</summary>
    private async Task<List<string>?> DeletedAsync(string nodeId, string? proof, string[] vmIds) =>
        Strings(await AskAsync(HttpMethod.Post, "deleted-vms", nodeId, proof, vmIds), "vmIds");

    private static List<string>? Strings(JsonElement? answer, string name) =>
        answer?.GetProperty(name).EnumerateArray().Select(id => id.GetString()!).ToList();

    /// <summary>Asks as a block store does. Null if it was refused.</summary>
    private async Task<JsonElement?> AskAsync(
        HttpMethod method, string what, string nodeId, string? proof, object? body = null)
    {
        using var api = _stack.NewClient();
        using var request = new HttpRequestMessage(method,
            $"/api/blockstore/{what}?nodeId={nodeId}&vmId=vm-of-the-store");
        if (body != null) request.Content = JsonContent.Create(body);
        if (proof != null) request.Headers.Add("X-BlockStore-Token", proof);
        using var response = await api.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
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

    internal static async Task<BlockStoreObligationState> StateAsync(HttpClient api) =>
        (await api.GetFromJsonAsync<BlockStoreObligationState>("/api/nodes/me/obligations/blockstore/state", Stack.Json))!;
}
