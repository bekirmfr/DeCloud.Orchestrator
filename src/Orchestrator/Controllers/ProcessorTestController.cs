using DeCloud.Shared.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>The processor test of a node, as part of `decloud evaluate`. See <see cref="ProcessorTest"/>.</summary>
[ApiController]
[Route("api/nodes/me/processor-test")]
[Authorize(Roles = "node")]
public class ProcessorTestController(ProcessorTest tests, DataStore dataStore) : ControllerBase
{
    private string? NodeId => User.FindFirst("node_id")?.Value;

    [HttpPost]
    [EnableRateLimiting(ProcessorTest.RateLimit)]
    public ActionResult<ProcessorTestStep> Start([FromBody] ProcessorTestRequest request)
    {
        if (NodeId is not { Length: > 0 } nodeId) return Unauthorized();
        if (request.Cores is < 1 or > ProcessorTest.MaxCores)
            return BadRequest($"Between 1 and {ProcessorTest.MaxCores} cores can be tested");
        return tests.Start(nodeId, request.Cores);
    }

    /// <summary>The round's work is done, its answers follow. Older nodes only send the answers.</summary>
    [HttpPost("{testId}/done")]
    public IActionResult Done(string testId, [FromBody] ProcessorTestDone done)
    {
        if (NodeId is not { } nodeId || tests.Find(nodeId) is not { } run || run.Id != testId) return NotFound();
        return run.Done(done.Fingerprint) ? NoContent() : BadRequest();
    }

    /// <summary>The answers of the round. The result is stored with the node.</summary>
    [HttpPost("{testId}/next")]
    public async Task<ActionResult<ProcessorTestStep>> Next(string testId, [FromBody] ProcessorTestAnswer answer, CancellationToken ct)
    {
        if (NodeId is not { } nodeId || tests.Find(nodeId) is not { } run || run.Id != testId) return NotFound();
        if (await tests.NextAsync(run, answer.States, ct) is not { } step) return BadRequest();
        if (step.Result != null && await dataStore.GetNodeAsync(nodeId) is { } node)
        {
            node.ProcessorSpeed = step.Result;
            await dataStore.SaveNodeAsync(node);
        }
        return step;
    }
}
