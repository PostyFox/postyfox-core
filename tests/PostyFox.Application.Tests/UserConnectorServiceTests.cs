using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Services;
using PostyFox.Application.Tests.Support;
using PostyFox.Domain.Entities;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Application.Tests;

public class UserConnectorServiceTests
{
    private static (UserConnectorService svc, FakeSecretStore secrets) New(TestDbContext db)
    {
        var secrets = new FakeSecretStore();
        return (new UserConnectorService(db, secrets, new FixedClock(DateTimeOffset.UnixEpoch)), secrets);
    }

    private static void SeedDefinition(TestDbContext db) =>
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "DiscordWH", Name = "Discord", Platform = "DiscordWH", Enabled = true });

    [Fact]
    public async Task Upsert_unknown_definition_returns_null()
    {
        using var db = TestDbContext.Create();
        var (svc, _) = New(db);
        var result = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "Nope", "d", "{}", null, true), TestContext.Current.CancellationToken);
        Assert.Null(result);
    }

    [Fact]
    public async Task Upsert_persists_config_and_stores_secret()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, secrets) = New(db);

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "My Discord", "{\"Webhook\":\"http://x\"}", "{\"token\":\"abc\"}", true), TestContext.Current.CancellationToken);

        Assert.NotNull(dto);
        Assert.Equal("DiscordWH", dto!.Platform);
        Assert.Equal("{\"token\":\"abc\"}", secrets.Store[UserConnectorService.SecretName(dto.Id, "u1")]);
    }

    [Fact]
    public async Task Saving_a_secret_marks_the_connector_manual_and_a_blank_save_keeps_the_mode()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, _) = New(db);

        var created = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "D", "{}", "{\"token\":\"abc\"}", true), TestContext.Current.CancellationToken);
        Assert.Equal(CredentialSource.Manual, created!.CredentialSource);

        // An OAuth connect later replaces the credential; re-saving settings without a secret keeps it.
        db.UserConnectors.Single(c => c.Id == created.Id).CredentialSource = CredentialSource.OAuth;
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var resaved = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(created.Id, "DiscordWH", "Renamed", "{}", null, true), TestContext.Current.CancellationToken);

        Assert.Equal(CredentialSource.OAuth, resaved!.CredentialSource);
        Assert.Equal(CredentialSource.OAuth, (await svc.GetAsync("u1", created.Id, TestContext.Current.CancellationToken))!.CredentialSource);
        Assert.Equal(CredentialSource.OAuth, Assert.Single(await svc.ListAsync("u1", TestContext.Current.CancellationToken)).CredentialSource);
    }

    [Fact]
    public async Task New_connector_without_a_secret_has_no_credential_source()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, _) = New(db);

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "D", "{}", null, true), TestContext.Current.CancellationToken);

        Assert.Null(dto!.CredentialSource);
    }

    [Fact]
    public async Task Upsert_rejects_config_that_violates_the_schema()
    {
        using var db = TestDbContext.Create();
        db.ServiceDefinitions.Add(new ServiceDefinition
        {
            Id = "BlueSky", Name = "BlueSky", Platform = "BlueSky", Enabled = true,
            ConfigSchema = """{ "Handle": { "label": "Handle", "pattern": "^[^@]", "message": "No leading @." } }"""
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, _) = New(db);

        var ex = await Assert.ThrowsAsync<ConnectorValidationException>(() =>
            svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "BlueSky", "Bsky", "{\"Handle\":\"@me\"}", null, true), TestContext.Current.CancellationToken));
        Assert.Equal("No leading @.", ex.Message);
        Assert.Empty(db.UserConnectors);
    }

    [Fact]
    public async Task Upsert_persists_default_include_tags()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, _) = New(db);

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "My Discord", "{}", null, true, DefaultIncludeTags: false), TestContext.Current.CancellationToken);

        Assert.NotNull(dto);
        Assert.False(dto!.DefaultIncludeTags);
        var stored = await svc.GetAsync("u1", dto.Id, TestContext.Current.CancellationToken);
        Assert.False(stored!.DefaultIncludeTags);
    }

    [Fact]
    public async Task Upsert_persists_default_rating()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, _) = New(db);

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "My Discord", "{}", null, true, DefaultRating: ContentRating.Mature), TestContext.Current.CancellationToken);

        Assert.NotNull(dto);
        Assert.Equal(ContentRating.Mature, dto!.DefaultRating);
        var stored = await svc.GetAsync("u1", dto.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ContentRating.Mature, stored!.DefaultRating);
    }

    [Fact]
    public async Task Upsert_defaults_rating_to_null_when_unspecified()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, _) = New(db);

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "d", "{}", null, true), TestContext.Current.CancellationToken);

        Assert.NotNull(dto);
        Assert.Null(dto!.DefaultRating);
    }

    [Fact]
    public async Task Upsert_refuses_to_move_a_connector_to_another_platform()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "Mastodon", Name = "Mastodon", Platform = "Mastodon", Enabled = true });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, _) = New(db);
        var created = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "D", "{}", "{\"token\":\"abc\"}", true), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ConnectorValidationException>(() =>
            svc.UpsertAsync("u1", new UserConnectorUpsertRequest(created!.Id, "Mastodon", "D", "{}", null, true), TestContext.Current.CancellationToken));

        Assert.Equal("DiscordWH", (await svc.GetAsync("u1", created!.Id, TestContext.Current.CancellationToken))!.ServiceDefinitionId);
    }

    private static async Task<(UserConnectorService svc, FakeSecretStore secrets, Guid id)> ConnectedTo(TestDbContext db, string server)
    {
        db.ServiceDefinitions.Add(new ServiceDefinition { Id = "Mastodon", Name = "Mastodon", Platform = "Mastodon", Enabled = true });
        var id = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = id, UserId = "u1", ServiceDefinitionId = "Mastodon", DisplayName = "M", Enabled = true,
            ConfigJson = $$"""{"InstanceUrl":"{{server}}"}""", CredentialSource = CredentialSource.OAuth
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, secrets) = New(db);
        secrets.Store[UserConnectorService.SecretName(id, "u1")] = """{"AccessToken":"t"}""";
        return (svc, secrets, id);
    }

    [Theory]
    [InlineData("""{"InstanceUrl":"https://two.example"}""")]
    [InlineData("""{"InstanceUrl":"https://one.example:8443"}""")]
    [InlineData("""{"InstanceUrl":"two.example://one.example"}""")]
    [InlineData("{}")]
    public async Task Changing_the_server_signs_the_connector_out(string configJson)
    {
        using var db = TestDbContext.Create();
        var (svc, secrets, id) = await ConnectedTo(db, "https://one.example");

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(id, "Mastodon", "M", configJson, null, true), TestContext.Current.CancellationToken);

        Assert.Empty(secrets.Store);
        Assert.Null(dto!.CredentialSource);
    }

    [Theory]
    [InlineData("https://one.example/")]
    [InlineData("One.example")]
    [InlineData("http://one.example")]
    public async Task Rewriting_the_same_server_keeps_the_sign_in(string server)
    {
        using var db = TestDbContext.Create();
        var (svc, secrets, id) = await ConnectedTo(db, "https://one.example");

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(id, "Mastodon", "Renamed", $$"""{"InstanceUrl":"{{server}}"}""", null, true), TestContext.Current.CancellationToken);

        Assert.Single(secrets.Store);
        Assert.Equal(CredentialSource.OAuth, dto!.CredentialSource);
    }

    [Fact]
    public async Task Delete_removes_row_and_secret()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var (svc, secrets) = New(db);
        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "d", "{}", "{\"s\":1}", true), TestContext.Current.CancellationToken);

        Assert.True(await svc.DeleteAsync("u1", dto!.Id, TestContext.Current.CancellationToken));
        Assert.Empty(db.UserConnectors);
        Assert.Empty(secrets.Store);
    }
}
