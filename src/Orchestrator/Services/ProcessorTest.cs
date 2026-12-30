using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using DeCloud.Shared;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Measures what a node's processor delivers: first its fastest core alone, then all the cores
/// that the node claims, together. The server gives out the work (<see cref="ProcessorWork"/>),
/// holds the clock and repeats a few pieces, so a changed node program can't claim more.
/// </summary>
public sealed class ProcessorTest(DataStore dataStore, IConfiguration config, ILogger<ProcessorTest> logger)
{
    public const string RateLimit = "processor-test";
    public const int MaxCores = 256;

    /// <summary>How long one round should take. Short rounds would mostly measure the line.</summary>
    private readonly TimeSpan _round = config.GetValue("ProcessorTest:Round", TimeSpan.FromSeconds(4));
    private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, ProcessorTestRun> _running = new();
    // Checking the answers takes one core of this server. No more than one, whoever tests.
    private readonly SemaphoreSlim _checking = new(1, 1);

    /// <summary>Gives the first round. A node that starts over has given up on its earlier test.</summary>
    public ProcessorTestStep Start(string nodeId, int cores)
    {
        var run = new ProcessorTestRun(nodeId, cores, _round);
        _running[nodeId] = run;
        _ = Task.Delay(MaxDuration).ContinueWith(_ => End(run));
        return run.NextRound();
    }

    /// <summary>The test that this node is doing, or null.</summary>
    public ProcessorTestRun? Find(string nodeId, string testId) =>
        _running.TryGetValue(nodeId, out var run) && run.Id == testId ? run : null;

    /// <summary>
    /// Ends the round and gives the next one, or the result, which is stored with the node.
    /// Null when the answer was wrong; the test is over then.
    /// </summary>
    public async Task<ProcessorTestStep?> NextAsync(ProcessorTestRun run, IReadOnlyList<byte[]> states, CancellationToken ct)
    {
        // First the clock, then the check: the node doesn't pay for the time that this takes.
        if (run.Arrived(states) is not { } took) return Refuse(run);

        await _checking.WaitAsync(ct);
        try
        {
            if (!await Task.Run(() => run.IsRight(states), ct)) return Refuse(run);
        }
        finally { _checking.Release(); }

        if (run.Count(took) is not { } speed) return run.NextRound();

        End(run);
        if (await dataStore.GetNodeAsync(run.NodeId) is { } node)
        {
            node.ProcessorSpeed = speed;
            await dataStore.SaveNodeAsync(node);
        }
        logger.LogInformation(
            "Node {NodeId} claims {Claimed} cores and delivers {Delivered} (fastest core {Fastest} M steps/s, all {All})",
            run.NodeId, speed.ClaimedCores, speed.CoresDelivered, speed.FastestCore / 1_000_000, speed.AllCores / 1_000_000);
        return new ProcessorTestStep(run.Id, [], 0, 0, speed);
    }

    private ProcessorTestStep? Refuse(ProcessorTestRun run)
    {
        logger.LogWarning("Processor test of node {NodeId} stopped: a wrong answer", run.NodeId);
        End(run);
        return null;
    }

    // Only this run: the node may have begun a new one.
    private void End(ProcessorTestRun run) => _running.TryRemove(new(run.NodeId, run));
}

/// <summary>One test of one node.</summary>
public sealed class ProcessorTestRun(string nodeId, int cores, TimeSpan round)
{
    /// <summary>
    /// With all cores, each has many starts to work through (half as many per thread where a core
    /// runs two). The fast ones then take on more of them, instead of waiting for the slowest.
    /// </summary>
    private const int StartsPerCore = 16;
    /// <summary>
    /// Pieces that the server repeats per round, together about an eighth of one core's round.
    /// Who invents a fifth of the pieces is caught five times out of six, in every round.
    /// </summary>
    private const int Checks = 8;
    /// <summary>The best of these counts: a machine can't do more than it can, but other programs may disturb it.</summary>
    private const int RoundsThatCount = 3;
    private const int FirstSteps = 10_000;
    private const int MaxSteps = 100_000_000;
    // The first rounds mostly measure the line, so they grow in steps.
    private const int MaxGrowth = 8;

    private readonly object _lock = new();
    private bool _allCores;
    private int Pieces => _allCores ? 8 : 64;
    private int _steps = FirstSteps;
    private int _counted;
    private double _best;
    private double _fastestCore;
    private List<byte[]> _starts = [];
    private long? _started;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string NodeId { get; } = nodeId;

    /// <summary>New starts for each round, and the clock runs.</summary>
    public ProcessorTestStep NextRound()
    {
        lock (_lock)
        {
            _starts = Enumerable.Range(0, _allCores ? cores * StartsPerCore : 1)
                .Select(_ => RandomNumberGenerator.GetBytes(ProcessorWork.StateBytes)).ToList();
            _started = Stopwatch.GetTimestamp();
            return new ProcessorTestStep(Id, _starts, Pieces, _steps);
        }
    }

    /// <summary>Stops the clock. Null when there is no open round or the answer has the wrong size.</summary>
    public TimeSpan? Arrived(IReadOnlyList<byte[]> states)
    {
        lock (_lock)
        {
            if (_started is not { } started) return null;
            _started = null; // each round is answered once
            if (states.Count != _starts.Count || states.Any(s => s?.Length != Pieces * ProcessorWork.StateBytes)) return null;
            return Stopwatch.GetElapsedTime(started);
        }
    }

    /// <summary>Repeats some pieces that nobody can foresee.</summary>
    public bool IsRight(IReadOnlyList<byte[]> states)
    {
        var after = new byte[ProcessorWork.StateBytes];
        for (var i = 0; i < Checks; i++)
        {
            var start = RandomNumberGenerator.GetInt32(states.Count);
            var piece = RandomNumberGenerator.GetInt32(Pieces);
            var claimed = states[start].AsSpan();
            ReadOnlySpan<byte> before = piece == 0
                ? _starts[start]
                : claimed.Slice((piece - 1) * ProcessorWork.StateBytes, ProcessorWork.StateBytes);
            ProcessorWork.RunPiece(before, after, piece, _steps);
            if (!claimed.Slice(piece * ProcessorWork.StateBytes, ProcessorWork.StateBytes).SequenceEqual(after)) return false;
        }
        return true;
    }

    /// <summary>Takes a right answer into account. The result after the last round, else null.</summary>
    public ProcessorSpeed? Count(TimeSpan took)
    {
        lock (_lock)
        {
            // Four rows of steps, see ProcessorWork.
            var speed = 4.0 * Pieces * _steps * _starts.Count / Math.Max(took.TotalSeconds, 0.000_001);
            if (took < round / 2 && _steps < MaxSteps)
            {
                var next = _steps * round.TotalSeconds / Math.Max(took.TotalSeconds, 0.000_001);
                _steps = (int)Math.Min(Math.Clamp(next, _steps * 2.0, _steps * (double)MaxGrowth), MaxSteps);
                return null;
            }

            _best = Math.Max(_best, speed);
            if (++_counted < RoundsThatCount) return null;

            if (!_allCores)
            {
                (_fastestCore, _best, _counted, _allCores, _steps) = (_best, 0, 0, true, FirstSteps);
                return null;
            }
            return new ProcessorSpeed
            {
                ClaimedCores = cores,
                FastestCore = (long)_fastestCore,
                AllCores = (long)Math.Max(_best, _fastestCore),
                MeasuredAt = DateTime.UtcNow,
            };
        }
    }
}
