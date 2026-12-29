using System.Diagnostics;
using System.Security.Cryptography;
using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Measures how fast the line between a node and this server is. The server holds the clock,
/// so that a node can't claim more than it has.
///
/// A direction is measured in rounds that grow until one takes long enough to mean something.
/// Download: the data ends with a code that nobody can know before it has all arrived, and the
/// clock stops when the node sends it back. What the server wrote says nothing: on a slow line
/// megabytes of it still wait in buffers. Upload: the server counts what arrives.
///
/// One test at a time: two would share this server's line and both look slow. The next one waits.
/// </summary>
public sealed class NetworkSpeedTest(DataStore dataStore, ILogger<NetworkSpeedTest> logger)
{
    public const string RateLimit = "network-test";

    private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(3);
    private readonly SemaphoreSlim _line = new(1, 1);
    private volatile SpeedTestRun? _running;

    /// <summary>Waits until the line is free and gives the first round.</summary>
    public async Task<SpeedTestStep> StartAsync(string nodeId, CancellationToken ct)
    {
        // A node that starts over has given up on its earlier test.
        if (_running is { } earlier && earlier.NodeId == nodeId)
            earlier.End();

        await _line.WaitAsync(ct);
        var run = new SpeedTestRun(nodeId, MaxDuration);
        _running = run;
        run.Ended.Register(() => { _running = null; _line.Release(); });
        return run.Step();
    }

    /// <summary>The test that this node is doing, or null.</summary>
    public SpeedTestRun? Find(string nodeId, string testId) =>
        _running is { } run && run.NodeId == nodeId && run.Id == testId ? run : null;

    /// <summary>Ends the round. After the last one, the result is stored with the node.</summary>
    public async Task<SpeedTestStep?> NextAsync(SpeedTestRun run, IReadOnlyList<string> codes)
    {
        var step = run.FinishRound(codes);
        if (step == null)
        {
            logger.LogWarning("Network test of node {NodeId} stopped: a round was not complete", run.NodeId);
            run.End();
            return null;
        }
        if (step.Result is not { } speed) return step;

        run.End();
        if (await dataStore.GetNodeAsync(run.NodeId) is { } node)
        {
            node.NetworkSpeed = speed;
            await dataStore.SaveNodeAsync(node);
        }
        logger.LogInformation("Node {NodeId} measured: {Down:F1} Mbps down, {Up:F1} Mbps up",
            run.NodeId, speed.DownloadBitsPerSecond / 1e6, speed.UploadBitsPerSecond / 1e6);
        return step;
    }
}

/// <summary>What the node has to do next. Result is set when the test is over.</summary>
public record SpeedTestStep(string TestId, string Direction, int Connections, int BytesPerConnection, NetworkSpeed? Result = null);

/// <summary>One test of one node.</summary>
public sealed class SpeedTestRun
{
    public const int Connections = 4;
    /// <summary>250 MB over all connections.</summary>
    public const int MaxBytesPerConnection = 62_500_000;
    private const int FirstBytesPerConnection = 64 * 1024;
    private const int CodeLength = 32;
    // Small rounds can ride on a burst that the line doesn't keep up, so rounds grow in steps.
    private const int MaxGrowth = 8;
    private static readonly TimeSpan LongEnough = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Aim = TimeSpan.FromSeconds(5);
    private static readonly byte[] Filler = RandomNumberGenerator.GetBytes(64 * 1024); // can't be compressed

    private readonly CancellationTokenSource _end;
    private readonly object _lock = new();
    private bool _upload;
    private int _bytes = FirstBytesPerConnection;
    private byte[][] _codes = NewCodes();
    private readonly bool[] _taken = new bool[Connections];
    private int _arrived;
    private long? _started;
    private long _lastArrival;
    private long _downloadSpeed;

    public SpeedTestRun(string nodeId, TimeSpan maxDuration)
    {
        NodeId = nodeId;
        _end = new CancellationTokenSource(maxDuration);
        Ended = _end.Token;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string NodeId { get; }
    public CancellationToken Ended { get; }
    public void End() => _end.Cancel();

    public SpeedTestStep Step() => new(Id, _upload ? "upload" : "download", Connections, _bytes);

    /// <summary>
    /// The size of this connection's part, or null when it is not its turn. The first part of a
    /// round starts the clock. Each part is given out once.
    /// </summary>
    public int? Take(bool upload, int connection)
    {
        lock (_lock)
        {
            if (upload != _upload || connection is < 0 or >= Connections || _taken[connection]) return null;
            _taken[connection] = true;
            _started ??= Stopwatch.GetTimestamp();
            return _bytes;
        }
    }

    public async Task SendAsync(Stream to, int connection, int bytes, CancellationToken ct)
    {
        for (var left = bytes - CodeLength; left > 0;)
        {
            var piece = Math.Min(left, Filler.Length);
            await to.WriteAsync(Filler.AsMemory(0, piece), ct);
            left -= piece;
        }
        await to.WriteAsync(_codes[connection], ct);
    }

    public async Task<bool> ReceiveAsync(Stream from, int bytes, CancellationToken ct)
    {
        var piece = new byte[64 * 1024];
        long total = 0;
        for (int read; total <= bytes && (read = await from.ReadAsync(piece, ct)) > 0;)
            total += read;
        if (total != bytes) return false;
        lock (_lock)
        {
            _arrived++;
            _lastArrival = Stopwatch.GetTimestamp();
        }
        return true;
    }

    /// <summary>The next round or the result; null when the round was not done, or not honestly.</summary>
    public SpeedTestStep? FinishRound(IReadOnlyList<string> codes)
    {
        lock (_lock)
        {
            if (_started is not { } started) return null;
            if (_upload ? _arrived != Connections : !codes.SequenceEqual(_codes.Select(Convert.ToHexString)))
                return null;

            var took = Stopwatch.GetElapsedTime(started, _upload ? _lastArrival : Stopwatch.GetTimestamp());
            var perSecond = _bytes / Math.Max(took.TotalSeconds, 0.000_001);
            var measured = took >= LongEnough || _bytes >= MaxBytesPerConnection;
            var speed = (long)(perSecond * Connections * 8);

            if (measured && _upload)
                return Step() with { Direction = "done", Result = new NetworkSpeed
                {
                    DownloadBitsPerSecond = _downloadSpeed,
                    UploadBitsPerSecond = speed,
                    MeasuredAt = DateTime.UtcNow,
                } };

            if (measured)
            {
                _downloadSpeed = speed;
                _upload = true;
                _bytes = FirstBytesPerConnection;
            }
            else
            {
                var next = Math.Clamp(perSecond * Aim.TotalSeconds, _bytes * 2.0, _bytes * (double)MaxGrowth);
                _bytes = (int)Math.Min(next, MaxBytesPerConnection);
            }
            _codes = NewCodes();
            Array.Clear(_taken);
            _arrived = 0;
            _started = null;
            return Step();
        }
    }

    private static byte[][] NewCodes() =>
        Enumerable.Range(0, Connections).Select(_ => RandomNumberGenerator.GetBytes(CodeLength)).ToArray();
}
