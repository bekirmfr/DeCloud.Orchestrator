using System.Text.Json;
using System.Text.Json.Serialization;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Options;

namespace Orchestrator.Models;

/// <summary>
/// Several VMs that belong together: which ones, the rules between them, and what is still to be
/// done to get there. The size and rules of a VM that runs are the VM's own, because it can be
/// part of several solutions. Whether all is as it should be is worked out when someone asks and
/// never stored (<see cref="Services.SolutionService"/>).
/// </summary>
[BsonIgnoreExtraElements]
public class Solution
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public string OwnerId { get; init; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<SolutionPart> Parts { get; set; } = [];
    public List<SolutionRule> Rules { get; set; } = [];

    /// <summary>The private connections as its owner wants them. They count from the next apply on.</summary>
    public List<SolutionLine> Lines { get; set; } = [];

    /// <summary>The ones that were applied last, so that exist: see <see cref="Services.VmLineService"/>.</summary>
    public List<AppliedLine> LinesInForce { get; set; } = [];

    /// <summary>
    /// Goes up with every change. Whoever changes the solution says which one they saw, so that
    /// an old browser tab can't undo what happened meanwhile.
    /// </summary>
    public int Revision { get; set; } = 1;
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A VM of a solution: either one that exists already, or one that is to be made.</summary>
[BsonIgnoreExtraElements]
public class SolutionPart
{
    /// <summary>What the solution's rules call it. Also the name that a new VM gets.</summary>
    public string Name { get; set; } = string.Empty;

    public string? VmId { get; set; }

    /// <summary>What an existing VM is to become. Null: it stays as it is.</summary>
    public VmChange? Change { get; set; }

    /// <summary>The VM to be made. Null once it exists.</summary>
    public NewVm? New { get; set; }
}

public class VmChange
{
    /// <summary>Null: as it is.</summary>
    public int? VirtualCpuCores { get; set; }
    public long? MemoryBytes { get; set; }
    public long? DiskBytes { get; set; }

    /// <summary>The placement rules from then on. Null: as they are.</summary>
    public List<Constraint>? Constraints { get; set; }

    public bool IsMetBy(VmSpec spec) =>
        (VirtualCpuCores ?? spec.VirtualCpuCores) == spec.VirtualCpuCores &&
        (MemoryBytes ?? spec.MemoryBytes) == spec.MemoryBytes &&
        (DiskBytes ?? spec.DiskBytes) == spec.DiskBytes &&
        (Constraints == null || JsonSerializer.Serialize(Constraints) == JsonSerializer.Serialize(spec.Constraints ?? []));
}

public class NewVm
{
    /// <summary>
    /// The id that the VM gets, written down before it is made. If the Orchestrator stops right
    /// then, the solution still finds its VM and doesn't make a second one.
    /// </summary>
    public string? VmId { get; set; }

    /// <summary>Null for a plain VM.</summary>
    public string? TemplateId { get; set; }

    /// <summary>
    /// The number of the published version that was the newest when it was added, so that a later
    /// one changes nothing. Null for a template that isn't published.
    /// </summary>
    public int? TemplateVersion { get; set; }

    public VmSpec Spec { get; set; } = new();

    [BsonDictionaryOptions(DictionaryRepresentation.ArrayOfDocuments)] // names may hold dots
    public Dictionary<string, string>? EnvironmentVariables { get; set; }

    /// <summary>
    /// The ports that open to the internet by themselves: of its template, and 80 for the web
    /// address of a plain VM. None unless named here: other VMs reach it over a line.
    /// </summary>
    public List<int>? PublicPorts { get; set; }

    public CreateVmRequest ToRequest(string name) => new(
        name, Spec.Copy(), TemplateId: TemplateId, TemplateVersion: TemplateVersion,
        EnvironmentVariables: EnvironmentVariables, PublicPorts: PublicPorts ?? []);
}

/// <summary>
/// One VM may reach one port of another, over an encrypted connection of the two. Nothing else is
/// let through.
/// </summary>
/// <param name="From">The name of the VM that calls.</param>
/// <param name="To">The name of the VM that answers.</param>
/// <param name="Protocol">tcp or udp</param>
public sealed record SolutionLine(string From, string To, int Port, string Protocol = "tcp");

/// <summary>As <see cref="SolutionLine"/>, by VM ids: a name in the design can go to another VM.</summary>
public sealed record AppliedLine(string FromVmId, string ToVmId, int Port, string Protocol);

/// <summary>What must hold between some of a solution's VMs, wherever they run.</summary>
public class SolutionRule
{
    [BsonRepresentation(BsonType.String)]
    public SolutionRuleKind Kind { get; set; }

    /// <summary>The names of the VMs it is about, two or more.</summary>
    public List<string> Parts { get; set; } = [];

    /// <summary>Whether VMs that are on these nodes, one entry per VM, keep to the rule.</summary>
    public bool HoldsFor(IReadOnlyCollection<Node> nodes) => Kind switch
    {
        SolutionRuleKind.SameNode => nodes.DistinctBy(n => n.Id).Count() <= 1,
        SolutionRuleKind.DifferentNodes => nodes.DistinctBy(n => n.Id).Count() == nodes.Count,
        // As for every location rule: a place counts only if it is confirmed.
        SolutionRuleKind.SameCountry => nodes.All(n => n.Locality?.CountryConfirmed == true) &&
                                        nodes.DistinctBy(n => n.Locality.Country).Count() <= 1,
        SolutionRuleKind.SameRegion => nodes.All(n => n.Locality is { CountryConfirmed: true, Region: not "unknown" }) &&
                                       nodes.DistinctBy(n => n.Locality.Region).Count() <= 1,
        _ => false,
    };

    public override string ToString() => $"{Kind switch
    {
        SolutionRuleKind.SameNode => "On the same node",
        SolutionRuleKind.DifferentNodes => "Each on a node of its own",
        SolutionRuleKind.SameCountry => "In the same country",
        SolutionRuleKind.SameRegion => "In the same region",
        _ => Kind.ToString(),
    }}: {string.Join(", ", Parts)}";
}

[JsonConverter(typeof(SolutionRuleKindConverter))]
public enum SolutionRuleKind
{
    SameNode,
    DifferentNodes,
    SameCountry,
    SameRegion,
}

public sealed class SolutionRuleKindConverter()
    : JsonStringEnumConverter<SolutionRuleKind>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false);
