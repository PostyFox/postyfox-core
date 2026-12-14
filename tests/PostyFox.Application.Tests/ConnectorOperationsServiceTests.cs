using PostyFox.Application.Connectors;
using PostyFox.Application.Services;
using PostyFox.Application.Tests.Support;
using PostyFox.Domain.Entities;
using Xunit;

namespace PostyFox.Application.Tests;

public class ConnectorOperationsServiceTests
{
    private static async Task<Guid> SeedAsync(TestDbContext db, string platform, string config, string displayName = "")
    {
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = platform, Name = platform, Platform = platform, Enabled = true });
        var id = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector { Id = id, UserId = "u1", ServiceDefinitionId = platform, DisplayName = string.IsNullOrEmpty(displayName) ? platform : displayName, ConfigJson = config, Enabled = true });
        await db.SaveChangesAsync();
        return id;
    }

    private static ConnectorOperationsService New(TestDbContext db, params IConnector[] connectors) =>
        New(db, new FakeSecretStore(), new FakeTelegramGateway(), connectors);

    private static ConnectorOperationsService New(
        TestDbContext db, FakeSecretStore secrets, FakeTelegramGateway telegram, params IConnector[] connectors)
    {
        var registry = new FakeRegistry(connectors);
        var tokens = new ConnectorTokenRefreshService(db, secrets, registry, new FixedClock(DateTimeOffset.UtcNow),
            Microsoft.Extensions.Options.Options.Create(new PostyFox.Application.Options.ConnectorRefreshOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ConnectorTokenRefreshService>.Instance);
        return new(db, secrets, registry, telegram, tokens);
    }

    [Fact]
    public async Task Completing_OAuth_stores_the_secret_and_marks_the_connector_as_OAuth()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "BlueSky", "{\"Handle\":\"a.bsky.social\"}");
        var secrets = new FakeSecretStore();
        var svc = New(db, secrets, new FakeTelegramGateway(), new FakeOAuthConnector("BlueSky", "{\"Did\":\"did:plc:a\"}"));

        var url = await svc.StartOAuthAsync("u1", id, "https://app/cb", ct: TestContext.Current.CancellationToken);
        var ok = await svc.CompleteOAuthAsync("u1", "request-token", "code", "https://bsky.social", TestContext.Current.CancellationToken);

        Assert.Equal("https://provider/authorize", url);
        Assert.True(ok);
        Assert.Equal("{\"Did\":\"did:plc:a\"}", secrets.Store[UserConnectorService.SecretName(id, "u1")]);
        Assert.Equal(PostyFox.Domain.Enums.CredentialSource.OAuth, db.UserConnectors.Single(c => c.Id == id).CredentialSource);
    }

    [Fact]
    public async Task OAuth_started_while_acting_as_completes_for_the_owner_from_the_callers_callback()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "BlueSky", "{\"Handle\":\"a.bsky.social\"}");
        db.AccountMembers.Add(new AccountMember { OwnerUserId = "u1", MemberUserId = "m1", OwnerEmail = "o@x", MemberEmail = "m@x" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var secrets = new FakeSecretStore();
        var svc = New(db, secrets, new FakeTelegramGateway(), new FakeOAuthConnector("BlueSky", "{\"Did\":\"did:plc:a\"}"));

        // The provider's callback is a plain navigation: no X-Act-As, so only the caller is known.
        await svc.StartOAuthAsync("u1", id, "https://app/cb", callerUserId: "m1", ct: TestContext.Current.CancellationToken);
        var ok = await svc.CompleteOAuthAsync("m1", "request-token", "code", ct: TestContext.Current.CancellationToken);

        Assert.True(ok);
        Assert.Equal("{\"Did\":\"did:plc:a\"}", secrets.Store[UserConnectorService.SecretName(id, "u1")]);
    }

    [Fact]
    public async Task OAuth_callback_from_anyone_but_the_person_who_started_it_is_refused()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "BlueSky", "{}");
        db.AccountMembers.Add(new AccountMember { OwnerUserId = "u1", MemberUserId = "m1", OwnerEmail = "o@x", MemberEmail = "m@x" });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var svc = New(db, new FakeOAuthConnector("BlueSky", "{}"));

        await svc.StartOAuthAsync("u1", id, "https://app/cb", callerUserId: "m1", ct: TestContext.Current.CancellationToken);

        Assert.False(await svc.CompleteOAuthAsync("u1", "request-token", "code", ct: TestContext.Current.CancellationToken));
        Assert.False(await svc.CompleteOAuthAsync("someone-else", "request-token", "code", ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OAuth_callback_is_refused_once_the_callers_access_is_revoked()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "BlueSky", "{}");
        var member = new AccountMember { OwnerUserId = "u1", MemberUserId = "m1", OwnerEmail = "o@x", MemberEmail = "m@x" };
        db.AccountMembers.Add(member);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var svc = New(db, new FakeOAuthConnector("BlueSky", "{}"));

        await svc.StartOAuthAsync("u1", id, "https://app/cb", callerUserId: "m1", ct: TestContext.Current.CancellationToken);
        db.AccountMembers.Remove(member);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.False(await svc.CompleteOAuthAsync("m1", "request-token", "code", ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task IsAuthenticated_dispatches_to_connector()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "DiscordWH", "{\"Webhook\":\"http://x\"}");
        var svc = New(db, new FakeConnector("DiscordWH"));

        var state = await svc.IsAuthenticatedAsync("u1", id, TestContext.Current.CancellationToken);
        Assert.NotNull(state);
        Assert.True(state!.IsAuthenticated);
    }

    [Fact]
    public async Task IsAuthenticated_refreshes_an_expired_token_first()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "DeviantArt", "{}");
        var secrets = new FakeSecretStore();
        var key = UserConnectorService.SecretName(id, "u1");
        secrets.Store[key] = """{"AccessToken":"old","ExpiresAt":"2000-01-01T00:00:00Z"}""";
        var connector = new FakeRefreshableConnector("DeviantArt");

        var state = await New(db, secrets, new FakeTelegramGateway(), connector).IsAuthenticatedAsync("u1", id, TestContext.Current.CancellationToken);

        Assert.True(state!.IsAuthenticated);
        Assert.Equal(1, connector.RefreshCount);
        Assert.Contains("\"new\"", secrets.Store[key]);
    }

    [Fact]
    public async Task Unknown_connector_returns_null()
    {
        using var db = TestDbContext.Create();
        Assert.Null(await New(db).IsAuthenticatedAsync("u1", Guid.NewGuid(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Platform_without_registered_connector_reports_unauthenticated()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "Ghost", "{}");
        var state = await New(db).IsAuthenticatedAsync("u1", id, TestContext.Current.CancellationToken); // no connectors registered
        Assert.NotNull(state);
        Assert.False(state!.IsAuthenticated);
    }

    [Fact]
    public async Task TelegramLogin_advances_flow_using_configured_phone()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "Telegram", "{\"PhoneNumber\":\"+123\"}");
        var gw = new FakeTelegramGateway();
        gw.Steps.Enqueue(new TelegramLoginStep(TelegramLoginStep.NeedsCode, "value", "Verification Code"));
        var svc = New(db, new FakeSecretStore(), gw);

        var step = await svc.TelegramLoginAsync("u1", id, null, TestContext.Current.CancellationToken);
        Assert.Equal(TelegramLoginStep.NeedsCode, step!.Status);
    }

    [Fact]
    public async Task TelegramLogin_without_phone_returns_null()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "Telegram", "{}");
        var svc = New(db);
        Assert.Null(await svc.TelegramLoginAsync("u1", id, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetLimits_exposes_media_spec_size_caps_for_in_process_connectors()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(1024, 1024, 5_000_000, ["image/jpeg"]),
            new VideoSpec(1920, 1080, 50_000_000, 60, ["video/mp4"]));
        var connector = new FakeConnectorWithMediaSpec("Platform1", spec);
        var id = await SeedAsync(db, "Platform1", "{}");
        var svc = New(db, connector);

        var limits = await svc.GetLimitsAsync("u1", id, TestContext.Current.CancellationToken);

        Assert.NotNull(limits);
        Assert.Equal(5_000_000, limits!.ImageSizeLimit);
        Assert.Equal(50_000_000, limits.VideoSizeLimit);
        // Video formats count too, so the client can tell a video platform from an image-only one.
        Assert.Equal(["image/jpeg", "video/mp4"], limits.SupportedMimeTypes);
    }

    [Fact]
    public async Task CheckMedia_flags_oversized_image_as_will_resize()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(null, null, 1_000_000, []),
            new VideoSpec(null, null, null, null, []));
        var id = await SeedAsync(db, "Platform2", "{}", "My Platform");
        var svc = New(db, new FakeConnectorWithMediaSpec("Platform2", spec));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 2_000_000, mimeType: "image/jpeg", ct: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.True(results[0].WillResize);
        Assert.Equal(id, results[0].ConnectorId);
        Assert.Equal("My Platform", results[0].DisplayName);
        Assert.Equal(1_000_000, results[0].ImageSizeLimit);
    }

    [Fact]
    public async Task CheckMedia_does_not_flag_image_within_limits()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(null, null, 5_000_000, []),
            new VideoSpec(null, null, null, null, []));
        var id = await SeedAsync(db, "Platform3", "{}");
        var svc = New(db, new FakeConnectorWithMediaSpec("Platform3", spec));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 1_000_000, mimeType: "image/png", ct: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.False(results[0].WillResize);
    }

    [Fact]
    public async Task CheckMedia_flags_oversized_video_as_will_resize()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(null, null, null, []),
            new VideoSpec(null, null, 10_000_000, null, []));
        var id = await SeedAsync(db, "Platform4", "{}");
        var svc = New(db, new FakeConnectorWithMediaSpec("Platform4", spec));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 20_000_000, mimeType: "video/mp4", ct: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.True(results[0].WillResize);
        Assert.Equal(10_000_000, results[0].VideoSizeLimit);
    }

    [Fact]
    public async Task CheckMedia_reports_the_connectors_attachment_cap()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(null, null, null, []),
            new VideoSpec(null, null, null, null, []),
            MaxAttachments: 4);
        var id = await SeedAsync(db, "Platform6", "{}");
        var svc = New(db, new FakeConnectorWithMediaSpec("Platform6", spec));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 1_000_000, mimeType: "image/jpeg", ct: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.Equal(4, results[0].MaxMediaAttachments);
    }

    /// <summary>
    /// A file well under the byte cap can still exceed the connector's max width/height and get
    /// resized at delivery regardless (see MediaProcessing's image normaliser) — the pre-flight check
    /// must catch that case too, not just an oversized byte count.
    /// </summary>
    [Fact]
    public async Task CheckMedia_flags_small_but_oversized_dimension_image_as_will_resize()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(2000, 2000, 10_000_000, []),
            new VideoSpec(null, null, null, null, []));
        var id = await SeedAsync(db, "Platform7", "{}");
        var svc = New(db, new FakeConnectorWithMediaSpec("Platform7", spec));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 200_000, mimeType: "image/png", width: 6000, height: 4000, ct: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.True(results[0].WillResize);
        Assert.Equal(2000, results[0].ImageMaxWidth);
        Assert.Equal(2000, results[0].ImageMaxHeight);
    }

    [Fact]
    public async Task CheckMedia_does_not_flag_image_within_dimension_limits()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(2000, 2000, 10_000_000, []),
            new VideoSpec(null, null, null, null, []));
        var id = await SeedAsync(db, "Platform8", "{}");
        var svc = New(db, new FakeConnectorWithMediaSpec("Platform8", spec));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 200_000, mimeType: "image/png", width: 1200, height: 800, ct: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.False(results[0].WillResize);
    }

    /// <summary>A caller with no decoded dimensions (non-image, or one it couldn't decode) skips the dimension check entirely.</summary>
    [Fact]
    public async Task CheckMedia_skips_dimension_check_without_reported_dimensions()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(2000, 2000, 10_000_000, []),
            new VideoSpec(null, null, null, null, []));
        var id = await SeedAsync(db, "Platform9", "{}");
        var svc = New(db, new FakeConnectorWithMediaSpec("Platform9", spec));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 200_000, mimeType: "image/png", ct: TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.False(results[0].WillResize);
    }

    [Theory]
    [InlineData(400, 1000, true)]   // 0.4, taller than 4:5
    [InlineData(2000, 500, true)]   // 4.0, wider than 1.91:1
    [InlineData(1000, 1000, false)]
    [InlineData(null, null, false)] // undecoded: nothing to judge
    public async Task CheckMedia_flags_an_image_outside_the_aspect_range_as_needing_framing(int? width, int? height, bool expected)
    {
        using var db = TestDbContext.Create();
        var limits = new ConnectorLimits(null, 10, ImageMinAspectRatio: 0.8, ImageMaxAspectRatio: 1.91);
        var id = await SeedAsync(db, "Instagram", "{}");
        var svc = New(db, new FakeConnectorWithLimits("Instagram", limits));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 100_000, mimeType: "image/jpeg", width, height, ct: TestContext.Current.CancellationToken);

        Assert.Equal(expected, results[0].NeedsFraming);
        Assert.Equal(0.8, results[0].ImageMinAspectRatio);
        Assert.Equal(1.91, results[0].ImageMaxAspectRatio);
    }

    [Fact]
    public async Task CheckMedia_never_needs_framing_without_an_aspect_range()
    {
        using var db = TestDbContext.Create();
        var id = await SeedAsync(db, "Platform8", "{}");
        var svc = New(db, new FakeConnectorWithLimits("Platform8", new ConnectorLimits(null, 4)));

        var results = await svc.CheckMediaAsync("u1", [id], fileSize: 100_000, mimeType: "image/jpeg", 100, 5000, ct: TestContext.Current.CancellationToken);

        Assert.False(results[0].NeedsFraming);
    }

    [Fact]
    public async Task CheckMedia_skips_unknown_connector_ids()
    {
        using var db = TestDbContext.Create();
        var svc = New(db, new FakeConnector("Platform5"));

        var results = await svc.CheckMediaAsync("u1", [Guid.NewGuid()], fileSize: 1_000_000, mimeType: "image/jpeg", ct: TestContext.Current.CancellationToken);

        Assert.Empty(results);
    }

    [Fact]
    public async Task CheckMedia_reports_the_platforms_formats()
    {
        using var db = TestDbContext.Create();
        var spec = new MediaSpec(
            new ImageSpec(null, null, null, ["image/jpeg", "image/gif"]),
            new VideoSpec(null, null, null, null, []));
        var id = await SeedAsync(db, "ImageOnly", "{}");
        var svc = New(db, new FakeConnectorWithMediaSpec("ImageOnly", spec));

        var results = await svc.CheckMediaAsync("u1", [id], 1000, "video/mp4", ct: TestContext.Current.CancellationToken);

        Assert.Equal(["image/jpeg", "image/gif"], Assert.Single(results).SupportedMimeTypes);
    }
}
