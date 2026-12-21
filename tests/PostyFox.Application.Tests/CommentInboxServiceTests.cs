using PostyFox.Application.Posting;
using PostyFox.Application.Tests.Support;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Application.Tests;

public class CommentInboxServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static CommentInboxService New(TestDbContext db) => new(db, new FixedClock(Now));

    private static Post AddPost(TestDbContext db, string userId, string title, string platform, params (string Text, int FetchedMinutesAgo, int PostedMinutesAgo)[] comments)
    {
        var post = new Post { Id = Guid.NewGuid(), UserId = userId, Title = title, RootStatus = PostRootStatus.Delivered, CreatedAt = Now, UpdatedAt = Now };
        var target = new PostTarget { Id = Guid.NewGuid(), Platform = platform, Status = TargetStatus.Delivered, CreatedAt = Now };
        foreach (var (text, fetched, posted) in comments)
            target.Comments.Add(new PostTargetComment
            {
                Id = Guid.NewGuid(), ExternalId = text, AuthorName = "A", Text = text,
                FetchedAt = Now.AddMinutes(-fetched), PostedAt = Now.AddMinutes(-posted)
            });
        post.Targets.Add(target);
        db.Posts.Add(post);
        db.SaveChanges();
        return post;
    }

    [Fact]
    public async Task Lists_only_the_users_comments_latest_fetched_first()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = TestDbContext.Create();
        // "late" was written before "recent" but only picked up afterwards.
        AddPost(db, "u1", "One", "BlueSky", ("recent", 30, 40), ("late", 5, 300));
        AddPost(db, "u1", "Two", "Mastodon", ("late too", 5, 200));
        AddPost(db, "u2", "Other", "BlueSky", ("not mine", 1, 1));

        var inbox = await New(db).ListAsync("u1", "u1", null, null, 0, 50, ct);

        Assert.Equal(["late too", "late", "recent"], inbox.Items.Select(i => i.Text));
        Assert.Equal("Two", inbox.Items[0].PostTitle);
        Assert.Equal(["BlueSky", "Mastodon"], inbox.Platforms);
        Assert.Equal(2, inbox.Posts.Count);
        Assert.Equal(Now.AddMinutes(-5), inbox.NewestFetchedAt);
        Assert.Null(inbox.ViewedAt);
    }

    [Fact]
    public async Task Filters_and_pages_without_narrowing_the_filter_choices()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = TestDbContext.Create();
        var one = AddPost(db, "u1", "One", "BlueSky", ("a", 1, 1), ("b", 2, 2), ("c", 3, 3));
        AddPost(db, "u1", "Two", "Mastodon", ("d", 4, 4));

        var page = await New(db).ListAsync("u1", "u1", null, one.Id, 1, 1, ct);
        Assert.Equal("b", Assert.Single(page.Items).Text);
        Assert.Equal(3, page.Total);
        Assert.Equal(2, page.Platforms.Count);

        var mastodon = await New(db).ListAsync("u1", "u1", "Mastodon", null, 0, 50, ct);
        Assert.Equal("d", Assert.Single(mastodon.Items).Text);
    }

    [Fact]
    public async Task Unread_counts_what_was_fetched_since_the_mark_and_the_mark_never_goes_back()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = TestDbContext.Create();
        AddPost(db, "u1", "One", "BlueSky", ("old", 60, 60), ("polled late", 5, 120));
        var svc = New(db);
        Assert.Equal(2, await svc.CountUnreadAsync("u1", "u1", ct));

        await svc.MarkViewedAsync("u1", "u1", Now.AddMinutes(-60), ct);
        Assert.Equal(1, await svc.CountUnreadAsync("u1", "u1", ct));

        await svc.MarkViewedAsync("u1", "u1", Now.AddMinutes(-5), ct);
        await svc.MarkViewedAsync("u1", "u1", Now.AddMinutes(-60), ct);
        Assert.Equal(0, await svc.CountUnreadAsync("u1", "u1", ct));
    }

    [Fact]
    public async Task A_mark_in_the_future_is_capped_at_now()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = TestDbContext.Create();
        await New(db).MarkViewedAsync("u1", "u1", Now.AddYears(1), ct);
        Assert.Equal(Now, Assert.Single(db.CommentViews).ViewedAt);
    }

    [Fact]
    public async Task A_delegate_reading_comments_leaves_the_owners_unread_count()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = TestDbContext.Create();
        AddPost(db, "owner", "One", "BlueSky", ("a", 5, 5));
        var svc = New(db);

        await svc.MarkViewedAsync("owner", "delegate", Now, ct);

        Assert.Equal(0, await svc.CountUnreadAsync("owner", "delegate", ct));
        Assert.Equal(1, await svc.CountUnreadAsync("owner", "owner", ct));
    }
}
