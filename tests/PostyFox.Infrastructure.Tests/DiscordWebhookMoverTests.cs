using Microsoft.Extensions.Logging.Abstractions;
using Neillans.Adapters.Secrets.Core;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Services;
using PostyFox.Domain.Entities;
using PostyFox.Infrastructure.Persistence;
using PostyFox.Infrastructure.Tests.Support;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class DiscordWebhookMoverTests
{
    private const string Webhook = "https://discord.com/api/webhooks/1/tok";
    private readonly Dictionary<string, string> _store = [];
    private readonly ISecretsProvider _secrets = Substitute.For<ISecretsProvider>();

    public DiscordWebhookMoverTests()
    {
        _secrets.GetSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(c => _store.GetValueOrDefault(c.Arg<string>()));
        _secrets.When(s => s.SetSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(c => _store[c.ArgAt<string>(0)] = c.ArgAt<string>(1));
    }

    private static async Task<UserConnector> SeedAsync(SqliteDb db, string service, string configJson)
    {
        await ServiceDefinitionSeeder.SeedAsync(db.Context, TestContext.Current.CancellationToken);
        var connector = new UserConnector { Id = Guid.NewGuid(), UserId = "u1", ServiceDefinitionId = service, DisplayName = "D", ConfigJson = configJson };
        db.Context.UserConnectors.Add(connector);
        await db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return connector;
    }

    private Task MoveAsync(SqliteDb db) =>
        DiscordWebhookMover.MoveAsync(db.Context, _secrets, NullLogger.Instance, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Moves_the_webhook_once()
    {
        using var db = new SqliteDb();
        var connector = await SeedAsync(db, "DiscordWH", $$"""{"Webhook":"{{Webhook}}","Other":"kept"}""");

        await MoveAsync(db);
        await MoveAsync(db);

        Assert.Equal("""{"Other":"kept"}""", connector.ConfigJson);
        Assert.Equal($$"""{"Webhook":"{{Webhook}}"}""", _store[UserConnectorService.SecretName(connector.Id, "u1")]);
    }

    [Fact]
    public async Task Keeps_a_webhook_already_stored()
    {
        using var db = new SqliteDb();
        var connector = await SeedAsync(db, "DiscordWH", $$"""{"Webhook":"{{Webhook}}"}""");
        var stored = _store[UserConnectorService.SecretName(connector.Id, "u1")] = """{"Webhook":"newer"}""";

        await MoveAsync(db);

        Assert.Equal("{}", connector.ConfigJson);
        Assert.Equal(stored, Assert.Single(_store).Value);
    }

    [Fact]
    public async Task Leaves_the_config_alone_when_the_store_fails()
    {
        using var db = new SqliteDb();
        var config = $$"""{"Webhook":"{{Webhook}}"}""";
        var connector = await SeedAsync(db, "DiscordWH", config);
        _secrets.GetSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("down"));

        await MoveAsync(db);

        Assert.Equal(config, connector.ConfigJson);
    }

    [Fact]
    public async Task Ignores_other_platforms()
    {
        using var db = new SqliteDb();
        await SeedAsync(db, "Telegram", """{"Webhook":"x"}""");

        await MoveAsync(db);

        Assert.Empty(_store);
    }

    [Theory]
    [InlineData(Webhook, true)]
    [InlineData("https://ptb.discord.com/api/v10/webhooks/1/tok?thread_id=2", true)]
    [InlineData("http://10.0.0.1/api/webhooks/1/tok", false)]
    [InlineData("https://discordxcom/api/webhooks/1/tok", false)]
    public void The_field_only_takes_discord_webhooks(string url, bool valid)
    {
        var schema = ServiceDefinitionSeeder.Definitions.Single(d => d.Id == "DiscordWH").SecureConfigSchema;

        Assert.Equal(valid, ConfigSchemaValidator.Validate(schema, $$"""{"Webhook":"{{url}}"}""") is null);
    }
}
