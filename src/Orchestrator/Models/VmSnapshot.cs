using System.Text.Json.Serialization;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Models;
using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>Stored as a number: never renumber.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum VmSnapshotState
{
    /// <summary>The VM's node reads the disk and gives the blocks to its own block store.</summary>
    Taking = 0,
    /// <summary>Taken, but no other node has all of it yet.</summary>
    Copying = 1,
    /// <summary>Another node had all of it at least once.</summary>
    Ready = 2,
    /// <summary>It was never taken. The block stores may drop what they have of it.</summary>
    Failed = 3,
    /// <summary>The same, by its owner's wish. The record stays, so that a store that was away learns of it.</summary>
    Deleted = 4
}

/// <summary>
/// A VM's disk as it was once, kept in the block stores until its owner deletes it, also if the VM
/// is gone (Mongo collection "vmSnapshots"). Which blocks it consists of is written down in the
/// stores too; here are only the names of the <see cref="Lists"/> that say so.
/// </summary>
public class VmSnapshot
{
    [BsonId] public string Id { get; set; } = Guid.NewGuid().ToString();
    public string OwnerId { get; set; } = "";
    public string Name { get; set; } = "";

    public string VmId { get; set; } = "";
    public string VmName { get; set; } = "";

    /// <summary>The node that takes it.</summary>
    public string NodeId { get; set; } = "";

    /// <summary>A disk holds programs for one kind of processor.</summary>
    public string? Architecture { get; set; }
    public long DiskBytes { get; set; }

    /// <summary>How many nodes should have all of it.</summary>
    public int Copies { get; set; }

    public VmSnapshotState State { get; set; }

    /// <summary>Why it failed, for its owner.</summary>
    public string? Error { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? TakenAt { get; set; }
    public DateTime? ReadyAt { get; set; }

    public List<string> Lists { get; set; } = [];

    /// <summary>Different blocks of 1 MB, without the lists.</summary>
    public int Blocks { get; set; }
    public CopyReaders Readers { get; set; }

    /// <summary>For display: how far taking it is, or copying it to the first other node.</summary>
    public CopyProgress? Progress { get; set; }

    /// <summary>When its node last answered while it was taken.</summary>
    public DateTime LastAnswerAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The nodes that were seen to have all of it, each with the number of blocks that are charged
    /// for there: those that no older snapshot of the VM, nor its copies, have on that node already.
    /// </summary>
    public Dictionary<string, int> Holders { get; set; } = [];

    /// <summary>What each of them is paid per block and hour, as agreed when it was first seen to have all of it.</summary>
    public Dictionary<string, decimal> Prices { get; set; } = [];

    /// <summary>Until when it is charged for, or was free of charge.</summary>
    public DateTime? ChargedUntil { get; set; }

    /// <summary>When it is deleted by itself. Null: its owner decides.</summary>
    public DateTime? DeleteAt { get; set; }

    /// <summary>Since when its owner has no credit for it.</summary>
    public DateTime? UnpaidSince { get; set; }

    /// <summary>In the block stores, or on its way there.</summary>
    [BsonIgnore]
    public bool IsKept => State is VmSnapshotState.Copying or VmSnapshotState.Ready;

    public SnapshotSource AsSource() => new() { Id = Id, Lists = Lists };
}

/// <summary>The snapshot that a new VM is made from. Its blocks are locked for the VM that it was taken of.</summary>
public sealed record SnapshotOrigin(string SnapshotId, string VmId);
