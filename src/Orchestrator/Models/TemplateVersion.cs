using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>
/// A template as it was published once. Copies are only ever added, never changed, and they
/// outlive the template: VMs keep using the one they were deployed from.
/// </summary>
[BsonIgnoreExtraElements]
public class TemplateVersion
{
    /// <summary>"{template id}:{number}", so that no number is ever given twice.</summary>
    [BsonId]
    public string Id { get; init; } = string.Empty;
    public string TemplateId { get; init; } = string.Empty;

    /// <summary>1, 2, 3 and so on. <see cref="VmTemplate.Version"/> is only the name its author gave it.</summary>
    public int Number { get; init; }
    public DateTime PublishedAt { get; init; }
    public VmTemplate Template { get; init; } = new();

    public static TemplateVersion Of(VmTemplate template, int number) => new()
    {
        Id = $"{template.Id}:{number}",
        TemplateId = template.Id,
        Number = number,
        PublishedAt = DateTime.UtcNow,
        Template = template,
    };

    // What happens to a template without its author changing it.
    private static readonly string[] NotContent =
    [
        "_id", nameof(VmTemplate.ParentTemplateId), nameof(VmTemplate.Revision),
        nameof(VmTemplate.DeploymentCount), nameof(VmTemplate.LastDeployedAt),
        nameof(VmTemplate.AverageRating), nameof(VmTemplate.TotalReviews), nameof(VmTemplate.RatingDistribution),
        nameof(VmTemplate.Status), nameof(VmTemplate.Visibility), nameof(VmTemplate.IsFeatured), nameof(VmTemplate.IsVerified),
        nameof(VmTemplate.ReviewedBy), nameof(VmTemplate.ReviewedAt), nameof(VmTemplate.RejectionReason),
        nameof(VmTemplate.AiAssessment), nameof(VmTemplate.CreatedAt), nameof(VmTemplate.UpdatedAt),
    ];

    public bool HasContentOf(VmTemplate other) => Content(Template).Equals(Content(other));

    private static BsonDocument Content(VmTemplate template)
    {
        // There and back once, so that both sides look the way the database returns them.
        var content = BsonSerializer.Deserialize<VmTemplate>(template.ToBson()).ToBsonDocument();
        foreach (var name in NotContent) content.Remove(name);
        return content;
    }
}

/// <summary>One line of a template's list of versions.</summary>
public record TemplateVersionSummary(int Number, string Version, DateTime PublishedAt);
