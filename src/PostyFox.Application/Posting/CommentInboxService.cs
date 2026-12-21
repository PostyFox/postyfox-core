using Microsoft.EntityFrameworkCore;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Dtos;
using PostyFox.Domain.Entities;

namespace PostyFox.Application.Posting;

/// <summary>
/// The comments read back across all of a user's posts, and which of them are unread. Unread goes by
/// when a comment was fetched, not posted: a poll can pick one up hours after it was written.
/// </summary>
public sealed class CommentInboxService(IAppDbContext db, IClock clock)
{
    public async Task<CommentInboxDto> ListAsync(
        string userId, string viewerUserId, string? platform, Guid? postId, int offset, int limit, CancellationToken ct = default)
    {
        offset = Math.Max(offset, 0);
        limit = Math.Clamp(limit, 1, 200);

        // Ordered client-side: SQLite cannot ORDER BY DateTimeOffset (see PostStatusService.ListAsync).
        // The rows are bounded by post retention, and only the page's own are loaded with their text.
        var all = await db.PostTargetComments.AsNoTracking()
            .Where(c => c.PostTarget!.Post!.UserId == userId)
            .Select(c => new
            {
                c.Id,
                c.FetchedAt,
                c.PostedAt,
                c.PostTarget!.Platform,
                c.PostTarget.PostId,
                c.PostTarget.Post!.Title
            })
            .ToListAsync(ct);

        var matching = all
            .Where(c => (platform is null || c.Platform == platform) && (postId is null || c.PostId == postId))
            .OrderByDescending(c => c.FetchedAt)
            .ThenByDescending(c => c.PostedAt ?? c.FetchedAt)
            .ThenBy(c => c.Id)
            .ToList();
        var page = matching.Skip(offset).Take(limit).ToList();

        var ids = page.Select(c => c.Id).ToList();
        var details = await db.PostTargetComments.AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, ct);

        return new CommentInboxDto(
            page.Where(c => details.ContainsKey(c.Id)) // gone if its post was deleted between the two reads
                .Select(c =>
                {
                    var d = details[c.Id];
                    return new CommentInboxItemDto(
                        c.Id, c.PostId, c.Title, c.Platform, d.AuthorName, d.AuthorUrl, d.Text, d.Url, d.PostedAt, d.FetchedAt);
                })
                .ToList(),
            matching.Count,
            await ViewedAtAsync(userId, viewerUserId, ct),
            all.Count == 0 ? null : all.Max(c => c.FetchedAt),
            all.Select(c => c.Platform).Distinct().Order().ToList(),
            all.GroupBy(c => c.PostId)
                .OrderByDescending(g => g.Max(c => c.FetchedAt))
                .Select(g => new CommentedPostDto(g.Key, g.First().Title))
                .ToList());
    }

    public async Task<int> CountUnreadAsync(string userId, string viewerUserId, CancellationToken ct = default)
    {
        var viewedAt = await ViewedAtAsync(userId, viewerUserId, ct);
        var fetched = await db.PostTargetComments
            .Where(c => c.PostTarget!.Post!.UserId == userId)
            .Select(c => c.FetchedAt)
            .ToListAsync(ct);
        return fetched.Count(f => viewedAt is null || f > viewedAt);
    }

    /// <summary>
    /// Marks everything fetched up to <paramref name="upTo"/> as read. The caller passes the newest
    /// comment it was shown, so one stored since then stays unread. Never moves backwards.
    /// </summary>
    public async Task MarkViewedAsync(string userId, string viewerUserId, DateTimeOffset upTo, CancellationToken ct = default)
    {
        // Npgsql only writes UTC offsets.
        upTo = upTo.ToUniversalTime();
        if (upTo > clock.UtcNow) upTo = clock.UtcNow;

        var view = await db.CommentViews.FirstOrDefaultAsync(v => v.UserId == userId && v.ViewerUserId == viewerUserId, ct);
        if (view is null)
            db.CommentViews.Add(new CommentView { UserId = userId, ViewerUserId = viewerUserId, ViewedAt = upTo });
        else if (upTo > view.ViewedAt)
            view.ViewedAt = upTo;
        else
            return;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (view is null)
        {
            // Another tab created the marker first; at worst the count clears on the next visit.
        }
    }

    private async Task<DateTimeOffset?> ViewedAtAsync(string userId, string viewerUserId, CancellationToken ct) =>
        (await db.CommentViews.AsNoTracking()
            .FirstOrDefaultAsync(v => v.UserId == userId && v.ViewerUserId == viewerUserId, ct))?.ViewedAt;
}
