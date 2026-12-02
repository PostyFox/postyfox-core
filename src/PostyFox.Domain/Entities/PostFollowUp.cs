using PostyFox.Domain.Enums;

namespace PostyFox.Domain.Entities;

/// <summary>
/// One follow-up step attached to a parent post (issue #36), either added directly or copied from a
/// <see cref="Sequence"/>. Runs once, or repeatedly, after the parent delivers.
/// </summary>
public class PostFollowUp
{
    public Guid Id { get; set; }
    public Guid ParentPostId { get; set; }

    /// <summary>The step, copied at attach time so later sequence edits don't change a running follow-up.</summary>
    public string StepJson { get; set; } = "{}";

    public FollowUpStatus Status { get; set; } = FollowUpStatus.Active;

    /// <summary>When it next runs. Null until the parent has delivered, and once it has finished.</summary>
    public DateTimeOffset? NextRunAt { get; set; }

    /// <summary>Runs claimed so far. Doubles as the claim marker between concurrent sweeper passes.</summary>
    public int RunCount { get; set; }

    /// <summary>The post created by the latest run, if it was a post step.</summary>
    public Guid? LastPostId { get; set; }

    /// <summary>Error from the latest run, cleared by the next successful one.</summary>
    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public Post? ParentPost { get; set; }
}
