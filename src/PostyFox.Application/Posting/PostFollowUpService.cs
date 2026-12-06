using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Options;
using PostyFox.Application.Resources;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;

namespace PostyFox.Application.Posting;

/// <summary>
/// Attaches, stops and runs post follow-ups (issue #36). Polled by <c>PostFollowUpSweeper</c>; a run
/// either creates a normal post through intake or queues repost automations on the parent.
/// </summary>
public sealed class PostFollowUpService(
    IAppDbContext db,
    PostIntakeService intake,
    PostStatusService status,
    MediaCopier mediaCopier,
    IConnectorRegistry registry,
    IClock clock,
    IOptions<PipelineOptions> options,
    ILogger<PostFollowUpService> logger)
{
    private const double MaxHours = 8760;

    /// <exception cref="ConnectorValidationException">The step is not runnable.</exception>
    public static void Validate(SequenceStep step)
    {
        if (step.Action == SequenceStepAction.Post && !Bodies(step).Any())
            throw new ConnectorValidationException(Messages.FollowUpBodyRequired);
        if (!Enum.IsDefined(step.Action)
            || step.DelayHours is not (>= 0 and <= MaxHours)
            || step.RepeatHours is not (null or (>= 1 and <= MaxHours))
            || step.MaxRuns is <= 0)
            throw new ConnectorValidationException(Messages.FollowUpTimingInvalid);
    }

    public static IEnumerable<PostFollowUp> Build(Guid parentPostId, Sequence sequence, DateTimeOffset now) =>
        (Json.Deserialize<List<SequenceStep>>(sequence.StepsJson) ?? []).Select(s => Build(parentPostId, s, now));

    private static PostFollowUp Build(Guid parentPostId, SequenceStep step, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        ParentPostId = parentPostId,
        StepJson = Json.Serialize(step),
        CreatedAt = now
    };

    /// <summary>Attaches a sequence or a single step to a submitted post. False if the post isn't the user's.</summary>
    /// <exception cref="ConnectorValidationException">The request or the parent's state is invalid.</exception>
    public async Task<bool> AddAsync(string userId, Guid postId, AddFollowUpsRequest request, CancellationToken ct = default)
    {
        var post = await db.Posts.AsNoTracking().FirstOrDefaultAsync(p => p.Id == postId && p.UserId == userId, ct);
        if (post is null) return false;
        if (post.RootStatus is PostRootStatus.Draft or PostRootStatus.Failed or PostRootStatus.Cancelled)
            throw new ConnectorValidationException(Messages.FollowUpParentInvalid);
        if (request.SequenceId is null == request.Step is null)
            throw new ConnectorValidationException(Messages.FollowUpStepOrSequenceRequired);

        if (request.Step is { } step)
        {
            Validate(step);
            db.PostFollowUps.Add(Build(postId, step, clock.UtcNow));
        }
        else
        {
            var sequence = await db.Sequences.FirstOrDefaultAsync(s => s.Id == request.SequenceId && s.UserId == userId, ct)
                ?? throw new ConnectorValidationException(Messages.SequenceNotFound);
            db.PostFollowUps.AddRange(Build(postId, sequence, clock.UtcNow));
        }
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Stops an active follow-up. Posts it already created are kept.</summary>
    public async Task<CancelAutomationOutcome> CancelAsync(string userId, Guid postId, Guid followUpId, CancellationToken ct = default)
    {
        var followUp = await db.PostFollowUps.FirstOrDefaultAsync(
            f => f.Id == followUpId && f.ParentPostId == postId && f.ParentPost!.UserId == userId, ct);
        if (followUp is null) return CancelAutomationOutcome.NotFound;
        if (followUp.Status != FollowUpStatus.Active) return CancelAutomationOutcome.AlreadyDone;

        followUp.Status = FollowUpStatus.Cancelled;
        followUp.NextRunAt = null;
        await db.SaveChangesAsync(ct);
        return CancelAutomationOutcome.Cancelled;
    }

    /// <summary>
    /// Schedules follow-ups whose parent has delivered, cancels those whose parent never will, and
    /// returns a batch that is now due.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> FindDueAsync(CancellationToken ct = default)
    {
        var waiting = await db.PostFollowUps
            .Include(f => f.ParentPost)
            .Where(f => f.Status == FollowUpStatus.Active && f.NextRunAt == null)
            .ToListAsync(ct);
        foreach (var followUp in waiting)
        {
            // Both transitions only apply while nothing else has changed the row since it was read.
            var unchanged = db.PostFollowUps.Where(f =>
                f.Id == followUp.Id && f.Status == FollowUpStatus.Active && f.NextRunAt == null);
            switch (followUp.ParentPost!.RootStatus)
            {
                case PostRootStatus.Delivered or PostRootStatus.PartiallyFailed:
                    var firstRun = followUp.ParentPost.UpdatedAt.AddHours(Step(followUp).DelayHours);
                    await unchanged.ExecuteUpdateAsync(s => s.SetProperty(f => f.NextRunAt, firstRun), ct);
                    break;
                case PostRootStatus.Failed or PostRootStatus.Cancelled:
                    await unchanged.ExecuteUpdateAsync(s => s.SetProperty(f => f.Status, FollowUpStatus.Cancelled), ct);
                    break;
            }
        }

        // Client-side due check: see PostSchedulerService.
        var now = clock.UtcNow;
        return (await db.PostFollowUps
                .Where(f => f.Status == FollowUpStatus.Active && f.NextRunAt != null)
                .Select(f => new { f.Id, f.NextRunAt })
                .ToListAsync(ct))
            .Where(f => f.NextRunAt <= now)
            .OrderBy(f => f.NextRunAt)
            .Take(options.Value.AutomationBatchSize)
            .Select(f => f.Id)
            .ToList();
    }

    /// <summary>Claims and runs one due follow-up. A failed run is recorded; a repeating one carries on.</summary>
    public async Task RunAsync(Guid followUpId, CancellationToken ct = default)
    {
        var followUp = await db.PostFollowUps.AsNoTracking().Include(f => f.ParentPost)
            .FirstOrDefaultAsync(f => f.Id == followUpId && f.Status == FollowUpStatus.Active, ct);
        var now = clock.UtcNow;
        if (followUp?.NextRunAt is not { } dueAt || dueAt > now) return;

        var step = Step(followUp);
        var claim = db.PostFollowUps.Where(f =>
            f.Id == followUpId && f.Status == FollowUpStatus.Active && f.RunCount == followUp.RunCount);

        var ended = step.EndAt is { } endAt && now > endAt;
        var skip = !ended && step.RepeatHours is not null && followUp.LastPostId is { } lastPostId
            && await db.Posts.AnyAsync(p => p.Id == lastPostId && PostStatusService.ActiveStatuses.Contains(p.RootStatus), ct);
        var runs = followUp.RunCount + (ended || skip ? 0 : 1);

        // Runs missed while the worker was down collapse into this one.
        DateTimeOffset? next = null;
        if (!ended && step.RepeatHours is { } hours && (step.MaxRuns is null || runs < step.MaxRuns))
        {
            var interval = TimeSpan.FromHours(hours);
            next = dueAt + interval * (Math.Floor((now - dueAt) / interval) + 1);
            if (next > step.EndAt) next = null;
        }
        var nextStatus = next is null ? FollowUpStatus.Done : FollowUpStatus.Active;

        // Atomic claim, as in PostSchedulerService: only the pass that advances RunCount runs it.
        var claimed = await claim.ExecuteUpdateAsync(s => s
            .SetProperty(f => f.RunCount, runs)
            .SetProperty(f => f.NextRunAt, next)
            .SetProperty(f => f.Status, nextStatus), ct);
        if (claimed == 0 || ended || skip) return;

        Guid? postId = followUp.LastPostId;
        string? error = null;
        try
        {
            if (step.Action == SequenceStepAction.Post) postId = await PostAsync(followUp, step, ct);
            else await RepostAsync(followUp, now, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Follow-up {FollowUpId} of post {PostId} failed", followUpId, followUp.ParentPostId);
            error = ex.Message;
        }

        var row = db.PostFollowUps.Where(f => f.Id == followUpId);
        await row.ExecuteUpdateAsync(s => s
            .SetProperty(f => f.LastPostId, postId)
            .SetProperty(f => f.Error, error), ct);
        if (error is not null && step.RepeatHours is null)
            await row.ExecuteUpdateAsync(s => s.SetProperty(f => f.Status, FollowUpStatus.Failed), ct);
    }

    private async Task<Guid> PostAsync(PostFollowUp followUp, SequenceStep step, CancellationToken ct)
    {
        var userId = followUp.ParentPost!.UserId;
        var parent = await status.GetContentAsync(userId, followUp.ParentPostId, ct)
            ?? throw new InvalidOperationException("Parent post not found");
        var targets = step.Targets is { Count: > 0 } chosen ? chosen : parent.ConnectorIds;
        var bodies = Bodies(step).ToList();

        var media = new List<MediaRef>();
        if (step.IncludeParentMedia)
            foreach (var item in parent.Media)
                media.Add(await mediaCopier.CopyAsync(userId, item, ct));

        var request = new CreatePostRequest(
            targets, step.Title, bodies[followUp.RunCount % bodies.Count], null,
            step.Tags is { Count: > 0 } tags ? tags : parent.Tags,
            media, null, parent.Variables, null,
            parent.TargetOptions, parent.TargetIncludeTags, await RatingsAsync(userId, targets, parent.TargetRating, ct));
        var created = await intake.CreateAsync(userId, request, ct, followUp.ParentPostId)
            ?? throw new ConnectorValidationException(Messages.NoValidTargets);
        return created.PostId;
    }

    /// <summary>The parent's ratings, plus the connector default for targets it did not post to (intake applies none).</summary>
    private async Task<Dictionary<Guid, ContentRating>> RatingsAsync(
        string userId, IReadOnlyList<Guid> targets, IReadOnlyDictionary<Guid, ContentRating> parentRatings, CancellationToken ct)
    {
        var ratings = new Dictionary<Guid, ContentRating>(parentRatings);
        var defaults = await db.UserConnectors
            .Where(c => c.UserId == userId && targets.Contains(c.Id) && c.DefaultRating != null)
            .Select(c => new { c.Id, c.DefaultRating })
            .ToListAsync(ct);
        defaults.AddRange(await db.ConnectorDestinations
            .Where(d => d.Connector!.UserId == userId && targets.Contains(d.Id) && d.Connector!.DefaultRating != null)
            .Select(d => new { d.Id, d.Connector!.DefaultRating })
            .ToListAsync(ct));
        foreach (var d in defaults) ratings.TryAdd(d.Id, d.DefaultRating!.Value);
        return ratings;
    }

    /// <summary>Queues an immediately due repost on each of the parent's delivered targets that supports it.</summary>
    private async Task RepostAsync(PostFollowUp followUp, DateTimeOffset now, CancellationToken ct)
    {
        var targets = (await db.PostTargets.AsNoTracking().Include(t => t.Automations)
                .Where(t => t.PostId == followUp.ParentPostId && t.Status == TargetStatus.Delivered && t.ExternalId != null)
                .ToListAsync(ct))
            .Where(t => registry.TryGet(t.Platform, out var connector) && connector.Describe().SupportsRepost)
            .ToList();
        if (targets.Count == 0) throw new InvalidOperationException("No delivered target supports reposting");

        foreach (var target in targets)
        {
            // Zero delay marks a rule queued here. Keep only the latest, or an endless repeat grows forever.
            var queued = target.Automations.Where(a => a.Action == AutomationAction.Repost && a.DelayHours == 0 && a.ByConnectorId == null).ToList();
            if (queued.Any(a => a.Status == AutomationStatus.Pending)) continue;
            var finished = queued.Select(a => a.Id).ToList();
            await db.PostTargetAutomations.Where(a => finished.Contains(a.Id)).ExecuteDeleteAsync(ct);

            db.PostTargetAutomations.Add(new PostTargetAutomation
            {
                Id = Guid.NewGuid(),
                PostTargetId = target.Id,
                Action = AutomationAction.Repost,
                DueAt = now,
                CreatedAt = now
            });
        }
        await db.SaveChangesAsync(ct);
    }

    private static SequenceStep Step(PostFollowUp followUp) => Json.Deserialize<SequenceStep>(followUp.StepJson)!;

    private static IEnumerable<string> Bodies(SequenceStep step) =>
        (step.Bodies ?? []).Where(b => !string.IsNullOrWhiteSpace(b));
}
