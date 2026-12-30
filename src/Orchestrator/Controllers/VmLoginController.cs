using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>Gives the browser a ticket for one terminal or file connection, see <see cref="VmLogins"/>.</summary>
[ApiController]
[Authorize]
public class VmLoginController(VmLogins logins, DataStore dataStore) : ControllerBase
{
    [HttpPost("api/vms/{vmId}/login")]
    public async Task<ActionResult<ApiResponse<VmLoginTicket>>> New(string vmId, [FromBody] VmLoginRequest request)
    {
        // Only its owner or an admin. One answer for "does not exist" and "not yours", so ids can't be probed.
        if (User.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } userId ||
            await dataStore.GetVmAsync(vmId) is not { } vm || (vm.OwnerId != userId && !User.IsInRole("Admin")))
            return NotFound(ApiResponse<VmLoginTicket>.Fail("NOT_FOUND", "VM not found"));
        return ApiResponse<VmLoginTicket>.Ok(new VmLoginTicket(logins.Keep(new VmLogin(vm.Id, request.User, request.Password))));
    }
}

public sealed class VmLoginRequest
{
    [Required, MaxLength(64)] public string User { get; init; } = "";
    [Required, MaxLength(1024)] public string Password { get; init; } = "";
}

public record VmLoginTicket(string Ticket);
