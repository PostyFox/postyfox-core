using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;
using PostyFox.Application.Options;
using PostyFox.Application.Posting;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using PostyFox.Infrastructure.Tests.Support;

namespace PostyFox.Infrastructure.Tests;

/// <summary>
/// <see cref="CommentPollService.EnqueueDueAsync"/> on the real EF provider (SQLite): its claim is an
/// <c>ExecuteUpdateAsync</c> conditioned on the poll time it read, which the in-memory provider can't run.
/// </summary>
public class CommentPollServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private sealed class Commenting(string platform, int? watchHours) : IConnector
    {
        public ConnectorDescriptor Describe() => new(platform, platform, false, false, false, null, CommentWatchHours: watchHours);
        public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default) => throw new NotSupportedException();
        public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default) => throw new NotSupportedException();
    }

    private static CommentPollService New(SqliteDb db, FakeBus bus, int batchSize = 25, int? watchHours = 168) =>
        new(db.Context, bus, new ConnectorRegistry([new Commenting("Masto", watchHours)]), new FixedClock(Now),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions { CommentBatchSize = batchSize }),
            NullLogger<CommentPollService>.Instance);

    private static PostTarget Seed(SqliteDb db, Guid? connectorId, DateTimeOffset? nextPollAt, DateTimeOffset? deliveredAt = null)
    {
        var post = new Post { Id = Guid.NewGuid(), UserId = "u1", RootStatus = PostRootStatus.Delivered };
        var target = new PostTarget
        {
            Id = Guid.NewGuid(), PostId = post.Id, ConnectorId = connectorId, Platform = "Masto", Status = TargetStatus.Delivered,
            ExternalId = "ext", DeliveredAt = deliveredAt ?? Now.AddMinutes(-15), CommentsNextPollAt = nextPollAt
        };
        db.Context.Posts.Add(post);
        db.Context.PostTargets.Add(target);
        db.Context.SaveChanges();
        return target;
    }

    private static DateTimeOffset? NextPoll(SqliteDb db, Guid id) =>
        db.Context.PostTargets.AsNoTracking().First(t => t.Id == id).CommentsNextPollAt;

    [Fact]
    public async Task Groups_due_targets_by_connector_into_batches_and_moves_each_to_its_next_poll()
    {
        using var db = new SqliteDb();
        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var a = Seed(db, c1, Now.AddMinutes(-1));
        var b = Seed(db, c1, Now);
        var c = Seed(db, c2, Now.AddMinutes(-3));
        var later = Seed(db, c1, Now.AddMinutes(5));
        var bus = new FakeBus();

        var claimed = await New(db, bus, batchSize: 1).EnqueueDueAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, claimed);
        var batches = bus.Of<PollCommentsCommand>().ToList();
        Assert.Equal(3, batches.Count);
        Assert.Equal([a.Id, b.Id], batches.Where(m => m.ConnectorId == c1).SelectMany(m => m.TargetIds));
        Assert.Equal([c.Id], batches.Single(m => m.ConnectorId == c2).TargetIds);
        // Delivered 15 minutes ago: still in the 15-minute tier.
        Assert.Equal(Now.AddMinutes(15), NextPoll(db, a.Id));
        Assert.Equal(Now.AddMinutes(5), NextPoll(db, later.Id));
    }

    [Fact]
    public async Task One_batch_holds_up_to_the_batch_size()
    {
        using var db = new SqliteDb();
        var cid = Guid.NewGuid();
        for (var i = 0; i < 3; i++) Seed(db, cid, Now.AddMinutes(-i));
        var bus = new FakeBus();

        await New(db, bus).EnqueueDueAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, Assert.Single(bus.Of<PollCommentsCommand>()).TargetIds.Count);
    }

    [Fact]
    public async Task The_last_poll_of_the_watch_period_clears_the_schedule()
    {
        using var db = new SqliteDb();
        var t = Seed(db, Guid.NewGuid(), Now, deliveredAt: Now.AddHours(-166));
        var bus = new FakeBus();

        await New(db, bus).EnqueueDueAsync(TestContext.Current.CancellationToken);

        Assert.Single(bus.Of<PollCommentsCommand>());
        Assert.Null(NextPoll(db, t.Id));
    }

    [Fact]
    public async Task Targets_that_cannot_be_polled_are_dropped_without_a_batch()
    {
        using var db = new SqliteDb();
        var noConnector = Seed(db, null, Now);
        var bus = new FakeBus();

        var claimed = await New(db, bus).EnqueueDueAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, claimed);
        Assert.Empty(bus.Messages);
        Assert.Null(NextPoll(db, noConnector.Id));
    }

    [Fact]
    public async Task A_platform_that_stopped_reading_comments_ends_the_watch()
    {
        using var db = new SqliteDb();
        var t = Seed(db, Guid.NewGuid(), Now);
        var bus = new FakeBus();

        await New(db, bus, watchHours: null).EnqueueDueAsync(TestContext.Current.CancellationToken);

        Assert.Empty(bus.Messages);
        Assert.Null(NextPoll(db, t.Id));
    }
}
