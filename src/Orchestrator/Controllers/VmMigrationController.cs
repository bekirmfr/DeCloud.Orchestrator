using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>
/// Moving a VM to another node because its owner asks for it. How far a move is comes with the
/// VM itself (<see cref="VirtualMachine.Move"/>).
/// </summary>
[ApiController]
[Route("api/vms/{vmId}/migration")]
[Authorize]
public class VmMigrationController(
    DataStore dataStore, VmMover mover, IConstraintEvaluator constraints) : ControllerBase
{
    /// <summary>The nodes that the VM could move to under these rules, the best first.</summary>
    [HttpPost("options")]
    public async Task<ActionResult<ApiResponse<MigrationOptionsResponse>>> Options(
        string vmId, [FromBody] MigrationOptionsRequest request, CancellationToken ct)
    {
        var (vm, refusal) = await FindAsync(vmId, request.Constraints);
        if (vm == null) return refusal!;

        var targets = await mover.TargetsAsync(vm, request.Constraints, ct);
        return Ok(ApiResponse<MigrationOptionsResponse>.Ok(new MigrationOptionsResponse(
            targets.Count,
            VmsController.CountRejections(targets.Select(t => t.RejectionReason)),
            targets.Where(t => t.RejectionReason == null).Select(t => new MigrationOption(
                t.Node.Id, t.Node.Name, t.Node.Locality?.Country, t.Node.Locality?.CountryConfirmed == true, t.Node.Locality?.Region,
                t.HourlyRate, t.Node.UptimePercentage, t.Node.NetworkSpeed)).ToList(),
            vm.BillingInfo.HourlyRateCrypto,
            targets.Select(t => t.TermsToAccept).OfType<NodeTerms>().ToList())));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResponse<bool>>> Start(
        string vmId, [FromBody] StartMigrationRequest request, CancellationToken ct)
    {
        var (vm, refusal) = await FindAsync(vmId, request.Constraints);
        if (vm == null) return refusal!;

        return await RunAsync(() => mover.StartAsync(
            vmId, request.Constraints, request.NodeId, request.WhenISaySo, byOwner: true, ct));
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

    public record MigrationOptionsRequest(List<Constraint>? Constraints);

    /// <param name="NodeId">Null for the best node that the rules allow.</param>
    public record StartMigrationRequest(List<Constraint>? Constraints, string? NodeId = null, bool WhenISaySo = false);

    /// <param name="TotalOnline">Online nodes, without the one that the VM is on.</param>
    /// <param name="Nodes">Those that the VM can move to.</param>
    /// <param name="TermsToAccept">Of the nodes that it could move to if its owner accepted them.</param>
    public record MigrationOptionsResponse(
        int TotalOnline, List<VmsController.RejectionReasonCount> RejectionReasons,
        List<MigrationOption> Nodes, decimal CurrentHourlyRate, List<NodeTerms> TermsToAccept);

    /// <param name="NetworkBitsPerSecond">What the network card can do, not a measurement.</param>
    public record MigrationOption(
        string NodeId, string Name, string? Country, bool CountryConfirmed, string? Region,
        decimal HourlyRate, double UptimePercentage, NetworkSpeed? NetworkSpeed);
}
