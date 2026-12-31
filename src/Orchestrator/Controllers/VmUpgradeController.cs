using System.Security.Claims;
using DeCloud.Shared.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>
/// Bringing a VM to a newer version of its template. Only its owner can ask for it: the scripts of
/// the template's author run in the VM. How far it is comes with the VM (<see cref="VirtualMachine.Upgrade"/>).
/// </summary>
[ApiController]
public class VmUpgradeController(DataStore dataStore, VmUpgradeService upgrades) : ControllerBase
{
    /// <summary>Null if there is nothing newer.</summary>
    [HttpGet("api/vms/{vmId}/upgrade")]
    [Authorize]
    public async Task<ActionResult<ApiResponse<VmUpgradeOffer?>>> Offer(string vmId) =>
        await OwnAsync(vmId) is { } vm
            ? ApiResponse<VmUpgradeOffer?>.Ok(await upgrades.OfferAsync(vm))
            : NotFound(ApiResponse<VmUpgradeOffer?>.Fail("NOT_FOUND", "VM not found"));

    [HttpPost("api/vms/{vmId}/upgrade")]
    [Authorize]
    public async Task<ActionResult<ApiResponse<bool>>> Start(string vmId, UpgradeRequest request, CancellationToken ct)
    {
        if (await OwnAsync(vmId) == null) return NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "VM not found"));
        try
        {
            await upgrades.StartAsync(vmId, UserId, request.ToNumber, ct);
            return ApiResponse<bool>.Ok(true);
        }
        catch (MoveRefusedException ex)
        {
            return Conflict(ApiResponse<bool>.Fail(ex.Code, ex.Message));
        }
    }

    /// <summary>What the VM's node has to do now. Only for the node that has the VM.</summary>
    [HttpGet("api/nodes/me/vms/{vmId}/upgrade")]
    [Authorize(Roles = "node")]
    public async Task<ActionResult<VmUpgradeJob>> Job(string vmId) =>
        User.FindFirst("node_id")?.Value is { Length: > 0 } nodeId &&
        await dataStore.GetVmAsync(vmId) is { } vm && vm.NodeId == nodeId && await upgrades.JobAsync(vm) is { } job
            ? job : NotFound();

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

    private async Task<VirtualMachine?> OwnAsync(string vmId) =>
        UserId.Length > 0 && await dataStore.GetVmAsync(vmId) is { } vm && vm.OwnerId == UserId ? vm : null;

    public sealed record UpgradeRequest(int ToNumber);
}
