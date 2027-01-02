using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>The network speed test of a node, as part of `decloud evaluate`. See <see cref="NetworkSpeedTest"/>.</summary>
[ApiController]
[Route("api/nodes/me/network-test")]
[Authorize(Roles = "node")]
public class NetworkTestController(NetworkSpeedTest tests) : ControllerBase
{
    private string? NodeId => User.FindFirst("node_id")?.Value;

    /// <summary>Starts a test. The answer comes when the server's line is free.</summary>
    [HttpPost]
    [EnableRateLimiting(NetworkSpeedTest.RateLimit)]
    public async Task<ActionResult<SpeedTestStep>> Start(CancellationToken ct) =>
        NodeId is { Length: > 0 } nodeId ? await tests.StartAsync(nodeId, ct) : Unauthorized();

    [HttpGet("{testId}/download/{connection:int}")]
    public async Task<IActionResult> Download(string testId, int connection, CancellationToken ct)
    {
        if (Find(testId) is not { } run) return NotFound();
        if (!run.Take(upload: false, connection)) return Conflict();

        Response.ContentType = "application/octet-stream";
        await MoveAsync(run, until => run.SendAsync(Response.Body, connection, until), ct);
        return new EmptyResult();
    }

    [HttpPost("{testId}/upload/{connection:int}")]
    [RequestSizeLimit(SpeedTestRun.MaxBytes + 1024 * 1024)]
    public async Task<IActionResult> Upload(string testId, int connection, CancellationToken ct)
    {
        if (Find(testId) is not { } run) return NotFound();
        if (!run.Take(upload: true, connection)) return Conflict();

        await MoveAsync(run, until => run.ReceiveAsync(Request.Body, until), ct);
        return NoContent();
    }

    /// <summary>The time is up, or enough has been moved.</summary>
    [HttpPost("{testId}/next")]
    public async Task<ActionResult<SpeedTestStep>> Next(string testId, [FromBody] SpeedTestRoundDone done)
    {
        if (Find(testId) is not { } run) return NotFound();
        return await tests.NextAsync(run, done) is { } step ? step : BadRequest();
    }

    /// <summary>The node hangs up when the time is over, so that is how a connection normally ends.</summary>
    private async Task MoveAsync(SpeedTestRun run, Func<CancellationToken, Task> move, CancellationToken ct)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Ended);
        try
        {
            await move(either.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
        }
    }

    private SpeedTestRun? Find(string testId) => NodeId is { } nodeId ? tests.Find(nodeId, testId) : null;
}
