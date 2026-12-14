using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Options;
using PostyFox.Application.Posting;
using PostyFox.Application.Tests.Support;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Application.Tests;

public class OrphanStorageServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 0, 0, 0, TimeSpan.Zero);

    private static OrphanStorageService New(TestDbContext db, FakeObjectStore store, int days = 30) =>
        new(db, store, new FixedClock(Now),
            Microsoft.Extensions.Options.Options.Create(new RetentionOptions { OrphanDays = days }),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()),
            NullLogger<OrphanStorageService>.Instance);

    private static void Put(FakeObjectStore store, string path, int ageDays)
    {
        store.Blobs[path] = [1];
        store.Modified[path] = Now.AddDays(-ageDays);
    }

    private static async Task AddPostAsync(TestDbContext db, string manifest)
    {
        db.Posts.Add(new Post { Id = Guid.NewGuid(), UserId = "u1", RootStatus = PostRootStatus.Draft, MediaManifestJson = manifest });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Deletes_only_old_unreferenced_media()
    {
        using var db = TestDbContext.Create();
        var store = new FakeObjectStore();
        Put(store, "media/u1/1/orphan.png", 31);
        Put(store, "media/u1/2/recent.png", 29);
        Put(store, "media/u1/3/used.png", 90);
        Put(store, "telegram/u1/session", 90);
        await AddPostAsync(db, Json.Serialize(new[] { new MediaRef("media", "u1/3/used.png", "image/png") }));

        Assert.Equal(1, await New(db, store).PurgeAsync(TestContext.Current.CancellationToken));
        Assert.Equal(
            new[] { "media/u1/2/recent.png", "media/u1/3/used.png", "telegram/u1/session" },
            store.Blobs.Keys.Order());
    }

    [Fact]
    public async Task Deletes_old_text_of_posts_that_no_longer_exist()
    {
        using var db = TestDbContext.Create();
        var store = new FakeObjectStore();
        await AddPostAsync(db, "[]");
        var live = db.Posts.Single().Id;
        Put(store, $"post/{live}/title", 90);
        Put(store, $"post/{Guid.NewGuid()}/title", 29);
        Put(store, "post/unknown/title", 90);
        var gone = $"post/{Guid.NewGuid()}/description-html";
        Put(store, gone, 31);

        Assert.Equal(1, await New(db, store).PurgeAsync(TestContext.Current.CancellationToken));
        Assert.False(store.Blobs.ContainsKey(gone));
    }

    [Fact]
    public async Task Deletes_staging_copies_after_a_day()
    {
        using var db = TestDbContext.Create();
        var store = new FakeObjectStore();
        Put(store, "instagram-staging/new.jpg", 0);
        Put(store, "instagram-staging/old.jpg", 2);

        Assert.Equal(1, await New(db, store).PurgeAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["instagram-staging/new.jpg"], store.Blobs.Keys);
    }

    [Fact]
    public async Task Deletes_nothing_when_a_manifest_cannot_be_read()
    {
        using var db = TestDbContext.Create();
        var store = new FakeObjectStore();
        Put(store, "media/u1/1/a.png", 31);
        await AddPostAsync(db, "{broken");

        await Assert.ThrowsAsync<JsonException>(() => New(db, store).PurgeAsync(TestContext.Current.CancellationToken));
        Assert.Single(store.Blobs);
    }

    [Fact]
    public async Task A_failed_delete_does_not_stop_the_rest()
    {
        using var db = TestDbContext.Create();
        var store = new FakeObjectStore { UndeletableKeys = { "u1/1/a.png" } };
        Put(store, "media/u1/1/a.png", 31);
        Put(store, "media/u1/2/b.png", 31);

        Assert.Equal(1, await New(db, store).PurgeAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["media/u1/1/a.png"], store.Blobs.Keys);
    }

    [Fact]
    public async Task Is_disabled_below_one_day()
    {
        using var db = TestDbContext.Create();
        var store = new FakeObjectStore();
        Put(store, "media/u1/1/a.png", 31);

        Assert.Equal(0, await New(db, store, days: 0).PurgeAsync(TestContext.Current.CancellationToken));
        Assert.Single(store.Blobs);
    }
}
