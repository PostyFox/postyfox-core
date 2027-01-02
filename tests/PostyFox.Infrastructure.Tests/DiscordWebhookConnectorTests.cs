using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PostyFox.Application.Connectors;
using PostyFox.Infrastructure.Connectors;
using PostyFox.Infrastructure.Tests.Support;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class DiscordWebhookConnectorTests
{
    private static DiscordWebhookConnector New(StubHttpHandler handler, IMediaResolver? resolver = null, string baseUrl = "https://discord.com") =>
        new(new StubHttpClientFactory(handler), resolver ?? new FakeMediaResolver(), Options.Create(new DiscordOptions { BaseUrl = baseUrl }), NullLogger<DiscordWebhookConnector>.Instance);

    private static ConnectorContext Context(string configJson) => new(Guid.NewGuid(), "u1", configJson, null, null);
    private static RenderedPost Post(IReadOnlyList<MediaRef>? media = null) => new("Title", "Hello world", [], media ?? []);

    [Fact]
    public async Task Deliver_posts_to_webhook_and_returns_message_id()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"id\":\"999\"}");
        var result = await New(handler).DeliverAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}"), Post(), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("999", result.ExternalId);
        Assert.Contains("wait=true", handler.LastRequest!.RequestUri!.ToString());
        Assert.Contains("Hello world", handler.LastBody);
    }

    [Fact]
    public async Task Deliver_builds_the_message_link_from_the_webhooks_guild()
    {
        // The same stub body answers both the message POST and the webhook GET.
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"id\":\"999\",\"channel_id\":\"22\",\"guild_id\":\"11\"}");
        var result = await New(handler).DeliverAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok?thread_id=5\"}"), Post(), TestContext.Current.CancellationToken);

        Assert.Equal("https://discord.com/channels/11/22/999", result.ExternalUrl);
        Assert.Equal("https://discord.com/api/webhooks/1/tok", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Deliver_succeeds_without_a_link_when_the_guild_cannot_be_read()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"id\":\"999\",\"channel_id\":\"22\"}");
        var result = await New(handler).DeliverAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}"), Post(), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Null(result.ExternalUrl);
    }

    [Fact]
    public async Task Deliver_returns_failure_on_http_error()
    {
        var handler = new StubHttpHandler(HttpStatusCode.BadRequest, "nope");
        var result = await New(handler).DeliverAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}"), Post(), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task Deliver_fails_when_no_webhook_configured()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{}");
        var result = await New(handler).DeliverAsync(Context("{}"), Post(), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task Deliver_with_media_resolves_normalized_media_and_sends_multipart()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"id\":\"55\"}");
        var resolver = new FakeMediaResolver();
        var post = Post([new MediaRef("media", "u1/abc/pic.png", "image/png")]);

        var result = await New(handler, resolver).DeliverAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}"), post, TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("multipart/form-data", handler.LastRequest!.Content!.Headers.ContentType!.MediaType);
        Assert.Contains("pic.png", handler.LastBody);
        Assert.Contains("payload_json", handler.LastBody);
        // The connector must route media through the resolver with Discord's declared spec.
        Assert.Same(PostyFox.Infrastructure.Media.PlatformMediaSpecs.Discord, resolver.LastSpec);
    }

    [Theory]
    [InlineData("https://canary.discord.com/api/v10/webhooks/1/tok/")]
    [InlineData("https://discordapp.com/api/webhooks/1/tok?wait=false&thread_id=5")]
    public async Task Deliver_builds_the_address_from_the_webhooks_id_and_token(string webhook)
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{}");
        await New(handler).DeliverAsync(Context($$"""{"Webhook":"{{webhook}}"}"""), Post(), TestContext.Current.CancellationToken);

        Assert.StartsWith("https://discord.com/api/webhooks/1/tok?wait=true", handler.LastRequest!.RequestUri!.ToString());
        Assert.Equal(webhook.Contains("thread_id"), handler.LastRequest.RequestUri.Query.Contains("thread_id=5"));
    }

    [Theory]
    [InlineData("http://discord.com/api/webhooks/1/tok")]
    [InlineData("https://discord.com.other.example/api/webhooks/1/tok")]
    [InlineData("https://other.example/?https://discord.com/api/webhooks/1/tok")]
    [InlineData("https://discord.com@other.example/api/webhooks/1/tok")]
    [InlineData("https://discord.com/api/webhooks/1/tok/../../../users/@me")]
    [InlineData("http://10.0.0.1:8200/v1/secret")]
    public async Task Anything_but_a_discord_webhook_is_not_called(string webhook)
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{}");
        var context = Context($$"""{"Webhook":"{{webhook}}"}""");

        Assert.False((await New(handler).DeliverAsync(context, Post(), TestContext.Current.CancellationToken)).Success);
        Assert.False(await New(handler).DeleteRemoteAsync(context, "999", TestContext.Current.CancellationToken));
        Assert.False((await New(handler).IsAuthenticatedAsync(context, TestContext.Current.CancellationToken)).IsAuthenticated);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task A_base_url_sends_webhooks_to_the_local_mock()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{}");
        await New(handler, baseUrl: "http://localhost:8090").DeliverAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}"), Post(), TestContext.Current.CancellationToken);

        Assert.StartsWith("http://localhost:8090/api/webhooks/1/tok", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task The_stored_secret_wins_over_the_config()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{}");
        var context = Context("""{"Webhook":"https://discord.com/api/webhooks/1/old"}""") with
        {
            SecretJson = """{"Webhook":"https://discord.com/api/webhooks/2/new"}"""
        };
        await New(handler).DeliverAsync(context, Post(), TestContext.Current.CancellationToken);

        Assert.StartsWith("https://discord.com/api/webhooks/2/new", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task ListTargets_identifies_the_webhook_by_its_id()
    {
        var targets = await New(new StubHttpHandler(HttpStatusCode.OK, "{}")).ListTargetsAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}"), TestContext.Current.CancellationToken);
        Assert.Equal("1", Assert.Single(targets).Id);
    }

    [Fact]
    public void Describe_reports_platform_and_media_support()
    {
        var d = New(new StubHttpHandler(HttpStatusCode.OK, "{}")).Describe();
        Assert.Equal("DiscordWH", d.Platform);
        Assert.True(d.SupportsMedia);
        Assert.True(d.SupportsDelete);
        Assert.False(d.SupportsRepost);
    }

    [Fact]
    public async Task DeleteRemote_issues_a_delete_against_the_webhooks_message_url()
    {
        var handler = new StubHttpHandler(HttpStatusCode.NoContent, "");
        var deleted = await New(handler).DeleteRemoteAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}"), "999", TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.Equal(HttpMethod.Delete, handler.LastRequest!.Method);
        Assert.EndsWith("/webhooks/1/tok/messages/999", handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task DeleteRemote_keeps_query_string_attached_for_thread_webhooks()
    {
        var handler = new StubHttpHandler(HttpStatusCode.NoContent, "");
        await New(handler).DeleteRemoteAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok?thread_id=1\"}"), "999", TestContext.Current.CancellationToken);

        Assert.EndsWith("/webhooks/1/tok/messages/999?thread_id=1", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task DeleteRemote_returns_false_on_http_error()
    {
        var handler = new StubHttpHandler(HttpStatusCode.NotFound, "");
        Assert.False(await New(handler).DeleteRemoteAsync(Context("{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}"), "999", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteRemote_fails_when_no_webhook_configured() =>
        Assert.False(await New(new StubHttpHandler(HttpStatusCode.OK, "")).DeleteRemoteAsync(Context("{}"), "999", TestContext.Current.CancellationToken));
}
