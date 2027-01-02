using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using DeCloud.Shared;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Models;
using Orchestrator.Models;

namespace Orchestrator.Services;

/// <summary>
/// Measures what the processor of a node or a VM delivers: first its fastest core alone, then all
/// the cores that it claims, together. The server gives out the work (<see cref="ProcessorWork"/>),
/// holds the clock and repeats a few pieces, so a changed node program can't claim more.
/// </summary>
public sealed class ProcessorTest(IConfiguration config, ILogger<ProcessorTest> logger)
{
    public const string RateLimit = "processor-test";
    public const int MaxCores = 256;
    /// <summary>How long after the test a node can be evaluated by it. The network test comes in between.</summary>
    public static readonly TimeSpan GoodFor = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Steps per second that are worth 1 on the scale where a basic core has 1,000. The VPS node, 1,477
    /// on that scale, did 380 million steps per second on one core (30 December 2026).
    /// </summary>
    private readonly double _stepsPerScore = config.GetValue("ProcessorTest:StepsPerScore", 257_600);

    /// <summary>How long one round should take. Short rounds would mostly measure the line.</summary>
    private readonly TimeSpan _round = config.GetValue("ProcessorTest:Round", TimeSpan.FromSeconds(4));
    private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, ProcessorTestRun> _running = new();
    // Checking the answers takes one core of this server. No more than one, whoever tests.
    private readonly SemaphoreSlim _checking = new(1, 1);

    public int Score(long stepsPerSecond) => (int)Math.Round(stepsPerSecond / _stepsPerScore);

    /// <summary>The compute points that this much work is worth.</summary>
    public double Points(long stepsPerSecond, SchedulingConfig scheduling) =>
        stepsPerSecond / _stepsPerScore / scheduling.BaselineBenchmark * scheduling.BaselineOvercommitRatio;

    /// <summary>Gives the first round. Who starts over has given up on the earlier test.</summary>
    /// <param name="who">The node's id, or what a VM goes by here.</param>
    public ProcessorTestStep Start(string who, int cores)
    {
        var run = new ProcessorTestRun(who, cores, _round);
        _running[who] = run;
        _ = Task.Delay(MaxDuration).ContinueWith(_ => End(run));
        return run.NextRound();
    }

    /// <summary>The test that is running there, or null.</summary>
    public ProcessorTestRun? Find(string who) => _running.GetValueOrDefault(who);

    /// <summary>
    /// Ends the round and gives the next one, or the result.
    /// Null when the answer was wrong; the test is over then.
    /// </summary>
    public async Task<ProcessorTestStep?> NextAsync(ProcessorTestRun run, IReadOnlyList<byte[]> states, CancellationToken ct)
    {
        // First the clock, then the check: nobody pays for the time that this takes.
        if (run.Arrived(states) is not { } took) return Refuse(run);

        await _checking.WaitAsync(ct);
        try
        {
            if (!await Task.Run(() => run.IsRight(states), ct)) return Refuse(run);
        }
        finally { _checking.Release(); }

        if (run.Count(took) is not { } speed) return run.NextRound();

        End(run);
        logger.LogInformation(
            "{Who} claims {Claimed} cores and delivers {Delivered} (fastest core {Fastest} M steps/s, all {All})",
            run.Who, speed.ClaimedCores, speed.CoresDelivered, speed.FastestCore / 1_000_000, speed.AllCores / 1_000_000);
        return new ProcessorTestStep(run.Id, [], 0, 0, speed);
    }

    private ProcessorTestStep? Refuse(ProcessorTestRun run)
    {
        logger.LogWarning("Processor test of {Who} stopped: a wrong answer", run.Who);
        End(run);
        return null;
    }

    // Only this run: a new one may have begun.
    private void End(ProcessorTestRun run) => _running.TryRemove(new(run.Who, run));
}

/// <summary>One test of one node or VM.</summary>
public sealed class ProcessorTestRun(string who, int cores, TimeSpan round)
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
    private long _firstStep;
    private long? _started;
    private (TimeSpan Took, byte[] Fingerprint)? _done;

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Who => who;

    /// <summary>New starts for each round, and the clock runs.</summary>
    public ProcessorTestStep NextRound()
    {
        lock (_lock)
        {
            _starts = Enumerable.Range(0, _allCores ? cores * StartsPerCore : 1)
                .Select(_ => RandomNumberGenerator.GetBytes(ProcessorWork.StateBytes)).ToList();
            // Without it, the answers of an earlier round would fit together here too.
            _firstStep = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(sizeof(long))) & ((1L << 53) - 1);
            _started = Stopwatch.GetTimestamp();
            return new ProcessorTestStep(Id, _starts, Pieces, _steps, FirstStep: _firstStep);
        }
    }

    /// <summary>
    /// Stops the clock: the work is done, and the answers with this fingerprint are on their way.
    /// On a slow line they can take longer than the work. False when there is no open round.
    /// </summary>
    public bool Done(byte[] fingerprint)
    {
        lock (_lock)
        {
            if (_started is not { } started) return false;
            _started = null;
            _done = (Stopwatch.GetElapsedTime(started), fingerprint);
            return true;
        }
    }

    /// <summary>
    /// How long the round took: until its fingerprint came, or else these answers, if it sends
    /// no fingerprint. Null when there is no open round, or the answers
    /// have the wrong size or are not those of the fingerprint.
    /// </summary>
    public TimeSpan? Arrived(IReadOnlyList<byte[]> states)
    {
        lock (_lock)
        {
            // First the clock. The fingerprint takes time of its own.
            TimeSpan? arrived = _started is { } started ? Stopwatch.GetElapsedTime(started) : null;
            var done = _done;
            (_started, _done) = (null, null); // each round is answered once
            if (states.Count != _starts.Count || states.Any(s => s?.Length != Pieces * ProcessorWork.StateBytes)) return null;
            if (done == null) return arrived;
            return ProcessorWork.Fingerprint(states).AsSpan().SequenceEqual(done.Value.Fingerprint) ? done.Value.Took : null;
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
            ProcessorWork.RunPiece(before, after, piece, _steps, _firstStep);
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
