using System.Net;
using System.Net.Http.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A node token works only while it is the node's current one. Registering again
/// issues a new token and must retire every earlier one; deregistering must retire
/// the last one. Played by a throwaway operator talking to the API directly, the
/// way `decloud register` and the agent do, so the simulated nodes are untouched.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class NodeTokenTests
{
    private readonly Stack _stack;
    public NodeTokenTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task Registering_again_retires_the_old_token_and_deregistering_retires_the_last()
    {
        var op = new Operator(_stack);

        var (nodeId, first) = await op.RegisterAsync();
        Assert.Equal(HttpStatusCode.OK, await op.WhoAmIAsync(first));

        var (sameNodeId, second) = await op.RegisterAsync();
        Assert.Equal(nodeId, sameNodeId);
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.Unauthorized, await op.WhoAmIAsync(first));
        Assert.Equal(HttpStatusCode.OK, await op.WhoAmIAsync(second));

        using (var api = _stack.NewClient(second))
            await Tenant.ReadAsync(
                await api.PostAsJsonAsync($"/api/nodes/{nodeId}/deregister", new { reason = "scenario test" }),
                "deregister");
        Assert.Equal(HttpStatusCode.Unauthorized, await op.WhoAmIAsync(second));
    }

    /// <summary>
    /// The block list of a VM is used to recover it and to bill its copies, so only the
    /// node that hosts the VM may write it. That the host itself is accepted is covered by
    /// BillingTests.Copies_are_billed_as_confirmed_and_pay_the_node_that_holds_them.
    /// </summary>
    [Fact]
    public async Task Only_the_host_of_a_vm_can_report_its_blocks()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync();
        var vm = await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(2));

        // Everything a stranger could know, the host's node id included.
        var forged = new
        {
            vmId, nodeId = vm.GetProperty("nodeId").GetString(), rootCid = "forged", version = 1,
            changedBlockCids = new[] { "forged" }, blockCount = 1, blockSizeKb = 1024, totalBytes = 1048576,
        };
        async Task<HttpStatusCode> ReportAsync(string? token)
        {
            using var api = _stack.NewClient(token);
            return (await api.PostAsJsonAsync("/api/blockstore/manifest", forged)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await ReportAsync(token: null));
        Assert.Equal(HttpStatusCode.Forbidden, await ReportAsync(tenant.AccessToken));

        var otherNode = new Operator(_stack);
        var (otherNodeId, otherToken) = await otherNode.RegisterAsync();
        Assert.Equal(HttpStatusCode.Forbidden, await ReportAsync(otherToken));

        using (var api = _stack.NewClient(otherToken))
            await Tenant.ReadAsync(
                await api.PostAsJsonAsync($"/api/nodes/{otherNodeId}/deregister", new { reason = "scenario test" }),
                "deregister");
        await tenant.DeleteVmAsync(vmId);
    }
}
