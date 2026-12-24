using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>Copies of a VM's disk on other nodes, which a lost VM is rebuilt from.</summary>
[Collection(StackCollection.Name)]
public sealed class ReplicationTests
{
    private readonly Stack _stack;
    public ReplicationTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_new_block_store_on_the_vms_own_node_does_not_cost_it_its_confirmed_copy()
    {
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the copy to be confirmed", TimeSpan.FromMinutes(3), () => IsConfirmedAsync(vmId));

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
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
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
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the copy to be confirmed", TimeSpan.FromMinutes(3), () => IsConfirmedAsync(vmId));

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

    private static async Task<JsonElement?> CopyProgressAsync(Tenant tenant, string vmId) =>
        (await tenant.GetVmAsync(vmId)).GetProperty("vm").TryGetProperty("copyProgress", out var found) ? found : null;

    private async Task<bool> IsConfirmedAsync(string vmId)
    {
        using var http = _stack.NewClient();
        return (await http.GetFromJsonAsync<JsonElement>($"/api/blockstore/audit/{vmId}"))
            .GetProperty("chunksWithSufficientProviders").GetInt32() > 0;
    }

    /// <summary>The container of the node that runs this VM.</summary>
    private static async Task<string> HostOfAsync(string vmId)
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
