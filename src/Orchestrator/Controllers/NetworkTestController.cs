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
        if (run.Take(upload: false, connection) is not { } bytes) return Conflict();

        Response.ContentType = "application/octet-stream";
        Response.ContentLength = bytes;
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Ended);
        await run.SendAsync(Response.Body, connection, bytes, either.Token);
        return new EmptyResult();
    }

    [HttpPost("{testId}/upload/{connection:int}")]
    [RequestSizeLimit(SpeedTestRun.MaxBytesPerConnection)]
    public async Task<IActionResult> Upload(string testId, int connection, CancellationToken ct)
    {
        if (Find(testId) is not { } run) return NotFound();
        if (run.Take(upload: true, connection) is not { } bytes) return Conflict();

        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, run.Ended);
        return await run.ReceiveAsync(Request.Body, bytes, either.Token) ? NoContent() : BadRequest();
    }

    /// <summary>The round is done. After a download, with the code that each connection's data ended with.</summary>
    [HttpPost("{testId}/next")]
    public async Task<ActionResult<SpeedTestStep>> Next(string testId, [FromBody] SpeedTestRoundDone done)
    {
        if (Find(testId) is not { } run) return NotFound();
        return await tests.NextAsync(run, done.Codes) is { } step ? step : BadRequest();
    }

    private SpeedTestRun? Find(string testId) => NodeId is { } nodeId ? tests.Find(nodeId, testId) : null;
}

/// <summary>Codes in upper case hex, in the order of the connections. Empty after an upload.</summary>
public record SpeedTestRoundDone(List<string> Codes);
