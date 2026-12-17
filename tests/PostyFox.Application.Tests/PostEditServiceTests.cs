using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Messaging;
using PostyFox.Application.Options;
using PostyFox.Application.Posting;
using PostyFox.Application.Tests.Support;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Application.Tests;

public class PostEditServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 23, 0, 0, 0, TimeSpan.Zero);

    private sealed record Harness(TestDbContext Db, FakeObjectStore Store, FakeBus Bus, PostEditService Svc, Guid ConnectorId);

    private static async Task<Harness> NewAsync()
    {
        var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "DiscordWH", Name = "Discord", Platform = "DiscordWH", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId,
            UserId = "u1",
            ServiceDefinitionId = "DiscordWH",
            DisplayName = "d",
            Enabled = true
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var store = new FakeObjectStore();
        var bus = new FakeBus();
        var intake = new PostIntakeService(db, store, bus, new FixedClock(Now),
            new FakeRegistry(new FakeConnector("DiscordWH")),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        return new Harness(db, store, bus, new PostEditService(db, intake, TestFactories.PayloadCleaner(store)), connectorId);
    }

    private static async Task<Post> SeedPostAsync(Harness h, string userId = "u1",
        PostRootStatus root = PostRootStatus.Queued, MediaRef? media = null, params TargetStatus[] targets)
    {
        var post = new Post
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Title = "old",
            RootStatus = root,
            CreatedAt = Now,
            UpdatedAt = Now,
            PostAt = Now.AddDays(1),
            MediaManifestJson = Json.Serialize(media is null ? new List<MediaRef>() : [media])
        };
        foreach (var st in targets)
            post.Targets.Add(new PostTarget
            {
                Id = Guid.NewGuid(),
                ConnectorId = h.ConnectorId,
                Platform = "DiscordWH",
                Status = st,
                CreatedAt = Now
            });
        h.Db.Posts.Add(post);
        await h.Db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await h.Store.PutTextAsync("post", $"{post.Id}/title", "old", t: TestContext.Current.CancellationToken);
        if (media is not null) await h.Store.PutTextAsync(media.Container, media.Key, "img", t: TestContext.Current.CancellationToken);
        return post;
    }

    private static CreatePostRequest Edited(Guid connectorId, MediaRef? media = null) =>
        new([connectorId], "new", "body", null, null, media is null ? null : [media], null, null, Now.AddDays(2));

    [Fact]
    public async Task Replace_creates_the_edited_post_and_deletes_the_original()
    {
        var h = await NewAsync();
        var oldMedia = new MediaRef("media", "u1/old.png", "image/png");
        var copy = new MediaRef("media", "u1/copy.png", "image/png");
        var old = await SeedPostAsync(h, media: oldMedia, targets: TargetStatus.Queued);
        await h.Store.PutTextAsync(copy.Container, copy.Key, "img", t: TestContext.Current.CancellationToken);

        var result = await h.Svc.ReplaceAsync("u1", old.Id, Edited(h.ConnectorId, copy), TestContext.Current.CancellationToken);

        Assert.Equal(ReplaceOutcome.Replaced, result.Outcome);
        var post = Assert.Single(h.Db.Posts);
        Assert.Equal(result.Response!.PostId, post.Id);
        Assert.NotEqual(old.Id, post.Id);
        Assert.Equal("new", post.Title);
        Assert.Equal(Now.AddDays(2), post.PostAt);
        Assert.All(h.Db.PostTargets, t => Assert.Equal(post.Id, t.PostId));
        // Still scheduled: nothing goes out until the scheduler picks it up.
        Assert.Empty(h.Bus.Of<GenerateTargetCommand>());
        Assert.False(await h.Store.ExistsAsync("post", $"{old.Id}/title", TestContext.Current.CancellationToken));
        Assert.False(await h.Store.ExistsAsync(oldMedia.Container, oldMedia.Key, TestContext.Current.CancellationToken));
        Assert.True(await h.Store.ExistsAsync(copy.Container, copy.Key, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Replace_keeps_original_media_the_edited_post_still_uses()
    {
        var h = await NewAsync();
        var media = new MediaRef("media", "u1/old.png", "image/png");
        var old = await SeedPostAsync(h, media: media, targets: TargetStatus.Queued);

        var result = await h.Svc.ReplaceAsync("u1", old.Id, Edited(h.ConnectorId, media), TestContext.Current.CancellationToken);

        Assert.Equal(ReplaceOutcome.Replaced, result.Outcome);
        Assert.True(await h.Store.ExistsAsync(media.Container, media.Key, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Replace_moves_active_follow_ups_to_the_new_post()
    {
        var h = await NewAsync();
        var old = await SeedPostAsync(h, targets: TargetStatus.Queued);
        h.Db.PostFollowUps.Add(new PostFollowUp { Id = Guid.NewGuid(), ParentPostId = old.Id, CreatedAt = Now });
        await h.Db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await h.Svc.ReplaceAsync("u1", old.Id, Edited(h.ConnectorId), TestContext.Current.CancellationToken);

        var followUp = Assert.Single(h.Db.PostFollowUps);
        Assert.Equal(result.Response!.PostId, followUp.ParentPostId);
        Assert.Equal(FollowUpStatus.Active, followUp.Status);
    }

    [Theory]
    [InlineData(TargetStatus.Delivering)]
    [InlineData(TargetStatus.Delivered)]
    [InlineData(TargetStatus.Failed)]
    public async Task Replace_refuses_once_any_target_has_started_sending(TargetStatus sent)
    {
        var h = await NewAsync();
        var old = await SeedPostAsync(h, root: PostRootStatus.Delivering, targets: [TargetStatus.Queued, sent]);

        var result = await h.Svc.ReplaceAsync("u1", old.Id, Edited(h.ConnectorId), TestContext.Current.CancellationToken);

        Assert.Equal(ReplaceOutcome.NotEditable, result.Outcome);
        Assert.Equal(old.Id, Assert.Single(h.Db.Posts).Id);
        Assert.True(await h.Store.ExistsAsync("post", $"{old.Id}/title", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Replace_refuses_a_draft()
    {
        var h = await NewAsync();
        var old = await SeedPostAsync(h, root: PostRootStatus.Draft);

        var result = await h.Svc.ReplaceAsync("u1", old.Id, Edited(h.ConnectorId), TestContext.Current.CancellationToken);

        Assert.Equal(ReplaceOutcome.NotEditable, result.Outcome);
        Assert.Single(h.Db.Posts);
    }

    [Fact]
    public async Task Replace_of_another_users_post_is_not_found()
    {
        var h = await NewAsync();
        var old = await SeedPostAsync(h, userId: "u2", targets: TargetStatus.Queued);

        var result = await h.Svc.ReplaceAsync("u1", old.Id, Edited(h.ConnectorId), TestContext.Current.CancellationToken);

        Assert.Equal(ReplaceOutcome.NotFound, result.Outcome);
        Assert.Equal(old.Id, Assert.Single(h.Db.Posts).Id);
    }

    [Fact]
    public async Task Replace_with_no_valid_targets_keeps_the_original()
    {
        var h = await NewAsync();
        var old = await SeedPostAsync(h, targets: TargetStatus.Queued);

        var result = await h.Svc.ReplaceAsync("u1", old.Id, Edited(Guid.NewGuid()), TestContext.Current.CancellationToken);

        Assert.Equal(ReplaceOutcome.NoValidTargets, result.Outcome);
        Assert.Equal(old.Id, Assert.Single(h.Db.Posts).Id);
        Assert.True(await h.Store.ExistsAsync("post", $"{old.Id}/title", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Replace_that_fails_validation_keeps_the_original()
    {
        var h = await NewAsync();
        var old = await SeedPostAsync(h, targets: TargetStatus.Queued);
        var request = Edited(h.ConnectorId) with { SequenceId = Guid.NewGuid() };

        await Assert.ThrowsAsync<ConnectorValidationException>(() =>
            h.Svc.ReplaceAsync("u1", old.Id, request, TestContext.Current.CancellationToken));

        Assert.Equal(old.Id, Assert.Single(h.Db.Posts).Id);
    }

    [Theory]
    [InlineData(PostRootStatus.Queued, new[] { TargetStatus.Queued, TargetStatus.Generating, TargetStatus.Ready }, true)]
    [InlineData(PostRootStatus.Delivering, new[] { TargetStatus.Queued, TargetStatus.Delivering }, false)]
    [InlineData(PostRootStatus.Delivering, new[] { TargetStatus.Queued, TargetStatus.Delivered }, false)]
    [InlineData(PostRootStatus.Cancelled, new[] { TargetStatus.Cancelled }, false)]
    [InlineData(PostRootStatus.Draft, new TargetStatus[0], false)]
    public void CanEdit_only_when_nothing_has_started_sending(PostRootStatus root, TargetStatus[] targets, bool expected) =>
        Assert.Equal(expected, PostEditService.CanEdit(root, targets));
}
