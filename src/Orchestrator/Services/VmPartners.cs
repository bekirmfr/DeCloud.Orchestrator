using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.VmScheduling;

namespace Orchestrator.Services;

/// <summary>A rule that a VM keeps to together with others, and the nodes that those are on.</summary>
public sealed record PartnerRule(string Solution, SolutionRule Rule, IReadOnlyList<Node> Others)
{
    public bool Allows(Node node) => Rule.HoldsFor([node, .. Others]);
}

/// <summary>
/// The VMs that a VM has to be together with or apart from (<see cref="Solution"/>), for whoever
/// gives it a new node without its owner choosing one.
/// </summary>
public sealed class VmPartners(DataStore dataStore, IVmSchedulingService scheduling)
{
    /// <summary>What the VM's solutions ask of its node now, with the others where they are.</summary>
    public async Task<List<PartnerRule>> OfAsync(VirtualMachine vm)
    {
        var rules = new List<PartnerRule>();
        foreach (var (solution, rule, ids) in await RulesAsync(vm.OwnerId, [vm.Id]))
        {
            var others = await NodesAsync(ids.Where(id => id != vm.Id));
            // The others may break it among themselves: then no node for this VM can mend it.
            if (others.Count > 0 && rule.HoldsFor(others)) rules.Add(new PartnerRule(solution, rule, others));
        }
        return rules;
    }

    /// <summary>
    /// A node for a VM that lost its own, such that the rules with its partners hold: with those
    /// that run, and with those that need a new node too.
    /// </summary>
    /// <param name="specs">Of every VM that needs a new node, what a node must offer for it.</param>
    /// <returns>Rule: null if no rule ties it to others. Node: null if there is none now.</returns>
    public async Task<(PartnerRule? Rule, Node? Node)> PlaceLostAsync(
        VirtualMachine vm, IReadOnlyDictionary<string, VmSpec> specs, CancellationToken ct)
    {
        // Those that are lost and tied to this one, directly or by others that are lost too.
        var lost = new HashSet<string> { vm.Id };
        List<(string Solution, SolutionRule Rule, List<string> Ids)> rules;
        do rules = await RulesAsync(vm.OwnerId, lost);
        while (rules.SelectMany(r => r.Ids).Where(specs.ContainsKey).Count(lost.Add) > 0);

        var parts = lost.ToDictionary(id => id, id => new PlacementPart(id, specs[id]));
        var kept = new List<SolutionRule>();
        PartnerRule? first = null;
        foreach (var (solution, rule, ids) in rules)
        {
            var fixedNodes = new List<Node>();
            var names = ids.Where(lost.Contains).ToList();
            foreach (var id in ids.Where(id => !lost.Contains(id)))
            {
                if (await NodeAsync(id) is not { } node) continue;
                fixedNodes.Add(node);
                names.Add(id);
                parts.TryAdd(id, new PlacementPart(id, new VmSpec()) { Home = node, OnlyNodeId = node.Id });
            }
            if (names.Count < 2 || !rule.HoldsFor(fixedNodes)) continue;
            kept.Add(new SolutionRule { Kind = rule.Kind, Parts = names });
            if (names.Contains(vm.Id)) first ??= new PartnerRule(solution, rule, fixedNodes);
        }
        if (first == null) return (null, null);

        var placement = await scheduling.PlaceTogetherAsync(parts.Values.ToList(), kept, ct);
        return (first, placement.Nodes.GetValueOrDefault(vm.Id));
    }

    /// <summary>The rules that name one of these VMs, with the VMs that they are about.</summary>
    private async Task<List<(string Solution, SolutionRule Rule, List<string> Ids)>> RulesAsync(string? ownerId, HashSet<string> vmIds)
    {
        if (ownerId == null) return [];
        return (
            from solution in await dataStore.GetSolutionsAsync(ownerId)
            from rule in solution.Rules
            let ids = solution.Parts.Where(p => p.VmId != null && rule.Parts.Contains(p.Name)).Select(p => p.VmId!).ToList()
            where ids.Count > 1 && ids.Any(vmIds.Contains)
            select (solution.Name, rule, ids)).ToList();
    }

    private async Task<List<Node>> NodesAsync(IEnumerable<string> vmIds)
    {
        var nodes = new List<Node>();
        foreach (var id in vmIds)
            if (await NodeAsync(id) is { } node) nodes.Add(node);
        return nodes;
    }

    /// <summary>Where a VM is, or where it goes. Null if it is gone, or its node is.</summary>
    private async Task<Node?> NodeAsync(string vmId) =>
        await dataStore.GetVmAsync(vmId) is { Status: not (VmStatus.Deleted or VmStatus.Deleting) } vm &&
        await dataStore.GetNodeAsync(vm.Move?.TargetNodeId ?? vm.NodeId ?? "") is { Status: NodeStatus.Online } node
            ? node : null;
}
