using PostyFox.Application.Options;
using PostyFox.Application.Posting;
using PostyFox.Application.Tests.Support;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Application.Tests;

public class PostStatusServiceCommentsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static PostStatusService New(TestDbContext db) =>
        new(db, new FixedClock(Now), Microsoft.Extensions.Options.Options.Create(new RetentionOptions()));

    private static async Task<Post> SeedAsync(TestDbContext db)
    {
        var post = new Post { Id = Guid.NewGuid(), UserId = "u1", Title = "t", RootStatus = PostRootStatus.Delivered, CreatedAt = Now, UpdatedAt = Now };
        var watched = new PostTarget
        {
            Id = Guid.NewGuid(), Platform = "Mastodon", Status = TargetStatus.Delivered, CreatedAt = Now,
            CommentsNextPollAt = Now.AddMinutes(15), CommentsError = "reconnect"
        };
        watched.Comments.Add(new PostTargetComment { Id = Guid.NewGuid(), ExternalId = "late", AuthorName = "B", Text = "second", PostedAt = Now.AddMinutes(-1), FetchedAt = Now });
        watched.Comments.Add(new PostTargetComment { Id = Guid.NewGuid(), ExternalId = "early", AuthorName = "A", Text = "first", Url = "https://x/1", PostedAt = Now.AddMinutes(-5), FetchedAt = Now });
        var other = new PostTarget { Id = Guid.NewGuid(), Platform = "Studiofed", Status = TargetStatus.Delivered, CreatedAt = Now };
        other.Comments.Add(new PostTargetComment { Id = Guid.NewGuid(), ExternalId = "x", AuthorName = "C", Text = "third", FetchedAt = Now });
        post.Targets.Add(watched);
        post.Targets.Add(other);
        db.Posts.Add(post);
        await db.SaveChangesAsync();
        return post;
    }

    [Fact]
    public async Task Status_lists_each_targets_comments_oldest_first_with_its_watch_state()
    {
        using var db = TestDbContext.Create();
        var post = await SeedAsync(db);

        var status = await New(db).GetAsync("u1", post.Id, TestContext.Current.CancellationToken);

        var mastodon = status!.Targets.Single(t => t.Platform == "Mastodon");
        Assert.Equal(["first", "second"], mastodon.Comments!.Select(c => c.Text));
        Assert.Equal("https://x/1", mastodon.Comments![0].Url);
        Assert.Equal(Now.AddMinutes(15), mastodon.CommentsNextPollAt);
        Assert.Equal("reconnect", mastodon.CommentsError);
        Assert.Null(status.Targets.Single(t => t.Platform == "Studiofed").CommentsNextPollAt);
    }

    [Fact]
    public async Task List_counts_comments_across_targets()
    {
        using var db = TestDbContext.Create();
        await SeedAsync(db);

        var list = await New(db).ListAsync("u1", activeOnly: false, limit: 50, ct: TestContext.Current.CancellationToken);

        Assert.Equal(3, Assert.Single(list).CommentCount);
    }
}
