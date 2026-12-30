using System.Text.Json.Serialization;
using DeCloud.Shared.Contracts;

namespace Orchestrator.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VmUpgradeStage
{
    /// <summary>The VM runs, and a snapshot of its disk is taken.</summary>
    Snapshot,
    /// <summary>The author's scripts run in the VM.</summary>
    Scripts,
    /// <summary>The scripts are done, and the VM restarts.</summary>
    Restarting,
    /// <summary>The services of the new version have to get ready.</summary>
    Checking,
    /// <summary>It failed. The VM gets its disk from the snapshot back.</summary>
    GoingBack
}

/// <summary>
/// A VM on its way to a newer version of its template. If anything fails after the snapshot was
/// taken, the VM gets its old disk back. See <see cref="Services.VmUpgradeService"/>.
/// </summary>
public class VmUpgrade
{
    /// <summary>New for every try: the VM keeps under it how far it is.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public int ToNumber { get; set; }
    public string ToVersion { get; set; } = string.Empty;

    public VmUpgradeStage Stage { get; set; } = VmUpgradeStage.Snapshot;
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When the stage began, or the next script.</summary>
    public DateTime LastProgressAt { get; set; } = DateTime.UtcNow;

    /// <summary>What the node said last. Null before it said anything about this upgrade.</summary>
    public VmUpgradeReport? Report { get; set; }

    /// <summary>The snapshot to go back to.</summary>
    public string? SnapshotId { get; set; }

    /// <summary>The node that was told to put the old disk back. Null before that.</summary>
    public string? GoingBackOn { get; set; }

    /// <summary>Whether the VM runs with its old disk again.</summary>
    public bool WentBack { get; set; }

    /// <summary>Whether its node has something to do for it now.</summary>
    public bool IsOnNode => Stage is VmUpgradeStage.Scripts or VmUpgradeStage.Restarting or VmUpgradeStage.Checking;
}

/// <summary>The last upgrade that failed. Gone when a later one works.</summary>
/// <param name="Output">The last lines that the script wrote, if it was the script.</param>
public record VmUpgradeFailure(string ToVersion, string Reason, string? Output, DateTime At);

/// <summary>One version on the way, for the VM's owner.</summary>
/// <param name="Script">What runs in the VM. Empty: nothing has to change in it.</param>
public record VmUpgradeVersion(int Number, string Version, DateTime PublishedAt, string? Script);

/// <param name="FromVersion">What the VM has now.</param>
/// <param name="Versions">All that are newer, the oldest first. They are gone through in this order.</param>
/// <param name="Refusal">Why it can't be upgraded now, null if it can.</param>
/// <param name="NeedsRestart">False: only what we know about the VM changes, and it isn't touched.</param>
public record VmUpgradeOffer(string FromVersion, List<VmUpgradeVersion> Versions, string? Refusal, bool NeedsRestart);
