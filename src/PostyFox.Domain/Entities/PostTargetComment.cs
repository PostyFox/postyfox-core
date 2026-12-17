namespace PostyFox.Domain.Entities;

/// <summary>
/// A comment (reply) someone left on a delivered <see cref="PostTarget"/>, read back from its platform
/// by the comment poller. Stored once per platform comment id; later edits on the platform are not
/// picked up.
/// </summary>
public class PostTargetComment
{
    public Guid Id { get; set; }
    public Guid PostTargetId { get; set; }
    /// <summary>The platform's own id for the comment, unique per target.</summary>
    public string ExternalId { get; set; } = string.Empty;
    public string AuthorName { get; set; } = string.Empty;
    public string? AuthorUrl { get; set; }
    /// <summary>Plain text: connectors strip the platform's HTML.</summary>
    public string Text { get; set; } = string.Empty;
    public string? Url { get; set; }
    /// <summary>When the platform says it was posted; null when it doesn't say.</summary>
    public DateTimeOffset? PostedAt { get; set; }
    public DateTimeOffset FetchedAt { get; set; }

    public PostTarget? PostTarget { get; set; }
}
