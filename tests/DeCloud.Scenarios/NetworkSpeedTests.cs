using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A node's network speed is what the orchestrator measured, never what the node says. These
/// tests do the node's side themselves, honestly and not.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class NetworkSpeedTests
{
    private const string Path = "/api/nodes/me/network-test";
    private const long GB = 1024L * 1024 * 1024;

    private readonly Stack _stack;
    public NetworkSpeedTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_measured_node_can_be_a_relay_and_is_found_by_its_speed()
    {
        var (nodeId, token) = await new Operator(_stack).RegisterAsync();
        using var node = _stack.NewClient(token);
        node.Timeout = TimeSpan.FromMinutes(2);

        // What its network card can do counts for nothing.
        Assert.DoesNotContain("relay", await EvaluateAsync(node));
        Assert.False((await NodeAsync(node, nodeId)).TryGetProperty("networkSpeed", out _));

        await MeasureAsync(node);
        var speed = (await NodeAsync(node, nodeId)).GetProperty("networkSpeed");
        Assert.InRange(speed.GetProperty("slowerBitsPerSecond").GetInt64(), 50_000_000, long.MaxValue);
        Assert.Contains("relay", await EvaluateAsync(node));
        await DeregisterAsync(node, nodeId);

        // The rule that customers choose, on a node that takes VMs. Its line stays too slow
        // for a relay, which a simulated node can't run.
        using var sim = _stack.NewClient(await SimNodes.TokenAsync(SimNodes.Containers[0]));
        sim.Timeout = TimeSpan.FromMinutes(2);
        await MeasureAsync(sim, downloadMbps: 40);
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 1m);
        using var api = tenant.Api();
        Assert.NotEqual(0, await EligibleAsync(api, 10));
        Assert.Equal(0, await EligibleAsync(api, 1000));
    }

    [Fact]
    public async Task Two_relays_never_get_the_same_addresses()
    {
        var (firstId, firstToken) = await new Operator(_stack).RegisterAsync();
        var (secondId, secondToken) = await new Operator(_stack).RegisterAsync();
        using var first = _stack.NewClient(firstToken);
        using var second = _stack.NewClient(secondToken);
        first.Timeout = second.Timeout = TimeSpan.FromMinutes(2);
        await MeasureAsync(first);
        await MeasureAsync(second);

        // Both become a relay at the same moment.
        var subnets = await Task.WhenAll(RelaySubnetAsync(first), RelaySubnetAsync(second));
        Assert.All(subnets, s => Assert.Matches(@"^10\.20\.\d*[02468]\.0/23$", s));
        Assert.NotEqual(subnets[0], subnets[1]);

        // A relay keeps its own for good.
        Assert.Equal(subnets[0], await RelaySubnetAsync(first));
        await DeregisterAsync(first, firstId);
        await DeregisterAsync(second, secondId);
    }

    [Fact]
    public async Task A_dishonest_node_gets_no_result()
    {
        var (nodeId, token) = await new Operator(_stack).RegisterAsync();
        var (otherId, otherToken) = await new Operator(_stack).RegisterAsync();
        using var node = _stack.NewClient(token);
        using var other = _stack.NewClient(otherToken);

        // It says that more has arrived than it read.
        var test = $"{Path}/{(await StartAsync(node)).GetProperty("testId").GetString()}";
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"{test}/download/0")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await node.PostAsync($"{test}/upload/0", new ByteArrayContent([1]))).StatusCode);
        var parts = await DownloadAsync(node, test, 16, 100_000);
        Assert.Equal(HttpStatusCode.Conflict, (await node.GetAsync($"{test}/download/0")).StatusCode);
        parts[3] = parts[3] with { Bytes = 50_000_000 };
        Assert.Equal(HttpStatusCode.BadRequest, (await node.PostAsJsonAsync($"{test}/next", new { parts })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await node.PostAsJsonAsync($"{test}/next", new { parts })).StatusCode);

        // It hopes that a short burst counts as the speed of its line.
        var step = await StartAsync(node);
        test = $"{Path}/{step.GetProperty("testId").GetString()}";
        await NextAsync(node, test, await DownloadAsync(node, test, 16, 100_000));
        await node.PostAsync($"{test}/upload/0", new ByteArrayContent(new byte[1_000_000]));
        step = await NextAsync(node, test, []);
        Assert.Equal(1_280_000, step.GetProperty("result").GetProperty("downloadBitsPerSecond").GetInt64());
        Assert.Equal(800_000, step.GetProperty("result").GetProperty("uploadBitsPerSecond").GetInt64());

        // One test at a time: the other node waits until the line is free.
        step = await StartAsync(node);
        var waiting = StartAsync(other);
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.False(waiting.IsCompleted);
        await StopAsync(node, step);
        await StopAsync(other, await waiting);

        // The line is not a node's toy: three tests in ten minutes.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await node.PostAsync(Path, null)).StatusCode);
        await DeregisterAsync(node, nodeId);
        await DeregisterAsync(other, otherId);
    }

    [Fact]
    public async Task Evaluating_again_keeps_the_operators_limit_on_GPU_memory()
    {
        var (nodeId, token) = await new Operator(_stack).RegisterAsync();
        using var node = _stack.NewClient(token);
        await EvaluateAsync(node);
        await Tenant.ReadAsync(await node.PostAsJsonAsync($"/api/nodes/{nodeId}/allocate", new { gpuVramPercent = 0.5 }), "allocate");

        await EvaluateAsync(node);

        Assert.Equal(4 * GB, (await NodeAsync(node, nodeId)).GetProperty("allocatedResources").GetProperty("gpuVramBytes").GetInt64());
        await DeregisterAsync(node, nodeId);
    }

    private static async Task MeasureAsync(HttpClient node, int? downloadMbps = null)
    {
        var step = await StartAsync(node);
        var test = $"{Path}/{step.GetProperty("testId").GetString()}";
        var connections = step.GetProperty("connections").GetInt32();
        // What a faster line needs to be done early, or what one of that speed gets in the time.
        var all = step.GetProperty("bytes").GetInt32();
        var down = downloadMbps is { } mbps ? mbps * 125_000 * step.GetProperty("seconds").GetInt32() : all;
        await NextAsync(node, test, await DownloadAsync(node, test, connections, down / connections));

        foreach (var sent in await Task.WhenAll(Enumerable.Range(0, connections)
            .Select(i => node.PostAsync($"{test}/upload/{i}", new ByteArrayContent(new byte[all / connections])))))
            Assert.Equal(HttpStatusCode.NoContent, sent.StatusCode);
        Assert.True((await NextAsync(node, test, [])).TryGetProperty("result", out _));
    }

    private static async Task<JsonElement> StartAsync(HttpClient node) =>
        await PlainAsync(await node.PostAsync(Path, null));

    private static async Task<JsonElement> NextAsync(HttpClient node, string test, List<Part> parts) =>
        await PlainAsync(await node.PostAsJsonAsync($"{test}/next", new { parts }));

    private sealed record Part(long Bytes, string End);

    /// <summary>Says that a round is done which was not even begun.</summary>
    private static async Task StopAsync(HttpClient node, JsonElement step) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await node.PostAsJsonAsync(
            $"{Path}/{step.GetProperty("testId").GetString()}/next", new { parts = Array.Empty<Part>() })).StatusCode);

    /// <summary>Reads that much on each connection and hangs up.</summary>
    private static async Task<List<Part>> DownloadAsync(HttpClient node, string test, int connections, int bytes) =>
        [.. await Task.WhenAll(Enumerable.Range(0, connections).Select(async i =>
        {
            using var answer = await node.GetAsync($"{test}/download/{i}", HttpCompletionOption.ResponseHeadersRead);
            var data = new byte[bytes];
            await (await answer.Content.ReadAsStreamAsync()).ReadExactlyAsync(data);
            return new Part(bytes, Convert.ToHexString(data[^32..]));
        }))];

    /// <summary>Evaluates a machine that is good enough for a relay, and returns the roles it gets.</summary>
    private static async Task<List<string>> EvaluateAsync(HttpClient node) =>
        [.. (await EvaluationAsync(node)).GetProperty("obligations").EnumerateArray().Select(o => o.GetProperty("role").GetString()!)];

    private static async Task<string?> RelaySubnetAsync(HttpClient node)
    {
        var state = (await EvaluationAsync(node)).GetProperty("obligationStates").GetProperty("relay").GetProperty("stateJson").GetString()!;
        return JsonSerializer.Deserialize<JsonElement>(state).GetProperty("relaySubnet").GetString();
    }

    private static async Task<JsonElement> EvaluationAsync(HttpClient node)
    {
        await ProcessorTests.MeasureAsync(node, 16);
        return await PlainAsync(await node.PostAsJsonAsync("/api/nodes/me/evaluate", new
        {
            cpu = new { model = "test", physicalCores = 16, logicalCores = 16 },
            memory = new { totalBytes = 32 * GB },
            storage = new[] { new { totalBytes = 500 * GB } },
            supportsGpu = true,
            gpus = new[] { new { model = "test", memoryBytes = 8 * GB, isAvailableForProxiedSharing = true } },
            network = new { publicIp = "192.0.2.7", privateIp = "192.0.2.7", natType = 1, bandwidthBitsPerSecond = 10_000_000_000 },
        }));
    }

    /// <summary>The answers that nodes get have no "success" and "data" around them.</summary>
    private static async Task<JsonElement> PlainAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode} {text}");
        return JsonSerializer.Deserialize<JsonElement>(text);
    }

    private static async Task<JsonElement> NodeAsync(HttpClient node, string nodeId) =>
        (await Tenant.ReadAsync(await node.GetAsync($"/api/nodes/{nodeId}"), "node")).GetProperty("data");

    private static async Task<int> EligibleAsync(HttpClient api, int mbps) =>
        (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/vms/scheduling/preview", new
        {
            constraints = new[] { new { target = "node.network.speedMbps", @operator = "gte", value = mbps } },
        }), "preview")).GetProperty("data").GetProperty("eligible").GetInt32();

    private static async Task DeregisterAsync(HttpClient node, string nodeId) =>
        await Tenant.ReadAsync(await node.PostAsJsonAsync($"/api/nodes/{nodeId}/deregister", new { reason = "scenario test" }), "deregister");
}
