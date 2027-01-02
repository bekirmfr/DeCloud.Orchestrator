using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Models;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.SystemVm;
using Orchestrator.Services.VmScheduling;

namespace Orchestrator.Services;

/// <summary>
/// "Check this VM": the owner of a VM pastes one line into it. A small program then does the same
/// calculation as the nodes (<see cref="ProcessorTest"/>), fills the memory and tries the disk,
/// with this server's clock. The code in the line stands for the VM; it works once.
/// </summary>
public sealed class VmChecks(DataStore dataStore, ProcessorTest processorTest, BinaryReleaseResolver releases, ISchedulingConfigService scheduling, ILogger<VmChecks> logger)
{
    public const string RateLimit = "vm-check";

    /// <summary>The release of DeCloud.Builds with the program vm-check. Apart from the system VMs' release, which moves with maintenance.</summary>
    private const string ProgramRelease = "binaries/v1.5.7";

    private static readonly TimeSpan CodeLasts = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, VmCheckRun> _runs = new();

    /// <summary>A code for this VM, in place of an earlier one.</summary>
    public string NewCode(VirtualMachine vm)
    {
        foreach (var (old, run) in _runs)
            if (run.VmId == vm.Id) _runs.TryRemove(old, out _);

        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _runs[code] = new VmCheckRun(vm.Id, vm.NodeId);
        _ = Task.Delay(CodeLasts).ContinueWith(_ => _runs.TryRemove(code, out VmCheckRun? _));
        return code;
    }

    /// <summary>Null when the code is unknown or was used, or the VM has gone or moved since.</summary>
    public async Task<ProcessorTestStep?> StartAsync(string code)
    {
        if (await FindAsync(code) is not var (run, vm) || !run.Take()) return null;
        // As many as were rented, whatever the VM says.
        return processorTest.Start($"vm {vm.Id}", vm.Spec.VirtualCpuCores);
    }

    /// <summary>The round's work is done, its answers follow.</summary>
    public async Task<bool> ProcessorDoneAsync(string code, byte[] fingerprint) =>
        await FindAsync(code) is var (_, vm) && processorTest.Find($"vm {vm.Id}") is { } test && test.Done(fingerprint);

    public async Task<ProcessorTestStep?> ProcessorAsync(string code, IReadOnlyList<byte[]> states, CancellationToken ct)
    {
        if (await FindAsync(code) is not var (run, vm) || processorTest.Find($"vm {vm.Id}") is not { } test) return null;
        var step = await processorTest.NextAsync(test, states, ct);
        if (step?.Result is { } speed) run.Speed = speed;
        return step;
    }

    /// <summary>Milliseconds on this server's clock, for as long as the check runs.</summary>
    public long? Clock(string code) =>
        _runs.TryGetValue(code, out var run) && run.Speed != null ? (long)Stopwatch.GetElapsedTime(run.Began).TotalMilliseconds : null;

    /// <summary>The end of the check: keeps it with the VM.</summary>
    public async Task<bool> FinishAsync(string code, VmCheckReport report)
    {
        if (await FindAsync(code) is not var (run, vm) || run.Speed is not { } speed || !_runs.TryRemove(code, out _)) return false;

        var check = new VmCheck
        {
            CheckedAt = DateTime.UtcNow,
            NodeId = vm.NodeId,
            ProcessorPercent = (int)Math.Round(100 * processorTest.Points(speed.AllCores, await scheduling.GetConfigAsync()) / Math.Max(vm.Spec.ComputePointCost, 1)),
            RentedMemoryBytes = vm.Spec.MemoryBytes,
            MemoryBytes = report.MemoryBytes,
            MemoryTestedBytes = report.MemoryTestedBytes,
            MemoryBytesPerSecond = PerSecond(report.MemoryTestedBytes, report.MemoryReadMilliseconds),
            MemoryDifferent = report.MemoryDifferent,
            DiskBytes = report.DiskBytes,
            DiskWriteBytesPerSecond = PerSecond(report.DiskTestedBytes, report.DiskWriteMilliseconds),
            DiskReadBytesPerSecond = PerSecond(report.DiskTestedBytes, report.DiskReadMilliseconds),
        };
        vm.LastCheck = check;
        await dataStore.SaveVmAsync(vm);
        logger.LogInformation("Check of VM {VmId} on node {NodeId}: {Percent} % of its processor time, memory {Memory}{Low}",
            vm.Id, vm.NodeId, check.ProcessorPercent, check.MemoryLow ? "not all right" : "all right", check.IsLow ? " (low)" : "");
        return true;
    }

    /// <summary>What the pasted line runs: it gets the program, compares it with the signed release, and removes it afterwards.</summary>
    public async Task<string> ScriptAsync(CancellationToken ct)
    {
        var release = await releases.ResolveAsync(ProgramRelease, ct);
        BinaryArtifactInfo intel = release.GetArtifact("vm-check-amd64"), arm = release.GetArtifact("vm-check-arm64");
        return $$"""
            #!/bin/sh
            # DeCloud: checks from inside whether this VM gets what it was rented with.
            set -eu
            case "$(uname -m)" in
              x86_64)  url='{{intel.Url}}'; sum={{intel.Sha256}} ;;
              aarch64) url='{{arm.Url}}'; sum={{arm.Sha256}} ;;
              *) echo "This VM's processor type isn't supported." >&2; exit 1 ;;
            esac
            dir=$(mktemp -d)
            trap 'rm -rf "$dir"' EXIT
            curl -fsSL -o "$dir/vm-check" "$url"
            echo "$sum  $dir/vm-check" | sha256sum -c - >/dev/null || { echo "The download is damaged, please try again." >&2; exit 1; }
            chmod +x "$dir/vm-check"
            "$dir/vm-check" "$1" "$2"
            echo "$1/app/vms/${3:-}"

            """.ReplaceLineEndings("\n");
    }

    private async Task<(VmCheckRun, VirtualMachine)?> FindAsync(string code) =>
        _runs.TryGetValue(code, out var run) && await dataStore.GetVmAsync(run.VmId) is { } vm && vm.NodeId == run.NodeId
            ? (run, vm) : null;

    // The program counts whole milliseconds.
    private static double? PerSecond(long bytes, long milliseconds) => bytes > 0 ? bytes * 1000.0 / Math.Max(milliseconds, 1) : null;

    private sealed class VmCheckRun(string vmId, string nodeId)
    {
        private int _taken;
        public string VmId => vmId;
        public string NodeId => nodeId;
        public long Began { get; } = Stopwatch.GetTimestamp();
        public ProcessorSpeed? Speed { get; set; }
        /// <summary>True for the first who asks.</summary>
        public bool Take() => Interlocked.Exchange(ref _taken, 1) == 0;
    }
}

/// <summary>What the program found. It comes from inside the VM, so it only counts for this VM's page.</summary>
public record VmCheckReport(
    long MemoryBytes, long MemoryTestedBytes, long MemoryReadMilliseconds, bool MemoryDifferent,
    long DiskBytes, long DiskTestedBytes, long DiskWriteMilliseconds, long DiskReadMilliseconds);
