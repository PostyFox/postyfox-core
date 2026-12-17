using Microsoft.EntityFrameworkCore;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Domain.Enums;

namespace PostyFox.Application.Posting;

/// <summary>Outcome of replacing a pending post with an edited version.</summary>
public enum ReplaceOutcome
{
    /// <summary>No such post for this user.</summary>
    NotFound,
    /// <summary>A draft, or part of it has already gone out (or is going out), so it can't be swapped.</summary>
    NotEditable,
    /// <summary>The edited content resolved to no postable target; the original is kept.</summary>
    NoValidTargets,
    Replaced
}

public sealed record ReplacePostResult(ReplaceOutcome Outcome, CreatePostResponse? Response);

/// <summary>
/// Edits a post that hasn't been sent yet: the edited content becomes a new post and the original
/// is deleted, in one save, so the user never ends up with both or neither.
/// </summary>
public sealed class PostEditService(IAppDbContext db, PostIntakeService intake, PostPayloadCleaner payloadCleaner)
{
    /// <summary>True when nothing of the post has started going out, so it can still be edited.</summary>
    public static bool CanEdit(PostRootStatus rootStatus, IReadOnlyCollection<TargetStatus> targets) =>
        rootStatus != PostRootStatus.Draft && targets.Count > 0 &&
        targets.All(t => PostLifecycleService.Cancellable.Contains(t));

    /// <exception cref="ConnectorValidationException">The edited content fails a target's validation; the original is kept.</exception>
    public async Task<ReplacePostResult> ReplaceAsync(
        string userId, Guid postId, CreatePostRequest request, CancellationToken ct = default)
    {
        var post = await db.Posts.Include(p => p.Targets)
            .FirstOrDefaultAsync(p => p.Id == postId && p.UserId == userId, ct);
        if (post is null) return new ReplacePostResult(ReplaceOutcome.NotFound, null);
        if (!CanEdit(post.RootStatus, post.Targets.Select(t => t.Status).ToList()))
            return new ReplacePostResult(ReplaceOutcome.NotEditable, null);

        var oldMedia = Json.Deserialize<List<MediaRef>>(post.MediaManifestJson) ?? [];
        var response = await intake.CreateAsync(userId, request with { IsDraft = false }, ct, post.ParentPostId, post);
        if (response is null) return new ReplacePostResult(ReplaceOutcome.NoValidTargets, null);

        // The edit form works on copies of the media (see PostDuplicationService), but a client that
        // resent the original refs must not lose them: only media the new post doesn't use is removed.
        var kept = (request.Media ?? []).Select(m => (m.Container, m.Key)).ToHashSet();
        await payloadCleaner.DeleteAsync(postId,
            Json.Serialize(oldMedia.Where(m => !kept.Contains((m.Container, m.Key))).ToList()), ct);
        return new ReplacePostResult(ReplaceOutcome.Replaced, response);
    }
}
