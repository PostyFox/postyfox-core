using System.Text;
using Microsoft.Extensions.Options;
using PostyFox.Application.Connectors;
using PostyFox.Application.Options;
using PostyFox.Application.Posting;
using PostyFox.Application.Tests.Support;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Application.Tests;

public class PostDuplicationServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 23, 0, 0, 0, TimeSpan.Zero);

    private static PostDuplicationService New(TestDbContext db, FakeObjectStore store)
    {
        var status = new PostStatusService(db, new FixedClock(Now),
            Microsoft.Extensions.Options.Options.Create(new RetentionOptions { PostRetentionDays = 30 }));
        return new PostDuplicationService(status, new MediaCopier(store), store);
    }

    private static async Task<Post> SeedAsync(TestDbContext db, string userId, params MediaRef[] media)
    {
        var post = new Post
        {
            Id = Guid.NewGuid(), UserId = userId, Title = "Title", Description = "Body",
            TagsJson = Json.Serialize(new[] { "a", "b" }),
            MediaManifestJson = Json.Serialize(media),
            RootStatus = PostRootStatus.Delivered, CreatedAt = Now, UpdatedAt = Now,
            Targets = { new PostTarget { Id = Guid.NewGuid(), ConnectorId = Guid.NewGuid(), Platform = "DiscordWH", Status = TargetStatus.Delivered, CreatedAt = Now } }
        };
        db.Posts.Add(post);
        await db.SaveChangesAsync();
        return post;
    }

    [Fact]
    public async Task Duplicate_copies_media_to_fresh_keys_with_same_bytes()
    {
        using var db = TestDbContext.Create();
        var store = new FakeObjectStore();
        var srcKey = "u1/original/a.png";
        store.Blobs[$"media/{srcKey}"] = Encoding.UTF8.GetBytes("PNGDATA");
        var post = await SeedAsync(db, "u1", new MediaRef("media", srcKey, "image/png", "alt text"));

        var content = await New(db, store).DuplicateAsync("u1", post.Id, TestContext.Current.CancellationToken);

        var copied = Assert.Single(content!.Media);
        Assert.NotEqual(srcKey, copied.Key);                 // new key
        Assert.StartsWith("u1/", copied.Key);                // owned by the user
        Assert.Equal("media", copied.Container);
        Assert.Equal("image/png", copied.ContentType);
        Assert.Equal("alt text", copied.Alt);                // metadata preserved
        Assert.True(store.Blobs.ContainsKey($"media/{copied.Key}"));
        Assert.Equal(store.Blobs[$"media/{srcKey}"], store.Blobs[$"media/{copied.Key}"]); // same bytes
        Assert.True(store.Blobs.ContainsKey($"media/{srcKey}")); // original left intact
    }

    [Fact]
    public async Task Duplicate_is_refused_without_copying_anything_when_any_media_is_gone()
    {
        using var db = TestDbContext.Create();
        var store = new FakeObjectStore();
        store.Blobs["media/u1/1/a.png"] = [1];
        var post = await SeedAsync(db, "u1",
            new MediaRef("media", "u1/1/a.png", "image/png"), new MediaRef("media", "u1/2/b.png", "image/png"));

        await Assert.ThrowsAsync<PostMediaPurgedException>(() => New(db, store).DuplicateAsync("u1", post.Id, TestContext.Current.CancellationToken));
        Assert.Single(store.Blobs);
    }

    [Fact]
    public async Task Duplicate_carries_authored_fields()
    {
        using var db = TestDbContext.Create();
        var post = await SeedAsync(db, "u1");

        var content = await New(db, new FakeObjectStore()).DuplicateAsync("u1", post.Id, TestContext.Current.CancellationToken);

        Assert.Equal("Title", content!.Title);
        Assert.Equal("Body", content.Description);
        Assert.Equal(["a", "b"], content.Tags);
        Assert.Single(content.ConnectorIds);
    }

    [Fact]
    public async Task Duplicate_other_users_post_is_null()
    {
        using var db = TestDbContext.Create();
        var post = await SeedAsync(db, "u1");

        Assert.Null(await New(db, new FakeObjectStore()).DuplicateAsync("someone-else", post.Id, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Per-submission platform choices (FurAffinity's category/species/…) have to survive "post again",
    /// or a duplicate silently reverts to the platform's defaults.
    /// </summary>
    [Fact]
    public async Task Duplicate_carries_per_target_platform_options()
    {
        using var db = TestDbContext.Create();
        var withOptions = Guid.NewGuid();
        var withNone = Guid.NewGuid();
        db.Posts.Add(new Post
        {
            Id = Guid.NewGuid(), UserId = "u1", Title = "T", RootStatus = PostRootStatus.Delivered,
            CreatedAt = Now, UpdatedAt = Now,
            Targets =
            {
                new PostTarget
                {
                    Id = Guid.NewGuid(), ConnectorId = withOptions, Platform = "FurAffinity",
                    OptionsJson = """{"Category":"13","Species":"6016"}""", CreatedAt = Now
                },
                new PostTarget
                {
                    Id = Guid.NewGuid(), ConnectorId = withNone, Platform = "DiscordWH",
                    OptionsJson = "{}", CreatedAt = Now
                }
            }
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var postId = db.Posts.Single().Id;

        var content = await New(db, new FakeObjectStore()).DuplicateAsync("u1", postId, TestContext.Current.CancellationToken);

        Assert.Equal(2, content!.ConnectorIds.Count);
        var options = Assert.Single(content.TargetOptions); // the target with no choices is omitted
        Assert.Equal(withOptions, options.Key);
        Assert.Equal("13", options.Value["Category"]);
        Assert.Equal("6016", options.Value["Species"]);
    }
}
