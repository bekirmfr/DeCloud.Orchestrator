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
    IConstraintEvaluator constraints, CreditLimit creditLimit)
{
    private const int MostSolutions = 100;
    private const int MostParts = 50;
    private const int MostRules = 50;
    private const int LongestName = 60;

    // ── The design ───────────────────────────────────────────────────────────

    public async Task<Solution> CreateAsync(string ownerId, SolutionDesign design)
    {
        await ValidateAsync(ownerId, design);
        await RequireOwnVmsAsync(ownerId, design, []);
        if ((await dataStore.GetSolutionsAsync(ownerId)).Count >= MostSolutions)
            throw new SolutionRefusedException("TOO_MANY", $"You can have at most {MostSolutions} solutions.");

        var solution = new Solution { OwnerId = ownerId, Name = design.Name, Parts = design.Parts, Rules = design.Rules };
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
        return await dataStore.ReplaceSolutionAsync(solution) ? solution : throw Changed();

        static SolutionRefusedException Changed() =>
            new("CHANGED_MEANWHILE", "This solution was changed somewhere else meanwhile. Load it again.");
    }

    /// <summary>
    /// Whether the design makes sense by itself. That something doesn't fit is no reason to refuse
    /// it: see <see cref="CheckAsync"/>.
    /// </summary>
    public async Task ValidateAsync(string ownerId, SolutionDesign design)
    {
        design.Name = Named(design.Name, "The solution");
        design.Parts ??= [];
        design.Rules ??= [];
        if (design.Parts.Count > MostParts || design.Rules.Count > MostRules)
            throw Invalid($"A solution can have at most {MostParts} VMs and {MostRules} rules.");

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
    private sealed record Step(SolutionPart Part, VirtualMachine Vm, VmSize? Size, bool NewRules, PlacementPart Placement);

    /// <summary>
    /// The dry run: where each VM would go now, what it would cost, and what stands in the way.
    /// Starts nothing and holds nothing. The design must have passed <see cref="ValidateAsync"/>.
    /// </summary>
    public async Task<SolutionCheck> CheckAsync(string ownerId, SolutionDesign design, CancellationToken ct)
    {
        var steps = new List<Step>();
        var problems = new Dictionary<string, List<string>>();
        foreach (var part in design.Parts)
            try { steps.Add(part.New != null ? await NewStepAsync(ownerId, part) : await ExistingStepAsync(ownerId, part)); }
            catch (MoveRefusedException ex) { problems[part.Name] = [ex.Message]; }

        var placement = await scheduling.PlaceTogetherAsync(steps.Select(s => s.Placement).ToList(), design.Rules, ct);
        foreach (var (name, reasons) in placement.Problems) problems[name] = reasons;

        var parts = new List<PartCheck>();
        var starting = new List<(VirtualMachine Vm, decimal HourlyRate)>();
        foreach (var part in design.Parts)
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
                if (isNew || changes && rate > step.Vm.BillingInfo.HourlyRateCrypto) starting.Add((step.Vm, rate.Value));
            }
            parts.Add(new PartCheck(
                part.Name, ActionFor(step, node), node?.Id, node?.Name, node?.Locality?.Country, rate, fee,
                problems.GetValueOrDefault(part.Name, []).GroupBy(r => r).OrderByDescending(g => g.Count()).Take(5)
                    .Select(g => new PartProblem(g.Key, g.Count())).ToList()));
        }

        var fits = placement.Fits && problems.Count == 0;
        return new SolutionCheck(
            fits, placement.GaveUp, parts,
            fits ? parts.Sum(p => p.HourlyRate ?? 0m) : null,
            fits ? parts.Sum(p => p.TemplateFee) : null,
            fits && starting.Count > 0 ? await creditLimit.RefusalAsync(ownerId, starting) : null,
            placement.TermsToAccept.ToList());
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
        var (request, template, version, refusal) = await vms.PrepareAsync(ownerId, part.New!.ToRequest(part.Name));
        if (refusal != null) throw new MoveRefusedException(refusal.Error!, refusal.Message);
        // Not stored: only what the price and the credit are worked out from.
        var vm = new VirtualMachine
        {
            Id = Guid.NewGuid().ToString(), Name = part.Name, OwnerId = ownerId, Spec = request.Spec,
            TemplateId = template?.Id, TemplateVersionNumber = version,
        };
        return new Step(part, vm, null, false, new PlacementPart(part.Name, request.Spec));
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
        return new Step(part, vm, size, newRules,
            await mover.AsPartAsync(part.Name, vm, rules, size, changes: size != null || newRules));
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
            parts.Add(new PartHealth(part.Name, vm.Id, vm.Name, vm.Status, node?.Name, problem));
        }

        var broken = solution.Rules
            .Where(rule => !rule.HoldsFor(rule.Parts.Where(nodes.ContainsKey).Select(name => nodes[name]).ToList()))
            .Select(rule => rule.ToString()).ToList();
        return new SolutionHealth(
            broken.Count == 0 && parts.All(p => p.Problem == null), parts, broken);
    }
}

/// <summary>A solution as its owner wants it.</summary>
public sealed class SolutionDesign
{
    public string Name { get; set; } = string.Empty;
    public List<SolutionPart> Parts { get; set; } = [];
    public List<SolutionRule> Rules { get; set; } = [];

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

/// <param name="Status">Null if the VM is still to be made.</param>
public sealed record PartHealth(
    string Name, string? VmId, string? VmName, VmStatus? Status, string? NodeName, string? Problem);

public sealed record SolutionHealth(bool Healthy, List<PartHealth> Parts, List<string> BrokenRules);
