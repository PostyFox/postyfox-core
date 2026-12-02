namespace PostyFox.Domain.Entities;

/// <summary>A reusable, named set of follow-up steps owned by a user, applied to a post (issue #36).</summary>
public class Sequence
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>JSON array of steps.</summary>
    public string StepsJson { get; set; } = "[]";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
