using System.Text.Json;
using System.Text.Json.Serialization;
using DeCloud.Shared.Enums;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>
/// Kinds of use that hosting companies often forbid. Ordinary workloads are not in it. The
/// website, the API and the node's `decloud terms` all use the same names, such as crypto-mining.
/// </summary>
[JsonConverter(typeof(NodeUseConverter))]
public enum NodeUse
{
    CryptoMining,
    BulkEmail,
    AdultContent,
    Gambling,
    PublicProxy,
    NetworkScanning,
    Torrents,
    Bots,
}

public sealed class NodeUseConverter()
    : JsonStringEnumConverter<NodeUse>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false);

/// <summary>
/// What a node's owner asks of customers on top of DeCloud's own terms, because they or their
/// hosting company forbid it. A fixed list instead of free text, so that the scheduler can
/// check it when it places, moves or rebuilds a VM without anyone there to read it.
/// </summary>
public sealed class NodeTerms
{
    public const int MaxLinkLength = 500;

    /// <summary>Why the scheduler turns down a node that has everything else the VM needs.</summary>
    public const string NotAccepted = "The node has extra terms that are not accepted yet";

    [BsonRepresentation(BsonType.String)]
    public List<NodeUse> Forbidden { get; set; } = [];

    public string? ConditionsUrl { get; set; }

    public bool AcceptedBy(AcceptedTerms? accepted) =>
        Forbidden.All(use => accepted?.Forbidden.Contains(use) == true) &&
        (ConditionsUrl == null || accepted?.ConditionsUrls.Contains(ConditionsUrl) == true);

    /// <summary>Whether a customer's VM is on this node without its owner having accepted the terms.</summary>
    public static bool MissingFor(VirtualMachine vm, Node? node) =>
        vm.Role == VmRole.General && vm.Status is VmStatus.Running or VmStatus.Stopped &&
        node?.Terms?.AcceptedBy(vm.Spec.AcceptedTerms) == false;

    /// <summary>
    /// The terms as they are stored: null when nothing is asked. The link is opened by
    /// customers, so only an ordinary https address will do.
    /// </summary>
    public static (NodeTerms? Terms, string? Error) From(List<NodeUse>? forbidden, string? conditionsUrl)
    {
        var uses = (forbidden ?? []).Distinct().Order().ToList();
        if (!uses.All(Enum.IsDefined))
            return (null, "Unknown kind of use.");

        string? link = null;
        if (!string.IsNullOrWhiteSpace(conditionsUrl))
        {
            if (!Uri.TryCreate(conditionsUrl.Trim(), UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.AbsoluteUri.Length > MaxLinkLength)
                return (null, $"The link to the hosting conditions must start with https:// and be at most {MaxLinkLength} characters long.");
            link = uri.AbsoluteUri;
        }
        return (uses.Count == 0 && link == null ? null : new NodeTerms { Forbidden = uses, ConditionsUrl = link }, null);
    }
}

/// <summary>All of a node's terms at once: what is left out is allowed.</summary>
public sealed record SetTermsRequest(List<NodeUse>? Forbidden, string? ConditionsUrl);

/// <summary>
/// Which terms of nodes a VM's owner has accepted for it. The VM only goes to nodes that ask
/// for no more than this, also when it is moved or rebuilt later.
/// </summary>
public sealed class AcceptedTerms
{
    private const int MaxLinks = 100;

    [BsonRepresentation(BsonType.String)]
    public List<NodeUse> Forbidden { get; set; } = [];

    public List<string> ConditionsUrls { get; set; } = [];

    /// <summary>When the owner last accepted something. Set by the server.</summary>
    public DateTime AcceptedAt { get; set; }

    /// <summary>
    /// What was accepted before and what is accepted now; null when that is nothing. It only
    /// grows: a VM may already run where its owner accepted the terms.
    /// </summary>
    public static AcceptedTerms? Add(AcceptedTerms? before, AcceptedTerms? now)
    {
        var uses = (before?.Forbidden ?? []).Concat(now?.Forbidden ?? []).Where(Enum.IsDefined).Distinct().Order().ToList();
        var links = (before?.ConditionsUrls ?? []).Concat(now?.ConditionsUrls ?? [])
            .Where(link => link is { Length: > 0 and <= NodeTerms.MaxLinkLength }).Distinct().Take(MaxLinks).ToList();
        return uses.Count == 0 && links.Count == 0
            ? null
            : new AcceptedTerms { Forbidden = uses, ConditionsUrls = links, AcceptedAt = DateTime.UtcNow };
    }

    /// <summary>For the VM's log.</summary>
    public override string ToString() => string.Join(", ",
        Forbidden.Select(use => $"no {Names[use]}").Concat(ConditionsUrls.Select(link => $"the conditions at {link}")));

    private static readonly Dictionary<NodeUse, string> Names = new()
    {
        [NodeUse.CryptoMining] = "mining of cryptocurrency",
        [NodeUse.BulkEmail] = "bulk email",
        [NodeUse.AdultContent] = "adult content",
        [NodeUse.Gambling] = "gambling",
        [NodeUse.PublicProxy] = "public VPN, proxy or Tor",
        [NodeUse.NetworkScanning] = "network scanning or security testing",
        [NodeUse.Torrents] = "torrents or file sharing",
        [NodeUse.Bots] = "bots, heavy scraping or traffic exchange",
    };
}
