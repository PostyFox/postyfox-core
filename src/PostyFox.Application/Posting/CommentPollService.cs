using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;
using PostyFox.Application.Options;

namespace PostyFox.Application.Posting;

/// <summary>
/// Claims delivered targets whose next comment poll has come due and enqueues them, grouped by
/// connector, as <see cref="PollCommentsCommand"/> batches. Polled by <c>CommentPollSweeper</c>;
/// reading the comments is <see cref="CommentPollHandler"/>'s job.
/// </summary>
public sealed class CommentPollService(
    IAppDbContext db,
    IMessageBus bus,
    IConnectorRegistry registry,
    IClock clock,
    IOptions<PipelineOptions> options,
    ILogger<CommentPollService> logger)
{
    /// <summary>Claims and enqueues every due target. Returns how many were claimed.</summary>
    public async Task<int> EnqueueDueAsync(CancellationToken ct = default)
    {
        var now = clock.UtcNow;

        // Due-check client-side, as PostTargetAutomationService does: EF's SQLite provider can't
        // translate DateTimeOffset comparisons.
        var candidates = await db.PostTargets
            .Where(t => t.CommentsNextPollAt != null)
            .Select(t => new { t.Id, t.ConnectorId, t.Platform, t.DeliveredAt, NextPollAt = t.CommentsNextPollAt!.Value })
            .ToListAsync(ct);

        var claimed = 0;
        foreach (var group in candidates.Where(t => t.NextPollAt <= now).GroupBy(t => t.ConnectorId))
        {
            var watchHours = registry.TryGet(group.First().Platform, out var connector) ? connector.Describe().CommentWatchHours : null;
            var ids = new List<Guid>();
            foreach (var t in group.OrderBy(t => t.NextPollAt))
            {
                // Claiming moves the target to its next poll, so a crashed batch only skips one poll.
                // Without a connector, a delivery time or a watch period there is nothing to poll.
                var next = group.Key is not null && watchHours is { } hours && t.DeliveredAt is { } deliveredAt
                    ? CommentPollSchedule.Next(deliveredAt, now, hours)
                    : null;
                var rows = await db.PostTargets
                    .Where(x => x.Id == t.Id && x.CommentsNextPollAt == t.NextPollAt)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.CommentsNextPollAt, next), ct);
                if (rows == 0 || group.Key is null || watchHours is null || t.DeliveredAt is null) continue;
                ids.Add(t.Id);
            }

            foreach (var chunk in ids.Chunk(Math.Max(1, options.Value.CommentBatchSize)))
                await bus.PublishAsync(new PollCommentsCommand { ConnectorId = group.Key!.Value, TargetIds = chunk.ToList() }, ct: ct);
            claimed += ids.Count;
        }

        if (claimed > 0)
            logger.LogInformation("Comment poll enqueued {Count} target(s).", claimed);
        return claimed;
    }
}
