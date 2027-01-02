using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Snapshots, from the customer's side: who gets them, what they cost, and what becomes of the
/// VM. The simulated nodes have no disks: that the files come back is for the network lab
/// (dev/lab, recipe snapshots).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "snapshots")]
public sealed class SnapshotTests(Stack stack)
{
    private const int Blocks = 2000; // Sim__VmDiskBlocks in dev/compose.yml
    private const decimal PerBlockHour = 0.000001m;

    [Fact]
    public async Task A_snapshot_costs_what_it_adds_and_outlives_its_vm()
    {
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        var vmId = await owner.CreateSmallVmAsync(); // without copies, so every block is the snapshot's
        await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        using var api = owner.Api();
        var snapshots = $"/api/vms/{vmId}/snapshots";

        // What the owner's wallet locked. The server can't read it and only keeps it.
        async Task SavePasswordAsync(string locked) => await Tenant.ReadAsync(
            await api.PostAsJsonAsync($"/api/vms/{vmId}/secure-password", new { encryptedPassword = locked }), "save the password");
        async Task<string?> SavedPasswordAsync(string id) => (await Tenant.ReadAsync(
            await api.GetAsync($"/api/vms/{id}/encrypted-password"), "saved password")).GetProperty("data").GetProperty("encryptedPassword").GetString();
        await SavePasswordAsync("the first");

        var first = await TakeAsync(api, vmId, "before the update");
        // One at a time: nobody pays for one that is not ready.
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsJsonAsync(snapshots, new { name = "too soon", copies = 1 })).StatusCode);
        var ready = await ReadyAsync(api, vmId, first);
        Assert.Equal(Blocks, ready.GetProperty("blocks").GetInt32());
        Assert.Equal(1, ready.GetProperty("copiesNow").GetInt32());
        Assert.Equal(Blocks * PerBlockHour, ready.GetProperty("perHour").GetDecimal());
        Assert.Single(await owner.NoticesAboutAsync("before the update"));

        // The same disk once more adds nothing.
        var second = await TakeAsync(api, vmId, "the same");
        Assert.Equal(0m, (await ReadyAsync(api, vmId, second)).GetProperty("perHour").GetDecimal());

        // Nobody else sees or uses them, not even an administrator.
        var stranger = new Tenant(stack);
        await stranger.SignInAsync();
        var admin = Tenant.Admin(stack);
        await admin.SignInAsync();
        foreach (var other in new[] { stranger, admin })
        {
            using var theirs = other.Api();
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.GetAsync(snapshots)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.PostAsJsonAsync(snapshots, new { name = "x", copies = 1 })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.DeleteAsync($"{snapshots}/{first}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.PostAsync($"{snapshots}/{first}/go-back", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.PostAsJsonAsync($"{snapshots}/{first}/vm", new { name = "x" })).StatusCode);
        }

        // Without the older one, the other pays for all of the blocks.
        await Tenant.ReadAsync(await api.DeleteAsync($"{snapshots}/{first}"), "delete the first snapshot");
        await Stack.Eventually("the second to take over the blocks", TimeSpan.FromMinutes(1), async () =>
            (await RowAsync(api, vmId, second))!.Value.GetProperty("perHour").GetDecimal() == Blocks * PerBlockHour);
        Assert.Null(await RowAsync(api, vmId, first));

        // The first was charged for until it was deleted, to the node that kept it.
        var vm = (await owner.GetVmAsync(vmId)).GetProperty("vm");
        var charges = (await owner.GetUsageAsync(vmId)).Where(u => u.GetProperty("kind").GetString() == "Snapshot").ToList();
        Assert.NotEmpty(charges);
        Assert.All(charges, c => Assert.True(c.GetProperty("cost").GetDecimal() > 0m));
        var bill = (await owner.GetStatisticsAsync("spending")).Single(r => r.GetProperty("vmId").GetString() == vmId);
        Assert.True(bill.GetProperty("snapshots").GetDecimal() > 0m);
        Assert.Equal(0m, bill.GetProperty("resources").GetProperty("replication").GetDecimal());

        // Going back: the VM is off for a moment and runs again on its node.
        await SavePasswordAsync("changed after the snapshot");
        await Tenant.ReadAsync(await api.PostAsync($"{snapshots}/{second}/go-back", null), "go back");
        Assert.Equal(HttpStatusCode.Conflict, (await api.DeleteAsync($"{snapshots}/{second}")).StatusCode);
        await Stack.Eventually("the VM to have gone back", TimeSpan.FromMinutes(3), async () =>
            (await owner.GetVmAsync(vmId)).GetProperty("vm").GetProperty("messages").EnumerateArray()
                .Any(m => m.GetProperty("text").GetString()!.StartsWith("The VM went back to the snapshot", StringComparison.Ordinal)));
        var back = await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(1));
        Assert.Equal(vm.GetProperty("nodeId").GetString(), back.GetProperty("nodeId").GetString());

        Assert.Equal("the first", await SavedPasswordAsync(vmId)); // as on the disk that it has again
        await SavePasswordAsync("changed once more");

        // The snapshot stays when its VM is deleted, and a new VM can be made from it.
        await owner.DeleteVmAsync(vmId);
        await Stack.Eventually("the deleted VM to be listed for its snapshot", TimeSpan.FromMinutes(1), async () =>
            (await Tenant.ReadAsync(await api.GetAsync("/api/vms/deleted-with-snapshots"), "deleted VMs")).GetProperty("data")
                .EnumerateArray().Any(d => d.GetProperty("id").GetString() == vmId));
        var made = await Tenant.ReadAsync(await api.PostAsJsonAsync($"{snapshots}/{second}/vm", new { name = "from-a-snapshot" }), "new VM");
        var newId = made.GetProperty("data").GetString()!;
        Assert.NotEqual(vmId, newId);
        var copy = await owner.WaitForVmAsync(newId, VmStatus.Running, TimeSpan.FromMinutes(3));
        Assert.Equal("the first", await SavedPasswordAsync(newId));
        Assert.Equal(vm.GetProperty("spec").GetProperty("diskBytes").GetInt64(), copy.GetProperty("spec").GetProperty("diskBytes").GetInt64());

        await Tenant.ReadAsync(await api.DeleteAsync($"{snapshots}/{second}"), "delete the second snapshot");
        await owner.DeleteVmAsync(newId);

        // The node that kept it is paid on the chain, under replication (Parts[5]).
        await stack.EventuallySettled("the snapshots' charges to be settled", TimeSpan.FromMinutes(2), async () =>
            (charges = (await owner.GetUsageAsync(vmId)).Where(u => u.GetProperty("kind").GetString() == "Snapshot").ToList())
                .All(u => u.GetProperty("settled").GetBoolean()));
        Assert.True(charges.Count >= 2, "the second snapshot was never charged for");
        var keeper = await owner.GetNodeWalletAsync(await owner.GetOtherNodeAsync(vm.GetProperty("nodeId").GetString()!));
        var paid = (await stack.GetAdditionsAsync()).Where(a => a.Payee.Equals(keeper, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.All(charges, c => Assert.Contains(paid, a =>
            a.TxHash == c.GetProperty("settlementTxHash").GetString() && a.Parts[5] > 0m));
    }

    [Fact]
    public async Task A_node_that_is_slow_to_begin_is_not_taken_for_one_that_was_interrupted()
    {
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        var vmId = await owner.CreateSmallVmAsync();
        await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        using var api = owner.Api();
        await ReadyAsync(api, vmId, await TakeAsync(api, vmId, "the VM has started"));
        var host = await ReplicationTests.HostOfAsync(vmId);

        // The orchestrator looks every 5 seconds how far a snapshot is. It must not ask the node
        // before the node has heard of it. If it does, either question can get there first: three times.
        for (var i = 1; i <= 3; i++)
        {
            await SimNodes.FreezeAsync(host, true);
            Task<string> taking;
            try
            {
                taking = TakeAsync(api, vmId, $"slow {i}");
                await Task.Delay(TimeSpan.FromSeconds(8));
            }
            finally
            {
                await SimNodes.FreezeAsync(host, false);
            }
            await ReadyAsync(api, vmId, await taking);
        }
        await owner.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task What_the_copies_of_a_vm_hold_already_costs_nothing_more()
    {
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        var vmId = await owner.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor: 1);
        await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the VM's copy", TimeSpan.FromMinutes(3), async () =>
            (await owner.GetVmAsync(vmId)).GetProperty("vm").GetProperty("lazysyncStatus").GetString() == "Protected");
        using var api = owner.Api();

        var id = await TakeAsync(api, vmId, "with copies");
        var ready = await ReadyAsync(api, vmId, id);
        Assert.Equal(0m, ready.GetProperty("perHour").GetDecimal());
        Assert.Equal(Blocks * PerBlockHour, ready.GetProperty("mostPerHour").GetDecimal());

        // The snapshot goes with the VM if its owner says so.
        await Tenant.ReadAsync(await api.DeleteAsync($"/api/vms/{vmId}?snapshots=true"), "delete the VM with its snapshots");
        Assert.Null(await RowAsync(api, vmId, id));
    }

    [Fact]
    public async Task Without_enough_credit_the_stores_never_keep_a_snapshot()
    {
        // Hardly more than the two minutes that a VM without copies must be paid for (0.0075 per hour).
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 0.0003m);
        var vmId = await owner.CreateSmallVmAsync();
        await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await owner.WaitForVmAsync(vmId, VmStatus.Stopped, TimeSpan.FromMinutes(6)); // the credit is used up
        using var api = owner.Api();
        // What is left, less than the smallest charge, would do for a small one. How big it is shows
        // only once the disk was read.
        using var taken = await api.PostAsJsonAsync($"/api/vms/{vmId}/snapshots", new { name = "for free", copies = 5 });
        var id = (await Tenant.ReadAsync(taken, "take a snapshot")).GetProperty("data").GetString()!;
        await Stack.Eventually("the snapshot to be given up", TimeSpan.FromMinutes(1), async () =>
            (await RowAsync(api, vmId, id))!.Value.GetProperty("state").GetString() == "Failed");
        Assert.Contains("credits to keep this", (await RowAsync(api, vmId, id))!.Value.GetProperty("error").GetString());
        await owner.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task Earned_credits_pay_for_snapshots_only_on_decloud_s_own_nodes()
    {
        var owner = new Tenant(stack);
        await owner.SignInAsync();
        await owner.AcceptTosAsync();
        await SimNodes.AddEarnedCreditsAsync(owner.Address, 5m, "GitHub account connected");
        using var api = owner.Api();
        var nodes = (await Tenant.ReadAsync(await api.GetAsync("/api/nodes/search"), "nodes")).GetProperty("data")
            .EnumerateArray().Select(n => n.GetProperty("nodeId").GetString()!).ToList();
        var wallets = new List<string>();
        var changed = new List<string>();
        foreach (var node in nodes) wallets.Add(await owner.GetNodeWalletAsync(node));
        try
        {
            foreach (var node in nodes)
            {
                await SimNodes.ChangeNodeWalletAsync(stack, node, Tenant.Company(stack).Address);
                changed.Add(node);
            }
            var vmId = await owner.CreateSmallVmAsync();
            var host = nodes.IndexOf((await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3))).GetProperty("nodeId").GetString()!);
            var id = await TakeAsync(api, vmId, "paid with earned credits");
            await ReadyAsync(api, vmId, id);
            await Task.Delay(TimeSpan.FromSeconds(5)); // some time to charge for
            await Tenant.ReadAsync(await api.DeleteAsync($"/api/vms/{vmId}/snapshots/{id}"), "delete the snapshot");
            Assert.Contains(await owner.GetUsageAsync(vmId), u => u.GetProperty("kind").GetString() == "Snapshot");

            // The only other node is somebody else's: they could be the customer.
            await SimNodes.ChangeNodeWalletAsync(stack, nodes[1 - host], wallets[1 - host]);
            changed.Remove(nodes[1 - host]);
            using var refused = await api.PostAsJsonAsync($"/api/vms/{vmId}/snapshots", new { name = "elsewhere", copies = 1 });
            Assert.False(refused.IsSuccessStatusCode);
            Assert.Contains("No other node that fits this VM", await refused.Content.ReadAsStringAsync());
            await owner.DeleteVmAsync(vmId);
        }
        finally
        {
            foreach (var node in changed) await SimNodes.ChangeNodeWalletAsync(stack, node, wallets[nodes.IndexOf(node)]);
        }
    }

    private static async Task<string> TakeAsync(HttpClient api, string vmId, string name)
    {
        string? id = null;
        // The Orchestrator calls a VM running once it is made; its node refuses until it has started.
        await Stack.Eventually("the VM to have started", TimeSpan.FromMinutes(1), async () =>
        {
            using var answer = await api.PostAsJsonAsync($"/api/vms/{vmId}/snapshots", new { name, copies = 1 });
            if (answer.StatusCode == HttpStatusCode.Conflict) return false;
            id = (await Tenant.ReadAsync(answer, "take a snapshot")).GetProperty("data").GetString();
            return true;
        });
        return id!;
    }

    private static async Task<JsonElement> ReadyAsync(HttpClient api, string vmId, string id)
    {
        JsonElement? row = null;
        await Stack.Eventually("the snapshot to be ready", TimeSpan.FromMinutes(2), async () =>
        {
            row = await RowAsync(api, vmId, id);
            Assert.NotEqual("Failed", row!.Value.GetProperty("state").GetString());
            return row.Value.GetProperty("state").GetString() == "Ready";
        });
        return row!.Value;
    }

    private static async Task<JsonElement?> RowAsync(HttpClient api, string vmId, string id) =>
        (await Tenant.ReadAsync(await api.GetAsync($"/api/vms/{vmId}/snapshots"), "snapshots")).GetProperty("data").GetProperty("snapshots")
            .EnumerateArray().Where(s => s.GetProperty("id").GetString() == id).Select(s => (JsonElement?)s).SingleOrDefault();
}
