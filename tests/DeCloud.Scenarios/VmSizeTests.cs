using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Another size and other placement rules for a running VM. That the system inside the VM really
/// gets them is for the network lab (dev/lab).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "migration")]
public sealed class VmSizeTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private static readonly object NotInNorthKorea = new { target = "node.locality.country", @operator = "not_in", value = new[] { "KP" } };
    private static readonly object NotHere = new { target = "node.locality.country", @operator = "not_in", value = new[] { "NL" } };

    private readonly Stack _stack;
    public VmSizeTests(Stack stack) => _stack = stack;

    private static object Size(int cores, int memoryGb, int diskGb) =>
        new { virtualCpuCores = cores, memoryBytes = memoryGb * Gb, diskBytes = diskGb * Gb };

    [Fact]
    public async Task A_vm_gets_new_rules_and_a_new_size_on_its_node_and_another_one_on_the_way_to_the_next()
    {
        var (tenant, vmId) = await RunningVmAsync();
        using var api = tenant.Api();
        var vm = await VmAsync(tenant, vmId);
        var node = vm.GetProperty("nodeId").GetString()!;
        var startedAt = vm.GetProperty("startedAt").GetString();

        // Rules that its node keeps: written down, and nothing happens to the VM.
        await ApplyAsync(api, vmId, new { constraints = new[] { NotInNorthKorea }, nodeId = node });
        vm = await VmAsync(tenant, vmId);
        Assert.Single(vm.GetProperty("spec").GetProperty("constraints").EnumerateArray());
        Assert.False(vm.TryGetProperty("move", out _));
        Assert.Equal(startedAt, vm.GetProperty("startedAt").GetString());

        // Rules that it breaks: the VM can't stay, and the owner is told why.
        var options = await OptionsAsync(api, vmId, new { constraints = new[] { NotHere } });
        Assert.Contains("node.locality.country", options.GetProperty("ownNodeRejection").GetString());
        await AssertRefusedAsync(api, vmId, new { constraints = new[] { NotHere }, nodeId = node }, "NODE_REJECTED");

        await AssertRefusedAsync(api, vmId, new { nodeId = node, size = Size(1, 1, 5) }, "INVALID_SIZE"); // smaller disk
        await AssertRefusedAsync(api, vmId, new { nodeId = node, size = Size(1, 500, 10) }, "NODE_REJECTED"); // no room

        // A new size on the same node.
        var bigger = new { constraints = new[] { NotInNorthKorea }, nodeId = node, size = Size(2, 2, 12) };
        options = await OptionsAsync(api, vmId, bigger);
        Assert.True(options.GetProperty("newSize").GetBoolean());
        var price = options.GetProperty("ownNode").GetProperty("hourlyRate").GetDecimal();
        Assert.True(price > options.GetProperty("currentHourlyRate").GetDecimal());
        await ApplyAsync(api, vmId, bigger);
        Assert.True((await VmAsync(tenant, vmId)).GetProperty("move").GetProperty("staysOnNode").GetBoolean());
        vm = await WaitUntilDoneAsync(tenant, vmId);
        AssertHas(vm, 2, 2, 12, node);
        Assert.Equal(price, Price(vm));
        Assert.Single(vm.GetProperty("spec").GetProperty("constraints").EnumerateArray());
        Assert.NotEqual(startedAt, vm.GetProperty("startedAt").GetString());

        // And less again, together with a move.
        var other = Assert.Single(options.GetProperty("nodes").EnumerateArray().ToList()).GetProperty("nodeId").GetString()!;
        await ApplyAsync(api, vmId, new { nodeId = other, size = Size(1, 1, 14) });
        vm = await WaitUntilDoneAsync(tenant, vmId);
        AssertHas(vm, 1, 1, 14, other);
        Assert.True(Price(vm) < price);

        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_vm_that_does_not_start_with_its_new_size_runs_again_with_the_old_one()
    {
        var (tenant, vmId) = await RunningVmAsync();
        using var api = tenant.Api();
        var before = await VmAsync(tenant, vmId);
        var node = before.GetProperty("nodeId").GetString()!;

        await ApplyAsync(api, vmId, new { nodeId = node, size = Size(3, 2, 12) }); // dev/compose.yml: no VM starts with 3 cores

        var vm = await WaitUntilDoneAsync(tenant, vmId);
        AssertHas(vm, 1, 1, 10, node);
        Assert.Equal(Price(before), Price(vm));
        Assert.Contains("didn't start with its new size (", vm.GetProperty("messages").ToString().Replace("\\u0027", "'"));
        await tenant.DeleteVmAsync(vmId);
    }

    private async Task<(Tenant Tenant, string VmId)> RunningVmAsync()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync();
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, Timeout);
        return (tenant, vmId);
    }

    private static async Task<JsonElement> VmAsync(Tenant tenant, string vmId) => (await tenant.GetVmAsync(vmId)).GetProperty("vm");

    private static decimal Price(JsonElement vm) => vm.GetProperty("billingInfo").GetProperty("hourlyRateCrypto").GetDecimal();

    private static async Task<JsonElement> OptionsAsync(HttpClient api, string vmId, object request) =>
        (await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/migration/options", request), "options")).GetProperty("data");

    private static async Task ApplyAsync(HttpClient api, string vmId, object request) =>
        await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/migration", request), "apply");

    private static async Task AssertRefusedAsync(HttpClient api, string vmId, object request, string code)
    {
        using var answer = await api.PostAsJsonAsync($"/api/vms/{vmId}/migration", request);
        Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
        Assert.Contains(code, await answer.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> WaitUntilDoneAsync(Tenant tenant, string vmId)
    {
        JsonElement vm = default;
        await Stack.Eventually("the change to be over and the VM to run", Timeout, async () =>
        {
            vm = await VmAsync(tenant, vmId);
            return !vm.TryGetProperty("move", out _) && vm.GetProperty("status").GetInt32() == (int)VmStatus.Running;
        });
        return vm;
    }

    private static void AssertHas(JsonElement vm, int cores, int memoryGb, int diskGb, string nodeId)
    {
        var spec = vm.GetProperty("spec");
        Assert.Equal((cores, memoryGb * Gb, diskGb * Gb, nodeId), (spec.GetProperty("virtualCpuCores").GetInt32(),
            spec.GetProperty("memoryBytes").GetInt64(), spec.GetProperty("diskBytes").GetInt64(), vm.GetProperty("nodeId").GetString()));
    }
}
