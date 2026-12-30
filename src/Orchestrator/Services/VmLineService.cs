using System.Collections.Concurrent;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Enums;
using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// The private connections between VMs that their solutions ask for (<see cref="Solution.LinesInForce"/>).
///
/// A connection is WireGuard inside the two VMs. Each VM makes its own key, so nothing here could
/// read what goes over it. A VM that is called has the port of its WireGuard opened like any
/// other public port, by way of the relay if its node has none of its own; the calling VM dials it.
///
/// This works out again and again what every VM must be set up with, from the solutions and from
/// where the VMs are now. Its node gets that with every heartbeat and does the rest. So a move, a
/// rebuild, a new relay or a restart of anything needs no steps of its own.
/// </summary>
public sealed class VmLineService(
    DataStore dataStore, DirectAccessService ports, ILogger<VmLineService> logger) : BackgroundService
{
    /// <summary>The port of WireGuard inside every VM, the same as in the node's VmLineSetup.</summary>
    public const int ListenPort = 51871;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>VMs whose port is being opened or closed: it waits for a node.</summary>
    private readonly ConcurrentDictionary<string, byte> _atPort = new();
    private volatile Dictionary<string, VmLines>? _wanted;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(ct))
            try { _wanted = await WorkOutAsync(ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "The private connections could not be worked out. Nodes keep what they have");
            }
    }

    /// <summary>What the node is told. Null, "leave everything as it is", until all are known.</summary>
    public Dictionary<string, VmLines>? ForNode(IEnumerable<VirtualMachine> vmsHere) =>
        _wanted is { } wanted
            ? vmsHere.Where(vm => wanted.ContainsKey(vm.Id)).ToDictionary(vm => vm.Id, vm => wanted[vm.Id])
            : null;

    /// <summary>Notes how a VM's end is, as its node reports it.</summary>
    /// <returns>Whether that is news, so that the VM has to be saved.</returns>
    public async Task<bool> NoteAsync(VirtualMachine vm, VmLinesReport report)
    {
        if (vm.Lines is not { } end) return false;
        // Other nodes and the owner get to see it, so only what makes sense is taken from a node.
        report = report with
        {
            PublicKey = IsKey(report.PublicKey) ? report.PublicKey : null,
            Up = (report.Up ?? []).Where(IsKey).Distinct().Take(500).ToList(),
            Problem = report.Problem is { Length: > 300 } text ? text[..300]
                : report.PublicKey != null && !IsKey(report.PublicKey) ? "Its node reports no usable key." : report.Problem,
        };
        if (report is { PublicKey: null, Problem: null })
        {
            // Nothing is left in the VM. Unless it was connected again meanwhile, that was the last of it.
            if ((await dataStore.GetLinesInForceAsync()).Any(l => l.Line.FromVmId == vm.Id || l.Line.ToVmId == vm.Id)) return false;
            vm.Lines = null;
            return true;
        }
        if ((report.PublicKey ?? end.PublicKey) == end.PublicKey && report.Problem == end.Problem &&
            report.Up.Order().SequenceEqual(end.Up.Order())) return false;
        vm.Lines = end with { PublicKey = report.PublicKey ?? end.PublicKey, Problem = report.Problem, Up = report.Up };
        return true;
    }

    private static bool IsKey(string? value) =>
        value is { Length: 44 } && Convert.TryFromBase64String(value, new byte[33], out var length) && length == 32;

    private async Task<Dictionary<string, VmLines>> WorkOutAsync(CancellationToken ct)
    {
        var ends = new Dictionary<string, VirtualMachine>();
        var lines = new List<AppliedLine>();
        foreach (var (ownerId, line) in await dataStore.GetLinesInForceAsync())
            if (await EndAsync(line.FromVmId, ownerId) is { } from && await EndAsync(line.ToVmId, ownerId) is { } to)
            {
                (ends[from.Id], ends[to.Id]) = (from, to);
                lines.Add(line);
            }

        foreach (var vm in ends.Values)
        {
            if (vm.Lines == null)
            {
                vm.Lines = new VmLineEnd(await FreeAddressAsync(vm.OwnerId!));
                await dataStore.SaveVmAsync(vm);
            }
            if (lines.Any(l => l.ToVmId == vm.Id)) KeepPort(vm, open: true, ct);
        }

        var wanted = new Dictionary<string, VmLines>();
        foreach (var vm in dataStore.GetActiveVMs())
        {
            // Also of a VM that has no lines any more: after a move its ports are opened again, maybe later than its last line went.
            if (!lines.Any(l => l.ToVmId == vm.Id)) KeepPort(vm, open: false, ct);
            if (vm.Lines != null && !ends.ContainsKey(vm.Id)) wanted[vm.Id] = new VmLines(null, []);
        }
        foreach (var vm in ends.Values)
        {
            var peers = new List<VmLinePeer>();
            foreach (var others in lines.Where(l => l.FromVmId == vm.Id || l.ToVmId == vm.Id)
                         .GroupBy(l => l.FromVmId == vm.Id ? l.ToVmId : l.FromVmId).OrderBy(g => g.Key))
                if (await PeerAsync(vm, ends[others.Key], others.ToList()) is { } peer) peers.Add(peer);
            wanted[vm.Id] = new VmLines(vm.Lines!.Address, peers);
        }
        return wanted;
    }

    private async Task<VirtualMachine?> EndAsync(string vmId, string ownerId) =>
        await dataStore.GetVmAsync(vmId) is { Status: not (VmStatus.Deleted or VmStatus.Deleting) } vm && vm.OwnerId == ownerId ? vm : null;

    /// <param name="lines">Of these two VMs, in either direction.</param>
    /// <returns>Null while something of the other VM isn't known yet.</returns>
    private async Task<VmLinePeer?> PeerAsync(VirtualMachine vm, VirtualMachine other, List<AppliedLine> lines)
    {
        if (other.Lines is not { PublicKey: { } key } end) return null;
        var calls = lines.Where(l => l.FromVmId == vm.Id).OrderBy(l => l.Port).ThenBy(l => l.Protocol).ToList();
        var open = lines.Where(l => l.ToVmId == vm.Id).OrderBy(l => l.Port).ThenBy(l => l.Protocol).ToList();

        string? host = null;
        int? port = null;
        if (calls.Count > 0)
        {
            port = other.DirectAccess?.PortMappings.Find(m => m.VmPort == ListenPort && m.PublicPort > 0)?.PublicPort;
            if (port == null) return null;
            if (DirectAccessService.NodeOfPorts(other) != vm.NodeId && (host = await ports.PublicAddressAsync(other)) == null) return null;
        }

        var mine = open.Count > 0 ? await dataStore.GetTemplateOfVmAsync(vm) : null;
        var theirs = calls.Count > 0 ? await dataStore.GetTemplateOfVmAsync(other) : null;
        return new VmLinePeer(key, end.Address, calls.Count > 0 ? NameOf(other) : null, host, port,
            calls.Select(l => LoginAt(theirs, l) is { } login
                ? new VmLineCall(l.Port, UserOf(vm), login.Values) : new VmLineCall(l.Port, null, null)).ToList(),
            open.Select(l => new VmLinePort(l.Port, l.Protocol, LoginAt(mine, l) is { } login
                ? new VmLineLogin(UserOf(other), login.Create, login.Remove) : null)).ToList());
    }

    /// <summary>What a VM is called from the VMs that are connected to it.</summary>
    public static string NameOf(VirtualMachine vm)
    {
        var name = new string(vm.Name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return $"{(name.Length == 0 ? "vm" : name.Length > 60 ? name[..60].TrimEnd('-') : name)}.internal";
    }

    private static string UserOf(VirtualMachine caller) => $"line_{caller.Id.Replace("-", "")[..12]}";

    private static LineLogin? LoginAt(VmTemplate? template, AppliedLine line) =>
        line.Protocol == "tcp" ? template?.ExposedPorts?.Find(p => p.Port == line.Port)?.LineLogin : null;

    /// <summary>
    /// From 10.128.0.0/9, which neither DeCloud's own network (10.20) nor Docker uses. Only VMs of
    /// one owner are ever connected, so only among those it must be the only one.
    /// </summary>
    private async Task<string> FreeAddressAsync(string ownerId)
    {
        var taken = (await dataStore.GetVmsByUserAsync(ownerId)).Select(vm => vm.Lines?.Address)
            .Concat(dataStore.GetActiveVMs().Where(vm => vm.OwnerId == ownerId).Select(vm => vm.Lines?.Address)).ToHashSet();
        while (true)
        {
            var address = $"10.{Random.Shared.Next(128, 256)}.{Random.Shared.Next(256)}.{Random.Shared.Next(1, 255)}";
            if (!taken.Contains(address)) return address;
        }
    }

    private void KeepPort(VirtualMachine vm, bool open, CancellationToken ct)
    {
        var isOpen = vm.DirectAccess?.PortMappings.Exists(m => m.VmPort == ListenPort) == true;
        // One that was open on the VM's last node is opened again with all its others.
        if (isOpen == open || vm.Status != VmStatus.Running || string.IsNullOrEmpty(vm.NetworkConfig?.PrivateIp) ||
            open && vm.DirectAccess?.PortsToReopen?.Exists(m => m.VmPort == ListenPort) == true ||
            !_atPort.TryAdd(vm.Id, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!open) await ports.RemovePortAsync(vm.Id, ListenPort, ct);
                else if (await ports.AllocatePortAsync(vm.Id, ListenPort, PortProtocol.UDP, "Private connections", ct) is { Success: false } failed)
                    logger.LogWarning("VM {VmId}: its port for private connections could not be opened: {Error}", vm.Id, failed.Error);
            }
            catch (Exception ex) { logger.LogError(ex, "VM {VmId}: its port for private connections", vm.Id); }
            finally { _atPort.TryRemove(vm.Id, out _); }
        }, CancellationToken.None);
    }
}
