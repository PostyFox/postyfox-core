using PostyFox.Application.Connectors;
using PostyFox.Infrastructure.Connectors;
using PostyFox.Infrastructure.Tests.Support;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class TelegramConnectorTests
{
    private static ConnectorContext Ctx(string config) => new(Guid.NewGuid(), "u1", config, null, null);
    private static RenderedPost Post(IReadOnlyList<MediaRef>? media = null) => new("Title", "<b>hi</b>", [], media ?? []);

    [Fact]
    public async Task Deliver_sends_via_gateway_to_configured_chat()
    {
        var gw = new FakeTelegramGateway();
        var result = await new TelegramConnector(gw).DeliverAsync(Ctx("{\"PhoneNumber\":\"+123\",\"DefaultPostingTarget\":\"555\"}"), Post(), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("555", gw.LastSend!.Value.chatId);
        Assert.Equal("+123", gw.LastSend.Value.phone);
        Assert.Contains("<b>Title</b>", gw.LastSend.Value.body);
    }

    [Fact]
    public async Task Deliver_fails_without_phone() =>
        Assert.False((await new TelegramConnector(new FakeTelegramGateway()).DeliverAsync(Ctx("{}"), Post(), TestContext.Current.CancellationToken)).Success);

    [Fact]
    public async Task Deliver_fails_without_target() =>
        Assert.False((await new TelegramConnector(new FakeTelegramGateway()).DeliverAsync(Ctx("{\"PhoneNumber\":\"+1\"}"), Post(), TestContext.Current.CancellationToken)).Success);

    [Fact]
    public async Task IsAuthenticated_reflects_gateway()
    {
        var gw = new FakeTelegramGateway { Authenticated = false };
        var state = await new TelegramConnector(gw).IsAuthenticatedAsync(Ctx("{\"PhoneNumber\":\"+1\"}"), TestContext.Current.CancellationToken);
        Assert.False(state.IsAuthenticated);
    }

    [Fact]
    public async Task ListTargets_returns_gateway_chats() =>
        Assert.Single(await new TelegramConnector(new FakeTelegramGateway()).ListTargetsAsync(Ctx("{\"PhoneNumber\":\"+1\"}"), TestContext.Current.CancellationToken));

    [Fact]
    public async Task Deliver_passes_media_refs_to_gateway()
    {
        var gw = new FakeTelegramGateway();
        var media = new List<MediaRef> { new("media", "k1", "image/jpeg"), new("media", "k2", "image/png") };
        await new TelegramConnector(gw).DeliverAsync(Ctx("{\"PhoneNumber\":\"+1\",\"DefaultPostingTarget\":\"5\"}"), Post(media), TestContext.Current.CancellationToken);
        Assert.Equal(2, gw.LastMediaCount);
        // The connector must hand the gateway Telegram's declared media spec, so bytes get normalized.
        Assert.Same(PostyFox.Infrastructure.Media.PlatformMediaSpecs.Telegram, gw.LastMediaSpec);
    }

    [Fact]
    public void Describe_reports_platform_and_media_support()
    {
        var d = new TelegramConnector(new FakeTelegramGateway()).Describe();
        Assert.Equal("Telegram", d.Platform);
        Assert.True(d.SupportsMedia);
        Assert.True(d.SupportsDelete);
        Assert.False(d.SupportsRepost);
        Assert.Same(PostyFox.Infrastructure.Media.PlatformMediaSpecs.Telegram, d.MediaSpec);
    }

    [Fact]
    public async Task DeleteRemote_sends_the_targets_chat_and_parsed_message_id()
    {
        var gw = new FakeTelegramGateway();
        var deleted = await new TelegramConnector(gw).DeleteRemoteAsync(Ctx("{\"PhoneNumber\":\"+123\",\"DefaultPostingTarget\":\"555\"}"), "42", TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.Equal(("u1", "+123", "555", 42), gw.LastDelete);
    }

    [Fact]
    public async Task DeleteRemote_prefers_the_targets_explicit_chat_over_the_connector_default()
    {
        var gw = new FakeTelegramGateway();
        var ctx = new ConnectorContext(Guid.NewGuid(), "u1", "{\"PhoneNumber\":\"+123\",\"DefaultPostingTarget\":\"555\"}", null, "999");
        await new TelegramConnector(gw).DeleteRemoteAsync(ctx, "42", TestContext.Current.CancellationToken);

        Assert.Equal("999", gw.LastDelete!.Value.chatId);
    }

    [Fact]
    public async Task DeleteRemote_fails_without_phone() =>
        Assert.False(await new TelegramConnector(new FakeTelegramGateway()).DeleteRemoteAsync(Ctx("{}"), "42", TestContext.Current.CancellationToken));

    [Fact]
    public async Task DeleteRemote_fails_on_a_non_numeric_external_id() =>
        Assert.False(await new TelegramConnector(new FakeTelegramGateway())
            .DeleteRemoteAsync(Ctx("{\"PhoneNumber\":\"+1\",\"DefaultPostingTarget\":\"5\"}"), "at://not-a-message-id", TestContext.Current.CancellationToken));
}
