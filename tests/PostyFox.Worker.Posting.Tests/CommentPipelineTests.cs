using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Messaging;
using PostyFox.Application.Posting;
using PostyFox.Domain.Entities;
using PostyFox.Worker.Posting.Tests.Support;
using Xunit;

namespace PostyFox.Worker.Posting.Tests;

/// <summary>A connector that delivers and then answers comment reads as programmed.</summary>
public sealed class CommentingConnector(string platform, int? watchHours = 168) : IConnector, ICommentsConnector
{
    private int _delivered;
    public Func<IReadOnlyList<CommentsRequest>, CommentsBatchResult> Answer { get; set; } = posts =>
        new(posts.Select(p => new PostComments(p.ExternalId, [])).ToList());
    public List<IReadOnlyList<CommentsRequest>> Batches { get; } = new();

    public ConnectorDescriptor Describe() => new(platform, platform, false, false, false, null, CommentWatchHours: watchHours);
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
    {
        _delivered++;
        return Task.FromResult(DeliveryResult.Ok($"ext-{_delivered}", $"https://x/{_delivered}"));
    }
    public Task<CommentsBatchResult> FetchCommentsAsync(ConnectorContext c, IReadOnlyList<CommentsRequest> posts, CancellationToken t = default)
    {
        Batches.Add(posts);
        return Task.FromResult(Answer(posts));
    }
}

/// <summary>
/// Comment polling through the real pipeline wiring: delivery starting the watch, and
/// <see cref="CommentPollHandler"/> storing what a connector reads. The sweeper's due-time claim is
/// covered against a fixed clock in PostyFox.Infrastructure.Tests.
/// </summary>
public class CommentPipelineTests
{
    private static async Task<List<PostTarget>> DeliverAsync(PipelineHarness h, string userId, params Guid[] connectors)
    {
        using (var scope = h.Services.CreateScope())
        {
            var intake = scope.ServiceProvider.GetRequiredService<PostIntakeService>();
            Assert.NotNull(await intake.CreateAsync(userId, new CreatePostRequest(
                connectors, "Title", "Hello", null, null, null, null, null, null)));
        }
        return await h.InScopeAsync(db => db.PostTargets.AsNoTracking().OrderBy(t => t.ExternalId).ToListAsync());
    }

    private static async Task PollAsync(PipelineHarness h, Guid connectorId, params Guid[] targets)
    {
        using var scope = h.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IMessageHandler<PollCommentsCommand>>()
            .HandleAsync(new PollCommentsCommand { ConnectorId = connectorId, TargetIds = targets.ToList() }, CancellationToken.None);
    }

    private static RemoteComment Comment(string id, string text = "hi", string? url = "https://x/c") =>
        new(id, "Bob", "https://x/bob", text, url, new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Delivery_starts_the_watch_15_minutes_out()
    {
        using var h = new PipelineHarness(new CommentingConnector("Masto"));
        var cid = await h.SeedConnectorAsync("u1", "Masto");
        var before = DateTimeOffset.UtcNow;

        var target = Assert.Single(await DeliverAsync(h, "u1", cid));

        Assert.NotNull(target.DeliveredAt);
        Assert.Equal(target.DeliveredAt!.Value.AddMinutes(15), target.CommentsNextPollAt);
        Assert.InRange(target.DeliveredAt.Value, before.AddSeconds(-5), before.AddMinutes(1));
    }

    [Fact]
    public async Task Delivery_on_a_platform_without_comment_reading_does_not_watch()
    {
        using var h = new PipelineHarness(new CommentingConnector("Masto", watchHours: null),
            new ProgrammableConnector("DiscordWH", succeed: true));
        var masto = await h.SeedConnectorAsync("u1", "Masto");
        var discord = await h.SeedConnectorAsync("u1", "DiscordWH");

        var targets = await DeliverAsync(h, "u1", masto, discord);

        Assert.Equal(2, targets.Count);
        Assert.All(targets, t => Assert.NotNull(t.DeliveredAt));
        Assert.All(targets, t => Assert.Null(t.CommentsNextPollAt));
    }

    [Fact]
    public async Task Poll_stores_new_comments_once_and_clears_an_earlier_error()
    {
        var connector = new CommentingConnector("Masto");
        using var h = new PipelineHarness(connector);
        var cid = await h.SeedConnectorAsync("u1", "Masto");
        var target = Assert.Single(await DeliverAsync(h, "u1", cid));
        await h.InScopeAsync(async db =>
        {
            await db.PostTargets.Where(t => t.Id == target.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.CommentsError, "old"));
            return 0;
        });
        connector.Answer = posts => new([new PostComments(posts[0].ExternalId,
            [Comment("c1", url: "javascript:alert(1)"), Comment("c1"), Comment("c2", new string('x', 20_000))])]);

        await PollAsync(h, cid, target.Id);
        await PollAsync(h, cid, target.Id);

        var stored = await h.InScopeAsync(db => db.PostTargetComments.AsNoTracking().OrderBy(c => c.ExternalId).ToListAsync());
        Assert.Equal(["c1", "c2"], stored.Select(c => c.ExternalId));
        Assert.Null(stored[0].Url); // only http(s) links are kept
        Assert.Equal(10_000, stored[1].Text.Length);
        Assert.Equal(new CommentsRequest("ext-1", "https://x/1"), Assert.Single(connector.Batches[0]));
        var reloaded = await h.InScopeAsync(db => db.PostTargets.AsNoTracking().FirstAsync(t => t.Id == target.Id));
        Assert.Null(reloaded.CommentsError);
    }

    [Fact]
    public async Task A_gone_post_stops_being_watched_and_an_error_is_kept_for_the_user()
    {
        var connector = new CommentingConnector("Masto");
        using var h = new PipelineHarness(connector);
        var cid = await h.SeedConnectorAsync("u1", "Masto");
        await DeliverAsync(h, "u1", cid);
        var targets = await DeliverAsync(h, "u1", cid);
        connector.Answer = posts => new([
            new PostComments("ext-1", [], Gone: true),
            new PostComments("ext-2", [], Error: "HTTP 403 insufficient_scope")]);

        await PollAsync(h, cid, targets.Select(t => t.Id).ToArray());

        var reloaded = await h.InScopeAsync(db => db.PostTargets.AsNoTracking().OrderBy(t => t.ExternalId).ToListAsync());
        Assert.Null(reloaded[0].CommentsNextPollAt);
        Assert.NotNull(reloaded[1].CommentsNextPollAt);
        Assert.Equal("HTTP 403 insufficient_scope", reloaded[1].CommentsError);
    }

    [Fact]
    public async Task A_rate_limit_pushes_back_the_posts_not_reached()
    {
        var connector = new CommentingConnector("Masto");
        using var h = new PipelineHarness(connector);
        var cid = await h.SeedConnectorAsync("u1", "Masto");
        await DeliverAsync(h, "u1", cid);
        var targets = await DeliverAsync(h, "u1", cid);
        connector.Answer = _ => new([new PostComments("ext-1", [Comment("c1")])], RateLimited: true, RetryAfter: TimeSpan.FromHours(1));
        var before = DateTimeOffset.UtcNow;

        await PollAsync(h, cid, targets.Select(t => t.Id).ToArray());

        var reloaded = await h.InScopeAsync(db => db.PostTargets.AsNoTracking().OrderBy(t => t.ExternalId).ToListAsync());
        Assert.Equal(targets[0].CommentsNextPollAt, reloaded[0].CommentsNextPollAt);
        Assert.InRange(reloaded[1].CommentsNextPollAt!.Value, before.AddHours(1).AddSeconds(-5), before.AddHours(1).AddMinutes(1));
        Assert.Equal(1, await h.InScopeAsync(db => db.PostTargetComments.CountAsync()));
    }

    [Fact]
    public async Task A_batch_wide_failure_is_recorded_on_every_target()
    {
        var connector = new CommentingConnector("Masto") { Answer = _ => new([], Error: "bad token") };
        using var h = new PipelineHarness(connector);
        var cid = await h.SeedConnectorAsync("u1", "Masto");
        await DeliverAsync(h, "u1", cid);
        var targets = await DeliverAsync(h, "u1", cid);

        await PollAsync(h, cid, targets.Select(t => t.Id).ToArray());

        var reloaded = await h.InScopeAsync(db => db.PostTargets.AsNoTracking().ToListAsync());
        Assert.All(reloaded, t => Assert.Equal("bad token", t.CommentsError));
        Assert.All(reloaded, t => Assert.NotNull(t.CommentsNextPollAt));
    }

    [Fact]
    public async Task A_removed_connector_ends_the_watch()
    {
        var connector = new CommentingConnector("Masto");
        using var h = new PipelineHarness(connector);
        var cid = await h.SeedConnectorAsync("u1", "Masto");
        var target = Assert.Single(await DeliverAsync(h, "u1", cid));
        await h.InScopeAsync(db => db.UserConnectors.Where(c => c.Id == cid).ExecuteDeleteAsync());

        await PollAsync(h, cid, target.Id);

        Assert.Empty(connector.Batches);
        var reloaded = await h.InScopeAsync(db => db.PostTargets.AsNoTracking().FirstAsync());
        Assert.Null(reloaded.CommentsNextPollAt);
    }
}
