using System.Security.Claims;
using System.Security.Cryptography;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Models;
using DeCloud.Shared.Utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>The keys of VMs' encrypted copies: see <see cref="CopyKeyService"/>.</summary>
[ApiController]
public class CopyKeyController(CopyKeyService copyKeys, DataStore dataStore, IUserService users) : ControllerBase
{
    /// <summary>Who the VM's node has to lock the key for. 404: copies aren't encrypted.</summary>
    [HttpGet("api/nodes/me/vms/{vmId}/copy-locks")]
    [Authorize(Roles = "node")]
    public async Task<ActionResult<CopyLocks>> Locks(string vmId) =>
        await HostedAsync(vmId) is not { } vm ? Forbid() : copyKeys.LocksFor(vm) is { } locks ? locks : NotFound();

    /// <summary>For the node that rebuilds the VM. 202: the owner has to open it.</summary>
    [HttpPost("api/nodes/me/vms/{vmId}/copy-key")]
    [Authorize(Roles = "node")]
    public async Task<ActionResult<CopyKey>> Open(string vmId, LockedCopyKey locked)
    {
        if (await HostedAsync(vmId) is not { } vm) return Forbid();
        return await copyKeys.OpenAsync(vm, locked) is { } key ? key : Accepted();
    }

    /// <summary>The locks that wait for the owner's wallet.</summary>
    [HttpGet("api/vms/{vmId}/copy-key")]
    [Authorize]
    public async Task<ActionResult<ApiResponse<List<byte[]>>>> Waiting(string vmId) =>
        await OwnAsync(vmId) == null
            ? NotFound(ApiResponse<List<byte[]>>.Fail("NOT_FOUND", "VM not found"))
            : ApiResponse<List<byte[]>>.Ok(copyKeys.WaitingFor(vmId).Select(l => l.Owner!).ToList());

    [HttpPost("api/vms/{vmId}/copy-key")]
    [Authorize]
    public async Task<ActionResult<ApiResponse<bool>>> Opened(string vmId, OpenedCopyKeyRequest request)
    {
        if (await OwnAsync(vmId) == null) return NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "VM not found"));
        return copyKeys.Opened(vmId, request.Key)
            ? ApiResponse<bool>.Ok(true)
            : BadRequest(ApiResponse<bool>.Fail("WRONG_KEY", "This doesn't open the VM's copies."));
    }

    /// <summary>What nodes lock copy keys with for this owner. The browser makes it from the wallet's signature.</summary>
    [HttpPut("api/user/me/copy-public-key")]
    [Authorize]
    public async Task<ActionResult<ApiResponse<bool>>> SetPublicKey(CopyPublicKeyRequest request)
    {
        try { CopyKeyLock.FromPoint(request.PublicKey).Dispose(); }
        catch (CryptographicException) { return BadRequest(ApiResponse<bool>.Fail("INVALID_KEY", "This is not a public key.")); }
        if (await users.GetUserByIdAsync(UserId) is not { } user) return NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "User not found"));
        if (user.CopyPublicKey?.SequenceEqual(request.PublicKey) == true) return ApiResponse<bool>.Ok(true);
        // The same wallet always makes the same key. Another one is a wallet that signs differently
        // every time, so it couldn't open anything later, or someone else who is signed in.
        if (user.CopyPublicKey != null)
            return Conflict(ApiResponse<bool>.Fail("OTHER_KEY", "Your wallet gave another signature than the first time."));
        user.CopyPublicKey = request.PublicKey;
        await users.UpdateUserAsync(user);
        return ApiResponse<bool>.Ok(true);
    }

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

    /// <summary>Only the node that has the VM now: not one that it left.</summary>
    private async Task<VirtualMachine?> HostedAsync(string vmId) =>
        User.FindFirst("node_id")?.Value is { Length: > 0 } nodeId && await dataStore.GetVmAsync(vmId) is { } vm && vm.NodeId == nodeId
            ? vm : null;

    private async Task<VirtualMachine?> OwnAsync(string vmId) =>
        UserId.Length > 0 && await dataStore.GetVmAsync(vmId) is { } vm && vm.OwnerId == UserId ? vm : null;
}

public sealed record OpenedCopyKeyRequest(byte[] Key);
public sealed record CopyPublicKeyRequest(byte[] PublicKey);
