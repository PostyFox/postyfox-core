using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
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

public class PostIntakeServiceTests
{
    private static async Task<Guid> SeedConnectorAsync(TestDbContext db, string userId, bool enabled = true, bool defaultIncludeTags = true)
    {
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "DiscordWH", Name = "Discord", Platform = "DiscordWH", Enabled = true });
        var id = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = id, UserId = userId, ServiceDefinitionId = "DiscordWH", DisplayName = "d", Enabled = enabled,
            DefaultIncludeTags = defaultIncludeTags
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static PostIntakeService New(TestDbContext db, FakeBus bus, FixedClock clock) =>
        new(db, new FakeObjectStore(), bus, clock, new FakeRegistry(new FakeConnector("DiscordWH")),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

    [Fact]
    public async Task Create_persists_post_and_enqueues_generate_per_target()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", "<p>Body</p>", ["tag"], null, null, null, null,
            TargetRating: new Dictionary<Guid, ContentRating> { [connectorId] = ContentRating.Mature }), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Single(db.Posts);
        var target = Assert.Single(db.PostTargets);
        Assert.Equal(ContentRating.Mature, target.Rating);
        var cmd = Assert.Single(bus.Of<GenerateTargetCommand>());
        Assert.Equal(target.PostId, cmd.PostId);
    }

    [Fact]
    public async Task Create_with_no_valid_targets_returns_null()
    {
        using var db = TestDbContext.Create();
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [Guid.NewGuid()], "t", "b", null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.Null(result);
        Assert.Empty(bus.Messages);
    }

    [Fact]
    public async Task Disabled_connector_is_not_targeted()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1", enabled: false);
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "t", "b", null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task Future_schedule_does_not_publish_immediately()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var now = DateTimeOffset.UnixEpoch;
        var svc = New(db, bus, new FixedClock(now));

        await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "t", "b", null, null, null, null, null, now.AddHours(2)), TestContext.Current.CancellationToken);

        // Scheduled posts are left for PostSchedulerService to enqueue once PostAt is due, rather
        // than publishing a delayed message here (RabbitMQ no longer carries scheduling delay).
        Assert.Empty(bus.Messages);
    }

    [Fact]
    public async Task Create_resolves_a_connector_destination_selection_to_its_chat_id()
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "Telegram", Name = "Telegram", Platform = "Telegram", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId, UserId = "u1", ServiceDefinitionId = "Telegram", DisplayName = "Telegram", Enabled = true
        });
        var destinationId = Guid.NewGuid();
        db.ConnectorDestinations.Add(new ConnectorDestination
        {
            Id = destinationId, ConnectorId = connectorId, ExternalId = "-100111", Name = "Channel A"
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeMultiTargetConnector("Telegram")),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [destinationId], "Title", "Body", null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        Assert.Equal(connectorId, target.ConnectorId);
        Assert.Equal("-100111", target.TargetId);
        Assert.Equal("Channel A", target.TargetName);
    }

    [Fact]
    public async Task Create_resolves_mixed_connector_and_destination_selections_into_separate_targets()
    {
        using var db = TestDbContext.Create();
        var discordId = await SeedConnectorAsync(db, "u1");
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "Telegram", Name = "Telegram", Platform = "Telegram", Enabled = true });
        var telegramConnectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = telegramConnectorId, UserId = "u1", ServiceDefinitionId = "Telegram", DisplayName = "Telegram", Enabled = true
        });
        var destinationId = Guid.NewGuid();
        db.ConnectorDestinations.Add(new ConnectorDestination
        {
            Id = destinationId, ConnectorId = telegramConnectorId, ExternalId = "-100111", Name = "Channel A"
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("DiscordWH"), new FakeMultiTargetConnector("Telegram")),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [discordId, destinationId], "Title", "Body", null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(2, db.PostTargets.Count());
        var discordTarget = db.PostTargets.Single(t => t.ConnectorId == discordId);
        Assert.Null(discordTarget.TargetId);
        var telegramTarget = db.PostTargets.Single(t => t.ConnectorId == telegramConnectorId);
        Assert.Equal("-100111", telegramTarget.TargetId);
    }

    [Fact]
    public async Task Create_with_isDraft_saves_a_draft_with_no_targets_and_nothing_enqueued()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Draft title", "Draft body", null, null, null, null, null, null,
            IsDraft: true), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(PostRootStatus.Draft, result.RootStatus);
        var post = Assert.Single(db.Posts);
        Assert.Equal(PostRootStatus.Draft, post.RootStatus);
        Assert.Empty(db.PostTargets);
        Assert.Empty(bus.Messages);
    }

    [Fact]
    public async Task SaveDraft_allows_zero_targets()
    {
        using var db = TestDbContext.Create();
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.SaveDraftAsync("u1", new CreatePostRequest(
            [], "Draft title", null, null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.Equal(PostRootStatus.Draft, result.RootStatus);
        Assert.Single(db.Posts);
    }

    [Fact]
    public async Task UpdateDraft_overwrites_content_and_stays_a_draft()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));
        var created = await svc.SaveDraftAsync("u1", new CreatePostRequest(
            [], "Old title", null, null, null, null, null, null, null), TestContext.Current.CancellationToken);

        var outcome = await svc.UpdateDraftAsync("u1", created.PostId, new CreatePostRequest(
            [connectorId], "New title", "New body", null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.Success, outcome);
        var post = Assert.Single(db.Posts);
        Assert.Equal("New title", post.Title);
        Assert.Equal(PostRootStatus.Draft, post.RootStatus);
        Assert.Empty(db.PostTargets);
    }

    [Fact]
    public async Task UpdateDraft_on_unknown_post_returns_NotFound()
    {
        using var db = TestDbContext.Create();
        var svc = New(db, new FakeBus(), new FixedClock(DateTimeOffset.UnixEpoch));

        var outcome = await svc.UpdateDraftAsync("u1", Guid.NewGuid(), new CreatePostRequest(
            [], "t", null, null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.NotFound, outcome);
    }

    [Fact]
    public async Task UpdateDraft_on_a_published_post_returns_NotADraft()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));
        var created = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "t", "b", null, null, null, null, null, null), TestContext.Current.CancellationToken);

        var outcome = await svc.UpdateDraftAsync("u1", created!.PostId, new CreatePostRequest(
            [connectorId], "t2", null, null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.NotADraft, outcome);
    }

    [Fact]
    public async Task PublishDraft_resolves_stored_targets_and_enqueues_generation()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));
        var created = await svc.SaveDraftAsync("u1", new CreatePostRequest(
            [connectorId], "Draft", "Body", null, null, null, null, null, null), TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear(); // simulates a fresh per-request DbContext, as in production

        var result = await svc.PublishDraftAsync("u1", created.PostId, TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.Success, result.Outcome);
        Assert.Equal(PostRootStatus.Queued, result.Response!.RootStatus);
        var post = Assert.Single(db.Posts);
        Assert.Equal(PostRootStatus.Queued, post.RootStatus);
        Assert.Null(post.DraftTargetsJson);
        Assert.Single(db.PostTargets);
        var cmd = Assert.Single(bus.Of<GenerateTargetCommand>());
        Assert.Equal(post.Id, cmd.PostId);
    }

    [Fact]
    public async Task PublishDraft_with_no_resolvable_targets_returns_NoValidTargets()
    {
        using var db = TestDbContext.Create();
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));
        var created = await svc.SaveDraftAsync("u1", new CreatePostRequest(
            [Guid.NewGuid()], "Draft", null, null, null, null, null, null, null), TestContext.Current.CancellationToken);

        var result = await svc.PublishDraftAsync("u1", created.PostId, TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.NoValidTargets, result.Outcome);
        Assert.Null(result.Response);
        Assert.Empty(bus.Messages);
    }

    [Fact]
    public async Task PublishDraft_on_an_already_published_post_returns_NotADraft()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));
        var created = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "t", "b", null, null, null, null, null, null), TestContext.Current.CancellationToken);

        var result = await svc.PublishDraftAsync("u1", created!.PostId, TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.NotADraft, result.Outcome);
    }

    [Fact]
    public async Task PublishDraft_on_unknown_post_returns_NotFound()
    {
        using var db = TestDbContext.Create();
        var svc = New(db, new FakeBus(), new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.PublishDraftAsync("u1", Guid.NewGuid(), TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task Create_rejects_a_target_that_requires_tags_when_none_supplied()
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "FurAffinity", Name = "FurAffinity", Platform = "FurAffinity", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId, UserId = "u1", ServiceDefinitionId = "FurAffinity", DisplayName = "FA", Enabled = true
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("FurAffinity", requiresTags: true)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        await Assert.ThrowsAsync<PostyFox.Application.Connectors.ConnectorValidationException>(() =>
            svc.CreateAsync("u1", new CreatePostRequest(
                [connectorId], "Title", "Body", null, null, null, null, null, null), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(new[] { "a", "b", "c", "d" }, true)]            // one short
    [InlineData(new[] { "a", "b", "c", "d", "A", " " }, true)]  // duplicates and blanks don't count
    [InlineData(new[] { "a", "b", "c", "d", "e" }, false)]
    public async Task Create_enforces_a_platforms_minimum_tag_count(string[] tags, bool rejected)
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "Artconomy", Name = "Artconomy", Platform = "Artconomy", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId, UserId = "u1", ServiceDefinitionId = "Artconomy", DisplayName = "AC", Enabled = true
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var svc = new PostIntakeService(db, new FakeObjectStore(), new FakeBus(), new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("Artconomy", requiresTags: true, minTags: 5)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        var request = new CreatePostRequest([connectorId], "Title", "Body", null, tags, null, null, null, null);

        if (rejected)
        {
            var error = await Assert.ThrowsAsync<PostyFox.Application.Connectors.ConnectorValidationException>(() => svc.CreateAsync("u1", request, TestContext.Current.CancellationToken));
            Assert.Contains("at least 5 tags", error.Message);
        }
        else
            Assert.NotNull(await svc.CreateAsync("u1", request, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_rejects_a_target_that_requires_media_when_none_supplied()
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "Instagram", Name = "Instagram", Platform = "Instagram", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId, UserId = "u1", ServiceDefinitionId = "Instagram", DisplayName = "IG", Enabled = true
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("Instagram", requiresMedia: true)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        await Assert.ThrowsAsync<PostyFox.Application.Connectors.ConnectorValidationException>(() =>
            svc.CreateAsync("u1", new CreatePostRequest(
                [connectorId], "Title", "Body", null, null, null, null, null, null), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false, false)] // text-only, no tags: exempt
    [InlineData(true, true)]   // with media, no tags: still required
    public async Task Create_exempts_text_only_posts_from_required_tags_only_when_the_platform_supports_them(bool withMedia, bool rejected)
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "FurAffinity", Name = "FurAffinity", Platform = "FurAffinity", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId, UserId = "u1", ServiceDefinitionId = "FurAffinity", DisplayName = "FA", Enabled = true
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var svc = new PostIntakeService(db, new FakeObjectStore(), new FakeBus(), new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("FurAffinity", requiresTags: true, supportsTextOnly: true)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        var request = new CreatePostRequest(
            [connectorId], "Title", "Body", null, null,
            withMedia ? [new MediaRef("media", "u1/abc/pic.png", "image/png")] : null, null, null, null);

        if (rejected)
            await Assert.ThrowsAsync<PostyFox.Application.Connectors.ConnectorValidationException>(() => svc.CreateAsync("u1", request, TestContext.Current.CancellationToken));
        else
            Assert.NotNull(await svc.CreateAsync("u1", request, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_accepts_a_target_that_requires_media_when_media_supplied()
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "Instagram", Name = "Instagram", Platform = "Instagram", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId, UserId = "u1", ServiceDefinitionId = "Instagram", DisplayName = "IG", Enabled = true
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("Instagram", requiresMedia: true)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, null,
            [new MediaRef("media", "u1/abc/pic.png", "image/png")], null, null, null), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
    }

    [Fact]
    public async Task Create_rejects_a_media_ref_outside_the_media_container()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        await Assert.ThrowsAsync<PostyFox.Application.Connectors.ConnectorValidationException>(() =>
            svc.CreateAsync("u1", new CreatePostRequest(
                [connectorId], "Title", "Body", null, null,
                [new MediaRef("telegram", "u1/x", "image/png")], null, null, null), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_rejects_malformed_media_framing()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var svc = New(db, new FakeBus(), new FixedClock(DateTimeOffset.UnixEpoch));
        var framing = new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(0.5, 0, 0.75, 1));

        await Assert.ThrowsAsync<PostyFox.Application.Connectors.ConnectorValidationException>(() =>
            svc.CreateAsync("u1", new CreatePostRequest(
                [connectorId], "Title", "Body", null, null,
                [new MediaRef("media", "u1/abc/pic.png", "image/png", Framing: framing)], null, null, null), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_rejects_a_focal_point_outside_the_image()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var svc = New(db, new FakeBus(), new FixedClock(DateTimeOffset.UnixEpoch));

        await Assert.ThrowsAsync<PostyFox.Application.Connectors.ConnectorValidationException>(() =>
            svc.CreateAsync("u1", new CreatePostRequest(
                [connectorId], "Title", "Body", null, null,
                [new MediaRef("media", "u1/abc/pic.png", "image/png", FocalPoint: new FocalPoint(1.5, 0))], null, null, null), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_stores_media_framing_in_the_manifest()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var svc = New(db, new FakeBus(), new FixedClock(DateTimeOffset.UnixEpoch));
        var framing = new MediaFraming(MediaFramingMode.Pad, "#112233");

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, null,
            [new MediaRef("media", "u1/abc/pic.png", "image/png", Framing: framing)], null, null, null), TestContext.Current.CancellationToken);

        var post = await db.Posts.SingleAsync(p => p.Id == result!.PostId, cancellationToken: TestContext.Current.CancellationToken);
        var media = Json.Deserialize<List<MediaRef>>(post.MediaManifestJson)!;
        Assert.Equal(framing, media[0].Framing);
    }

    [Fact]
    public async Task Create_rejects_a_media_ref_owned_by_another_user()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        await Assert.ThrowsAsync<PostyFox.Application.Connectors.ConnectorValidationException>(() =>
            svc.CreateAsync("u1", new CreatePostRequest(
                [connectorId], "Title", "Body", null, null,
                [new MediaRef("media", "u2/victim/pic.png", "image/png")], null, null, null), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_accepts_a_media_ref_the_caller_owns()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, null,
            [new MediaRef("media", "u1/abc/pic.png", "image/png")], null, null, null), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
    }

    [Fact]
    public async Task Create_forces_include_tags_on_for_a_target_that_requires_tags()
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "FurAffinity", Name = "FurAffinity", Platform = "FurAffinity", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId, UserId = "u1", ServiceDefinitionId = "FurAffinity", DisplayName = "FA", Enabled = true
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("FurAffinity", requiresTags: true)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, ["tag1", "tag2", "tag3"], null, null, null, null,
            TargetIncludeTags: new Dictionary<Guid, bool> { [connectorId] = false }), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        Assert.True(target.IncludeTags);
    }

    [Fact]
    public async Task Create_honours_a_per_target_include_tags_choice()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, ["tag"], null, null, null, null,
            TargetIncludeTags: new Dictionary<Guid, bool> { [connectorId] = false }), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        Assert.False(target.IncludeTags);
    }

    [Fact]
    public async Task Create_defaults_include_tags_to_true_when_unspecified()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, ["tag"], null, null, null, null), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        Assert.True(target.IncludeTags);
    }

    [Fact]
    public async Task Create_falls_back_to_the_connectors_default_include_tags_when_unspecified()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1", defaultIncludeTags: false);
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, ["tag"], null, null, null, null), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        Assert.False(target.IncludeTags);
    }

    [Fact]
    public async Task Create_lets_a_per_target_choice_override_the_connectors_default()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1", defaultIncludeTags: false);
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, ["tag"], null, null, null, null,
            TargetIncludeTags: new Dictionary<Guid, bool> { [connectorId] = true }), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        Assert.True(target.IncludeTags);
    }

    [Fact]
    public async Task Create_stores_a_targets_rating_exactly_as_sent()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, null, null, null, null, null,
            TargetRating: new Dictionary<Guid, ContentRating> { [connectorId] = ContentRating.Extreme }), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        Assert.Equal(ContentRating.Extreme, target.Rating);
    }

    [Fact]
    public async Task Create_leaves_rating_null_when_unspecified_regardless_of_the_connectors_default()
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "FurAffinity", Name = "FurAffinity", Platform = "FurAffinity", Enabled = true });
        var connectorId = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = connectorId, UserId = "u1", ServiceDefinitionId = "FurAffinity", DisplayName = "FA", Enabled = true,
            DefaultRating = ContentRating.Adult
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("FurAffinity")),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        // No TargetRating sent: unlike IncludeTags, intake never falls back to the connector's own
        // default itself (see PostTarget.Rating) — that's left to whoever built the request.
        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, null, null, null, null, null), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        Assert.Null(target.Rating);
    }

    [Fact]
    public async Task PublishDraft_carries_the_drafts_per_target_rating_through()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));
        var created = await svc.SaveDraftAsync("u1", new CreatePostRequest(
            [connectorId], "Draft", "Body", null, null, null, null, null, null,
            TargetRating: new Dictionary<Guid, ContentRating> { [connectorId] = ContentRating.Mature }), TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        var result = await svc.PublishDraftAsync("u1", created.PostId, TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.Success, result.Outcome);
        var target = Assert.Single(db.PostTargets);
        Assert.Equal(ContentRating.Mature, target.Rating);
    }

    // ----- automation (issue #323) ----------------------------------------------

    [Fact]
    public async Task Create_stores_a_requested_automation_rule_on_the_target()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("DiscordWH", supportsDelete: true)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        var result = await svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, null, null, null, null, null,
            TargetAutomations: new Dictionary<Guid, IReadOnlyList<AutomationRequest>>
            {
                [connectorId] = [new AutomationRequest(AutomationAction.Delete, 6)]
            }), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var target = Assert.Single(db.PostTargets);
        var automation = Assert.Single(target.Automations);
        Assert.Equal(AutomationAction.Delete, automation.Action);
        Assert.Equal(6, automation.DelayHours);
        Assert.Equal(AutomationStatus.Pending, automation.Status);
        Assert.Null(automation.DueAt); // not set until the target actually delivers
    }

    [Fact]
    public async Task Create_rejects_an_automation_action_the_platform_does_not_support()
    {
        using var db = TestDbContext.Create();
        // FakeConnector defaults to no repost/delete support.
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = New(db, bus, new FixedClock(DateTimeOffset.UnixEpoch));

        await Assert.ThrowsAsync<ConnectorValidationException>(() => svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, null, null, null, null, null,
            TargetAutomations: new Dictionary<Guid, IReadOnlyList<AutomationRequest>>
            {
                [connectorId] = [new AutomationRequest(AutomationAction.Delete, 6)]
            }), TestContext.Current.CancellationToken));

        Assert.Empty(db.Posts);
    }

    // ----- repost from another account --------------------------------------------

    private static async Task<Guid> SeedPlatformConnectorAsync(TestDbContext db, string userId, string platform, bool enabled = true)
    {
        if (!db.ServiceDefinitions.Any(s => s.Id == platform))
            db.ServiceDefinitions.Add(new ServiceDefinition { Id = platform, Name = platform, Platform = platform, Enabled = true });
        var id = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = id, UserId = userId, ServiceDefinitionId = platform, DisplayName = platform, Enabled = enabled
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static PostIntakeService NewWithNetworks(TestDbContext db) =>
        new(db, new FakeObjectStore(), new FakeBus(), new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(
                new FakeConnector("Mastodon", supportsRepost: true, supportsDelete: true, repostNetwork: "fediverse"),
                new FakeConnector("Akkoma", supportsRepost: true, repostNetwork: "fediverse"),
                new FakeConnector("BlueSky", supportsRepost: true, repostNetwork: "atproto"),
                new FakeConnector("Studiofed", supportsRepost: true, repostNetwork: "fediverse", repostsByUrl: false)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

    private static CreatePostRequest RepostFrom(Guid target, Guid by, AutomationAction action = AutomationAction.Repost) =>
        new([target], "Title", "Body", null, null, null, null, null, null,
            TargetAutomations: new Dictionary<Guid, IReadOnlyList<AutomationRequest>>
            {
                [target] = [new AutomationRequest(action, 0.25, by)]
            });

    [Fact]
    public async Task Create_stores_a_repost_from_another_account_on_the_same_network()
    {
        using var db = TestDbContext.Create();
        var mastodon = await SeedPlatformConnectorAsync(db, "u1", "Mastodon");
        var akkoma = await SeedPlatformConnectorAsync(db, "u1", "Akkoma");

        var result = await NewWithNetworks(db).CreateAsync("u1", RepostFrom(mastodon, akkoma), TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        var automation = Assert.Single(Assert.Single(db.PostTargets).Automations);
        Assert.Equal(akkoma, automation.ByConnectorId);
        Assert.Equal(0.25, automation.DelayHours);
    }

    [Fact]
    public async Task Create_lets_a_Fediverse_account_boost_a_Studiofed_post_and_a_Studiofed_account_boost_another()
    {
        using var db = TestDbContext.Create();
        var studiofed = await SeedPlatformConnectorAsync(db, "u1", "Studiofed");
        var otherStudiofed = await SeedPlatformConnectorAsync(db, "u1", "Studiofed");
        var mastodon = await SeedPlatformConnectorAsync(db, "u1", "Mastodon");
        var svc = NewWithNetworks(db);

        Assert.NotNull(await svc.CreateAsync("u1", RepostFrom(studiofed, mastodon), TestContext.Current.CancellationToken));
        Assert.NotNull(await svc.CreateAsync("u1", RepostFrom(studiofed, otherStudiofed), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_rejects_a_Studiofed_account_boosting_a_post_on_another_platform()
    {
        using var db = TestDbContext.Create();
        var mastodon = await SeedPlatformConnectorAsync(db, "u1", "Mastodon");
        var studiofed = await SeedPlatformConnectorAsync(db, "u1", "Studiofed");

        // Studiofed can't look a post up by its link, so it can only boost posts on Studiofed.
        await Assert.ThrowsAsync<ConnectorValidationException>(() =>
            NewWithNetworks(db).CreateAsync("u1", RepostFrom(mastodon, studiofed), TestContext.Current.CancellationToken));
        Assert.Empty(db.Posts);
    }

    public enum BadReposter { Itself, OtherNetwork, OtherUser, Disabled, DeleteAction }

    [Theory]
    [InlineData(BadReposter.Itself)]
    [InlineData(BadReposter.OtherNetwork)]
    [InlineData(BadReposter.OtherUser)]
    [InlineData(BadReposter.Disabled)]
    [InlineData(BadReposter.DeleteAction)]
    public async Task Create_rejects_a_repost_from_an_account_that_cannot_repost_it(BadReposter bad)
    {
        using var db = TestDbContext.Create();
        var mastodon = await SeedPlatformConnectorAsync(db, "u1", "Mastodon");
        var by = bad switch
        {
            BadReposter.Itself => mastodon,
            BadReposter.OtherNetwork => await SeedPlatformConnectorAsync(db, "u1", "BlueSky"),
            BadReposter.OtherUser => await SeedPlatformConnectorAsync(db, "u2", "Akkoma"),
            BadReposter.Disabled => await SeedPlatformConnectorAsync(db, "u1", "Akkoma", enabled: false),
            _ => await SeedPlatformConnectorAsync(db, "u1", "Akkoma"),
        };
        var action = bad == BadReposter.DeleteAction ? AutomationAction.Delete : AutomationAction.Repost;

        await Assert.ThrowsAsync<ConnectorValidationException>(() =>
            NewWithNetworks(db).CreateAsync("u1", RepostFrom(mastodon, by, action), TestContext.Current.CancellationToken));

        Assert.Empty(db.Posts);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Create_rejects_a_non_positive_automation_delay(double delayHours)
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("DiscordWH", supportsDelete: true)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));

        await Assert.ThrowsAsync<ConnectorValidationException>(() => svc.CreateAsync("u1", new CreatePostRequest(
            [connectorId], "Title", "Body", null, null, null, null, null, null,
            TargetAutomations: new Dictionary<Guid, IReadOnlyList<AutomationRequest>>
            {
                [connectorId] = [new AutomationRequest(AutomationAction.Delete, delayHours)]
            }), TestContext.Current.CancellationToken));

        Assert.Empty(db.Posts);
    }

    [Fact]
    public async Task PublishDraft_carries_the_drafts_per_target_automations_through()
    {
        using var db = TestDbContext.Create();
        var connectorId = await SeedConnectorAsync(db, "u1");
        var bus = new FakeBus();
        var svc = new PostIntakeService(db, new FakeObjectStore(), bus, new FixedClock(DateTimeOffset.UnixEpoch),
            new FakeRegistry(new FakeConnector("DiscordWH", supportsDelete: true)),
            Microsoft.Extensions.Options.Options.Create(new PipelineOptions()));
        var created = await svc.SaveDraftAsync("u1", new CreatePostRequest(
            [connectorId], "Draft", "Body", null, null, null, null, null, null,
            TargetAutomations: new Dictionary<Guid, IReadOnlyList<AutomationRequest>>
            {
                [connectorId] = [new AutomationRequest(AutomationAction.Delete, 12)]
            }), TestContext.Current.CancellationToken);
        db.ChangeTracker.Clear();

        var result = await svc.PublishDraftAsync("u1", created.PostId, TestContext.Current.CancellationToken);

        Assert.Equal(DraftActionOutcome.Success, result.Outcome);
        var target = Assert.Single(db.PostTargets);
        var automation = Assert.Single(target.Automations);
        Assert.Equal(AutomationAction.Delete, automation.Action);
        Assert.Equal(12, automation.DelayHours);
    }
}
