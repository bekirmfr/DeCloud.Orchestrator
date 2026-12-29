using DeCloud.Shared.Enums;
using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Tells node owners that a node is offline and that it is back, and customers that a VM can't
/// be brought back by itself. Looks at the state as it is, so nothing is missed by a restart.
/// Called with every node health check (<see cref="NodeHealthMonitorService"/>).
/// </summary>
public sealed class OutageNotices(DataStore dataStore, NoticeService notices)
{
    // As long as a lost node gets before its VMs are rebuilt elsewhere (VmSchedulerService).
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);

    // An outage older than this is no news.
    private static readonly TimeSpan News = TimeSpan.FromDays(1);

    // While the orchestrator itself was away it heard nobody, so the nodes get that time again.
    private static readonly DateTime StartedAt = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();

    public async Task CheckAsync()
    {
        var now = DateTime.UtcNow;
        var nodes = (await dataStore.GetAllNodesAsync()).ToDictionary(n => n.Id);
        var offline = now - StartedAt < Patience ? [] : nodes.Values
            .Where(n => n.Status == NodeStatus.Offline && now - n.LastSeenAt > Patience && now - n.LastSeenAt < News)
            .ToDictionary(n => n.Id);

        var open = await notices.GetOpenOutagesAsync();
        foreach (var node in offline.Values.Where(n => open.All(o => o.OfflineNodeId != n.Id)))
            await notices.AddAsync(node.WalletAddress, $"node-offline:{Moment(node)}", VmMessageLevel.Warning,
                $"Your node {node.Name} is offline. It has not been heard for {Patience.TotalMinutes:0} minutes. " +
                "VMs that have a copy are rebuilt on other nodes.",
                $"/nodes/{node.Id}", offlineNodeId: node.Id);

        foreach (var outage in open)
        {
            var node = nodes.GetValueOrDefault(outage.OfflineNodeId!);
            if (node is { Status: NodeStatus.Offline }) continue;
            if (node is { Status: NodeStatus.Online })
                await notices.AddAsync(node.WalletAddress, $"node-back:{outage.Id}", VmMessageLevel.Info,
                    $"Your node {node.Name} is online again.", $"/nodes/{node.Id}");
            await notices.CloseOutageAsync(outage);
        }

        var lost = (await dataStore.GetAllVMsAsync()).Where(v =>
            v.Status == VmStatus.Error && v.Role == VmRole.General &&
            v.LazysyncStatus is LazysyncStatus.Lost or LazysyncStatus.Unrecoverable &&
            !string.IsNullOrEmpty(v.NodeId));
        foreach (var vm in lost)
        {
            if (vm.NodeReportedMissingAt != null || !nodes.ContainsKey(vm.NodeId!))
                await notices.AddAsync(vm.OwnerId, $"vm-lost:{vm.Id}", VmMessageLevel.Error,
                    $"Your VM {vm.Name} is lost: its node no longer has it, and there is no copy to rebuild it from. " +
                    "Deploy it again to run it.", $"/vms/{vm.Id}");
            else if (offline.TryGetValue(vm.NodeId!, out var node))
                await notices.AddAsync(vm.OwnerId, $"vm-stranded:{vm.Id}:{Moment(node)}", VmMessageLevel.Error,
                    $"The node your VM {vm.Name} runs on is offline, and there is no copy to rebuild it from. " +
                    "It can only come back together with that node.", $"/vms/{vm.Id}");
        }
    }

    // In seconds: the database cuts the time to milliseconds, memory does not.
    private static string Moment(Node node) => $"{node.Id}:{new DateTimeOffset(node.LastSeenAt!.Value).ToUnixTimeSeconds()}";
}
