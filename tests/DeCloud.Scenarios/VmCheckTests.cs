using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// "Check this VM". These tests do the part of the program in the VM themselves, honestly and not;
/// the program has its own tests in DeCloud.Builds.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class VmCheckTests(Stack stack)
{
    private const long Gb = 1L << 30;

    [Fact]
    public async Task The_owner_sees_what_the_VM_got_and_the_admin_sees_nodes_with_low_results()
    {
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        var vmId = await owner.CreateSmallVmAsync();
        var vm = await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        var nodeId = vm.GetProperty("nodeId").GetString()!;
        using var api = owner.Api();
        using var inVm = stack.NewClient();
        var admin = Tenant.Admin(stack);
        await admin.SignInAsync();
        using var adminApi = admin.Api();

        // Nobody else can test it, not even an administrator.
        var stranger = new Tenant(stack);
        await stranger.SignInAsync();
        using var strangerApi = stranger.Api();
        foreach (var other in new[] { strangerApi, adminApi })
            Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/vms/{vmId}/check", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await inVm.PostAsync($"/api/vms/{vmId}/check", null)).StatusCode);

        // All is well.
        var code = await NewCodeAsync(api, vmId);
        await ProcessorAsync(inVm, code);
        Assert.Equal(HttpStatusCode.OK, (await FinishAsync(inVm, code, memoryBytes: Gb)).StatusCode);
        var check = await CheckAsync(owner, vmId);
        Assert.True(check.GetProperty("processorPercent").GetInt32() > 0);
        Assert.Equal(Gb, check.GetProperty("rentedMemoryBytes").GetInt64());
        Assert.False(check.GetProperty("memoryLow").GetBoolean());
        // The code has done its work.
        Assert.Equal(HttpStatusCode.NotFound, (await inVm.PostAsync($"/api/vm-check/{code}/start", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await FinishAsync(inVm, code, memoryBytes: 1)).StatusCode);

        // Half of the memory. It takes the place of the result before, and shows on the node for the admin only.
        var lowBefore = await LowChecksAsync(adminApi, nodeId);
        if (check.GetProperty("processorLow").GetBoolean()) lowBefore--; // this VM, on a busy test machine
        code = await NewCodeAsync(api, vmId);
        await ProcessorAsync(inVm, code);
        Assert.Equal(HttpStatusCode.OK, (await FinishAsync(inVm, code, memoryBytes: Gb / 2)).StatusCode);
        Assert.True((await CheckAsync(owner, vmId)).GetProperty("memoryLow").GetBoolean());
        Assert.Equal(lowBefore + 1, await LowChecksAsync(adminApi, nodeId));
        Assert.Null(await LowChecksAsync(api, nodeId));

        await owner.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_result_needs_the_whole_calculation()
    {
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        var vmId = await owner.CreateSmallVmAsync();
        await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        using var api = owner.Api();
        using var inVm = stack.NewClient();

        Assert.Equal(HttpStatusCode.NotFound, (await inVm.PostAsync($"/api/vm-check/{new string('0', 32)}/start", null)).StatusCode);

        // A new code takes the place of the one before.
        var old = await NewCodeAsync(api, vmId);
        var code = await NewCodeAsync(api, vmId);
        Assert.Equal(HttpStatusCode.NotFound, (await inVm.PostAsync($"/api/vm-check/{old}/start", null)).StatusCode);

        // Without the calculation, and with invented numbers.
        Assert.Equal(HttpStatusCode.NotFound, (await FinishAsync(inVm, code, memoryBytes: Gb)).StatusCode);
        var step = await ProcessorTests.PlainAsync(await inVm.PostAsync($"/api/vm-check/{code}/start", null));
        var states = ProcessorTests.Work(step);
        foreach (var s in states) Random.Shared.NextBytes(s);
        Assert.Equal(HttpStatusCode.BadRequest, (await inVm.PostAsJsonAsync($"/api/vm-check/{code}/processor", new { states })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await inVm.PostAsync($"/api/vm-check/{code}/clock", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await FinishAsync(inVm, code, memoryBytes: Gb)).StatusCode);
        Assert.False((await owner.GetVmAsync(vmId)).GetProperty("vm").TryGetProperty("lastCheck", out var none) && none.ValueKind != JsonValueKind.Null);

        // Three codes in ten minutes.
        await NewCodeAsync(api, vmId);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await api.PostAsync($"/api/vms/{vmId}/check", null)).StatusCode);

        await owner.DeleteVmAsync(vmId);
    }

    private static async Task<string> NewCodeAsync(HttpClient api, string vmId) =>
        (await Tenant.ReadAsync(await api.PostAsync($"/api/vms/{vmId}/check", null), "code")).GetProperty("data").GetProperty("code").GetString()!;

    private static async Task ProcessorAsync(HttpClient inVm, string code)
    {
        var step = await ProcessorTests.PlainAsync(await inVm.PostAsync($"/api/vm-check/{code}/start", null));
        while (!step.TryGetProperty("result", out _))
        {
            var states = ProcessorTests.Work(step);
            Assert.Equal(HttpStatusCode.OK, (await inVm.PostAsJsonAsync($"/api/vm-check/{code}/processor-done", new { fingerprint = ProcessorWork.Fingerprint(states) })).StatusCode);
            step = await ProcessorTests.PlainAsync(await inVm.PostAsJsonAsync($"/api/vm-check/{code}/processor", new { states }));
        }
        Assert.Equal(HttpStatusCode.OK, (await inVm.PostAsync($"/api/vm-check/{code}/clock", null)).StatusCode);
    }

    private static Task<HttpResponseMessage> FinishAsync(HttpClient inVm, string code, long memoryBytes) =>
        inVm.PostAsJsonAsync($"/api/vm-check/{code}/result", new
        {
            memoryBytes, memoryTestedBytes = memoryBytes / 2, memoryReadMilliseconds = 100, memoryDifferent = false,
            diskBytes = 10 * Gb, diskTestedBytes = Gb / 4, diskWriteMilliseconds = 1000, diskReadMilliseconds = 500,
        });

    private static async Task<JsonElement> CheckAsync(Tenant owner, string vmId) =>
        (await owner.GetVmAsync(vmId)).GetProperty("vm").GetProperty("lastCheck");

    private static async Task<int?> LowChecksAsync(HttpClient api, string nodeId)
    {
        var nodes = (await Tenant.ReadAsync(await api.GetAsync("/api/nodes"), "nodes")).GetProperty("data");
        var node = nodes.EnumerateArray().FirstOrDefault(n => n.GetProperty("id").GetString() == nodeId);
        return node.ValueKind == JsonValueKind.Object && node.TryGetProperty("lowVmChecks", out var low) && low.ValueKind == JsonValueKind.Number ? low.GetInt32() : null;
    }
}
