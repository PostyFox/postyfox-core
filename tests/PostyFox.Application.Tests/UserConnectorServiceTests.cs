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
        var result = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "Nope", "d", "{}", null, true));
        Assert.Null(result);
    }

    [Fact]
    public async Task Upsert_persists_config_and_stores_secret()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync();
        var (svc, secrets) = New(db);

        var dto = await svc.UpsertAsync("u1",
            new UserConnectorUpsertRequest(null, "DiscordWH", "My Discord", "{\"Webhook\":\"http://x\"}", "{\"token\":\"abc\"}", true));

        Assert.NotNull(dto);
        Assert.Equal("DiscordWH", dto!.Platform);
        Assert.Equal("{\"token\":\"abc\"}", secrets.Store[UserConnectorService.SecretName(dto.Id, "u1")]);
    }

    [Fact]
    public async Task Saving_a_secret_marks_the_connector_manual_and_a_blank_save_keeps_the_mode()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync();
        var (svc, _) = New(db);

        var created = await svc.UpsertAsync("u1",
            new UserConnectorUpsertRequest(null, "DiscordWH", "D", "{}", "{\"token\":\"abc\"}", true));
        Assert.Equal(CredentialSource.Manual, created!.CredentialSource);

        // An OAuth connect later replaces the credential; re-saving settings without a secret keeps it.
        db.UserConnectors.Single(c => c.Id == created.Id).CredentialSource = CredentialSource.OAuth;
        await db.SaveChangesAsync();
        var resaved = await svc.UpsertAsync("u1",
            new UserConnectorUpsertRequest(created.Id, "DiscordWH", "Renamed", "{}", null, true));

        Assert.Equal(CredentialSource.OAuth, resaved!.CredentialSource);
        Assert.Equal(CredentialSource.OAuth, (await svc.GetAsync("u1", created.Id))!.CredentialSource);
        Assert.Equal(CredentialSource.OAuth, Assert.Single(await svc.ListAsync("u1")).CredentialSource);
    }

    [Fact]
    public async Task New_connector_without_a_secret_has_no_credential_source()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync();
        var (svc, _) = New(db);

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "D", "{}", null, true));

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
        await db.SaveChangesAsync();
        var (svc, _) = New(db);

        var ex = await Assert.ThrowsAsync<ConnectorValidationException>(() =>
            svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "BlueSky", "Bsky", "{\"Handle\":\"@me\"}", null, true)));
        Assert.Equal("No leading @.", ex.Message);
        Assert.Empty(db.UserConnectors);
    }

    [Fact]
    public async Task Upsert_persists_default_include_tags()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync();
        var (svc, _) = New(db);

        var dto = await svc.UpsertAsync("u1",
            new UserConnectorUpsertRequest(null, "DiscordWH", "My Discord", "{}", null, true, DefaultIncludeTags: false));

        Assert.NotNull(dto);
        Assert.False(dto!.DefaultIncludeTags);
        var stored = await svc.GetAsync("u1", dto.Id);
        Assert.False(stored!.DefaultIncludeTags);
    }

    [Fact]
    public async Task Upsert_persists_default_rating()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync();
        var (svc, _) = New(db);

        var dto = await svc.UpsertAsync("u1",
            new UserConnectorUpsertRequest(null, "DiscordWH", "My Discord", "{}", null, true, DefaultRating: ContentRating.Mature));

        Assert.NotNull(dto);
        Assert.Equal(ContentRating.Mature, dto!.DefaultRating);
        var stored = await svc.GetAsync("u1", dto.Id);
        Assert.Equal(ContentRating.Mature, stored!.DefaultRating);
    }

    [Fact]
    public async Task Upsert_defaults_rating_to_null_when_unspecified()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync();
        var (svc, _) = New(db);

        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "d", "{}", null, true));

        Assert.NotNull(dto);
        Assert.Null(dto!.DefaultRating);
    }

    [Fact]
    public async Task Delete_removes_row_and_secret()
    {
        using var db = TestDbContext.Create();
        SeedDefinition(db);
        await db.SaveChangesAsync();
        var (svc, secrets) = New(db);
        var dto = await svc.UpsertAsync("u1", new UserConnectorUpsertRequest(null, "DiscordWH", "d", "{}", "{\"s\":1}", true));

        Assert.True(await svc.DeleteAsync("u1", dto!.Id));
        Assert.Empty(db.UserConnectors);
        Assert.Empty(secrets.Store);
    }
}
