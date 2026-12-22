using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A node that no longer has a VM (disk wiped, deleted by hand) says so when asked to
/// start it. Auto-resume must stop asking, and the VM must end up in a clear state.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class LostVmTests
{
    private const string LazysyncLost = "Lost"; // LazysyncStatus, served by name
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);

    // The sim nodes' own agent APIs, published on loopback by dev/compose.yml. This is
    // the operator-side API the node CLI uses; here it plays "the VM vanished".
    private static readonly string[] NodeApis =
        (Environment.GetEnvironmentVariable("DECLOUD_NODE_URLS") ?? "http://127.0.0.1:5101,http://127.0.0.1:5102")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private readonly Stack _stack;
    public LostVmTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_vm_its_node_no_longer_has_is_marked_lost_and_not_restarted_forever()
    {
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync(); // replicationFactor 0: no replica by design
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        // The VM disappears from its node behind the orchestrator's back.
        var deletedOn = 0;
        foreach (var nodeApi in NodeApis)
        {
            if (!new Uri(nodeApi).IsLoopback)
                throw new InvalidOperationException($"{nodeApi} is not on this machine; only the local stack's nodes may be used.");
            using var node = new HttpClient { BaseAddress = new Uri(nodeApi), Timeout = TimeSpan.FromSeconds(30) };
            if (!(await node.GetAsync($"/api/vms/{vmId}")).IsSuccessStatusCode) continue; // not on this node
            Assert.True((await node.DeleteAsync($"/api/vms/{vmId}")).IsSuccessStatusCode, $"delete on {nodeApi}");
            deletedOn++;
        }
        Assert.Equal(1, deletedOn);

        // The heartbeat shows it gone (Error), auto-resume asks the node to start it,
        // the node answers NOT_FOUND, and the VM is classified: no replica, so Lost.
        // Auto-resume starts two minutes after the orchestrator does, hence the timeout.
        JsonElement vm = default;
        await Stack.Eventually("the VM to be marked lost", TimeSpan.FromMinutes(4), async () =>
        {
            vm = (await tenant.GetVmAsync(vmId)).GetProperty("vm");
            return vm.GetProperty("lazysyncStatus").GetString() == LazysyncLost;
        });
        Assert.Equal((int)VmStatus.Error, vm.GetProperty("status").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, vm.GetProperty("nodeReportedMissingAt").ValueKind);
        Assert.False(vm.GetProperty("isRecovering").GetBoolean()); // no copy, so nothing to rebuild it from
        var markedAt = LatestMessageTime(vm);

        // Over more than one auto-resume cycle (30 s), nothing tries to start it again.
        await Task.Delay(TimeSpan.FromSeconds(45));
        vm = (await tenant.GetVmAsync(vmId)).GetProperty("vm");
        Assert.Equal((int)VmStatus.Error, vm.GetProperty("status").GetInt32());
        Assert.Equal(LazysyncLost, vm.GetProperty("lazysyncStatus").GetString());
        var resumedAgain = vm.GetProperty("messages").EnumerateArray().Where(m =>
            m.GetProperty("timestamp").GetDateTime() > markedAt &&
            m.GetProperty("text").GetString()!.StartsWith("Auto-resume", StringComparison.Ordinal));
        Assert.Empty(resumedAgain);

        // The owner can still delete it; the node's "not found" counts as deleted.
        using var api = tenant.Api();
        await Tenant.ReadAsync(await api.DeleteAsync($"/api/vms/{vmId}"), "delete VM");
        await Stack.Eventually("the lost VM to be deleted", VmTimeout, async () =>
            (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("status").GetInt32() == (int)VmStatus.Deleted);
    }

    private static DateTime LatestMessageTime(JsonElement vm) =>
        vm.GetProperty("messages").EnumerateArray()
          .Select(m => m.GetProperty("timestamp").GetDateTime())
          .DefaultIfEmpty(DateTime.MinValue)
          .Max();
}
