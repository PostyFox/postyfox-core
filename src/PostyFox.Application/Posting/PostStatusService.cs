using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Options;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;

namespace PostyFox.Application.Posting;

public sealed class PostStatusService(IAppDbContext db, IClock clock, IOptions<RetentionOptions> retention)
{
    private readonly RetentionOptions _retention = retention.Value;

    /// <summary>Root statuses that mean the post is still in flight (worth live-polling).</summary>
    public static readonly PostRootStatus[] ActiveStatuses =
        [PostRootStatus.Queued, PostRootStatus.Generating, PostRootStatus.Delivering];

    public async Task<PostStatusDto?> GetAsync(string userId, Guid postId, CancellationToken ct = default)
    {
        var post = await db.Posts
            .Include(p => p.Targets).ThenInclude(t => t.Automations)
            .Include(p => p.Targets).ThenInclude(t => t.Comments)
            .FirstOrDefaultAsync(p => p.Id == postId && p.UserId == userId, ct);
        if (post is null) return null;

        var targets = post.Targets
            .OrderBy(t => t.Platform)
            .Select(t => new PostTargetStatusDto(
                t.Id, t.Platform, t.Status, t.ExternalId, t.ExternalUrl, t.Error, t.Attempts,
                t.IncludeTags,
                t.RenderedContentJson is { } rendered
                    ? Json.Deserialize<RenderedPost>(rendered)?.TagsOmitted ?? 0
                    : 0,
                t.Rating,
                t.Automations
                    .Select(a => new PostTargetAutomationDto(a.Id, a.Action, a.DelayHours, a.DueAt, a.Status, a.Error, a.ExecutedAt, a.ByConnectorId))
                    .ToList(),
                t.Comments
                    .OrderBy(c => (c.PostedAt ?? c.FetchedAt).UtcTicks)
                    .Select(c => new PostTargetCommentDto(c.Id, c.AuthorName, c.AuthorUrl, c.Text, c.Url, c.PostedAt))
                    .ToList(),
                t.CommentsNextPollAt,
                t.CommentsError))
            .ToList();

        var followUps = (await db.PostFollowUps.AsNoTracking().Where(f => f.ParentPostId == postId).ToListAsync(ct))
            .OrderBy(f => f.CreatedAt)
            .Select(f => new PostFollowUpDto(
                f.Id, Json.Deserialize<SequenceStep>(f.StepJson)!, f.Status, f.NextRunAt, f.RunCount, f.LastPostId, f.Error))
            .ToList();

        return new PostStatusDto(post.Id, post.RootStatus, targets, post.ParentPostId, followUps, post.Title,
            PostEditService.CanEdit(post.RootStatus, post.Targets.Select(t => t.Status).ToList()));
    }

    /// <summary>
    /// Returns a post's authored content (everything the compose form needs to recreate it), or null
    /// if the post isn't the user's. Read straight from the row: the object-store copies are just a
    /// mirror of these columns.
    /// </summary>
    public async Task<PostContentDto?> GetContentAsync(string userId, Guid postId, CancellationToken ct = default)
    {
        var post = await db.Posts
            .AsNoTracking()
            .Include(p => p.Targets).ThenInclude(t => t.Automations)
            .FirstOrDefaultAsync(p => p.Id == postId && p.UserId == userId, ct);
        if (post is null) return null;

        // A draft has no PostTarget rows yet: its target selection lives in DraftTargetsJson/
        // DraftTargetOptionsJson instead (see PostIntakeService), until it's published.
        if (post.RootStatus == PostRootStatus.Draft)
            return new PostContentDto(
                string.IsNullOrEmpty(post.Title) ? null : post.Title,
                string.IsNullOrEmpty(post.Description) ? null : post.Description,
                string.IsNullOrEmpty(post.HtmlDescription) ? null : post.HtmlDescription,
                Json.Deserialize<List<string>>(post.TagsJson) ?? [],
                Json.Deserialize<List<MediaRef>>(post.MediaManifestJson) ?? [],
                post.TemplateId,
                Json.Deserialize<Dictionary<string, string>>(post.VariablesJson) ?? new(),
                Json.Deserialize<List<Guid>>(post.DraftTargetsJson ?? "[]") ?? [],
                post.PostAt,
                Json.Deserialize<Dictionary<Guid, IReadOnlyDictionary<string, string>>>(post.DraftTargetOptionsJson ?? "{}") ?? new(),
                Json.Deserialize<Dictionary<Guid, bool>>(post.DraftTargetIncludeTagsJson ?? "{}") ?? new(),
                Json.Deserialize<Dictionary<Guid, ContentRating>>(post.DraftTargetRatingJson ?? "{}") ?? new(),
                Json.Deserialize<Dictionary<Guid, IReadOnlyList<AutomationRequest>>>(post.DraftTargetAutomationsJson ?? "{}") ?? new(),
                post.DraftSequenceId);

        // "Post again" must re-tick the exact same destination the post was originally sent to, not
        // just its connector: for a multi-target platform (Telegram) that means resolving each
        // target's chat id back to the ConnectorDestination the compose form originally selected.
        // Falls back to the connector itself if that destination is no longer exposed.
        var connectorIdsWithTarget = post.Targets
            .Where(t => t.ConnectorId.HasValue && t.TargetId != null)
            .Select(t => t.ConnectorId!.Value)
            .Distinct()
            .ToList();
        var destinationLookup = connectorIdsWithTarget.Count == 0
            ? new Dictionary<(Guid ConnectorId, string ExternalId), Guid>()
            : (await db.ConnectorDestinations
                .Where(d => connectorIdsWithTarget.Contains(d.ConnectorId))
                .Select(d => new { d.Id, d.ConnectorId, d.ExternalId })
                .ToListAsync(ct))
                .ToDictionary(d => (d.ConnectorId, d.ExternalId), d => d.Id);

        Guid SelectionId(PostTarget t) =>
            t.TargetId != null && destinationLookup.TryGetValue((t.ConnectorId!.Value, t.TargetId), out var destinationId)
                ? destinationId
                : t.ConnectorId!.Value;

        return new PostContentDto(
            string.IsNullOrEmpty(post.Title) ? null : post.Title,
            string.IsNullOrEmpty(post.Description) ? null : post.Description,
            string.IsNullOrEmpty(post.HtmlDescription) ? null : post.HtmlDescription,
            Json.Deserialize<List<string>>(post.TagsJson) ?? [],
            Json.Deserialize<List<MediaRef>>(post.MediaManifestJson) ?? [],
            post.TemplateId,
            Json.Deserialize<Dictionary<string, string>>(post.VariablesJson) ?? new(),
            post.Targets.Where(t => t.ConnectorId.HasValue).Select(SelectionId).Distinct().ToList(),
            post.PostAt,
            post.Targets
                .Where(t => t.ConnectorId.HasValue)
                .Select(t => (SelectionId: SelectionId(t),
                    Options: Json.Deserialize<Dictionary<string, string>>(t.OptionsJson)))
                .Where(x => x.Options is { Count: > 0 })
                .GroupBy(x => x.SelectionId)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyDictionary<string, string>)g.First().Options!),
            post.Targets
                .Where(t => t.ConnectorId.HasValue)
                .Select(t => (SelectionId: SelectionId(t), t.IncludeTags))
                .GroupBy(x => x.SelectionId)
                .ToDictionary(g => g.Key, g => g.First().IncludeTags),
            post.Targets
                .Where(t => t.ConnectorId.HasValue && t.Rating.HasValue)
                .Select(t => (SelectionId: SelectionId(t), Rating: t.Rating!.Value))
                .GroupBy(x => x.SelectionId)
                .ToDictionary(g => g.Key, g => g.First().Rating),
            // Every rule here is one the post was actually created with (issue #323), so "post again"
            // re-seeds it as an explicit choice rather than silently dropping it.
            post.Targets
                .Where(t => t.ConnectorId.HasValue && t.Automations.Any(a => a.DelayHours > 0))
                .Select(t => (SelectionId: SelectionId(t),
                    Requests: (IReadOnlyList<AutomationRequest>)t.Automations
                        .Where(a => a.DelayHours > 0) // zero: queued by a follow-up, not chosen by the author
                        .Select(a => new AutomationRequest(a.Action, a.DelayHours, a.ByConnectorId)).ToList()))
                .GroupBy(x => x.SelectionId)
                .ToDictionary(g => g.Key, g => g.First().Requests));
    }

    /// <summary>
    /// Lists a user's posts, newest first. Bounded by the retention window, apart from the
    /// unfinished posts the sweeper also keeps. <paramref name="activeOnly"/> narrows to
    /// in-flight posts (the "what's processing right now" view).
    /// </summary>
    public async Task<IReadOnlyList<PostSummaryDto>> ListAsync(
        string userId, bool activeOnly, int limit, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        var cutoff = clock.UtcNow.AddDays(-_retention.PostRetentionDays);

        var query = db.Posts
            .AsNoTracking()
            .Where(p => p.UserId == userId);

        if (activeOnly)
            query = query.Where(p => ActiveStatuses.Contains(p.RootStatus));

        // Window (cutoff), order and limit client-side: SQLite cannot compare/ORDER BY
        // DateTimeOffset (see ApiKeyService), so the query stays provider-agnostic. The set is
        // bounded by the retention window: older posts are purged by PostRetentionSweeper.
        var rows = (await query
            .Select(p => new
            {
                p.Id,
                p.RootStatus,
                p.Title,
                p.CreatedAt,
                p.UpdatedAt,
                p.PostAt,
                HasActiveFollowUps = db.PostFollowUps.Any(f => f.ParentPostId == p.Id && f.Status == FollowUpStatus.Active),
                Targets = p.Targets.Select(t => new
                {
                    t.Platform,
                    t.Status,
                    CommentCount = t.Comments.Count,
                    PendingAutomations = t.Automations
                        .Where(a => a.Status == AutomationStatus.Pending)
                        .Select(a => new { a.Action, a.DelayHours, a.DueAt })
                        .ToList()
                }).ToList()
            })
            .ToListAsync(ct))
            .Where(p => p.CreatedAt >= cutoff || p.HasActiveFollowUps || ActiveStatuses.Contains(p.RootStatus))
            .OrderByDescending(p => p.CreatedAt)
            .Take(limit);

        return rows.Select(p => new PostSummaryDto(
            p.Id,
            p.RootStatus,
            p.Title,
            p.Targets.Select(t => t.Platform).Distinct().OrderBy(x => x).ToList(),
            p.Targets.Count,
            p.Targets.Count(t => t.Status == TargetStatus.Delivered),
            p.Targets.Count(t => t.Status == TargetStatus.Failed),
            p.CreatedAt,
            p.UpdatedAt,
            p.PostAt,
            p.Targets.Sum(t => t.PendingAutomations.Count),
            p.Targets
                .SelectMany(t => t.PendingAutomations.Select(a => new PendingAutomationDto(
                    a.Action,
                    t.Platform,
                    // Not delivered yet: estimate from when it's due to go out.
                    a.DueAt ?? (p.PostAt ?? p.CreatedAt).AddHours(a.DelayHours),
                    a.DueAt is null)))
                .OrderBy(a => a.DueAt.UtcTicks)
                .ToList(),
            PostEditService.CanEdit(p.RootStatus, p.Targets.Select(t => t.Status).ToList()),
            p.Targets.Sum(t => t.CommentCount))).ToList();
    }
}
