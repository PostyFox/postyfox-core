using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Posting;
using PostyFox.Domain.Enums;
using PostyFox.Web.Auth;
using PostyFox.Application.Resources;

namespace PostyFox.Api.Post.Endpoints;

public static class PostEndpoints
{
    public static void MapPostEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/posts")
            .RequireAuthorization().WithTags("posts")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapPost("", async (CreatePostRequest body, ClaimsPrincipal user, PostIntakeService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.CreateAsync(user.UserId()!, body, ct);
                if (result is null) return Results.BadRequest(new { error = Messages.NoValidTargets });
                return result.RootStatus == PostRootStatus.Draft
                    ? Results.Created($"/api/posts/{result.PostId}", result)
                    : Results.Accepted($"/api/posts/{result.PostId}", result);
            }
            catch (ConnectorValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithSummary("Create a post")
        .WithDescription("Accepts a post for one or more target connectors and enqueues generation + delivery. `targetOptions` carries per-submission platform choices keyed by connector id (see the service definition's `postOptionsSchema`). Set `isDraft` to save it for later instead: it's persisted with no targets resolved/validated and nothing enqueued; publish it later via `POST /{id}/publish`. Returns 202 (or 201 for a draft) with the post id; poll the status endpoint for progress.")
        .Produces<CreatePostResponse>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapGet("", async (ClaimsPrincipal user, PostStatusService svc, CancellationToken ct, string? filter = null, int limit = 50) =>
            Results.Ok(await svc.ListAsync(user.UserId()!, string.Equals(filter, "active", StringComparison.OrdinalIgnoreCase), limit, ct)))
        .WithSummary("List posts")
        .WithDescription("Returns the user's posts newest-first (id, title, aggregated status, target counts), bounded by the retention window. Pass `filter=active` for only the posts still being processed. `limit` is clamped to 1..200 (default 50).")
        .Produces<IReadOnlyList<PostSummaryDto>>();

        group.MapGet("comments", async (
                ClaimsPrincipal user, CommentInboxService svc, CancellationToken ct,
                string? platform = null, Guid? postId = null, int offset = 0, int limit = 50) =>
            Results.Ok(await svc.ListAsync(user.UserId()!, user.CallerUserId()!, platform, postId, offset, limit, ct)))
        .WithSummary("List comments across posts")
        .WithDescription("Returns the comments read back from every platform on the user's posts, most recently fetched first. Narrow with `platform` and `postId`. `limit` is clamped to 1..200 (default 50). Comments with a `fetchedAt` after `viewedAt` are unread; listing doesn't mark them read.")
        .Produces<CommentInboxDto>();

        group.MapGet("comments/unread", async (ClaimsPrincipal user, CommentInboxService svc, CancellationToken ct) =>
            Results.Ok(new UnreadCommentsDto(await svc.CountUnreadAsync(user.UserId()!, user.CallerUserId()!, ct))))
        .WithSummary("Count unread comments")
        .WithDescription("Returns how many comments were fetched since the caller last marked them read.")
        .Produces<UnreadCommentsDto>();

        group.MapPost("comments/viewed", async (MarkCommentsViewedRequest body, ClaimsPrincipal user, CommentInboxService svc, CancellationToken ct) =>
        {
            await svc.MarkViewedAsync(user.UserId()!, user.CallerUserId()!, body.UpTo, ct);
            return Results.NoContent();
        })
        .WithSummary("Mark comments read")
        .WithDescription("Marks every comment fetched up to `upTo` as read: pass the list's `newestFetchedAt`. Kept per person, so someone acting as another account doesn't clear its owner's unread count.")
        .Produces(StatusCodes.Status204NoContent);

        group.MapGet("{id:guid}", async (Guid id, ClaimsPrincipal user, PostStatusService svc, CancellationToken ct) =>
            await svc.GetAsync(user.UserId()!, id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound())
        .WithSummary("Get post status")
        .WithDescription("Returns the aggregated root status and per-target delivery status.")
        .Produces<PostStatusDto>()
        .Produces(StatusCodes.Status404NotFound);

        group.MapGet("{id:guid}/content", async (Guid id, ClaimsPrincipal user, PostStatusService svc, CancellationToken ct) =>
            await svc.GetContentAsync(user.UserId()!, id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound())
        .WithSummary("Get a post's authored content")
        .WithDescription("Returns a post's authored content as-is, no media duplication: used to load a draft back into the compose form for editing.")
        .Produces<PostContentDto>()
        .Produces(StatusCodes.Status404NotFound);

        group.MapPut("{id:guid}", async (Guid id, CreatePostRequest body, ClaimsPrincipal user, PostIntakeService svc, CancellationToken ct) =>
        {
            try
            {
                return await svc.UpdateDraftAsync(user.UserId()!, id, body, ct) switch
                {
                    DraftActionOutcome.Success => Results.NoContent(),
                    DraftActionOutcome.NotADraft => Results.Conflict(new { error = Messages.DraftAlreadyPublished }),
                    _ => Results.NotFound()
                };
            }
            catch (ConnectorValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithSummary("Update a draft")
        .WithDescription("Overwrites a draft's authored content and target selection in place. 409 once it's been published: recreate it via duplicate instead.")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost("{id:guid}/publish", async (Guid id, ClaimsPrincipal user, PostIntakeService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.PublishDraftAsync(user.UserId()!, id, ct);
                return result.Outcome switch
                {
                    DraftActionOutcome.Success => Results.Ok(result.Response),
                    DraftActionOutcome.NotADraft => Results.Conflict(new { error = Messages.PostAlreadyPublished }),
                    DraftActionOutcome.NoValidTargets => Results.BadRequest(new { error = Messages.NoValidTargets }),
                    _ => Results.NotFound()
                };
            }
            catch (ConnectorValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithSummary("Publish a draft")
        .WithDescription("Resolves the draft's stored target selection against the user's current connectors, enqueues generation + delivery, and it stops being a draft. Returns 202 with the post id; poll the status endpoint for progress.")
        .Produces<CreatePostResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost("{id:guid}/duplicate", async (Guid id, ClaimsPrincipal user, PostDuplicationService svc, CancellationToken ct) =>
        {
            try
            {
                return await svc.DuplicateAsync(user.UserId()!, id, ct) is { } dto ? Results.Ok(dto) : Results.NotFound();
            }
            catch (PostMediaPurgedException)
            {
                return Results.Conflict(new { error = Messages.PostMediaPurged });
            }
        })
        .WithSummary("Duplicate a post for editing")
        .WithDescription("Returns a post's authored content (title, body, tags, media, targets, schedule) to re-seed the compose form for \"post again\". Media is copied to fresh blobs so the recreated post is independent of the original. Does not itself create a post.")
        .Produces<PostContentDto>()
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost("{id:guid}/cancel", async (Guid id, ClaimsPrincipal user, PostLifecycleService svc, CancellationToken ct) =>
            await svc.CancelAsync(user.UserId()!, id, ct) switch
            {
                CancelOutcome.Cancelled => Results.NoContent(),
                CancelOutcome.NothingToCancel => Results.Conflict(new { error = Messages.NothingToCancel }),
                _ => Results.NotFound()
            })
        .WithSummary("Cancel a post")
        .WithDescription("Cancels every target that hasn't been sent yet (queued/generating/ready). Already-delivered targets are kept. Returns 204 on success, 409 if there is nothing left to cancel.")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPost("{id:guid}/replace", async (Guid id, CreatePostRequest body, ClaimsPrincipal user, PostEditService svc, CancellationToken ct) =>
        {
            try
            {
                var result = await svc.ReplaceAsync(user.UserId()!, id, body, ct);
                return result.Outcome switch
                {
                    ReplaceOutcome.Replaced => Results.Accepted($"/api/posts/{result.Response!.PostId}", result.Response),
                    ReplaceOutcome.NotEditable => Results.Conflict(new { error = Messages.PostNotEditable }),
                    ReplaceOutcome.NoValidTargets => Results.BadRequest(new { error = Messages.NoValidTargets }),
                    _ => Results.NotFound()
                };
            }
            catch (ConnectorValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithSummary("Replace a pending post with an edited version")
        .WithDescription("Edits a post nothing of which has gone out yet: creates a new post from the body (same shape as create) and deletes the original, in one step. Use `duplicate` to load the original's content with fresh media copies first. Returns 202 with the new post id; 409 if the original is a draft or has started sending, 400 if the edit fails validation (the original is kept either way).")
        .Produces<CreatePostResponse>(StatusCodes.Status202Accepted)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound);

        group.MapPut("{id:guid}/title", async (Guid id, RenamePostRequest body, ClaimsPrincipal user, PostLifecycleService svc, CancellationToken ct) =>
            await svc.RenameAsync(user.UserId()!, id, body.Title, ct) switch
            {
                RenameOutcome.Renamed => Results.NoContent(),
                RenameOutcome.NotFinished => Results.Conflict(new { error = Messages.PostTitleNotFinished }),
                _ => Results.NotFound()
            })
        .WithSummary("Rename a finished post")
        .WithDescription("Changes the title PostyFox shows for a delivered, partially failed, failed or cancelled post. Content already posted to platforms is not changed. 409 for a draft or a post still in flight.")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("{id:guid}", async (Guid id, ClaimsPrincipal user, PostLifecycleService svc, CancellationToken ct) =>
            await svc.DeleteAsync(user.UserId()!, id, ct) ? Results.NoContent() : Results.NotFound())
        .WithSummary("Delete a post")
        .WithDescription("Permanently removes a post and its stored payload/media. Works for history entries and for stale/orphaned queued rows; any pending queue message for it then no-ops.")
        .Produces(StatusCodes.Status204NoContent)
        .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("history", async (ClaimsPrincipal user, PostLifecycleService svc, CancellationToken ct) =>
            Results.Ok(new DeleteHistoryResponse(await svc.DeleteAllHistoryAsync(user.UserId()!, ct))))
        .WithSummary("Clear post history")
        .WithDescription("Permanently deletes every one of the caller's terminal posts (delivered/partially failed/failed/cancelled), and their stored payload/media. Drafts and posts still in flight are left untouched. Returns the number of posts removed.")
        .Produces<DeleteHistoryResponse>();

        group.MapPost("{id:guid}/follow-ups", async (Guid id, AddFollowUpsRequest body, ClaimsPrincipal user, PostFollowUpService svc, CancellationToken ct) =>
        {
            try
            {
                return await svc.AddAsync(user.UserId()!, id, body, ct) ? Results.NoContent() : Results.NotFound();
            }
            catch (ConnectorValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        })
        .WithSummary("Add follow-ups to a post")
        .WithDescription("Attaches a saved sequence's steps (`sequenceId`) or a single `step` to a submitted post. Delays and repeats count from the post's delivery. Bodies can link to the parent with `{parent_post_platform}`, e.g. `{parent_post_bluesky}`.")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("{postId:guid}/follow-ups/{followUpId:guid}", async (
                Guid postId, Guid followUpId, ClaimsPrincipal user, PostFollowUpService svc, CancellationToken ct) =>
            await svc.CancelAsync(user.UserId()!, postId, followUpId, ct) switch
            {
                CancelAutomationOutcome.Cancelled => Results.NoContent(),
                CancelAutomationOutcome.AlreadyDone => Results.Conflict(new { error = Messages.FollowUpAlreadyDone }),
                _ => Results.NotFound()
            })
        .WithSummary("Stop a follow-up")
        .WithDescription("Stops an active follow-up's remaining runs. Posts it already created are kept. 409 if it has already finished.")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status404NotFound);

        group.MapDelete("{postId:guid}/automations/{automationId:guid}", async (
                Guid postId, Guid automationId, ClaimsPrincipal user, PostTargetAutomationService svc, CancellationToken ct) =>
            await svc.CancelAsync(user.UserId()!, automationId, ct) switch
            {
                CancelAutomationOutcome.Cancelled => Results.NoContent(),
                CancelAutomationOutcome.AlreadyDone => Results.Conflict(new { error = Messages.AutomationAlreadyDone }),
                _ => Results.NotFound()
            })
        .WithSummary("Cancel a post automation rule")
        .WithDescription("Cancels a not-yet-executed automation rule (issue #323's \"repost/delete after X hours\"). Returns 204 on success, 409 if it already ran or was already cancelled.")
        .Produces(StatusCodes.Status204NoContent)
        .ProducesProblem(StatusCodes.Status409Conflict)
        .Produces(StatusCodes.Status404NotFound);
    }
}
