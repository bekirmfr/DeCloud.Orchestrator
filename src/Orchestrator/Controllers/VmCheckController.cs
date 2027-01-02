using System.Security.Claims;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>"Check this VM", see <see cref="VmChecks"/>.</summary>
[ApiController]
public class VmCheckController(VmChecks checks, DataStore dataStore, ILogger<VmCheckController> logger) : ControllerBase
{
    /// <summary>A code for the line that the owner pastes into the VM.</summary>
    [HttpPost("api/vms/{vmId}/check")]
    [Authorize]
    [EnableRateLimiting(VmChecks.RateLimit)]
    public async Task<ActionResult<ApiResponse<VmCheckCode>>> New(string vmId)
    {
        // One answer for "does not exist" and "not yours".
        if (await dataStore.GetVmAsync(vmId) is not { } vm || vm.OwnerId != User.FindFirstValue(ClaimTypes.NameIdentifier))
            return NotFound(ApiResponse<VmCheckCode>.Fail("NOT_FOUND", "VM not found"));
        if (vm.Status != VmStatus.Running || vm.Move != null || vm.Upgrade != null)
            return Conflict(ApiResponse<VmCheckCode>.Fail("NOT_RUNNING", "The VM must be running, and not on its way to another node."));
        return ApiResponse<VmCheckCode>.Ok(new VmCheckCode(checks.NewCode(vm)));
    }

    [HttpGet("vm-check.sh")]
    [AllowAnonymous]
    public async Task<IActionResult> Script(CancellationToken ct)
    {
        try
        {
            return Content(await checks.ScriptAsync(ct), "text/plain");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or KeyNotFoundException)
        {
            logger.LogError(ex, "The program for checking VMs is not available");
            return StatusCode(503, "The check is not available right now.");
        }
    }

    // From here on the program in the VM asks. The code stands for the login.

    [HttpPost("api/vm-check/{code}/start")]
    [AllowAnonymous]
    public async Task<ActionResult<ProcessorTestStep>> Start(string code) =>
        await checks.StartAsync(code) is { } step ? step : NotFound();

    [HttpPost("api/vm-check/{code}/processor-done")]
    [AllowAnonymous]
    [RequestSizeLimit(4 * 1024)]
    public async Task<IActionResult> ProcessorDone(string code, [FromBody] ProcessorTestDone done) =>
        await checks.ProcessorDoneAsync(code, done.Fingerprint) ? Ok() : BadRequest();

    [HttpPost("api/vm-check/{code}/processor")]
    [AllowAnonymous]
    [RequestSizeLimit(4 * 1024 * 1024)] // twice what the most cores send
    public async Task<ActionResult<ProcessorTestStep>> Processor(string code, [FromBody] ProcessorTestAnswer answer, CancellationToken ct) =>
        await checks.ProcessorAsync(code, answer.States, ct) is { } step ? step : BadRequest();

    [HttpPost("api/vm-check/{code}/clock")]
    [AllowAnonymous]
    public ActionResult<long> Clock(string code) => checks.Clock(code) is { } now ? now : NotFound();

    [HttpPost("api/vm-check/{code}/result")]
    [AllowAnonymous]
    [RequestSizeLimit(4 * 1024)]
    public async Task<IActionResult> Result(string code, [FromBody] VmCheckReport report) =>
        await checks.FinishAsync(code, report) ? Ok() : NotFound();

    public record VmCheckCode(string Code);
}
