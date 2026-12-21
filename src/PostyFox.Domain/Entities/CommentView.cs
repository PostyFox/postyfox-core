namespace PostyFox.Domain.Entities;

/// <summary>
/// How far one person has read an account's comments, for the unread count. Composite key
/// (<see cref="UserId"/>, <see cref="ViewerUserId"/>): a delegate acting as an account keeps their own
/// marker, so reading its comments doesn't clear the owner's unread count.
/// </summary>
public class CommentView
{
    /// <summary>The account whose comments were read.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>The person who read them.</summary>
    public string ViewerUserId { get; set; } = string.Empty;

    /// <summary>Comments with a later <see cref="PostTargetComment.FetchedAt"/> are unread.</summary>
    public DateTimeOffset ViewedAt { get; set; }
}
