using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;

namespace Orchestrator.Controllers;

/// <summary>Several VMs that belong together (<see cref="Solution"/>). Everyone sees only their own.</summary>
[ApiController]
[Route("api/solutions")]
[Authorize]
[RequestSizeLimit(1024 * 1024)]
public class SolutionsController(DataStore dataStore, SolutionService solutions) : ControllerBase
{
    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;

    /// <param name="vmId">Only those with this VM. Null: all.</param>
    [HttpGet]
    public async Task<ActionResult<ApiResponse<List<SolutionView>>>> List([FromQuery] string? vmId = null)
    {
        var views = new List<SolutionView>();
        foreach (var solution in vmId == null
                     ? await dataStore.GetSolutionsAsync(UserId)
                     : await dataStore.GetSolutionsWithVmAsync(UserId, vmId))
            views.Add(await ViewAsync(solution));
        return Ok(ApiResponse<List<SolutionView>>.Ok(views));
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<ApiResponse<SolutionView>>> Get(string id) =>
        await dataStore.GetSolutionAsync(id, UserId) is { } solution
            ? Ok(ApiResponse<SolutionView>.Ok(await ViewAsync(solution)))
            : Missing();

    [HttpPost]
    public Task<ActionResult<ApiResponse<SolutionView>>> Create([FromBody] SolutionDesign design) =>
        RunAsync(async () => await ViewAsync(await solutions.CreateAsync(UserId, design)));

    [HttpPut("{id}")]
    public Task<ActionResult<ApiResponse<SolutionView>>> Update(string id, [FromBody] SolutionDesign design) =>
        RunAsync(async () => await solutions.UpdateAsync(UserId, id, design) is { } solution ? await ViewAsync(solution) : null);

    /// <summary>Its VMs stay.</summary>
    [HttpDelete("{id}")]
    public async Task<ActionResult<ApiResponse<bool>>> Delete(string id) =>
        await dataStore.DeleteSolutionAsync(id, UserId) ? Ok(ApiResponse<bool>.Ok(true)) : Missing();

    /// <summary>
    /// The dry run of a design, saved or not: where everything would go now, the price, and what
    /// doesn't fit. Starts nothing.
    /// </summary>
    [HttpPost("check")]
    public Task<ActionResult<ApiResponse<SolutionCheck>>> Check([FromBody] SolutionDesign design, CancellationToken ct) =>
        RunAsync<SolutionCheck>(async () =>
        {
            await solutions.ValidateAsync(UserId, design);
            return await solutions.CheckAsync(UserId, design, ct);
        });

    /// <summary>
    /// Starts everything that is still to be done. The answer holds the passwords of new VMs, and
    /// nothing else ever does.
    /// </summary>
    [HttpPost("{id}/apply")]
    public Task<ActionResult<ApiResponse<AppliedView>>> Apply(string id, [FromBody] SolutionApply asked, CancellationToken ct) =>
        RunAsync(async () => await solutions.ApplyAsync(UserId, id, asked, ct) is { } applied
            ? new AppliedView(await ViewAsync(applied.Solution), applied.Results) : null);

    private async Task<SolutionView> ViewAsync(Solution solution) => new(solution, await solutions.HealthAsync(solution));

    private async Task<ActionResult<ApiResponse<T>>> RunAsync<T>(Func<Task<T?>> action) where T : class
    {
        try
        {
            return await action() is { } result ? Ok(ApiResponse<T>.Ok(result)) : Missing();
        }
        catch (SolutionRefusedException ex)
        {
            return ex.Code is "CHANGED_MEANWHILE" or "PLAN_CHANGED"
                ? Conflict(ApiResponse<T>.Fail(ex.Code, ex.Message))
                : BadRequest(ApiResponse<T>.Fail(ex.Code, ex.Message));
        }
    }

    private NotFoundObjectResult Missing() => NotFound(ApiResponse<bool>.Fail("NOT_FOUND", "Solution not found"));

    public sealed record SolutionView(Solution Solution, SolutionHealth Health);

    public sealed record AppliedView(SolutionView Solution, List<PartResult> Results);
}
