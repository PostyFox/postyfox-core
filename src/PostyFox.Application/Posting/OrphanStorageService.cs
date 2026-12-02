using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Options;

namespace PostyFox.Application.Posting;

/// <summary>
/// Deletes stored objects nothing needs any more: media no post references (abandoned uploads, media
/// removed from a draft, unused "post again" copies), the text of posts that no longer exist, and
/// Instagram staging copies left by an interrupted delivery. Also picks up failed deletes.
/// </summary>
public sealed class OrphanStorageService(
    IAppDbContext db,
    IObjectStore objectStore,
    IClock clock,
    IOptions<RetentionOptions> retention,
    IOptions<PipelineOptions> pipeline,
    ILogger<OrphanStorageService> logger)
{
    /// <summary>Staged copies are publicly reachable and only needed during delivery, so they go sooner.</summary>
    private static readonly TimeSpan StagingAge = TimeSpan.FromDays(1);

    /// <summary>Purges orphaned objects. Returns the number deleted.</summary>
    public async Task<int> PurgeAsync(CancellationToken ct = default)
    {
        if (retention.Value.OrphanDays < 1) return 0;
        var age = TimeSpan.FromDays(retention.Value.OrphanDays);

        // Media last: it is the one that can be abandoned by an unreadable manifest.
        return await PurgeAsync(MediaContainers.Staging, StagingAge, () => Task.FromResult<Func<string, bool>>(_ => true), ct)
            + await PurgeAsync(pipeline.Value.PostContainer, age, () => PostTextOrphansAsync(ct), ct)
            + await PurgeAsync(MediaContainers.Media, age, () => MediaOrphansAsync(ct), ct);
    }

    private async Task<int> PurgeAsync(string container, TimeSpan age, Func<Task<Func<string, bool>>> loadIsOrphan, CancellationToken ct)
    {
        var cutoff = clock.UtcNow - age;
        var candidates = new List<string>();
        await foreach (var item in objectStore.ListAsync(container, ct))
            if (item.LastModified < cutoff) candidates.Add(item.Key);
        if (candidates.Count == 0) return 0;

        // Loaded after listing, so anything put to use in between counts as referenced.
        var isOrphan = await loadIsOrphan();

        var deleted = 0;
        foreach (var key in candidates.Where(isOrphan))
        {
            try
            {
                await objectStore.DeleteAsync(container, key, ct);
                deleted++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Failed deleting orphaned object {Container}/{Key}; will retry next sweep", container, key);
            }
        }

        if (deleted > 0)
            logger.LogInformation(
                "Retention sweep deleted {Count} orphaned {Container} objects last modified before {Cutoff:o}", deleted, container, cutoff);
        return deleted;
    }

    /// <summary>Text is stored as <c>{postId}/...</c>. Anything not named that way isn't ours to judge, so it stays.</summary>
    private async Task<Func<string, bool>> PostTextOrphansAsync(CancellationToken ct)
    {
        var posts = (await db.Posts.AsNoTracking().Select(p => p.Id).ToListAsync(ct)).ToHashSet();
        return key => Guid.TryParse(key.Split('/')[0], out var postId) && !posts.Contains(postId);
    }

    /// <summary>An unreadable manifest throws and abandons the purge: guessing what it references would delete live media.</summary>
    private async Task<Func<string, bool>> MediaOrphansAsync(CancellationToken ct)
    {
        var referenced = (await db.Posts.AsNoTracking()
                .Where(p => p.MediaManifestJson != "[]")
                .Select(p => p.MediaManifestJson)
                .ToListAsync(ct))
            .SelectMany(json => Json.Deserialize<List<MediaRef>>(json) ?? [])
            .Select(m => m.Key)
            .ToHashSet(StringComparer.Ordinal);
        return key => !referenced.Contains(key);
    }
}
