using Orchestrator.Models;
using Orchestrator.Models.Payment;

namespace Orchestrator.Services.Payment;

/// <summary>
/// What keeping data for other nodes costs: a VM's copies and its snapshots. Each node is paid its
/// own storage price (<see cref="PricingResolver"/>) for what it keeps.
///
/// The stores choose the nodes, not the customer. So a node's price for a copy is fixed when it
/// starts to keep it, as the price of a VM is when it is placed: later the node can only make it cheaper.
/// </summary>
public static class CopyPricing
{
    /// <summary>What a node asks for a block of 1 MB now, per hour; the default price without a node, or for one that set none.</summary>
    public static decimal PerBlockHour(Node? node, PricingConfig cfg) =>
        PricingResolver.Resolve(node?.Pricing, cfg).StoragePerGbPerHour / 1024m;

    /// <summary>The price per block and hour of each node that keeps something now.</summary>
    /// <param name="agreed">The same from before; null if there were none.</param>
    public static async Task<Dictionary<string, decimal>> SettleAsync(
        Dictionary<string, decimal>? agreed, IEnumerable<string> holders, Func<string, Task<Node?>> node, PricingConfig cfg)
    {
        var prices = new Dictionary<string, decimal>();
        foreach (var id in holders)
        {
            var asked = await node(id) is { } n ? PerBlockHour(n, cfg) : (decimal?)null;
            prices[id] = agreed?.TryGetValue(id, out var before) == true
                ? Math.Min(before, asked ?? before)
                : asked ?? PerBlockHour(null, cfg);
        }
        return prices;
    }

    /// <summary>What a VM's copies on one of its nodes cost per hour.</summary>
    /// <param name="share">The node's part of all copies, see <see cref="VirtualMachine.ReplicaShares"/>.</param>
    public static decimal PerHour(VirtualMachine vm, string nodeId, decimal share, PricingConfig cfg) =>
        (vm.CurrentManifestBlockCount ?? 0) * vm.Spec.ReplicationFactor * share
        * (vm.ReplicaPrices?.TryGetValue(nodeId, out var price) == true ? price : PerBlockHour(null, cfg));

    /// <summary>What all copies of a VM cost per hour.</summary>
    public static decimal PerHour(VirtualMachine vm, PricingConfig cfg) =>
        (vm.ReplicaShares ?? []).Sum(s => PerHour(vm, s.Key, s.Value, cfg));
}
