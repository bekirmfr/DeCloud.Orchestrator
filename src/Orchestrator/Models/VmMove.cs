using System.Text.Json.Serialization;
using DeCloud.Shared.Models;
using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VmMoveStep
{
    /// <summary>The VM runs, and the new node gets a copy of its disk.</summary>
    Copying,
    /// <summary>The new node has a copy. The owner wants to say when the VM is shut down.</summary>
    Ready,
    /// <summary>The VM is shutting down on the old node.</summary>
    Stopping,
    /// <summary>The VM is off. What changed since the last copy follows.</summary>
    LastCopy,
    /// <summary>The new node builds the disk and starts the VM.</summary>
    Starting
}

/// <summary>
/// A VM on its way to another node. Until it runs there, the old node keeps it, so a move
/// that fails ends with the VM starting again where it was. See <see cref="Services.VmMover"/>.
///
/// Also a VM that gets a new size and stays on its node (<see cref="StaysOnNode"/>): it only
/// goes through <see cref="VmMoveStep.Stopping"/> and <see cref="VmMoveStep.Starting"/>.
/// The same for one that goes back to a snapshot (<see cref="SnapshotId"/>).
/// </summary>
public class VmMove : ArrivingBlocks
{
    public string SourceNodeId { get; set; } = string.Empty;
    public string TargetNodeId { get; set; } = string.Empty;
    public string TargetNodeName { get; set; } = string.Empty;

    /// <summary>What the VM will cost per hour there, for <see cref="Services.CreditLimit"/>.</summary>
    public decimal HourlyRate { get; set; }

    /// <summary>The size that the VM gets on the way. Null if it stays the same.</summary>
    public VmSize? Size { get; set; }

    /// <summary>
    /// The snapshot that the VM goes back to, staying on its node. While
    /// <see cref="VmMoveStep.Copying"/>, the node builds the disk from it.
    /// </summary>
    [BsonIgnoreIfNull]
    public string? SnapshotId { get; set; }

    public bool StaysOnNode => SourceNodeId == TargetNodeId;

    /// <summary>Whether the VM's node reports it running with the new size. Only if it stays there.</summary>
    public bool HasNewSize { get; set; }

    /// <summary>The placement rules that apply once the VM runs on the new node.</summary>
    public List<Constraint>? Constraints { get; set; }

    /// <summary>Whether the VM is shut down only when its owner says so.</summary>
    public bool WaitForOwner { get; set; }

    public VmMoveStep Step { get; set; } = VmMoveStep.Copying;
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When the step began, or its copy last came forward.</summary>
    public DateTime LastProgressAt { get; set; } = DateTime.UtcNow;

    /// <summary>When the VM was told to shut down.</summary>
    public DateTime? OffSince { get; set; }

    public override bool Count(int there, int total, DateTime now)
    {
        if (there > (BlocksThere ?? 0)) LastProgressAt = now;
        return base.Count(there, total, now);
    }

    /// <summary>The version that the old node made after the VM was shut down.</summary>
    public int? LastVersion { get; set; }
}

/// <summary>How far the blocks of a disk are that a node gets, and how fast they arrive.</summary>
public class ArrivingBlocks
{
    /// <summary>How many of the disk's blocks (1 MB each) are there. Null before the first count.</summary>
    public int? BlocksThere { get; set; }
    public int? BlocksTotal { get; set; }

    /// <summary>Moving average of the copy, like that of <see cref="CopyProgress"/>. Null before the first reading.</summary>
    public double? BlocksPerMinute { get; set; }

    /// <summary>When the running reading of the speed began, and with how many blocks. Null while nothing is copied.</summary>
    public DateTime? ReadingSince { get; set; }
    public int ReadingFrom { get; set; }

    // The blocks are counted every few seconds, but one can take longer than that to arrive.
    private static readonly TimeSpan ReadingTime = TimeSpan.FromMinutes(1);

    /// <summary>Notes how many blocks are there now. False if that changes nothing.</summary>
    public virtual bool Count(int there, int total, DateTime now)
    {
        var changed = BlocksThere != there || BlocksTotal != total;
        (BlocksThere, BlocksTotal) = (there, total);

        if (there >= total)
            ReadingSince = null; // waiting for the next step must not count as a slow copy
        else if (ReadingSince is not { } since)
            (ReadingSince, ReadingFrom, changed) = (now, there, true);
        else if (now - since >= ReadingTime)
        {
            var elapsed = now - since;
            BlocksPerMinute = CopyProgress.Average(
                BlocksPerMinute, Math.Max(0, (there - ReadingFrom) / elapsed.TotalMinutes), elapsed);
            (ReadingSince, ReadingFrom, changed) = (now, there, true);
        }
        return changed;
    }
}
