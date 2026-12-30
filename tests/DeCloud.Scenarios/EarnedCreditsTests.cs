using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Credits that a customer got as a gift only pay DeCloud's own nodes: those registered with the
/// company wallet or the administrator's. On any other node, or with a paid template, somebody
/// could pay themselves with them and withdraw the money.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "billing")]
public sealed class EarnedCreditsTests(Stack stack)
{
    private const string OnlyOwnNodes = "Earned credits only pay for VMs on DeCloud's own nodes";
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task Earned_credits_only_pay_decloud_itself()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(stack, 0.00002m);
        await SimNodes.AddEarnedCreditsAsync(tenant.Address, 5m, "GitHub account connected");
        Assert.Equal(5.00002m, await tenant.GetBalanceAsync());
        var row = (await tenant.GetPurchasesAsync()).Single(p => p.GetProperty("credits").GetDecimal() == 5m);
        Assert.Equal("GitHub account connected", row.GetProperty("text").GetString());

        using var api = tenant.Api();
        async Task<string> RefusedAsync(string path, object request)
        {
            var answer = await api.PostAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            return await answer.Content.ReadAsStringAsync();
        }

        // Neither of the two nodes is DeCloud's own.
        var nodes = (await Tenant.ReadAsync(await api.GetAsync("/api/nodes/search"), "nodes")).GetProperty("data")
            .EnumerateArray().Select(n => n.GetProperty("nodeId").GetString()!).ToList();
        foreach (var node in nodes) Assert.Contains(OnlyOwnNodes, await RefusedAsync("/api/vms", Vm(node)));

        var refused = await Assert.ThrowsAnyAsync<Exception>(tenant.CreateSmallVmAsync);
        Assert.Contains("None of DeCloud's own nodes can take this now", refused.Message);

        var wallet = Tenant.NodeOwners(stack)[0].Address;
        var own = wallet == await tenant.GetNodeWalletAsync(nodes[0]) ? nodes[0] : nodes[1];
        var outside = nodes.Single(n => n != own);
        try
        {
            await SimNodes.ChangeNodeWalletAsync(stack, own, Tenant.Company(stack).Address);

            // Without a choice of node, it lands there. With the other one chosen, it is refused.
            var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4, replicationFactor: 1);
            var vm = await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
            Assert.Equal(own, vm.GetProperty("nodeId").GetString());
            Assert.Contains(OnlyOwnNodes, await RefusedAsync("/api/vms", Vm(outside)));
            // The page shows that rule in words.
            Assert.Contains("node.platformOwned", await RefusedAsync($"/api/vms/{vmId}/migration", new { nodeId = outside, constraints = NoRules }));

            // Nor do they pay for a template, whose author could be the customer.
            var author = await Tenant.ReadyWithCreditsAsync(stack, 0.0001m);
            var templateId = await author.PublishTemplateAsync(price: 1m);
            Assert.Contains(OnlyOwnNodes, await RefusedAsync($"/api/marketplace/templates/{templateId}/deploy", new { vmName = "earned" }));

            // The nodes are told to keep its copy only where this node is.
            using (var node = stack.NewClient(await SimNodes.TokenAsync(SimNodes.Containers[0])))
            {
                var store = await BlockStoreShareTests.StateAsync(node);
                var list = await new BlockStoreShareTests(stack).GuestListAsync(own, BlockStoreShareTests.Proof(store.AuthToken, own));
                var here = list.GetProperty("stores").EnumerateArray().Single(s => s.GetProperty("peerId").GetString() == store.PeerId);
                var guest = list.GetProperty("vms").EnumerateArray().Single(v => v.GetProperty("vmId").GetString() == vmId);
                Assert.Equal([here.GetProperty("place").GetInt32()], guest.GetProperty("places").EnumerateArray().Select(p => p.GetInt32()));
            }

            // The simulated ones don't follow that list: the other node keeps a copy anyway. Earned
            // credits pay for the VM, but not for that. With the few bought ones used up, it stops.
            await tenant.WaitForVmAsync(vmId, VmStatus.Stopped, TimeSpan.FromMinutes(5));
            var charges = await tenant.GetUsageAsync(vmId);
            Assert.InRange(charges.Where(IsForCopies).Sum(Cost), 0m, 0.00002m);
            Assert.InRange(charges.Where(c => !IsForCopies(c)).Sum(Cost), 0.0001m, 5m);
            Assert.Single(await tenant.NoticesAboutAsync("Your bought credits ran out"));

            // Bought credits pay for everything, as always.
            await tenant.BuyCreditsAsync(5m);
            await Stack.Eventually("the credits", TimeSpan.FromSeconds(30), async () => await tenant.GetBalanceAsync() > 9m);
            await Tenant.ReadAsync(await tenant.TryStartVmAsync(vmId), "start VM");
            await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
            await Tenant.ReadAsync(await api.PostAsJsonAsync(
                $"/api/vms/{vmId}/migration", new { nodeId = outside, constraints = NoRules }), "move");
            await Stack.Eventually("the VM to be on the other node", VmTimeout, async () =>
                (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("nodeId").GetString() == outside);
            await Stack.Eventually("the other node to be paid", VmTimeout, async () =>
                (await tenant.GetUsageAsync(vmId)).Sum(Cost) > charges.Sum(Cost) + 0.0005m);
            await tenant.DeleteVmAsync(vmId);
        }
        finally
        {
            await SimNodes.ChangeNodeWalletAsync(stack, own, wallet);
        }
    }

    private static readonly object[] NoRules = [];

    private static bool IsForCopies(JsonElement charge) => charge.GetProperty("kind").GetString() == "StorageReward";

    private static decimal Cost(JsonElement charge) => charge.GetProperty("cost").GetDecimal();

    private static object Vm(string nodeId) => new
    {
        name = "earned", nodeId,
        spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30, replicationFactor = 0 },
    };
}
