using DeCloud.Shared.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Services;
using System.Security.Claims;

namespace Orchestrator.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class UserController : ControllerBase
{
    private readonly IUserService _userService;
    private readonly IVmService _vmService;
    private readonly IWalletBlocklistService _blocklist;
    private readonly NoticeService _notices;
    private readonly ILogger<UserController> _logger;

    public UserController(
        IUserService userService,
        IVmService vmService,
        IWalletBlocklistService blocklist,
        NoticeService notices,
        ILogger<UserController> logger)
    {
        _userService = userService;
        _vmService = vmService;
        _blocklist = blocklist;
        _notices = notices;
        _logger = logger;
    }

    private string GetUserId() => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    /// <summary>
    /// Get current user profile
    /// </summary>
    [HttpGet("me")]
    public async Task<ActionResult<ApiResponse<UserProfileResponse>>> GetProfile()
    {
        var userId = GetUserId();
        var user = await _userService.GetUserByIdAsync(userId);

        if (user == null)
        {
            return NotFound(ApiResponse<UserProfileResponse>.Fail("NOT_FOUND", "User not found"));
        }

        // Get VM count
        var vms = await _vmService.GetVmsByUserAsync(userId);
        var runningVms = vms.Count(v => v.Status == VmStatus.Running);

        var response = new UserProfileResponse(
            user.Id,
            user.WalletAddress,
            user.DisplayName,
            // Suspended and blocked are the same to the customer: nothing runs. Why is not said.
            await _blocklist.IsWalletBlockedAsync(user.Id) ? UserStatus.Suspended : user.Status,
            user.CreatedAt,
            user.LastLoginAt,
            user.SshKeys.Select(k => new SshKeySummary(k.Id, k.Name, k.Fingerprint, k.CreatedAt)).ToList(),
            vms.Count,
            runningVms,
            user.CopyPublicKey != null
        );

        return Ok(ApiResponse<UserProfileResponse>.Ok(response));
    }

    /// <summary>
    /// Update user profile
    /// </summary>
    [HttpPatch("me")]
    public async Task<ActionResult<ApiResponse<bool>>> UpdateProfile([FromBody] UpdateProfileRequest request)
    {
        var userId = GetUserId();
        var user = await _userService.GetUserByIdAsync(userId);

        if (user == null)
        {
            return NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "User not found"));
        }

        if (!string.IsNullOrEmpty(request.DisplayName))
            user.DisplayName = request.DisplayName;

        await _userService.UpdateUserAsync(user);

        return Ok(ApiResponse<bool>.Ok(true));
    }

    /// <summary>
    /// What the user should know, newest first
    /// </summary>
    [HttpGet("me/notices")]
    public async Task<ActionResult<ApiResponse<NoticesResponse>>> GetNotices()
    {
        var user = await _userService.GetUserByIdAsync(GetUserId());
        return user == null
            ? NotFound(ApiResponse<NoticesResponse>.Fail("NOT_FOUND", "User not found"))
            : Ok(ApiResponse<NoticesResponse>.Ok(await _notices.GetAsync(user)));
    }

    /// <summary>
    /// Mark the notices up to a moment as read
    /// </summary>
    [HttpPut("me/notices/read")]
    public async Task<ActionResult<ApiResponse<bool>>> ReadNotices([FromBody] ReadNoticesRequest request)
    {
        var user = await _userService.GetUserByIdAsync(GetUserId());
        if (user == null)
            return NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "User not found"));

        await _notices.MarkReadAsync(user, request.UpTo);
        return Ok(ApiResponse<bool>.Ok(true));
    }

    /// <summary>
    /// Get user's SSH keys
    /// </summary>
    [HttpGet("me/ssh-keys")]
    public async Task<ActionResult<ApiResponse<List<SshKey>>>> GetSshKeys()
    {
        var userId = GetUserId();
        var user = await _userService.GetUserByIdAsync(userId);

        if (user == null)
        {
            return NotFound(ApiResponse<List<SshKey>>.Fail("NOT_FOUND", "User not found"));
        }

        return Ok(ApiResponse<List<SshKey>>.Ok(user.SshKeys));
    }

    /// <summary>
    /// Add an SSH key
    /// </summary>
    [HttpPost("me/ssh-keys")]
    public async Task<ActionResult<ApiResponse<SshKey>>> AddSshKey([FromBody] AddSshKeyRequest request)
    {
        var userId = GetUserId();
        var (key, error) = await _userService.AddSshKeyAsync(userId, request);

        if (key == null)
        {
            return BadRequest(ApiResponse<SshKey>.Fail("INVALID_KEY", error ?? "Invalid SSH key"));
        }

        return Ok(ApiResponse<SshKey>.Ok(key));
    }

    /// <summary>
    /// Remove an SSH key
    /// </summary>
    [HttpDelete("me/ssh-keys/{keyId}")]
    public async Task<ActionResult<ApiResponse<bool>>> RemoveSshKey(string keyId)
    {
        var userId = GetUserId();
        var success = await _userService.RemoveSshKeyAsync(userId, keyId);

        if (!success)
        {
            return NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "SSH key not found"));
        }

        return Ok(ApiResponse<bool>.Ok(true));
    }
}

// Response DTOs
public record UserProfileResponse(
    string Id,
    string WalletAddress,
    string? DisplayName,
    UserStatus Status,
    DateTime CreatedAt,
    DateTime LastLoginAt,
    List<SshKeySummary> SshKeys,
    int TotalVms,
    int RunningVms,
    bool WalletOpensCopies // see CopyKeyController
);

public record SshKeySummary(string Id, string Name, string Fingerprint, DateTime CreatedAt);
public record UpdateProfileRequest(string? DisplayName);
