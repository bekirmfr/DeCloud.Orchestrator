using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Measures how fast the line between a node and this server is. The server holds the clock,
/// so that a node can't claim more than it has.
///
/// Each direction gets a fixed time, and what arrived in it counts. Waiting until everything has
/// arrived would measure the slowest connection: one that gets stuck, as on phone networks, and the
/// whole line looked slow. Many connections, because a single one is slow over a long distance.
///
/// Download: what the server wrote says nothing, megabytes of it still wait in buffers. So the node
/// says how much it got, with the last bytes of it. Nobody can know those before they arrive.
/// Upload: the server counts what arrives.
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
    public async Task<SpeedTestStep?> NextAsync(SpeedTestRun run, SpeedTestRoundDone done)
    {
        var step = run.FinishRound(done);
        if (step == null)
        {
            logger.LogWarning("Network test of node {NodeId} stopped: the node can't have got what it says", run.NodeId);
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

/// <summary>
/// What the node has to do next: move data over that many connections until the time is up, or until
/// all together have moved Bytes. Result is set when the test is over.
/// </summary>
public record SpeedTestStep(string TestId, string Direction, int Connections, int Seconds, int Bytes, NetworkSpeed? Result = null);

/// <summary>After a download: what each connection got, in the order of the connections. Empty after an upload.</summary>
public record SpeedTestRoundDone(List<SpeedTestPart> Parts);

/// <param name="Bytes">How much arrived.</param>
/// <param name="End">The last 32 bytes of it in upper case hex, or all if there are fewer.</param>
public record SpeedTestPart(long Bytes, string End);

/// <summary>One test of one node.</summary>
public sealed class SpeedTestRun
{
    public const int Connections = 16;
    public const int Seconds = 10;
    /// <summary>A fast line is done earlier: it doesn't need more to be measured.</summary>
    public const int MaxBytes = 250_000_000;
    private const int EndLength = 32;
    private const int PieceLength = 64 * 1024;

    private readonly CancellationTokenSource _end;
    private readonly object _lock = new();
    // The data of connection n is AES in counter mode with the nth key: it can't be guessed or
    // compressed, and the server can work out any part of it again.
    private readonly Aes[] _keys = [.. Enumerable.Range(0, Connections).Select(_ => Aes.Create())];
    private readonly bool[] _taken = new bool[Connections];
    private bool _upload;
    private long? _started;
    private long _arrived;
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

    public SpeedTestStep Step() => new(Id, _upload ? "upload" : "download", Connections, Seconds, MaxBytes);

    /// <summary>
    /// Whether it is this connection's turn. The first one of a direction starts the clock. Each can be
    /// used once.
    /// </summary>
    public bool Take(bool upload, int connection)
    {
        lock (_lock)
        {
            if (upload != _upload || connection is < 0 or >= Connections || _taken[connection]) return false;
            _taken[connection] = true;
            _started ??= Stopwatch.GetTimestamp();
            return true;
        }
    }

    /// <summary>Sends until the node has enough and hangs up.</summary>
    public async Task SendAsync(Stream to, int connection, CancellationToken ct)
    {
        var piece = new byte[PieceLength];
        for (long sent = 0; sent < MaxBytes; sent += piece.Length)
        {
            Fill(piece, connection, sent);
            await to.WriteAsync(piece.AsMemory(0, (int)Math.Min(piece.Length, MaxBytes - sent)), ct);
        }
    }

    /// <summary>Counts what arrives while the time runs.</summary>
    public async Task ReceiveAsync(Stream from, CancellationToken ct)
    {
        var piece = new byte[PieceLength];
        for (int read; (read = await from.ReadAsync(piece, ct)) > 0;)
            lock (_lock)
            {
                if (!_upload || Stopwatch.GetElapsedTime(_started!.Value).TotalSeconds > Seconds || _arrived >= MaxBytes) return;
                _arrived += read;
                _lastArrival = Stopwatch.GetTimestamp();
            }
    }

    /// <summary>The next direction or the result; null when nothing was done, or not honestly.</summary>
    public SpeedTestStep? FinishRound(SpeedTestRoundDone done)
    {
        lock (_lock)
        {
            if (_started is not { } started) return null;

            if (!_upload)
            {
                var took = Stopwatch.GetElapsedTime(started);
                if (done.Parts is not { Count: Connections } parts || parts.Where((p, i) => !IsRight(p, i)).Any()) return null;
                _downloadSpeed = Speed(parts.Sum(p => p.Bytes), took);
                _upload = true;
                Array.Clear(_taken);
                _started = null;
                return Step();
            }

            return Step() with { Direction = "done", Result = new NetworkSpeed
            {
                DownloadBitsPerSecond = _downloadSpeed,
                UploadBitsPerSecond = Speed(_arrived, Stopwatch.GetElapsedTime(started, _lastArrival)),
                MeasuredAt = DateTime.UtcNow,
            } };
        }
    }

    /// <summary>Who stops early gets no better speed: a short burst isn't what the line keeps up.</summary>
    private static long Speed(long bytes, TimeSpan took) =>
        (long)(bytes * 8 / (bytes >= MaxBytes ? Math.Max(took.TotalSeconds, 0.000_001) : Math.Max(took.TotalSeconds, Seconds)));

    private bool IsRight(SpeedTestPart part, int connection)
    {
        if (part.Bytes == 0) return true;
        if (!_taken[connection] || part.Bytes is < 0 or > MaxBytes) return false;
        var length = (int)Math.Min(part.Bytes, EndLength);
        var from = part.Bytes - length;
        var around = new byte[EndLength + 16]; // whole blocks of 16 bytes
        Fill(around, connection, from / 16 * 16);
        return part.End == Convert.ToHexString(around, (int)(from % 16), length);
    }

    /// <summary>The connection's data from a position on, both in whole blocks.</summary>
    private void Fill(byte[] piece, int connection, long position)
    {
        for (var i = 0; i < piece.Length; i += 16)
        {
            BinaryPrimitives.WriteInt64LittleEndian(piece.AsSpan(i), (position + i) / 16);
            BinaryPrimitives.WriteInt64LittleEndian(piece.AsSpan(i + 8), 0);
        }
        // The node's answer may be checked while data is still being sent.
        lock (_keys[connection]) _keys[connection].EncryptEcb(piece, piece, PaddingMode.None);
    }
}
