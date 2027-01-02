using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared;
using DeCloud.Shared.Models;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// What a node's processor delivers is what the orchestrator measured, never what the node says.
/// These tests do the node's side themselves, honestly and not.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class ProcessorTests(Stack stack)
{
    private const string Path = "/api/nodes/me/processor-test";

    [Fact]
    public async Task A_node_that_claims_more_cores_than_it_has_is_shown_with_what_it_delivers()
    {
        var (nodeId, token) = await new Operator(stack).RegisterAsync();
        using var node = stack.NewClient(token);
        Assert.False((await NodeAsync(node, nodeId)).TryGetProperty("processorSpeed", out _));

        // No points without the measurement.
        var claims = new HardwareInventory
        {
            Cpu = new CpuInfo { PhysicalCores = 16, LogicalCores = 16, BenchmarkScore = 1_000_000 },
            Memory = new MemoryInfo { TotalBytes = 16L << 30 },
            Storage = [new StorageInfo { DevicePath = "/dev/sda", MountPoint = "/", TotalBytes = 1000L << 30 }],
        };
        using (var refused = await node.PostAsJsonAsync("/api/nodes/me/evaluate", claims))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("measured", await refused.Content.ReadAsStringAsync());
        }

        // It says 16 and does the work on one, a core after the other.
        await MeasureAsync(node, 16);
        var speed = (await NodeAsync(node, nodeId)).GetProperty("processorSpeed");
        Assert.Equal(16, speed.GetProperty("claimedCores").GetInt32());
        var delivered = speed.GetProperty("coresDelivered").GetDouble();
        Assert.InRange(delivered, 1, 3);

        // The points are for the work, not for the claims.
        var evaluation = (await PlainAsync(await node.PostAsJsonAsync("/api/nodes/me/evaluate", claims))).GetProperty("performanceEvaluation");
        Assert.NotEqual(1_000_000, evaluation.GetProperty("benchmarkScore").GetInt32());
        var perCoreDelivered = evaluation.GetProperty("cappedBenchmarkScore").GetInt32() / 1000.0 * 4;
        Assert.InRange(evaluation.GetProperty("totalComputePoints").GetDouble(), perCoreDelivered * (delivered - 0.2), perCoreDelivered * (delivered + 0.2));
        await DeregisterAsync(node, nodeId);
    }

    [Fact]
    public async Task A_dishonest_node_gets_no_result()
    {
        var (nodeId, token) = await new Operator(stack).RegisterAsync();
        var (otherId, otherToken) = await new Operator(stack).RegisterAsync();
        using var node = stack.NewClient(token);
        using var other = stack.NewClient(otherToken);
        try
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await other.PostAsJsonAsync(Path, new { cores = 0 })).StatusCode);

            // Invented numbers.
            var step = await StartAsync(node, 4);
            var states = Work(step);
            Assert.Equal(HttpStatusCode.NotFound, (await AnswerAsync(other, step, states)).StatusCode);
            foreach (var s in states) Random.Shared.NextBytes(s);
            Assert.Equal(HttpStatusCode.BadRequest, (await AnswerAsync(node, step, states)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await AnswerAsync(node, step, Work(step))).StatusCode);

            // The right numbers of the round before.
            step = await StartAsync(node, 4);
            states = Work(step);
            step = await PlainAsync(await AnswerAsync(node, step, states));
            Assert.Equal(HttpStatusCode.BadRequest, (await AnswerAsync(node, step, states)).StatusCode);

            // Nothing at all.
            step = await StartAsync(node, 4);
            Assert.Equal(HttpStatusCode.BadRequest, (await AnswerAsync(node, step, [])).StatusCode);

            // Checking takes the server's time: three tests in ten minutes.
            Assert.Equal(HttpStatusCode.TooManyRequests, (await node.PostAsJsonAsync(Path, new { cores = 4 })).StatusCode);
            Assert.False((await NodeAsync(node, nodeId)).TryGetProperty("processorSpeed", out _));
        }
        finally
        {
            // Left behind, they would disturb the other tests.
            await DeregisterAsync(node, nodeId);
            await DeregisterAsync(other, otherId);
        }
    }

    [Fact]
    public async Task A_slow_line_does_not_make_the_processor_slow()
    {
        var (nodeId, token) = await new Operator(stack).RegisterAsync();
        using var node = stack.NewClient(token);

        var fast = await FastestCoreAsync(TimeSpan.Zero);
        // The answers take several times as long as the work (0.1 seconds here).
        var slow = await FastestCoreAsync(TimeSpan.FromSeconds(0.5));
        Assert.InRange(slow, fast / 3, fast * 3);

        // Who stops the clock with one fingerprint can't come with other answers.
        var step = await StartAsync(node, 4);
        var states = Work(step);
        Assert.Equal(HttpStatusCode.NoContent, (await DoneAsync(step, [new byte[32]])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await DoneAsync(step, states)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AnswerAsync(node, step, states)).StatusCode);
        await DeregisterAsync(node, nodeId);

        async Task<long> FastestCoreAsync(TimeSpan sending)
        {
            var step = await StartAsync(node, 1);
            while (!step.TryGetProperty("result", out _))
            {
                var states = Work(step);
                Assert.Equal(HttpStatusCode.NoContent, (await DoneAsync(step, states)).StatusCode);
                await Task.Delay(sending);
                step = await PlainAsync(await AnswerAsync(node, step, states));
            }
            return step.GetProperty("result").GetProperty("fastestCore").GetInt64();
        }

        Task<HttpResponseMessage> DoneAsync(JsonElement step, List<byte[]> states) =>
            node.PostAsJsonAsync($"{Path}/{step.GetProperty("testId").GetString()}/done", new { fingerprint = ProcessorWork.Fingerprint(states) });
    }

    /// <summary>Lets the orchestrator measure this node, which does all the work on one core.</summary>
    internal static async Task MeasureAsync(HttpClient node, int cores)
    {
        var step = await StartAsync(node, cores);
        while (!step.TryGetProperty("result", out _))
            step = await PlainAsync(await AnswerAsync(node, step, Work(step)));
    }

    internal static List<byte[]> Work(JsonElement step) =>
        [.. step.GetProperty("starts").EnumerateArray().Select(s => ProcessorWork.Run(
            s.GetBytesFromBase64(), step.GetProperty("pieces").GetInt32(), step.GetProperty("stepsPerPiece").GetInt32(), firstStep: step.GetProperty("firstStep").GetInt64()))];

    private static async Task<JsonElement> StartAsync(HttpClient node, int cores) =>
        await PlainAsync(await node.PostAsJsonAsync(Path, new { cores }));

    private static Task<HttpResponseMessage> AnswerAsync(HttpClient node, JsonElement step, List<byte[]> states) =>
        node.PostAsJsonAsync($"{Path}/{step.GetProperty("testId").GetString()}/next", new { states });

    internal static async Task<JsonElement> PlainAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode} {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task<JsonElement> NodeAsync(HttpClient node, string nodeId) =>
        (await Tenant.ReadAsync(await node.GetAsync($"/api/nodes/{nodeId}"), "node")).GetProperty("data");

    private static async Task DeregisterAsync(HttpClient node, string nodeId) =>
        await Tenant.ReadAsync(await node.PostAsJsonAsync($"/api/nodes/{nodeId}/deregister", new { reason = "scenario test" }), "deregister");
}
