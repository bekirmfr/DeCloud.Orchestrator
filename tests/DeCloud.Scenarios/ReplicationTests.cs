using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>Copies of a VM's disk on other nodes, which a lost VM is rebuilt from.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "copies")]
public sealed class ReplicationTests
{
    private readonly Stack _stack;
    public ReplicationTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_new_block_store_on_the_vms_own_node_does_not_cost_it_its_confirmed_copy()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the copy to be confirmed", TimeSpan.FromMinutes(3), () => IsConfirmedAsync(vmId));

        // Its owner sees which version the copies hold.
        var versions = (await tenant.GetVmAsync(vmId)).GetProperty("copies");
        Assert.InRange(versions.GetProperty("complete").GetInt32(), 1, versions.GetProperty("newest").GetInt32());

        // The block store next to the VM is lost. The node sets up a new, empty one,
        // which signs in to the orchestrator. The copy on the other node is untouched.
        var host = await HostOfAsync(vmId);
        var oldStore = await LoseBlockStoreAsync(host);

        // The orchestrator looks for copies every 10 s here, so a dropped confirmation comes
        // back soon. Watch without a break until the new store has been running for a while
        // (it signs in within seconds).
        using var stop = new CancellationTokenSource();
        var watch = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                Assert.True(await IsConfirmedAsync(vmId), "the confirmed copy was dropped");
                await Task.Delay(50);
            }
        });
        await Stack.Eventually("the node to run a new block store", TimeSpan.FromMinutes(4), async () =>
            watch.IsCompleted || (await BlockStoreIdAsync(host) is { } id && id != oldStore));
        await Task.WhenAny(watch, Task.Delay(TimeSpan.FromSeconds(20)));
        stop.Cancel();
        await watch;

        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_copy_lost_with_its_block_store_is_no_longer_confirmed()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the copy to be confirmed", TimeSpan.FromMinutes(3), () => IsConfirmedAsync(vmId));

        // The block store with the only copy is replaced by an empty one. The DHT still
        // names it as a holder of every block.
        var host = await HostOfAsync(vmId);
        await LoseBlockStoreAsync(SimNodes.Containers.Single(c => c != host));

        await Stack.Eventually("the lost copy to be noticed", TimeSpan.FromMinutes(4),
            async () => !await IsConfirmedAsync(vmId));

        // Until the new copy is complete, the owner sees how far it is.
        var progress = await CopyProgressAsync(tenant, vmId);
        Assert.NotNull(progress);
        Assert.InRange(progress.Value.GetProperty("copied").GetInt32(), 0, progress.Value.GetProperty("total").GetInt32() - 1);

        await Stack.Eventually("the new copy to be confirmed", TimeSpan.FromMinutes(4), () => IsConfirmedAsync(vmId));
        await Stack.Eventually("the progress to end with it", TimeSpan.FromMinutes(1),
            async () => await CopyProgressAsync(tenant, vmId) == null);

        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_holder_that_does_not_answer_does_not_count_as_no_copies()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the copy to be confirmed", TimeSpan.FromMinutes(3), () => IsConfirmedAsync(vmId));
        // A count from while it was still being copied stays until the next one.
        await Stack.Eventually("the progress to end with it", TimeSpan.FromMinutes(1),
            async () => await CopyProgressAsync(tenant, vmId) == null);

        var host = await HostOfAsync(vmId);
        var holder = SimNodes.Containers.Single(c => c != host);
        await SimNodes.FreezeAsync(holder, true);
        try
        {
            JsonElement? progress = null;
            await Stack.Eventually("the silence to be noticed", TimeSpan.FromSeconds(100),
                async () => (progress = await CopyProgressAsync(tenant, vmId)) != null);
            Assert.True(progress!.Value.GetProperty("holderSilent").GetBoolean());
            Assert.True(progress.Value.GetProperty("copied").GetInt32() > 0, "the last known count was dropped");
        }
        finally
        {
            await SimNodes.FreezeAsync(holder, false);
        }
        await Stack.Eventually("the full copy to be seen again", TimeSpan.FromMinutes(3),
            async () => await CopyProgressAsync(tenant, vmId) == null);

        await tenant.DeleteVmAsync(vmId);
    }

    /// <summary>
    /// The nodes copy and count by themselves while the orchestrator is away. If the VM's own
    /// node is lost in that time too, the orchestrator must learn of the newest copy from the
    /// node that has it, and not rebuild the VM from the older one that it knows itself.
    /// </summary>
    [Fact]
    public async Task A_lost_vm_is_rebuilt_from_a_copy_that_was_completed_while_the_orchestrator_was_away()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the copy to be confirmed", TimeSpan.FromMinutes(3), () => IsConfirmedAsync(vmId));
        var known = await VersionAsync(vmId);

        var host = await HostOfAsync(vmId);
        var lostNode = await NodeIdAsync(tenant, vmId);
        var owner = Tenant.NodeOwners(_stack)[Array.IndexOf(SimNodes.Containers, host)];
        await owner.SignInAsync();
        // The customer has to hear that this is what they pay from then on.
        await SimNodes.SetPriceAsync(_stack, SimNodes.Containers.Single(c => c != host), new { cpuPerHour = 0.05m });
        await SimNodes.RunOrchestratorAsync(false);
        try
        {
            await SimNodes.ChangeDiskAsync(host, vmId);
            await Stack.Eventually("the stores to confirm the new version", TimeSpan.FromMinutes(2), async () =>
                (await SimNodes.LogAsync(host)).Contains($"v{known + 1} of VM {vmId} confirmed", StringComparison.Ordinal));
            await SimNodes.FreezeAsync(host, true);
        }
        finally
        {
            await SimNodes.RunOrchestratorAsync(true);
        }

        try
        {
            using var http = _stack.NewClient();
            await Stack.Eventually("the orchestrator to be back", TimeSpan.FromMinutes(1), async () =>
            {
                try { return (await http.GetAsync("/health")).IsSuccessStatusCode; }
                catch (HttpRequestException) { return false; }
            });
            await Stack.Eventually("the other node to report the new version", TimeSpan.FromMinutes(1),
                async () => await VersionAsync(vmId) == known + 1 && await IsConfirmedAsync(vmId));

            // A lost node gets five minutes to come back.
            await Stack.Eventually("the VM to run on the other node", TimeSpan.FromMinutes(8), async () =>
                await NodeIdAsync(tenant, vmId) != lostNode &&
                (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("status").GetInt32() == (int)VmStatus.Running);
            var messages = (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("messages").EnumerateArray()
                .Select(m => m.GetProperty("text").GetString()!).ToList();
            Assert.Contains(messages, m => m.Contains($"confirmedV={known + 1},", StringComparison.Ordinal));
            await Stack.Eventually("the customer's notice", TimeSpan.FromSeconds(30), async () =>
                (await tenant.NoticesAboutAsync("was rebuilt from its copy")).Count == 1);
            Assert.Single(await tenant.NoticesAboutAsync("because the new node has other prices"));
            await Stack.Eventually("the node owner's notice", TimeSpan.FromMinutes(2), async () =>
                (await owner.NoticesAboutAsync("is offline")).Count == 1);
        }
        finally
        {
            await SimNodes.FreezeAsync(host, false);
            await SimNodes.SetPricesAsync(_stack, new { });
        }

        await Stack.Eventually("the node owner's notice that it is back", TimeSpan.FromMinutes(3), async () =>
            (await owner.NoticesAboutAsync("is online again")).Count == 1);
        Assert.Single(await owner.NoticesAboutAsync("is offline"));

        // Back in use for the other tests, and with it a second place for the copy.
        await Stack.Eventually("the copy to be confirmed again", TimeSpan.FromMinutes(4), () => IsConfirmedAsync(vmId));
        await tenant.DeleteVmAsync(vmId);
    }

    /// <summary>
    /// Every node may report about every VM, so what it reports must be signed by the store on
    /// the VM's own node.
    /// </summary>
    [Fact]
    public async Task Only_the_vms_own_block_store_can_confirm_its_copies()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the copy to be confirmed", TimeSpan.FromMinutes(3), () => IsConfirmedAsync(vmId));
        var known = await VersionAsync(vmId);

        // A registered node with a store of its own, which knows all that a store is told.
        var (nodeId, token) = await new Operator(_stack).RegisterAsync();
        using var api = _stack.NewClient(token);
        await BlockStoreShareTests.EvaluateAsync(api);
        var store = await BlockStoreShareTests.StateAsync(api);
        var guests = await new BlockStoreShareTests(_stack).GuestListAsync(nodeId, BlockStoreShareTests.Proof(store.AuthToken, nodeId));
        var vmHost = guests.GetProperty("vms").EnumerateArray()
            .Single(v => v.GetProperty("vmId").GetString() == vmId).GetProperty("host").GetString()!;
        Assert.NotEqual(store.PeerId, vmHost);

        foreach (var host in new[] { store.PeerId, vmHost })
        {
            var statement = JsonSerializer.SerializeToUtf8Bytes(new
            {
                vmId, version = known + 10, copies = 1, blocks = 1, lists = new[] { "bafkreia" }, blockSizeKb = 1024,
                totalBytes = 1048576, holders = new Dictionary<string, int> { [store.PeerId] = 2 }, host, countedAt = DateTime.UtcNow,
            });
            byte[] message = [.. "decloud: copies confirmed\n"u8, .. statement];
            var signer = new Ed25519Signer();
            signer.Init(true, new Ed25519PrivateKeyParameters(Convert.FromBase64String(store.Ed25519PrivateKeyBase64)));
            signer.BlockUpdate(message, 0, message.Length);
            using var response = await api.PostAsJsonAsync("/api/blockstore/confirmations", new
            {
                confirmations = new Dictionary<string, object> { [vmId] = new { statement, signature = signer.GenerateSignature() } },
            });
            var answer = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(0, answer.GetProperty("missingLists").GetArrayLength()); // an accepted one would need its list
        }
        Assert.Equal(known, await VersionAsync(vmId));

        using var tenantApi = tenant.Api();
        Assert.Equal(HttpStatusCode.Forbidden,
            (await tenantApi.PostAsJsonAsync("/api/blockstore/confirmations", new { confirmations = new { } })).StatusCode);

        await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/nodes/{nodeId}/deregister", new { reason = "scenario test" }), "deregister");
        await tenant.DeleteVmAsync(vmId);
    }

    private async Task<int> VersionAsync(string vmId)
    {
        using var http = _stack.NewClient();
        return (await http.GetFromJsonAsync<JsonElement>($"/api/blockstore/audit/{vmId}")).GetProperty("version").GetInt32();
    }

    private static async Task<string?> NodeIdAsync(Tenant tenant, string vmId) =>
        (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("nodeId").GetString();

    private static async Task<JsonElement?> CopyProgressAsync(Tenant tenant, string vmId) =>
        (await tenant.GetVmAsync(vmId)).GetProperty("vm").TryGetProperty("copyProgress", out var found) ? found : null;

    private Task<bool> IsConfirmedAsync(string vmId) => IsConfirmedAsync(_stack, vmId);

    internal static async Task<bool> IsConfirmedAsync(Stack stack, string vmId)
    {
        using var http = stack.NewClient();
        return (await http.GetFromJsonAsync<JsonElement>($"/api/blockstore/audit/{vmId}"))
            .GetProperty("chunksWithSufficientProviders").GetInt32() > 0;
    }

    /// <summary>The container of the node that runs this VM.</summary>
    internal static async Task<string> HostOfAsync(string vmId)
    {
        foreach (var container in SimNodes.Containers)
            if (await SimNodes.CallAsync(container, "GET", $"/api/vms/{vmId}") != null) return container;
        throw new InvalidOperationException($"No node runs VM {vmId}");
    }

    /// <summary>Removes the block store VM of a node, which then sets up a new, empty one. Returns the old one's id.</summary>
    private static async Task<string> LoseBlockStoreAsync(string container)
    {
        var id = await BlockStoreIdAsync(container);
        Assert.NotNull(id);
        Assert.NotNull(await SimNodes.CallAsync(container, "DELETE", $"/api/vms/{id}"));
        return id;
    }

    /// <summary>The running block store VM of a node, or null while it has none.</summary>
    private static async Task<string?> BlockStoreIdAsync(string container)
    {
        var vms = await SimNodes.CallAsync(container, "GET", "/api/vms");
        Assert.NotNull(vms);
        return JsonDocument.Parse(vms).RootElement.EnumerateArray()
            .Where(v => v.GetProperty("spec").GetProperty("role").GetString() == nameof(VmRole.BlockStore) &&
                        v.GetProperty("status").GetInt32() == (int)VmStatus.Running)
            .Select(v => v.GetProperty("vmId").GetString())
            .FirstOrDefault();
    }
}
