using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>
/// Three-axis location attributes for a node: country, region, zone.
/// See <c>docs/LOCALITY.md</c> for the full standard.
///
/// <para>
/// The three axes answer three different questions and have different
/// matching semantics:
/// </para>
/// <list type="bullet">
///   <item>
///     <term>Country</term>
///     <description>Legal jurisdiction; ISO 3166-1 alpha-2; categorical.
///     Declared by the operator, checked against the node's internet address.</description>
///   </item>
///   <item>
///     <term>Region</term>
///     <description>Network locality; DeCloud-defined enumeration; similarity
///     scoring via adjacency graph.</description>
///   </item>
///   <item>
///     <term>Zone</term>
///     <description>Operator-scoped grouping within a region; categorical;
///     no failure-independence guarantee.</description>
///   </item>
/// </list>
/// </summary>
[BsonIgnoreExtraElements] // stored ones may still have fields of an earlier release
public class NodeLocality
{
    /// <summary>
    /// ISO 3166-1 alpha-2 country code, uppercase. Operator-declared.
    /// <c>"ZZ"</c> indicates unknown / declined / pre-locality-standard.
    /// Validated against <c>countries.json</c> at registration.
    /// </summary>
    public string Country { get; set; } = "ZZ";

    /// <summary>
    /// Supranational membership tags derived from <see cref="Country"/> at
    /// registration time using <c>countries.json</c>'s <c>tags</c> field.
    /// Examples: <c>["EU", "EEA", "Schengen", "NATO"]</c>.
    /// Recomputed on each registration; not directly mutable by node agents.
    /// </summary>
    public List<string> JurisdictionTags { get; set; } = new();

    /// <summary>
    /// DeCloud-defined region code from <c>regions.json</c>.
    /// <c>"unknown"</c> indicates pre-locality-standard.
    /// Validated against the regions list at registration.
    /// </summary>
    public string Region { get; set; } = "unknown";

    /// <summary>
    /// Operator-scoped zone, format <c>&lt;region&gt;-&lt;n&gt;</c>.
    /// Optional. Must start with the parent <see cref="Region"/> code if
    /// present. No failure-independence guarantee — zone is an organizational
    /// convenience, not a SLA primitive.
    /// </summary>
    public string? Zone { get; set; }

    /// <summary>
    /// Country of the internet address that the node calls from, looked up at registration and
    /// at every heartbeat (<see cref="Services.Locality.IpCountryList"/>). Null if unknown.
    /// </summary>
    public string? IpDerivedCountry { get; set; }

    /// <summary>
    /// The declared country is also the country of the node's internet address. Only then does
    /// the node pass any location rule. Not a proof: a VPN can still hide the real place.
    /// </summary>
    public bool CountryConfirmed => Country != "ZZ" && Country == IpDerivedCountry;

    /// <summary>The node's internet address is in another country than the declared one.</summary>
    public bool LocationMismatch => Country != "ZZ" && IpDerivedCountry != null && Country != IpDerivedCountry;
}
