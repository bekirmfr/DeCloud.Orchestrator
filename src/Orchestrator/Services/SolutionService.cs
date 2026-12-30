using System.Text.Json;
using System.Text.Json.Serialization;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Orchestrator.Interfaces;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.VmScheduling;

namespace Orchestrator.Services;

/// <summary>Why a solution can't be saved like this, in words for its owner.</summary>
public sealed class SolutionRefusedException(string code, string message) : Exception(message)
{
    public string Code => code;
}

/// <summary>
/// Several VMs as one: keeps the design (<see cref="Solution"/>), says what would happen if it
/// were set up now (<see cref="CheckAsync"/>), and whether what runs still keeps to it
/// (<see cref="HealthAsync"/>).
/// </summary>
public sealed class SolutionService(
    DataStore dataStore, IVmService vms, VmMover mover, VmRebuilder rebuilder, IVmSchedulingService scheduling,
    IConstraintEvaluator constraints, CreditLimit creditLimit, VmUpgradeService upgrades, ILogger<SolutionService> logger)
{
    private const int MostSolutions = 100;
    private const int MostParts = 50;
    private const int MostRules = 50;
    private const int MostLines = 200;
    private const int LongestName = 60;

    // ── The design ───────────────────────────────────────────────────────────

    public async Task<Solution> CreateAsync(string ownerId, SolutionDesign design)
    {
        await ValidateAsync(ownerId, design);
        await RequireOwnVmsAsync(ownerId, design, []);
        if ((await dataStore.GetSolutionsAsync(ownerId)).Count >= MostSolutions)
            throw new SolutionRefusedException("TOO_MANY", $"You can have at most {MostSolutions} solutions.");

        var solution = new Solution { OwnerId = ownerId, Name = design.Name, Parts = design.Parts, Rules = design.Rules, Lines = design.Lines };
        await dataStore.AddSolutionAsync(solution);
        return solution;
    }

    /// <returns>Null if the owner has no such solution.</returns>
    public async Task<Solution?> UpdateAsync(string ownerId, string id, SolutionDesign design)
    {
        if (await dataStore.GetSolutionAsync(id, ownerId) is not { } solution) return null;
        if (solution.Revision != design.Revision) throw Changed();
        await ValidateAsync(ownerId, design);
        await RequireOwnVmsAsync(ownerId, design, solution.Parts);

        solution.Name = design.Name;
        solution.Parts = design.Parts;
        solution.Rules = design.Rules;
        solution.Lines = design.Lines;
        return await dataStore.ReplaceSolutionAsync(solution) ? solution : throw Changed();
    }

    private static SolutionRefusedException Changed() =>
        new("CHANGED_MEANWHILE", "This solution was changed somewhere else meanwhile. Load it again.");

    /// <summary>
    /// Whether the design makes sense by itself. That something doesn't fit is no reason to refuse
    /// it: see <see cref="CheckAsync"/>.
    /// </summary>
    public async Task ValidateAsync(string ownerId, SolutionDesign design)
    {
        design.Name = Named(design.Name, "The solution");
        design.Parts ??= [];
        design.Rules ??= [];
        design.Lines = (design.Lines ?? []).Distinct().ToList();
        if (design.Parts.Count > MostParts || design.Rules.Count > MostRules || design.Lines.Count > MostLines)
            throw Invalid($"A solution can have at most {MostParts} VMs, {MostRules} rules and {MostLines} private connections.");

        foreach (var part in design.Parts)
        {
            if (part == null) throw Invalid("A VM is missing.");
            part.Name = Named(part.Name, "Every VM");
            if (string.IsNullOrEmpty(part.VmId) == (part.New == null))
                throw Invalid($"{part.Name}: say either which VM it is or what to make.");
            if (part.New != null) await ValidateNewAsync(ownerId, part);
            else ValidateRules(part.Name, part.Change?.Constraints);
        }
        if (Twice(design.Parts.Select(p => p.Name.ToLowerInvariant())))
            throw Invalid("Two VMs have the same name in this solution.");
        if (Twice(design.Parts.Select(p => p.VmId).OfType<string>()))
            throw Invalid("The same VM is in this solution twice.");

        var names = design.Parts.Select(p => p.Name).ToHashSet();
        foreach (var rule in design.Rules)
        {
            if (rule == null || !Enum.IsDefined(rule.Kind)) throw Invalid("Unknown rule.");
            rule.Parts = (rule.Parts ?? []).Distinct().ToList();
            if (rule.Parts.Count < 2) throw Invalid("A rule between VMs needs at least two of them.");
            if (rule.Parts.FirstOrDefault(name => name == null || !names.Contains(name)) is { } unknown)
                throw Invalid($"A rule names {unknown}, which is not in this solution.");
        }
        foreach (var line in design.Lines)
        {
            if (line?.From == null || line.To == null) throw Invalid("A private connection needs two VMs.");
            if (new[] { line.From, line.To }.FirstOrDefault(name => !names.Contains(name)) is { } unknown)
                throw Invalid($"A private connection names {unknown}, which is not in this solution.");
            if (line.From == line.To) throw Invalid($"{line.From} can't have a private connection to itself.");
            if (line.Port is < 1 or > 65535 || line.Protocol is not ("tcp" or "udp"))
                throw Invalid($"{line.From} to {line.To}: a private connection leads to a port from 1 to 65535, tcp or udp.");
        }

        static bool Twice(IEnumerable<string> values) => values.GroupBy(v => v).Any(g => g.Count() > 1);

        static string Named(string? name, string what)
        {
            name = name?.Trim();
            return string.IsNullOrEmpty(name) || name.Length > LongestName || name.Any(char.IsControl)
                ? throw Invalid($"{what} needs a name of at most {LongestName} characters.")
                : name;
        }
    }

    private async Task ValidateNewAsync(string ownerId, SolutionPart part)
    {
        var wanted = part.New!;
        part.VmId = null;
        part.Change = null;
        if (wanted.VmId is { Length: > 60 }) wanted.VmId = null;
        if (wanted.Spec == null) throw Invalid($"{part.Name}: its size is missing.");
        ValidateRules(part.Name, wanted.Spec.Constraints);
        if (string.IsNullOrEmpty(wanted.TemplateId)) wanted.TemplateVersion = null;
        else if (wanted.TemplateVersion == null &&
                 await dataStore.GetTemplateByIdAsync(wanted.TemplateId) is { Status: TemplateStatus.Published } template &&
                 template.WhyNotDeployable(ownerId) == null)
            wanted.TemplateVersion = (await dataStore.GetNewestTemplateVersionAsync(template.Id))?.Number;
    }

    /// <param name="before">VMs that are in the solution already may stay even if they were deleted: it shows them as missing.</param>
    private async Task RequireOwnVmsAsync(string ownerId, SolutionDesign design, List<SolutionPart> before)
    {
        foreach (var part in design.Parts.Where(p => p.VmId != null && before.All(b => b.VmId != p.VmId)))
            if (await FindVmAsync(ownerId, part.VmId!) == null) throw Invalid($"{part.Name}: you have no such VM.");
    }

    private async Task<VirtualMachine?> FindVmAsync(string ownerId, string vmId) =>
        await dataStore.GetVmAsync(vmId) is { Role: VmRole.General, Status: not (VmStatus.Deleted or VmStatus.Deleting) } vm &&
        vm.OwnerId == ownerId ? vm : null;

    private void ValidateRules(string part, List<Constraint>? rules)
    {
        if (rules is not { Count: > 0 }) return;
        if ((rules.Contains(null!) ? "a rule is empty" : constraints.ValidateSet(rules)) is { } error)
            throw Invalid($"{part}: {error}");
        foreach (var rule in rules) rule.NormalizeValue(); // for MongoDB
    }

    private static SolutionRefusedException Invalid(string message) => new("INVALID_SOLUTION", message);

    // ── What would happen ────────────────────────────────────────────────────

    /// <summary>What is to be done for one VM, before it is known where.</summary>
    private sealed record Step(
        SolutionPart Part, VirtualMachine Vm, VmSize? Size, List<Constraint> Rules, bool NewRules, PlacementPart Placement);

    /// <param name="Starting">New VMs, and running ones that will cost more.</param>
    private sealed record Plan(
        SolutionCheck Check, List<(Step Step, Node Node, PartCheck Part)> ToDo,
        List<(VirtualMachine Vm, decimal HourlyRate, string? NodeId)> Starting);

    /// <summary>
    /// The dry run: where each VM would go now, what it would cost, and what stands in the way.
    /// Starts nothing and holds nothing. The design must have passed <see cref="ValidateAsync"/>.
    /// </summary>
    public async Task<SolutionCheck> CheckAsync(string ownerId, SolutionDesign design, CancellationToken ct)
    {
        await FindMadeAsync(ownerId, design.Parts);
        return (await PlanAsync(ownerId, design.Parts, design.Rules, design.Lines, null, ct)).Check;
    }

    /// <summary>For VMs that were made while the Orchestrator stopped before the solution was saved.</summary>
    private async Task FindMadeAsync(string ownerId, List<SolutionPart> parts)
    {
        foreach (var part in parts)
            if (part.New?.VmId is { } made && await FindVmAsync(ownerId, made) != null)
                (part.VmId, part.New) = (made, null);
    }

    /// <param name="nodes">By the VM's name, the only node that it may get. Null: any.</param>
    private async Task<Plan> PlanAsync(
        string ownerId, List<SolutionPart> wanted, List<SolutionRule> rules, List<SolutionLine> lines,
        IReadOnlyDictionary<string, string>? nodes, CancellationToken ct)
    {
        var steps = new List<Step>();
        var problems = new Dictionary<string, List<string>>();
        foreach (var part in wanted)
            try { steps.Add(part.New != null ? await NewStepAsync(ownerId, part) : await ExistingStepAsync(ownerId, part)); }
            catch (MoveRefusedException ex) { problems[part.Name] = [ex.Message]; }

        var placement = await scheduling.PlaceTogetherAsync(
            steps.Select(s => nodes == null ? s.Placement : s.Placement with { OnlyNodeId = nodes.GetValueOrDefault(s.Part.Name, "") }).ToList(),
            rules, ct);
        foreach (var (name, reasons) in placement.Problems) problems[name] = reasons;
        foreach (var step in steps.Where(s => lines.Any(l => l.From == s.Part.Name || l.To == s.Part.Name)))
            if (WhyNoLines(step.Vm, placement.Nodes.GetValueOrDefault(step.Part.Name)) is { } reason)
                problems[step.Part.Name] = [.. problems.GetValueOrDefault(step.Part.Name, []), reason];

        var parts = new List<PartCheck>();
        var toDo = new List<(Step, Node, PartCheck)>();
        var starting = new List<(VirtualMachine Vm, decimal HourlyRate, string? NodeId)>();
        foreach (var part in wanted)
        {
            var step = steps.Find(s => s.Part == part);
            var node = placement.Nodes.GetValueOrDefault(part.Name);
            decimal? rate = null;
            var fee = 0m;
            if (step != null && node != null)
            {
                var isNew = part.New != null;
                var changes = isNew || step.Size != null || node.Id != step.Placement.Home?.Id;
                rate = changes ? (await rebuilder.RateAsync(step.Vm, node, step.Size)).Total
                    : step.Vm.Status == VmStatus.Stopped ? 0m
                    : step.Vm.BillingInfo.HourlyRateCrypto;
                if (isNew) fee = (await dataStore.GetTemplateOfVmAsync(step.Vm))?.FeeDue(step.Vm) ?? 0m;
                // What costs no more than now is always allowed.
                if (isNew || changes && rate > step.Vm.BillingInfo.HourlyRateCrypto) starting.Add((step.Vm, rate.Value, node.Id));
            }
            var check = new PartCheck(
                part.Name, ActionFor(step, node), node?.Id, node?.Name, node?.Locality?.Country, rate, fee,
                problems.GetValueOrDefault(part.Name, []).GroupBy(r => r).OrderByDescending(g => g.Count()).Take(5)
                    .Select(g => new PartProblem(g.Key, g.Count())).ToList());
            parts.Add(check);
            if (check.Action != PartAction.None) toDo.Add((step!, node!, check));
        }

        var fits = placement.Fits && problems.Count == 0;
        return new Plan(new SolutionCheck(
            fits, placement.GaveUp, parts,
            fits ? parts.Sum(p => p.HourlyRate ?? 0m) : null,
            fits ? parts.Sum(p => p.TemplateFee) : null,
            fits ? await creditLimit.RefusalAsync(ownerId, starting) : null,
            placement.TermsToAccept.ToList()), toDo, starting);
    }

    /// <summary>Why a VM can't have private connections there. Null: it can.</summary>
    private static string? WhyNoLines(VirtualMachine vm, Node? node) =>
        vm.Spec.DeploymentMode != DeploymentMode.VirtualMachine
            ? "It runs as a container, and private connections need a full VM."
        : node is { CanConnectVms: false }
            ? $"The program of node {node.Name} is too old for private connections. Its owner has to update it."
        : null;

    /// <summary>The solution's lines by VM ids. Those of new VMs are known before they are made.</summary>
    private static List<AppliedLine> ById(Solution solution)
    {
        var ids = solution.Parts.ToDictionary(p => p.Name, p => p.VmId ?? p.New?.VmId);
        return solution.Lines.Where(l => ids[l.From] != null && ids[l.To] != null)
            .Select(l => new AppliedLine(ids[l.From]!, ids[l.To]!, l.Port, l.Protocol)).ToList();
    }

    private static PartAction ActionFor(Step? step, Node? node) =>
        step == null || node == null ? PartAction.None
        : step.Part.New != null ? PartAction.Create
        : node.Id != step.Placement.Home?.Id ? PartAction.Move
        : step.Size != null ? PartAction.Resize
        : step.NewRules ? PartAction.ChangeRules
        : PartAction.None;

    private async Task<Step> NewStepAsync(string ownerId, SolutionPart part)
    {
        var (vm, refusal) = await vms.DraftAsync(ownerId, part.New!.ToRequest(part.Name));
        if (vm == null) throw new MoveRefusedException(refusal!.Error ?? "INVALID", refusal.Message);
        if (await creditLimit.WithOwnNodesAsync(vm, vm.Spec.Constraints) is { Count: > 0 } rules) vm.Spec.Constraints = rules;
        return new Step(part, vm, null, [], false, new PlacementPart(part.Name, vm.Spec));
    }

    private async Task<Step> ExistingStepAsync(string ownerId, SolutionPart part)
    {
        var vm = await FindVmAsync(ownerId, part.VmId!)
            ?? throw new MoveRefusedException("NOT_FOUND", "This VM was deleted. Take it out of the solution.");

        var now = vm.Spec;
        var size = part.Change is { } change
            ? await mover.SizeAsync(vm, change.VirtualCpuCores ?? now.VirtualCpuCores,
                change.MemoryBytes ?? now.MemoryBytes, change.DiskBytes ?? now.DiskBytes)
            : null;
        var own = now.Constraints ?? [];
        var rules = part.Change?.Constraints is { } wanted ? await mover.RulesAsync(vm, wanted) : own;
        var newRules = JsonSerializer.Serialize(rules) != JsonSerializer.Serialize(own);
        return new Step(part, vm, size, rules, newRules,
            await mover.AsPartAsync(part.Name, vm, rules, size, changes: size != null || newRules));
    }

    // ── Doing it ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Does what is still to be done: creates VMs, changes them, moves them. Nothing starts unless
    /// all of it fits, on the nodes and for no more than its owner was shown. If something fails
    /// after that, the rest goes on, and what is left can be applied again.
    /// </summary>
    /// <returns>Null if the owner has no such solution.</returns>
    public async Task<SolutionApplied?> ApplyAsync(string ownerId, string id, SolutionApply asked, CancellationToken ct)
    {
        if (await dataStore.GetSolutionAsync(id, ownerId) is not { } solution) return null;
        if (await vms.WhyNotAllowedAsync(ownerId) is { } notAllowed)
            throw new SolutionRefusedException(notAllowed.Error!, notAllowed.Message);

        var results = new Dictionary<string, PartResult>();
        var created = new List<(Step Step, Node Node)>();
        // From here on it goes through even if the browser is closed.
        await mover.AloneAsync(async () =>
        {
            if (solution.Revision != asked.Revision) throw Changed();
            await FindMadeAsync(ownerId, solution.Parts);
            var plan = await PlanAsync(ownerId, solution.Parts, solution.Rules, solution.Lines, asked.Nodes ?? [], ct);
            if (!plan.Check.Fits || plan.Check.HourlyRate > asked.HourlyRate || plan.Check.TemplateFees > asked.TemplateFees)
                throw new SolutionRefusedException("PLAN_CHANGED", "This isn't possible any more as it was shown to you. Nothing was started. Check it again.");
            if (plan.ToDo.Count == 0)
            {
                solution.LinesInForce = ById(solution);
                if (!await dataStore.ReplaceSolutionAsync(solution)) throw Changed();
                return;
            }

            var refusal = await creditLimit.StartAsync(ownerId, plan.Starting, () => BeginAsync(solution, plan, results, created), ct);
            if (refusal != null) throw new SolutionRefusedException("INSUFFICIENT_BALANCE", refusal);
        }, ct);

        // One after the other: each only takes the time to hand it to its node.
        foreach (var (step, node) in created)
            try
            {
                results[step.Part.Name] = new PartResult(step.Part.Name, PartAction.Create, step.Vm.Id, await vms.SetUpAsync(step.Vm, node), null);
                if (step.Vm.TemplateId != null) await dataStore.IncrementTemplateDeploymentCountAsync(step.Vm.TemplateId);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Solution {SolutionId}: VM {VmId} could not be set up", id, step.Vm.Id);
                results[step.Part.Name] = new PartResult(step.Part.Name, PartAction.Create, step.Vm.Id, null, "The VM could not be prepared. Delete it and try again.");
            }
        solution = await dataStore.GetSolutionAsync(id, ownerId) ?? solution; // a change of rules is done by now
        return new SolutionApplied(solution, solution.Parts.Where(p => results.ContainsKey(p.Name)).Select(p => results[p.Name]).ToList());
    }

    /// <summary>Holds the room for all, then writes down everything that starts, so that the room and the credit stay taken.</summary>
    private async Task BeginAsync(
        Solution solution, Plan plan, Dictionary<string, PartResult> results, List<(Step Step, Node Node)> created)
    {
        var held = new List<(VmSpec Spec, string NodeId)>();
        try
        {
            foreach (var (step, node, _) in plan.ToDo)
            {
                var needs = node.Id == step.Placement.Home?.Id ? step.Placement.Growth : step.Placement.Spec;
                if (needs == null) continue;
                var (reserved, rejection) = await scheduling.ReserveNodeForVmAsync(needs, node.Id);
                if (reserved == null)
                    throw new SolutionRefusedException("PLAN_CHANGED", $"{step.Part.Name}: {rejection} Nothing was started. Check it again.");
                held.Add((needs, node.Id));
            }

            foreach (var (step, _, _) in plan.ToDo)
            {
                if (step.Part.New != null) step.Part.New.VmId = step.Vm.Id;
                // With the rules of its template, as the VM will have them: so that it shows when it is done.
                else if (step.Part.Change?.Constraints != null) step.Part.Change.Constraints = step.Rules;
            }
            solution.LinesInForce = ById(solution);
            if (!await dataStore.ReplaceSolutionAsync(solution)) throw Changed();
        }
        catch
        {
            foreach (var (spec, nodeId) in held) await scheduling.ReleaseNodeAsync(spec, nodeId);
            throw;
        }

        // New VMs first: they are only written down here, so all of them count from now on.
        foreach (var (step, node, part) in plan.ToDo.Where(t => t.Part.Action == PartAction.Create))
            await TryAsync(part, async () =>
            {
                await vms.AssignToNodeAsync(step.Vm, node);
                await dataStore.SaveVmAsync(step.Vm);
                created.Add((step, node));
                (step.Part.VmId, step.Part.New) = (step.Vm.Id, null);
            });
        if (created.Count > 0 && !await dataStore.ReplaceSolutionAsync(solution))
            logger.LogWarning("Solution {SolutionId} was changed while it was applied; it finds its new VMs the next time", solution.Id);

        foreach (var (step, node, part) in plan.ToDo.Where(t => t.Part.Action != PartAction.Create))
            await TryAsync(part, async () =>
            {
                await mover.BeginHeldAsync(step.Vm, node, part.HourlyRate ?? 0m, step.Rules, step.Size, waitForOwner: false);
                results[part.Name] = new PartResult(part.Name, part.Action, step.Vm.Id, null, null);
            });

        async Task TryAsync(PartCheck part, Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex)
            {
                // Its room is free again with the node's next heartbeat, which counts only what was written down.
                logger.LogError(ex, "Solution {SolutionId}: {Action} of {Part} failed", solution.Id, part.Action, part.Name);
                results[part.Name] = new PartResult(part.Name, part.Action, null, null, "This didn't work. Apply the solution again to do the rest.");
            }
        }
    }

    // ── What is ──────────────────────────────────────────────────────────────

    /// <summary>Which of the solution's VMs are not as they should be, and which rules don't hold.</summary>
    public async Task<SolutionHealth> HealthAsync(Solution solution)
    {
        var parts = new List<PartHealth>();
        var nodes = new Dictionary<string, Node>();
        foreach (var part in solution.Parts)
        {
            if (part.VmId == null)
            {
                parts.Add(new PartHealth(part.Name, null, null, null, null, null));
                continue;
            }
            if (await FindVmAsync(solution.OwnerId, part.VmId) is not { } vm)
            {
                parts.Add(new PartHealth(part.Name, null, null, VmStatus.Deleted, null, "This VM was deleted."));
                continue;
            }

            var node = await dataStore.GetNodeAsync(vm.NodeId ?? "");
            if (node != null) nodes[part.Name] = node;
            var problem = vm.Status switch
            {
                VmStatus.Error => vm.StatusMessage ?? "This VM has failed.",
                VmStatus.Stopped => "This VM is stopped.",
                _ => node == null ? null : mover.WhichRuleFails(vm.Spec.Constraints, node),
            };
            parts.Add(new PartHealth(part.Name, vm.Id, vm.Name, vm.Status, node?.Name, problem, upgrades.NewerFor(vm)));
        }

        var broken = solution.Rules
            .Where(rule => !rule.HoldsFor(rule.Parts.Where(nodes.ContainsKey).Select(name => nodes[name]).ToList()))
            .Select(rule => rule.ToString()).ToList();
        var lines = await LinesAsync(solution);
        return new SolutionHealth(
            broken.Count == 0 && parts.All(p => p.Problem == null) && lines.All(l => l.Problem == null), parts, broken, lines);
    }

    private async Task<List<LineHealth>> LinesAsync(Solution solution)
    {
        var wanted = ById(solution).ToHashSet();
        // Those that lead to a VM that is still to be made have no ids yet.
        var names = solution.Parts.Where(p => p.VmId != null).ToDictionary(p => p.VmId!, p => p.Name);
        var health = new List<LineHealth>();
        foreach (var line in solution.LinesInForce.Where(l => !wanted.Contains(l)))
            health.Add(new LineHealth(
                await NameAsync(line.FromVmId), await NameAsync(line.ToVmId), line.Port, line.Protocol, LineState.Leaving, null, null));

        foreach (var line in solution.Lines)
        {
            var from = solution.Parts.Find(p => p.Name == line.From)?.VmId;
            var to = solution.Parts.Find(p => p.Name == line.To)?.VmId;
            var (state, problem) =
                from == null || to == null || !solution.LinesInForce.Contains(new AppliedLine(from, to, line.Port, line.Protocol))
                    ? (LineState.Planned, null)
                    : await StateAsync(line, from, to);
            var target = to == null ? null : await FindVmAsync(solution.OwnerId, to);
            health.Add(new LineHealth(line.From, line.To, line.Port, line.Protocol, state, problem,
                target == null ? null : VmLineService.NameOf(target)));
        }
        return health;

        async Task<string> NameAsync(string vmId) =>
            names.GetValueOrDefault(vmId) ?? (await FindVmAsync(solution.OwnerId, vmId))?.Name ?? "a deleted VM";

        async Task<(LineState, string?)> StateAsync(SolutionLine line, string fromId, string toId)
        {
            var from = await FindVmAsync(solution.OwnerId, fromId);
            var to = await FindVmAsync(solution.OwnerId, toId);
            // That a VM is gone, stopped or still starting is said of the VM.
            if (from is not { Status: VmStatus.Running } || to is not { Status: VmStatus.Running }) return (LineState.Down, null);
            foreach (var (name, vm) in new[] { (line.From, from), (line.To, to) })
                if ((WhyNoLines(vm, await dataStore.GetNodeAsync(vm.NodeId ?? "")) ?? vm.Lines?.Problem) is { } problem)
                    return (LineState.Down, $"{name}: {problem}");
            return to.Lines?.PublicKey is { } key && from.Lines?.Up.Contains(key) == true
                ? (LineState.Up, null)
                : (LineState.Down, "This connection isn't up. If it is new, give it a few minutes.");
        }
    }
}

/// <summary>A solution as its owner wants it.</summary>
public sealed class SolutionDesign
{
    public string Name { get; set; } = string.Empty;
    public List<SolutionPart> Parts { get; set; } = [];
    public List<SolutionRule> Rules { get; set; } = [];
    public List<SolutionLine> Lines { get; set; } = [];

    /// <summary>For a change: the <see cref="Solution.Revision"/> that it was made from.</summary>
    public int? Revision { get; set; }
}

[JsonConverter(typeof(PartActionConverter))]
public enum PartAction { None, Create, ChangeRules, Resize, Move }

public sealed class PartActionConverter()
    : JsonStringEnumConverter<PartAction>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false);

/// <param name="Count">On how many nodes, if it is about nodes.</param>
public sealed record PartProblem(string Reason, int Count);

/// <param name="Action">What would be done.</param>
/// <param name="HourlyRate">On that node. Null if it has no place.</param>
/// <param name="TemplateFee">Once, for a new VM from a paid template.</param>
public sealed record PartCheck(
    string Name, PartAction Action, string? NodeId, string? NodeName, string? Country,
    decimal? HourlyRate, decimal TemplateFee, List<PartProblem> Problems);

/// <param name="Fits">Every VM has a place, and all rules hold.</param>
/// <param name="GaveUp">Too many ways to try them all: there may be one that fits.</param>
/// <param name="CreditRefusal">Why the credit isn't enough for all of it, null if it is.</param>
/// <param name="TermsToAccept">Of nodes that some VM could go to if its owner accepted them.</param>
public sealed record SolutionCheck(
    bool Fits, bool GaveUp, List<PartCheck> Parts, decimal? HourlyRate, decimal? TemplateFees,
    string? CreditRefusal, List<NodeTerms> TermsToAccept);

/// <summary>What its owner was shown by the dry run and agreed to.</summary>
/// <param name="Nodes">By the VM's name.</param>
/// <param name="HourlyRate">Of all VMs. It may cost less by now, but not more.</param>
public sealed record SolutionApply(int Revision, Dictionary<string, string>? Nodes, decimal HourlyRate, decimal TemplateFees);

/// <param name="Results">Of each VM that something was done for.</param>
public sealed record SolutionApplied(Solution Solution, List<PartResult> Results);

/// <param name="Password">Of a new VM. It is kept nowhere, so it can only be shown now.</param>
public sealed record PartResult(string Name, PartAction Action, string? VmId, string? Password, string? Problem);

/// <param name="Status">Null if the VM is still to be made.</param>
/// <param name="NewerVersion">Of its template, that it can be upgraded to.</param>
public sealed record PartHealth(
    string Name, string? VmId, string? VmName, VmStatus? Status, string? NodeName, string? Problem, string? NewerVersion = null);

[JsonConverter(typeof(LineStateConverter))]
public enum LineState
{
    /// <summary>Comes with the next apply.</summary>
    Planned,
    Up,
    Down,
    /// <summary>Goes with the next apply.</summary>
    Leaving,
}

public sealed class LineStateConverter()
    : JsonStringEnumConverter<LineState>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false);

/// <param name="Address">Under which the calling VM reaches the other one.</param>
public sealed record LineHealth(string From, string To, int Port, string Protocol, LineState State, string? Problem, string? Address);

public sealed record SolutionHealth(bool Healthy, List<PartHealth> Parts, List<string> BrokenRules, List<LineHealth> Lines);
