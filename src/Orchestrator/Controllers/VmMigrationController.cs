using System.Security.Claims;
using DeCloud.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>
/// Another size, other placement rules or another node for a VM, because its owner asks for it. How far a move is comes with the
/// VM itself (<see cref="VirtualMachine.Move"/>).
/// </summary>
[ApiController]
[Route("api/vms/{vmId}/migration")]
[Authorize]
public class VmMigrationController(
    DataStore dataStore, VmMover mover, VmPartners partners, IConstraintEvaluator constraints) : ControllerBase
{
    /// <summary>
    /// The nodes that the VM could move to with this size and these rules, the best first, and
    /// whether it can stay where it is.
    /// </summary>
    [HttpPost("options")]
    public async Task<ActionResult<ApiResponse<MigrationOptionsResponse>>> Options(
        string vmId, [FromBody] MigrationOptionsRequest request, CancellationToken ct)
    {
        var (vm, refusal) = await FindAsync(vmId, request.Constraints);
        if (vm == null) return refusal!;

        VmSize? size;
        try { size = await SizeAsync(vm, request.Size); }
        catch (MoveRefusedException ex) { return BadRequest(ApiResponse<bool>.Fail(ex.Code, ex.Message)); }

        var rules = await mover.RulesAsync(vm, request.Constraints);
        var own = await mover.OwnNodeAsync(vm, rules, size, ct);
        var targets = await mover.TargetsAsync(vm, rules, size, ct);
        var together = await partners.OfAsync(vm);
        return Ok(ApiResponse<MigrationOptionsResponse>.Ok(new MigrationOptionsResponse(
            targets.Count,
            VmsController.CountRejections(targets.Select(t => t.RejectionReason)),
            targets.Where(t => t.RejectionReason == null).Select(Option).ToList(),
            vm.BillingInfo.HourlyRateCrypto,
            own == null ? null : Option(own), own?.RejectionReason, size != null,
            await mover.RulesAsync(vm, []),
            targets.Append(own).Select(t => t?.TermsToAccept).OfType<NodeTerms>().ToList())));

        MigrationOption Option(MoveTarget t) => new(
            t.Node.Id, t.Node.Name, t.Node.Locality?.Country, t.Node.Locality?.CountryConfirmed == true, t.Node.Locality?.Region,
            t.HourlyRate, t.Node.UptimePercentage, t.Node.NetworkSpeed,
            together.Where(p => !p.Allows(t.Node)).Select(p => $"{p.Rule} ({p.Solution})").ToList());
    }

    [HttpPost]
    public async Task<ActionResult<ApiResponse<bool>>> Start(
        string vmId, [FromBody] StartMigrationRequest request, CancellationToken ct)
    {
        var (vm, refusal) = await FindAsync(vmId, request.Constraints);
        if (vm == null) return refusal!;

        return await RunAsync(async () => await mover.StartAsync(
            vmId, request.Constraints, await SizeAsync(vm, request.Size), request.NodeId, request.WhenISaySo, byOwner: true, ct));
    }

    /// <summary>The VM may be shut down now, for a move that waits for its owner.</summary>
    [HttpPost("switch")]
    public async Task<ActionResult<ApiResponse<bool>>> SwitchOver(string vmId, CancellationToken ct) =>
        await FindAsync(vmId) is { Refusal: { } refusal }
            ? refusal
            : await RunAsync(() => mover.SwitchOverAsync(vmId, ct));

    [HttpDelete]
    public async Task<ActionResult<ApiResponse<bool>>> Cancel(string vmId, CancellationToken ct) =>
        await FindAsync(vmId) is { Refusal: { } refusal }
            ? refusal
            : await RunAsync(() => mover.CancelAsync(vmId, ct));

    private async Task<VmSize?> SizeAsync(VirtualMachine vm, SizeRequest? size) =>
        size == null ? null : await mover.SizeAsync(vm, size.VirtualCpuCores, size.MemoryBytes, size.DiskBytes);

    private async Task<(VirtualMachine? Vm, ActionResult? Refusal)> FindAsync(string vmId, List<Constraint>? rules = null)
    {
        if (await dataStore.GetVmAsync(vmId) is not { } vm)
            return (null, NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "VM not found")));
        if (vm.OwnerId != User.FindFirstValue(ClaimTypes.NameIdentifier) && !User.IsInRole("Admin"))
            return (null, Forbid());
        if (rules is { Count: > 0 })
        {
            if (constraints.ValidateSet(rules) is { } error)
                return (null, BadRequest(ApiResponse<bool>.Fail("INVALID_CONSTRAINT", error)));
            foreach (var rule in rules) rule.NormalizeValue(); // for MongoDB
        }
        return (vm, null);
    }

    private async Task<ActionResult<ApiResponse<bool>>> RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            return Ok(ApiResponse<bool>.Ok(true));
        }
        catch (MoveRefusedException ex)
        {
            return BadRequest(ApiResponse<bool>.Fail(ex.Code, ex.Message));
        }
    }

    public record SizeRequest(int VirtualCpuCores, long MemoryBytes, long DiskBytes);

    /// <param name="Size">Null: as it is.</param>
    public record MigrationOptionsRequest(List<Constraint>? Constraints, SizeRequest? Size = null);

    /// <param name="NodeId">Null for the best other node that the rules allow. The VM's own node: it stays there.</param>
    /// <param name="Size">Null: as it is.</param>
    public record StartMigrationRequest(
        List<Constraint>? Constraints, string? NodeId = null, bool WhenISaySo = false, SizeRequest? Size = null);

    /// <param name="TotalOnline">Online nodes, without the one that the VM is on.</param>
    /// <param name="Nodes">Those that the VM can move to.</param>
    /// <param name="OwnNode">Where the VM is now, with its price there.</param>
    /// <param name="OwnNodeRejection">Why the VM can't stay there, null if it can.</param>
    /// <param name="NewSize">Whether the size changes: then the VM is off for a moment even if it stays.</param>
    /// <param name="FixedRules">The rules of the template's author, which always apply.</param>
    /// <param name="TermsToAccept">Of the nodes, its own too, that could take it if its owner accepted them.</param>
    public record MigrationOptionsResponse(
        int TotalOnline, List<VmsController.RejectionReasonCount> RejectionReasons,
        List<MigrationOption> Nodes, decimal CurrentHourlyRate,
        MigrationOption? OwnNode, string? OwnNodeRejection, bool NewSize, List<Constraint> FixedRules,
        List<NodeTerms> TermsToAccept);

    /// <param name="NetworkBitsPerSecond">What the network card can do, not a measurement.</param>
    /// <param name="Breaks">Rules of the VM's solutions that would not hold with the VM there.</param>
    public record MigrationOption(
        string NodeId, string Name, string? Country, bool CountryConfirmed, string? Region,
        decimal HourlyRate, double UptimePercentage, NetworkSpeed? NetworkSpeed, List<string> Breaks);
}
