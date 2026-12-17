namespace PostyFox.Application.Messaging;

/// <summary>Marks a message type with its logical queue/routing name.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class QueueAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>
/// A message whose processing concerns a specific post/target. The messaging layer stamps these
/// ids onto the span and into Baggage so every log emitted while handling the message is searchable
/// by PostId: a user can hand a dev the post id from the UI and the dev finds all its telemetry.
/// </summary>
public interface ITraceableMessage
{
    Guid PostId { get; }
    Guid TargetId { get; }
}

/// <summary>Stage 1: render a target's content from the post + template.</summary>
[Queue("generate")]
public sealed class GenerateTargetCommand : ITraceableMessage
{
    public Guid PostId { get; set; }
    public Guid TargetId { get; set; }
}

/// <summary>Stage 2: deliver a rendered target to its platform.</summary>
[Queue("deliver")]
public sealed class DeliverTargetCommand : ITraceableMessage
{
    public Guid PostId { get; set; }
    public Guid TargetId { get; set; }
}

/// <summary>
/// Stage 3 (post-delivery, optional): run one due <see cref="Domain.Entities.PostTargetAutomation"/>
/// rule against its target's platform (issue #323: repost/reblog or delete after a delay). Published
/// by <c>PostAutomationSweeper</c> once the rule's <c>DueAt</c> comes due, exactly as
/// <see cref="GenerateTargetCommand"/> is published by the scheduler once a post's <c>PostAt</c> comes due.
/// </summary>
[Queue("automation")]
public sealed class ExecuteAutomationCommand : ITraceableMessage
{
    public Guid PostId { get; set; }
    public Guid TargetId { get; set; }
    public Guid AutomationId { get; set; }
}

/// <summary>
/// Reads the comments on a batch of one connector's delivered targets. Published by
/// <c>CommentPollSweeper</c> as targets come due on their polling schedule.
/// </summary>
[Queue("comments")]
public sealed class PollCommentsCommand
{
    public Guid ConnectorId { get; set; }
    public List<Guid> TargetIds { get; set; } = new();
}

public static class QueueNames
{
    public static string For<T>() =>
        (Attribute.GetCustomAttribute(typeof(T), typeof(QueueAttribute)) as QueueAttribute)?.Name
        ?? typeof(T).Name;
}
