using System.Security.Claims;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>
/// The snapshots of a VM, for its owner only: they hold everything on the disk. They are still
/// here when the VM is deleted.
/// </summary>
[ApiController]
[Route("api/vms/{vmId}/snapshots")]
[Authorize]
public class VmSnapshotsController(
    SnapshotService snapshots, SnapshotCopies copies, VmMover mover, IVmService vms, DataStore dataStore) : ControllerBase
{
    [HttpGet]
    public Task<ActionResult<ApiResponse<SnapshotList>>> List(string vmId) => AnswerAsync(async () =>
    {
        var vm = await OwnVmAsync(vmId);
        var fee = await dataStore.GetTemplateOfVmAsync(vm) is { } template
            ? template.FeeDue(new VirtualMachine { OwnerId = vm.OwnerId }) : 0m;
        return new SnapshotList(
            (await dataStore.GetSnapshotsAsync(UserId, vmId)).Select(s => new SnapshotRow(
                s.Id, s.Name, s.State, s.Error, s.CreatedAt, s.TakenAt, s.Blocks, s.Copies, s.Holders.Count,
                s.Progress, s.Readers, copies.PerHour(s), copies.MostPerHour(s),
                s.UnpaidSince?.AddDays(30), s.DeleteAt)).ToList(),
            await snapshots.MostPerBlockHourAsync(vm), await snapshots.ExpectedBlocksAsync(vm), (int)Math.Min(vm.Spec.DiskBytes / (1024 * 1024), int.MaxValue), fee);
    });

    /// <summary>The caller's deleted VMs that still have snapshots: no list of VMs shows them.</summary>
    [HttpGet("~/api/vms/deleted-with-snapshots")]
    public async Task<ActionResult<ApiResponse<List<DeletedVm>>>> Deleted()
    {
        var found = new List<DeletedVm>();
        foreach (var ofVm in (await dataStore.GetSnapshotsAsync(UserId)).Where(s => s.IsKept).GroupBy(s => s.VmId))
            if (await dataStore.GetVmAsync(ofVm.Key) is null or { Status: VmStatus.Deleted })
                found.Add(new DeletedVm(ofVm.Key, ofVm.Last().VmName, ofVm.Count()));
        return ApiResponse<List<DeletedVm>>.Ok(found);
    }

    [HttpPost]
    public Task<ActionResult<ApiResponse<string>>> Take(string vmId, TakeSnapshotRequest request, CancellationToken ct) => AnswerAsync(async () =>
        (await snapshots.TakeAsync(await OwnVmAsync(vmId), UserId, request.Name ?? "", request.Copies, ct)).Id);

    [HttpDelete("{id}")]
    public Task<ActionResult<ApiResponse<bool>>> Delete(string vmId, string id) => AnswerAsync(async () =>
    {
        await snapshots.DeleteAsync(await snapshots.GetAsync(UserId, vmId, id));
        return true;
    });

    /// <summary>The VM shuts down and starts again with the disk of the snapshot.</summary>
    [HttpPost("{id}/go-back")]
    public Task<ActionResult<ApiResponse<bool>>> GoBack(string vmId, string id, CancellationToken ct) => AnswerAsync(async () =>
    {
        await OwnVmAsync(vmId);
        await mover.GoBackToAsync(vmId, await snapshots.GetReadyAsync(UserId, vmId, id), ct);
        return true;
    });

    /// <summary>A new VM from the snapshot, on any node that fits.</summary>
    [HttpPost("{id}/vm")]
    public Task<ActionResult<ApiResponse<string>>> NewVm(string vmId, string id, NewVmFromSnapshotRequest request) => AnswerAsync(async () =>
    {
        var created = await vms.CreateFromSnapshotAsync(UserId, await snapshots.GetReadyAsync(UserId, vmId, id), request.Name ?? "");
        return created.Error == null ? created.VmId : throw new SnapshotRefusedException(created.Error, created.Message);
    });

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

    /// <summary>One answer for "does not exist" and "not yours".</summary>
    private async Task<VirtualMachine> OwnVmAsync(string vmId) =>
        await dataStore.GetVmAsync(vmId) is { } vm && vm.OwnerId == UserId ? vm : throw new SnapshotRefusedException("NOT_FOUND", "VM not found");

    private async Task<ActionResult<ApiResponse<T>>> AnswerAsync<T>(Func<Task<T>> action)
    {
        ActionResult<ApiResponse<T>> Refuse(string code, string message) =>
            StatusCode(code switch { "NOT_FOUND" => 404, "VM_HELD" => 403, "NODE_UNREACHABLE" => 503, "INSUFFICIENT_BALANCE" => 402, _ => 409 },
                ApiResponse<T>.Fail(code, message));
        try { return ApiResponse<T>.Ok(await action()); }
        catch (SnapshotRefusedException ex) { return Refuse(ex.Code, ex.Message); }
        catch (MoveRefusedException ex) { return Refuse(ex.Code, ex.Message); }
    }

    public sealed record DeletedVm(string Id, string Name, int Snapshots);
    public sealed record TakeSnapshotRequest(string? Name, int Copies);
    public sealed record NewVmFromSnapshotRequest(string? Name);

    /// <param name="PerBlockHour">What one block of 1 MB can cost in one copy, in an hour: on the dearest node that may keep it.</param>
    /// <param name="ExpectedBlocks">What a snapshot taken now would have at most; null if that isn't known.</param>
    /// <param name="MostBlocks">What it can have if the disk is full.</param>
    /// <param name="NewVmFee">What the author of the VM's template gets once for a new VM.</param>
    public sealed record SnapshotList(
        List<SnapshotRow> Snapshots, decimal PerBlockHour, int? ExpectedBlocks, int MostBlocks, decimal NewVmFee);

    /// <param name="PerHour">What it costs now: without blocks that the VM's copies or older snapshots have too.</param>
    /// <param name="MostPerHour">What it costs once nothing else has any of its blocks.</param>
    /// <param name="DeletedOn">If its owner has no credit until then.</param>
    /// <param name="KeptUntil">The disk from before an upgrade is deleted by itself then.</param>
    public sealed record SnapshotRow(
        string Id, string Name, VmSnapshotState State, string? Error, DateTime CreatedAt, DateTime? TakenAt, int Blocks,
        int Copies, int CopiesNow, CopyProgress? Progress, CopyReaders Readers, decimal PerHour, decimal MostPerHour, DateTime? DeletedOn, DateTime? KeptUntil);
}
