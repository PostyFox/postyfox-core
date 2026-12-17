using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;
using PostyFox.Application.Services;
using PostyFox.Domain.Entities;

namespace PostyFox.Application.Posting;

/// <summary>
/// Reads the comments on one connector's batch of delivered targets and stores the new ones. A
/// rate-limited account pushes the targets it didn't reach back by the platform's wait; a post that
/// is gone stops being watched. Nothing here retries: the next scheduled poll is the retry.
/// </summary>
public sealed class CommentPollHandler(
    IAppDbContext db,
    IConnectorRegistry registry,
    ISecretsProvider secrets,
    ConnectorTokenRefreshService tokens,
    IClock clock,
    ILogger<CommentPollHandler> logger) : IMessageHandler<PollCommentsCommand>
{
    /// <summary>Wait after a rate limit that came without one of the platform's own.</summary>
    internal static readonly TimeSpan DefaultRateLimitWait = TimeSpan.FromMinutes(15);

    private const int MaxTextLength = 10_000;

    public async Task HandleAsync(PollCommentsCommand message, CancellationToken ct)
    {
        var targets = await db.PostTargets
            .Where(t => message.TargetIds.Contains(t.Id) && t.ConnectorId == message.ConnectorId && t.ExternalId != null)
            .ToListAsync(ct);
        if (targets.Count == 0) return;

        var uc = await db.UserConnectors.AsNoTracking().FirstOrDefaultAsync(c => c.Id == message.ConnectorId, ct);
        if (uc is null)
        {
            // The account was removed: nothing can read these posts any more.
            foreach (var t in targets) t.CommentsNextPollAt = null;
            await db.SaveChangesAsync(ct);
            return;
        }
        if (!uc.Enabled) return;

        var platform = targets[0].Platform;
        if (!registry.TryGet(platform, out var connector) || connector is not ICommentsConnector commenter
            || connector.Describe().CommentWatchHours is null)
        {
            foreach (var t in targets) t.CommentsNextPollAt = null;
            await db.SaveChangesAsync(ct);
            return;
        }

        CommentsBatchResult result;
        try
        {
            var secretJson = await secrets.GetSecretAsync(UserConnectorService.SecretName(uc.Id, uc.UserId), ct);
            secretJson = await tokens.RefreshIfExpiredAsync(connector, new ConnectorContext(uc.Id, uc.UserId, uc.ConfigJson, secretJson, null), ct);
            var context = new ConnectorContext(uc.Id, uc.UserId, uc.ConfigJson, secretJson, null);
            result = await commenter.FetchCommentsAsync(context,
                targets.Select(t => new CommentsRequest(t.ExternalId!, t.ExternalUrl)).ToList(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Comment poll: {Platform} connector {ConnectorId} threw", platform, uc.Id);
            result = new CommentsBatchResult([], Error: ex.Message);
        }

        var now = clock.UtcNow;
        if (result.Error is not null)
        {
            foreach (var t in targets) t.CommentsError = Truncate(result.Error, 1000);
            await db.SaveChangesAsync(ct);
            return;
        }

        var byExternalId = result.Posts.GroupBy(p => p.ExternalId).ToDictionary(g => g.Key, g => g.First());
        var targetIds = targets.Select(t => t.Id).ToList();
        var known = (await db.PostTargetComments
                .Where(c => targetIds.Contains(c.PostTargetId))
                .Select(c => new { c.PostTargetId, c.ExternalId })
                .ToListAsync(ct))
            .Select(c => (c.PostTargetId, c.ExternalId))
            .ToHashSet();

        var added = 0;
        foreach (var target in targets)
        {
            if (!byExternalId.TryGetValue(target.ExternalId!, out var post))
            {
                // Not reached before the platform rate-limited the account: wait as long as it asked.
                if (result.RateLimited)
                {
                    var after = now + (result.RetryAfter ?? DefaultRateLimitWait);
                    if (target.CommentsNextPollAt is { } next && next < after) target.CommentsNextPollAt = after;
                }
                continue;
            }
            if (post.Gone)
            {
                target.CommentsNextPollAt = null;
                target.CommentsError = null;
                continue;
            }
            if (post.Error is not null)
            {
                target.CommentsError = Truncate(post.Error, 1000);
                continue;
            }

            target.CommentsError = null;
            foreach (var c in post.Comments)
            {
                if (string.IsNullOrEmpty(c.Id) || c.Id.Length > 512 || !known.Add((target.Id, c.Id))) continue;
                db.PostTargetComments.Add(new PostTargetComment
                {
                    Id = Guid.NewGuid(),
                    PostTargetId = target.Id,
                    ExternalId = c.Id,
                    AuthorName = Truncate(c.AuthorName, 256),
                    AuthorUrl = UrlOrNull(c.AuthorUrl),
                    Text = Truncate(c.Text, MaxTextLength),
                    Url = UrlOrNull(c.Url),
                    PostedAt = c.PostedAt,
                    FetchedAt = now
                });
                added++;
            }
        }

        if (result.RateLimited)
            logger.LogWarning("Comment poll: {Platform} rate-limited connector {ConnectorId}; deferred the rest of its batch", platform, uc.Id);
        if (added > 0)
            logger.LogInformation("Comment poll: stored {Count} new comment(s) for connector {ConnectorId}", added, uc.Id);
        await db.SaveChangesAsync(ct);
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>Only absolute http(s) links are kept: the UI renders these as hrefs.</summary>
    private static string? UrlOrNull(string? url) =>
        url is { Length: <= 2048 } && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? url
            : null;
}
