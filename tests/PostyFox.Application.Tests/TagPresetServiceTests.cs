using PostyFox.Application.Dtos;
using PostyFox.Application.Services;
using PostyFox.Application.Tests.Support;
using Xunit;

namespace PostyFox.Application.Tests;

public class TagPresetServiceTests
{
    private static TagPresetService NewService(TestDbContext db) => new(db, new FixedClock(DateTimeOffset.UnixEpoch));

    [Fact]
    public async Task Upsert_creates_then_updates()
    {
        using var db = TestDbContext.Create();
        var svc = NewService(db);

        var created = await svc.UpsertAsync("u1", new TagPresetUpsertRequest(null, "Weekly art", ["art", "fursona"]), TestContext.Current.CancellationToken);
        Assert.NotEqual(Guid.Empty, created.Id);
        Assert.Equal(["art", "fursona"], created.Tags);

        var updated = await svc.UpsertAsync("u1", new TagPresetUpsertRequest(created.Id, "Weekly", ["art"]), TestContext.Current.CancellationToken);
        Assert.Equal(created.Id, updated.Id);
        Assert.Equal("Weekly", updated.Name);
        Assert.Equal(["art"], updated.Tags);
        Assert.Single(db.TagPresets);
    }

    [Fact]
    public async Task Get_and_delete_are_owner_scoped()
    {
        using var db = TestDbContext.Create();
        var svc = NewService(db);
        var created = await svc.UpsertAsync("owner", new TagPresetUpsertRequest(null, "P", ["a", "b"]), TestContext.Current.CancellationToken);

        Assert.Null(await svc.GetAsync("intruder", created.Id, TestContext.Current.CancellationToken));
        Assert.False(await svc.DeleteAsync("intruder", created.Id, TestContext.Current.CancellationToken));
        Assert.True(await svc.DeleteAsync("owner", created.Id, TestContext.Current.CancellationToken));
        Assert.Empty(db.TagPresets);
    }

    [Fact]
    public async Task List_is_owner_scoped_and_ordered_by_name()
    {
        using var db = TestDbContext.Create();
        var svc = NewService(db);
        await svc.UpsertAsync("u1", new TagPresetUpsertRequest(null, "Zebra", ["z"]), TestContext.Current.CancellationToken);
        await svc.UpsertAsync("u1", new TagPresetUpsertRequest(null, "Alpha", ["a"]), TestContext.Current.CancellationToken);
        await svc.UpsertAsync("u2", new TagPresetUpsertRequest(null, "Other", ["o"]), TestContext.Current.CancellationToken);

        var list = await svc.ListAsync("u1", TestContext.Current.CancellationToken);
        Assert.Equal(["Alpha", "Zebra"], list.Select(t => t.Name));
    }
}
