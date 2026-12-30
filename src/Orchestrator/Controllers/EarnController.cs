using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Models;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>Credits for telling others about DeCloud (<see cref="Rewards"/>).</summary>
[ApiController]
[Authorize]
public class EarnController(Rewards rewards) : ControllerBase
{
    private string Wallet => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet("api/earn")]
    public async Task<ActionResult<ApiResponse<EarnResponse>>> Get() =>
        Ok(ApiResponse<EarnResponse>.Ok(await rewards.GetAsync(Wallet)));

    [HttpPost("api/earn/claims/{kind}")]
    public async Task<ActionResult<ApiResponse<bool>>> Send(ClaimKind kind, [FromBody] SendClaimRequest request) =>
        await rewards.SendAsync(Wallet, kind, request.Url) is { } problem
            ? BadRequest(ApiResponse<bool>.Fail("NOT_TAKEN", problem))
            : Ok(ApiResponse<bool>.Ok(true));

    /// <summary>The customer came with a friend's link. False if that doesn't count.</summary>
    [HttpPost("api/earn/invited")]
    public async Task<ActionResult<ApiResponse<bool>>> Invited([FromBody] InvitedRequest request) =>
        Ok(ApiResponse<bool>.Ok(await rewards.InviteAsync(Wallet, request.Code)));

    /// <summary>The link that customers give to friends. The app keeps the code until they signed in.</summary>
    [HttpGet("i/{code:regex(^[[a-z0-9]]{{10}}$)}")]
    [AllowAnonymous]
    public IActionResult Link(string code) => Redirect($"/app/?invite={code}");

    [HttpGet("api/admin/rewards")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<ApiResponse<List<ClaimToReview>>>> Waiting() =>
        Ok(ApiResponse<List<ClaimToReview>>.Ok(await rewards.GetWaitingAsync()));

    [HttpPost("api/admin/rewards/{id}/approve")]
    [Authorize(Roles = "Admin")]
    public Task<ActionResult<ApiResponse<bool>>> Approve(string id) => DecideAsync(id, null);

    [HttpPost("api/admin/rewards/{id}/refuse")]
    [Authorize(Roles = "Admin")]
    public async Task<ActionResult<ApiResponse<bool>>> Refuse(string id, [FromBody] RefuseClaimRequest request) =>
        request.Reason?.Trim() is { Length: > 0 and <= 300 } reason
            ? await DecideAsync(id, reason)
            : BadRequest(ApiResponse<bool>.Fail("NO_REASON", "Say why, in at most 300 characters. The customer reads it."));

    private async Task<ActionResult<ApiResponse<bool>>> DecideAsync(string id, string? reasonAgainst) =>
        await rewards.DecideAsync(id, Wallet, reasonAgainst)
            ? Ok(ApiResponse<bool>.Ok(true))
            : Conflict(ApiResponse<bool>.Fail("NOT_WAITING", "Somebody decided on this already, or it gives no credits."));
}
