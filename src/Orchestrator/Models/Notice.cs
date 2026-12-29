using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models;

/// <summary>Something a wallet's owner should know, shown behind the bell (see NoticeService).</summary>
[BsonIgnoreExtraElements]
public class Notice
{
    /// <summary>Wallet and occasion, so that the same thing is never told twice.</summary>
    public string Id { get; set; } = string.Empty;
    public string Wallet { get; set; } = string.Empty;
    public VmMessageLevel Level { get; set; }
    public string Text { get; set; } = string.Empty;

    /// <summary>The page of the app to go to.</summary>
    public string Link { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }

    /// <summary>A node of the wallet that was offline then. Cleared once the owner is told that it is back.</summary>
    [BsonIgnoreIfNull]
    public string? OfflineNodeId { get; set; }

    /// <summary>The channels (<see cref="Services.INoticeChannel"/>) that still have to send it, and when they are tried next.</summary>
    [BsonIgnoreIfNull]
    public List<string>? SendTo { get; set; }
    [BsonIgnoreIfNull]
    public DateTime? SendAt { get; set; }
}

/// <summary>The newest notices, newest first, and how many of them are not read yet.</summary>
public record NoticesResponse(List<NoticeView> Items, int Unread);

public record NoticeView(string Id, VmMessageLevel Level, string Text, string Link, DateTime CreatedAt);

/// <summary>Everything up to this moment is read: the time of the newest notice that was on the screen.</summary>
public record ReadNoticesRequest(DateTime UpTo);
