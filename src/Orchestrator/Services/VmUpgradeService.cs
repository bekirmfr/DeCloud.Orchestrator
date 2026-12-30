using DeCloud.Shared.Contracts;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Microsoft.Extensions.Options;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.SystemVm;

namespace Orchestrator.Services;

/// <summary>How long an upgrade waits before the VM goes back ("Upgrade" configuration section).</summary>
public sealed class UpgradeOptions
{
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>For one script to end.</summary>
    public TimeSpan ScriptPatience { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>For the VM to boot again and answer.</summary>
    public TimeSpan RestartPatience { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The node says it sooner if a service isn't ready in the time that the author gave it.</summary>
    public TimeSpan CheckPatience { get; set; } = TimeSpan.FromMinutes(60);

    /// <summary>How long the old disk is kept after an upgrade.</summary>
    public TimeSpan KeepSnapshot { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Between two looks for new versions to tell owners about.</summary>
    public TimeSpan NewsInterval { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Brings running VMs to the newest version of their template, when their owner asks for it:
///
///   1. A snapshot of the disk is taken. The VM's own node has all of it when the next step begins.
///   2. The node runs the authors' scripts in the VM, the oldest version first (<see cref="VmUpgradeJob"/>).
///   3. The VM restarts once.
///   4. The node checks the services of the new version.
///
/// If 2, 3 or 4 fails, the VM goes back to the snapshot (<see cref="VmMover.GoBackToAsync"/>).
/// What a step needs to know is stored with the VM (<see cref="VmUpgrade"/>) and in the VM itself.
/// </summary>
public sealed class VmUpgradeService(
    DataStore dataStore, VmMover mover, SnapshotService snapshots, IVmService vms, IVmLifecycleManager lifecycle,
    IVmNotificationService notifications, NoticeService notices, IOptions<UpgradeOptions> options,
    ILogger<VmUpgradeService> logger) : BackgroundService
{
    private readonly UpgradeOptions _options = options.Value;

    /// <summary>By template, its published versions since the oldest that a running VM has. Only for telling owners.</summary>
    private volatile Dictionary<string, List<VmUpgradeVersion>> _news = [];

    // ── What the owner asks for ──────────────────────────────────────────────

    /// <summary>What a VM can be upgraded to. Null if there is nothing newer, or nobody knows what it came from.</summary>
    public async Task<VmUpgradeOffer?> OfferAsync(VirtualMachine vm)
    {
        var versions = await NewerAsync(vm);
        return versions.Count == 0 ? null : new VmUpgradeOffer(
            vm.TemplateVersion ?? "", versions.Select(Describe).ToList(),
            await WhyNotAsync(vm, versions), !OnlyOnPaper(vm, versions));
    }

    private async Task<List<TemplateVersion>> NewerAsync(VirtualMachine vm) =>
        vm.TemplateId is { } templateId && vm.TemplateVersionNumber > 0 && vm.Role == VmRole.General &&
        // One that was taken off the market is not for running VMs either.
        await dataStore.GetTemplateByIdAsync(templateId) is { Status: TemplateStatus.Published }
            ? Way(await dataStore.GetTemplateVersionsAfterAsync(templateId, vm.TemplateVersionNumber)) : [];

    /// <summary>What is left to go through: nothing before a version that can be reached from any older one.</summary>
    private static List<TemplateVersion> Way(List<TemplateVersion> versions) =>
        versions[Math.Max(0, versions.FindLastIndex(v => v.Template is { UpgradesFromAnyVersion: true, UpgradeScript: not null }))..];

    private static VmUpgradeVersion Describe(TemplateVersion v) => new(v.Number, v.Template.Version, v.PublishedAt, v.Template.UpgradeScript);

    private async Task<string?> WhyNotAsync(VirtualMachine vm, List<TemplateVersion> versions)
    {
        if (versions.Find(v => v.Template.UpgradeScript == null) is { } gap)
            return $"The author gave no way to bring a running VM to version {gap.Template.Version}. A new VM can have it.";
        if (vm.Spec.DeploymentMode == DeploymentMode.Container) return "A container can't be upgraded. Deploy it again instead.";
        if (VmMover.WhyNotChange(vm)?.Message is { } fixedHere) return fixedHere;

        var node = await dataStore.GetNodeAsync(vm.NodeId);
        if (node is not { Status: NodeStatus.Online }) return "This VM's node is offline.";
        if (!node.CanUpgradeVms) return "The program of this VM's node is too old for upgrades. Its operator has to update it.";
        // Otherwise nobody could tell afterwards whether the upgrade broke it.
        if (vm.Services.Find(s => s.Status != ServiceStatus.Ready) is { } notReady)
            return $"{(notReady.Name == "System" ? "The VM" : $"\"{notReady.Name}\" in this VM")} isn't ready. Upgrade it when everything in it works.";

        var target = versions[^1].Template;
        if (target.WhyTooSmall(vm.Spec, null) is { } tooSmall) return $"{tooSmall} Change the size of the VM first.";
        return mover.WhichRuleFails(target.WithFixedRules(vm.Spec.Constraints), node) is { } rule
            ? $"The VM's node doesn't fit the new version ({rule}). Move the VM first." : null;
    }

    /// <summary>Nothing has to change in the VM, nor in how it is checked.</summary>
    private static bool OnlyOnPaper(VirtualMachine vm, List<TemplateVersion> versions) =>
        versions.All(v => v.Template.UpgradeScript is { } script && string.IsNullOrWhiteSpace(script)) &&
        Checks(vm.Services).SequenceEqual(Checks(VmService.BuildServiceList(versions[^1].Template)));

    private static IEnumerable<object> Checks(IEnumerable<VmServiceModel> services) =>
        services.Select(s => (object)(s.Name, s.Port, s.Protocol, s.CheckType, s.HttpPath, s.ExecCommand));

    /// <param name="toNumber">The newest version that the owner was shown.</param>
    public Task StartAsync(string vmId, string ownerId, int toNumber, CancellationToken ct) => mover.AloneAsync(async () =>
    {
        var vm = await dataStore.GetVmAsync(vmId) ?? throw new MoveRefusedException("NOT_FOUND", "VM not found.");
        var versions = await NewerAsync(vm);
        if (versions.Count == 0) throw new MoveRefusedException("NOTHING_NEWER", "This VM already has the newest version.");
        if (versions[^1].Number != toNumber)
            throw new MoveRefusedException("CHANGED", "There is an even newer version now. Look at it first.");
        if (await WhyNotAsync(vm, versions) is { } refusal) throw new MoveRefusedException("NOT_POSSIBLE", refusal);

        var target = versions[^1].Template;
        if (OnlyOnPaper(vm, versions))
        {
            await FinishAsync(vm, target, toNumber);
            return;
        }

        VmSnapshot snapshot;
        try
        {
            snapshot = await snapshots.TakeAsync(
                vm, ownerId, $"Before version {(target.Version.Length > 40 ? target.Version[..40] : target.Version)}", 1, ct,
                DateTime.UtcNow + _options.KeepSnapshot);
        }
        catch (SnapshotRefusedException ex)
        {
            throw new MoveRefusedException(ex.Code, $"An upgrade needs a snapshot of the VM first. {ex.Message}");
        }
        vm.Upgrade = new VmUpgrade { ToNumber = toNumber, ToVersion = target.Version, SnapshotId = snapshot.Id };
        vm.UpgradeFailure = null;
        await SaveAsync(vm, $"Upgrading to version {target.Version}. A snapshot of the disk is taken first; the VM keeps running.");
        logger.LogInformation("VM {VmId} is upgraded from version {From} to {To} of template {TemplateId}",
            vm.Id, vm.TemplateVersionNumber, toNumber, vm.TemplateId);
    }, ct);

    // ── For the VM's node ────────────────────────────────────────────────────

    public async Task<VmUpgradeJob?> JobAsync(VirtualMachine vm)
    {
        if (vm.Upgrade is not { IsOnNode: true } upgrade || await dataStore.GetNodeAsync(vm.NodeId) is not { } node) return null;
        var versions = Way((await dataStore.GetTemplateVersionsAfterAsync(vm.TemplateId!, vm.TemplateVersionNumber))
            .Where(v => v.Number <= upgrade.ToNumber).ToList());
        if (versions.Count == 0) return null;
        var architecture = VmImage.NormaliseArchTag(node.HardwareInventory?.Cpu?.Architecture) ?? "amd64";
        return new VmUpgradeJob(
            upgrade.Id,
            versions.Where(v => !string.IsNullOrWhiteSpace(v.Template.UpgradeScript))
                .Select(v => new VmUpgradeStep(v.Template.Version, WithFiles(v.Template, architecture))).ToList(),
            versions.SelectMany(v => v.Template.Artifacts).DistinctBy(a => a.Sha256).ToList(),
            VmService.DefinitionsOf(VmService.BuildServiceList(versions[^1].Template)),
            VmService.DefinitionsOf(vm.Services));
    }

    /// <summary>Only the files of the version are filled in. Any other ${...} belongs to the script.</summary>
    private static string WithFiles(VmTemplate template, string architecture) =>
        TemplateService.ResolveArtifactVariables(template, architecture)
            .Aggregate(template.UpgradeScript!, (script, v) => script.Replace($"${{{v.Key}}}", v.Value));

    // ── The steps ────────────────────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var newsAt = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var vmId in await dataStore.GetUpgradingVmIdsAsync())
                    try { await mover.AloneAsync(() => AdvanceAsync(vmId), stoppingToken); await GoBackAsync(vmId, stoppingToken); }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogError(ex, "VM {VmId}: the upgrade got no further this time", vmId);
                    }
                if (DateTime.UtcNow >= newsAt)
                {
                    await TellNewsAsync();
                    newsAt = DateTime.UtcNow + _options.NewsInterval;
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Upgrades could not be read; trying again");
            }
            await Task.Delay(_options.Interval, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
        }
    }

    private async Task AdvanceAsync(string vmId)
    {
        if (await dataStore.GetVmAsync(vmId) is not { Upgrade: { } upgrade } vm) return;
        if (vm.Status is VmStatus.Deleting or VmStatus.Deleted)
        {
            vm.Upgrade = null;
            await dataStore.SaveVmAsync(vm);
            return;
        }
        if (vm.ComplianceHold) return;

        var waited = DateTime.UtcNow - upgrade.LastProgressAt;
        var report = upgrade.Report;
        var version = report?.Version is { } v ? $"The script to version {v}" : "The upgrade";
        switch (upgrade.Stage)
        {
            case VmUpgradeStage.Snapshot:
                switch ((await dataStore.GetSnapshotAsync(upgrade.SnapshotId!))?.State)
                {
                    case VmSnapshotState.Taking:
                        return;
                    // The VM's own node has all of it, and that is where the VM would go back.
                    case VmSnapshotState.Copying or VmSnapshotState.Ready:
                        await StageAsync(vm, VmUpgradeStage.Scripts, "The snapshot is taken. The upgrade runs in the VM now.");
                        return;
                    default:
                        await FailAsync(vm, "The snapshot could not be taken.", null, "Nothing was changed.");
                        return;
                }

            case VmUpgradeStage.Scripts or VmUpgradeStage.Restarting or VmUpgradeStage.Checking when report?.State == VmUpgradeState.Failed:
                // The server restarts the VM only after the scripts, and may not have heard that checking began.
                await MustGoBackAsync(vm, upgrade.Stage == VmUpgradeStage.Scripts
                    ? $"{version} failed." : "The new version didn't get ready.", report.Output);
                return;

            case VmUpgradeStage.Scripts when report?.State == VmUpgradeState.ScriptsDone && vm is { Status: VmStatus.Running, ActiveCommandId: null }:
                // Saved together with the command, so that it goes out once.
                (upgrade.Stage, upgrade.LastProgressAt) = (VmUpgradeStage.Restarting, DateTime.UtcNow);
                await vms.PerformVmActionAsync(vm.Id, VmAction.Restart);
                return;

            case VmUpgradeStage.Scripts or VmUpgradeStage.Restarting when report?.State is VmUpgradeState.Checking or VmUpgradeState.Ready:
                await StageAsync(vm, VmUpgradeStage.Checking, "The VM has restarted. Its services are being checked.");
                return;

            case VmUpgradeStage.Checking when report?.State == VmUpgradeState.Ready:
                if (await dataStore.GetTemplateVersionAsync(vm.TemplateId!, upgrade.ToNumber) is { } reached)
                    await FinishAsync(vm, reached.Template, reached.Number);
                return;

            case VmUpgradeStage.Scripts when waited > _options.ScriptPatience:
                await MustGoBackAsync(vm, $"{version} took longer than {_options.ScriptPatience.TotalMinutes:0} minutes.", null);
                return;
            case VmUpgradeStage.Restarting when waited > _options.RestartPatience:
                await MustGoBackAsync(vm, "The VM didn't start again after the upgrade.", null);
                return;
            case VmUpgradeStage.Checking when waited > _options.CheckPatience:
                await MustGoBackAsync(vm, "The new version didn't get ready in time.", null);
                return;
        }
    }

    private async Task MustGoBackAsync(VirtualMachine vm, string reason, string? output)
    {
        vm.UpgradeFailure = new VmUpgradeFailure(vm.Upgrade!.ToVersion, reason, output, DateTime.UtcNow);
        await StageAsync(vm, VmUpgradeStage.GoingBack, $"{reason} The VM gets its old disk back.", VmMessageLevel.Warning);
    }

    /// <summary>
    /// Tried until its node begins: it may be away, or the VM just starting. Not inside
    /// <see cref="VmMover.AloneAsync"/>, because going back takes its own turn.
    /// </summary>
    private async Task GoBackAsync(string vmId, CancellationToken ct)
    {
        if (await dataStore.GetVmAsync(vmId) is not { Upgrade: { Stage: VmUpgradeStage.GoingBack } upgrade, Move: null, ComplianceHold: false } vm) return;
        var failure = vm.UpgradeFailure!;
        if (upgrade.WentBack)
        {
            await FailAsync(vm, failure.Reason, failure.Output, $"The VM has its old disk back and runs version {vm.TemplateVersion}.");
            return;
        }
        if (upgrade.GoingBackOn == vm.NodeId)
        {
            // It is the owner's turn now: the card with the snapshots has the same button.
            await FailAsync(vm, failure.Reason, failure.Output,
                "The VM could not get its old disk back by itself, so it may not work. Go back to the snapshot on the VM's page.");
            return;
        }
        if (await dataStore.GetSnapshotAsync(upgrade.SnapshotId!) is not { IsKept: true } snapshot)
        {
            await FailAsync(vm, failure.Reason, failure.Output, "The snapshot is gone, so the VM keeps its disk as it is and may not work.");
            return;
        }
        try
        {
            await mover.GoBackToAsync(vmId, snapshot, ct);
            upgrade.GoingBackOn = vm.NodeId;
            await dataStore.SaveVmAsync(vm);
        }
        catch (MoveRefusedException ex)
        {
            var message = $"The VM can't get its old disk back yet: {ex.Message}";
            if (vm.StatusMessage != message) await SaveAsync(vm, message, VmMessageLevel.Warning);
        }
    }

    // ── The end ──────────────────────────────────────────────────────────────

    private async Task FinishAsync(VirtualMachine vm, VmTemplate template, int number)
    {
        var before = await dataStore.GetTemplateOfVmAsync(vm);
        var touched = vm.Upgrade != null;
        var now = DateTime.UtcNow;
        vm.Upgrade = null;
        vm.UpgradeFailure = null;
        vm.TemplateName = template.Name;
        vm.TemplateVersion = template.Version;
        vm.TemplateVersionNumber = number;
        vm.Spec.Constraints = template.WithFixedRules(vm.Spec.Constraints) is { Count: > 0 } rules ? rules : null;
        // The fee is for a new VM. Without this the next start would charge that of the new version.
        vm.Labels.TryAdd(template.FeeSettledLabel, "upgraded");
        vm.Services = VmService.BuildServiceList(template);
        foreach (var service in vm.Services) (service.Status, service.ReadyAt) = (ServiceStatus.Ready, now);
        if (vm.IngressConfig is { } web && MainPort(before) == web.DefaultPort && MainPort(template) is { } port)
            web.DefaultPort = port;

        await SaveAsync(vm, $"The VM now has version {template.Version}." +
            (touched ? $" Its old disk is kept as a snapshot for {_options.KeepSnapshot.TotalDays:0} days." : ""));
        logger.LogInformation("VM {VmId} has version {Number} of template {TemplateId}", vm.Id, number, vm.TemplateId);
        await lifecycle.OpenTemplatePortsAsync(vm);
        if (touched)
            await notices.AddAsync(vm.OwnerId, $"{vm.Id}:vm-upgraded:{number}", VmMessageLevel.Info,
                $"Your VM {vm.Name} now has version {template.Version} of {template.Name}.", $"/vms/{vm.Id}");
    }

    private static int? MainPort(VmTemplate? template) => template?.ExposedPorts.Where(p => p.IsPublic).Min(p => (int?)p.Port);

    private async Task FailAsync(VirtualMachine vm, string reason, string? output, string now)
    {
        var upgrade = vm.Upgrade!;
        vm.Upgrade = null;
        vm.UpgradeFailure = new VmUpgradeFailure(upgrade.ToVersion, reason, output, DateTime.UtcNow);
        await SaveAsync(vm, $"The upgrade to version {upgrade.ToVersion} didn't work. {reason} {now}", VmMessageLevel.Error);
        logger.LogWarning("VM {VmId}: upgrade {UpgradeId} failed: {Reason} {Now}", vm.Id, upgrade.Id, reason, now);
        await notices.AddAsync(vm.OwnerId, $"{vm.Id}:vm-upgrade-failed:{upgrade.Id}", VmMessageLevel.Warning,
            $"Your VM {vm.Name} could not be upgraded to version {upgrade.ToVersion}. {reason} {now}", $"/vms/{vm.Id}");
    }

    private async Task StageAsync(VirtualMachine vm, VmUpgradeStage stage, string message, VmMessageLevel level = VmMessageLevel.Info)
    {
        (vm.Upgrade!.Stage, vm.Upgrade.LastProgressAt) = (stage, DateTime.UtcNow);
        await SaveAsync(vm, message, level);
    }

    private async Task SaveAsync(VirtualMachine vm, string message, VmMessageLevel level = VmMessageLevel.Info)
    {
        vm.PushMessage(message, level, "upgrade");
        vm.UpdatedAt = DateTime.UtcNow;
        await dataStore.SaveVmAsync(vm);
        await notifications.BroadcastStatusAsync(vm.Id, vm.OwnerId, vm.Status, vm.StatusMessage);
    }

    // ── New versions ─────────────────────────────────────────────────────────

    /// <summary>The newest version that this VM can be upgraded to, as of the last look. Null if there is none.</summary>
    public string? NewerFor(VirtualMachine vm)
    {
        if (vm.TemplateId == null || vm.TemplateVersionNumber == 0 || !_news.TryGetValue(vm.TemplateId, out var versions)) return null;
        var newer = versions.Where(v => v.Number > vm.TemplateVersionNumber).ToList();
        return newer.Count > 0 && newer.All(v => v.Script != null) ? newer[^1].Version : null;
    }

    private async Task TellNewsAsync()
    {
        var news = new Dictionary<string, List<VmUpgradeVersion>>();
        var running = dataStore.GetActiveVMs().Where(vm =>
            vm is { Status: VmStatus.Running, TemplateId: not null, TemplateVersionNumber: > 0, Role: VmRole.General }).ToList();
        foreach (var ofTemplate in running.GroupBy(vm => vm.TemplateId!))
            if (await NewerAsync(ofTemplate.MinBy(vm => vm.TemplateVersionNumber)!) is { Count: > 0 } newer)
                news[ofTemplate.Key] = newer.Select(Describe).ToList();
        _news = news;

        foreach (var mine in running.Where(vm => NewerFor(vm) != null).GroupBy(vm => (vm.OwnerId, vm.TemplateId)))
        {
            var (first, count) = (mine.First(), mine.Count());
            var newest = news[mine.Key.TemplateId!][^1];
            await notices.AddAsync(mine.Key.OwnerId, $"template-version:{mine.Key.TemplateId}:{newest.Number}", VmMessageLevel.Info,
                $"Version {newest.Version} of {first.TemplateName} is out. You can upgrade {(count == 1 ? $"your VM {first.Name}" : $"your {count} VMs")} to it.",
                count == 1 ? $"/vms/{first.Id}" : "/vms");
        }
    }
}
