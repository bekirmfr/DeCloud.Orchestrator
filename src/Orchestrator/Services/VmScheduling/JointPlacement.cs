using Orchestrator.Models;

namespace Orchestrator.Services.VmScheduling;

/// <summary>One of several VMs that are placed together.</summary>
/// <param name="Spec">What a node must offer to take it in.</param>
public sealed record PlacementPart(string Name, VmSpec Spec)
{
    /// <summary>The node it is on already.</summary>
    public Node? Home { get; init; }

    public string? WhyNotStay { get; init; }
    public string? WhyNotMove { get; init; }

    /// <summary>What it needs on <see cref="Home"/> on top of what it has there. Null if nothing.</summary>
    public VmSpec? Growth { get; init; }

    /// <summary>The only node to look at, because its owner was shown this one. Null: all of them.</summary>
    public string? OnlyNodeId { get; init; }
}

/// <summary>Where the VMs go; all of them, or none and the reasons.</summary>
/// <param name="Problems">By the VM's name: why it found no place, one reason for each node.</param>
/// <param name="GaveUp">There were too many ways to try them all, so there may be one that fits.</param>
/// <param name="TermsToAccept">Of nodes that failed for nothing else.</param>
public sealed record JointPlacement(
    IReadOnlyDictionary<string, Node> Nodes,
    IReadOnlyDictionary<string, List<string>> Problems,
    bool GaveUp,
    IReadOnlyCollection<NodeTerms> TermsToAccept)
{
    public bool Fits => Problems.Count == 0 && !GaveUp;
}

/// <summary>
/// Places VMs one after the other, each time on the best node that is left, and goes back a step
/// when one finds no place. A VM that runs stays where it is if it can.
/// </summary>
/// <param name="scoreAsync">The scheduler's own check of a node for a VM, next to what others,
/// not placed yet, are to take there.</param>
public sealed class JointPlacementSearch(
    IReadOnlyList<PlacementPart> parts, IReadOnlyList<SolutionRule> rules, IReadOnlyList<Node> online,
    Func<Node, VmSpec, VmSpec?, Task<ScoredNode>> scoreAsync)
{
    /// <summary>Looks at one node for one VM. Straight through takes one for each VM and node; the rest is for going back.</summary>
    private readonly int _mostChecks = Math.Max(20_000, 2 * parts.Count * (online.Count + 1));

    private readonly Dictionary<string, Node> _placed = [];
    private readonly Dictionary<string, VmSpec> _load = []; // by node
    private readonly HashSet<NodeTerms> _terms = [];
    private Dictionary<string, List<string>> _problems = [];
    private int _furthest = -1;
    private int _checks;
    private CancellationToken _ct;

    public async Task<JointPlacement> RunAsync(CancellationToken ct)
    {
        _ct = ct;

        // Alone first: that names every VM that can't run anywhere, not just the first one.
        var choices = new Dictionary<string, int>();
        foreach (var part in parts)
        {
            var options = await OptionsAsync(part);
            choices[part.Name] = options.Count(o => o.Reason == null);
            if (choices[part.Name] == 0) _problems[part.Name] = Reasons(part, options);
        }
        _checks = 0;
        if (_problems.Count > 0) return Result();

        if (await PlaceAsync(Order(choices), 0)) return new JointPlacement(_placed, new Dictionary<string, List<string>>(), false, []);
        return Result();

        JointPlacement Result() => new(new Dictionary<string, Node>(), _problems, _checks >= _mostChecks, _terms);
    }

    /// <summary>The hardest first: few nodes to choose from, much memory. VMs for one node follow each other.</summary>
    private List<PlacementPart> Order(Dictionary<string, int> choices)
    {
        var left = parts.OrderBy(p => choices[p.Name]).ThenByDescending(p => p.Spec.MemoryBytes).ToList();
        var order = new List<PlacementPart>();
        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(p => rules.Any(r => r.Kind == SolutionRuleKind.SameNode &&
                r.Parts.Contains(p.Name) && order.Any(o => r.Parts.Contains(o.Name)))) ?? left[0];
            order.Add(next);
            left.Remove(next);
        }
        return order;
    }

    private async Task<bool> PlaceAsync(List<PlacementPart> order, int index)
    {
        if (index == order.Count) return true;
        var part = order[index];

        var options = await OptionsAsync(part);
        if (index > _furthest && options.All(o => o.Reason != null))
        {
            _furthest = index;
            _problems = new() { [part.Name] = Reasons(part, options) };
        }
        foreach (var (node, needs, _, _) in options.Where(o => o.Reason == null))
        {
            var before = _load.GetValueOrDefault(node.Id);
            _placed[part.Name] = node;
            if (needs != null) _load[node.Id] = Sum(before, needs);

            if (await PlaceAsync(order, index + 1)) return true;

            _placed.Remove(part.Name);
            if (before != null) _load[node.Id] = before;
            else _load.Remove(node.Id);
            if (_checks >= _mostChecks) return false;
        }
        return false;
    }

    private sealed record Option(Node Node, VmSpec? Needs, string? Reason, double Score);

    /// <summary>All nodes, with what the VM needs there or why it can't go there: its own first, then the best.</summary>
    private async Task<List<Option>> OptionsAsync(PlacementPart part)
    {
        _ct.ThrowIfCancellationRequested();
        var options = new List<Option>();
        if (part.Home is { } home && (part.OnlyNodeId ?? home.Id) == home.Id)
            options.Add(await OptionAsync(home, part.Growth, part.WhyNotStay, double.MaxValue));
        foreach (var node in online.Where(n => n.Id != part.Home?.Id && (part.OnlyNodeId ?? n.Id) == n.Id))
            options.Add(await OptionAsync(node, part.Spec, part.WhyNotMove, null));
        return options.OrderByDescending(o => o.Score).ToList();

        async Task<Option> OptionAsync(Node node, VmSpec? needs, string? reason, double? score)
        {
            _checks++;
            reason ??= rules.FirstOrDefault(r => r.Parts.Contains(part.Name) && !r.HoldsFor(
                [node, .. r.Parts.Where(_placed.ContainsKey).Select(name => _placed[name])])) is { } broken
                ? $"Rule between VMs: {broken}"
                : null;
            if (reason != null || needs == null) return Seen(node, needs, reason, score ?? 0);

            var scored = await scoreAsync(node, needs, _load.GetValueOrDefault(node.Id));
            return Seen(node, needs, scored.RejectionReason, score ?? scored.TotalScore);
        }

        Option Seen(Node node, VmSpec? needs, string? reason, double score)
        {
            if (reason == NodeTerms.NotAccepted && node.Terms != null) _terms.Add(node.Terms);
            return new Option(node, needs, reason, score);
        }
    }

    private static List<string> Reasons(PlacementPart part, List<Option> options) =>
        options.Count == 0 ? [part.OnlyNodeId == null ? "No node is online." : "The node isn't online any more."] : options.Select(o => o.Reason!).ToList();

    private static VmSpec Sum(VmSpec? a, VmSpec b) => new()
    {
        ComputePointCost = (a?.ComputePointCost ?? 0) + b.ComputePointCost,
        MemoryBytes = (a?.MemoryBytes ?? 0) + b.MemoryBytes,
        DiskBytes = (a?.DiskBytes ?? 0) + b.DiskBytes,
        GpuVramBytes = (a?.GpuVramBytes ?? 0) + (b.GpuVramBytes ?? 0),
    };
}
