using System.Text.Json.Serialization;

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
/// </summary>
public class VmMove
{
    public string SourceNodeId { get; set; } = string.Empty;
    public string TargetNodeId { get; set; } = string.Empty;
    public string TargetNodeName { get; set; } = string.Empty;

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

    /// <summary>How many of the disk's blocks (1 MB each) the new node has. Null before the first count.</summary>
    public int? BlocksThere { get; set; }
    public int? BlocksTotal { get; set; }

    /// <summary>The version that the old node made after the VM was shut down.</summary>
    public int? LastVersion { get; set; }
}
