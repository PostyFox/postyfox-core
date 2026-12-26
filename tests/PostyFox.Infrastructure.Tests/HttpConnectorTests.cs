using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Neillans.Adapters.Secrets.Core;
using Neillans.Adapters.Secrets.InMemory;
using PostyFox.Application.Connectors;
using PostyFox.Application.Services;
using PostyFox.Infrastructure.Connectors;
using PostyFox.Infrastructure.Tests.Support;
using PostyFox.Domain.Enums;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class HttpConnectorTests
{
    private static HttpConnector New(StubHttpHandler handler) => new(
        "BlueSky",
        new ConnectorDescriptor("BlueSky", "Bluesky", false, true, true, 300),
        new StubHttpClientFactory(handler),
        Options.Create(new NodeConnectorsOptions { BaseUrl = "http://node:8090", InternalToken = "tok" }),
        NullLogger<HttpConnector>.Instance);

    private static ConnectorContext Ctx() => new(Guid.NewGuid(), "u1", "{\"Handle\":\"a.bsky\"}", "{\"AppPassword\":\"p\"}", null);
    private static RenderedPost Post(IReadOnlyList<MediaRef>? media = null) => new(null, "hello", [], media ?? []);

    [Fact]
    public async Task Deliver_success_maps_external_id_and_url_and_sends_token()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true,\"externalId\":\"at://x\",\"externalUrl\":\"https://bsky.app/p\"}");
        var result = await New(handler).DeliverAsync(Ctx(), Post(), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("at://x", result.ExternalId);
        Assert.Equal("https://bsky.app/p", result.ExternalUrl);
        Assert.Equal("tok", handler.LastRequest!.Headers.GetValues("X-Internal-Token").Single());
        Assert.EndsWith("/connectors/BlueSky/deliver", handler.LastRequest.RequestUri!.ToString());
    }

    [Theory]
    [InlineData("{\"success\":false,\"error\":\"too long\",\"retryable\":false}", false)]
    [InlineData("{\"success\":false,\"error\":\"too long\"}", true)]
    public async Task Deliver_failure_is_retryable_unless_the_connector_says_not(string response, bool retryable)
    {
        var result = await New(new StubHttpHandler(HttpStatusCode.OK, response)).DeliverAsync(Ctx(), Post(), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("too long", result.Error);
        Assert.Equal(retryable, result.Retryable);
    }

    [Fact]
    public async Task Deliver_sends_media_refs_with_alt_not_bytes()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true}");
        var post = Post([new MediaRef("media", "u1/x/pic.png", "image/png", "a cat")]);
        await New(handler).DeliverAsync(Ctx(), post, TestContext.Current.CancellationToken);

        Assert.Contains("\"key\":\"u1/x/pic.png\"", handler.LastBody);
        Assert.Contains("\"alt\":\"a cat\"", handler.LastBody);
        Assert.DoesNotContain("dataBase64", handler.LastBody);
    }

    [Fact]
    public async Task Deliver_sends_thread_replies()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true}");
        await New(handler).DeliverAsync(Ctx(), Post() with { Replies = ["two", "three"] }, TestContext.Current.CancellationToken);
        Assert.Contains("\"replies\":[\"two\",\"three\"]", handler.LastBody);

        await New(handler).DeliverAsync(Ctx(), Post(), TestContext.Current.CancellationToken);
        Assert.Contains("\"replies\":null", handler.LastBody);
    }

    [Fact]
    public async Task Deliver_sends_the_authors_framing_choice()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true}");
        var post = Post([
            new MediaRef("media", "u1/x/pic.png", "image/png", Framing: new MediaFraming(MediaFramingMode.Crop, Crop: new CropRegion(0.25, 0, 0.5, 1))),
            new MediaRef("media", "u1/y/pic2.png", "image/png", Framing: new MediaFraming(MediaFramingMode.Pad, "#112233", AspectRatio: 1.5)),
            new MediaRef("media", "u1/z/pic3.png", "image/png", FocalPoint: new FocalPoint(0.75, 0.25)),
        ]);
        await New(handler).DeliverAsync(Ctx(), post, TestContext.Current.CancellationToken);

        Assert.Contains("\"focalPoint\":{\"x\":0.75,\"y\":0.25}", handler.LastBody);
        Assert.Contains("\"focalPoint\":null", handler.LastBody);
        Assert.Contains("\"framing\":{\"mode\":\"crop\",\"background\":null,\"crop\":{\"x\":0.25,\"y\":0,\"width\":0.5,\"height\":1},\"aspectRatio\":null}", handler.LastBody);
        Assert.Contains("\"framing\":{\"mode\":\"pad\",\"background\":\"#112233\",\"crop\":null,\"aspectRatio\":1.5}", handler.LastBody);
        Assert.Contains("\"framing\":null", handler.LastBody);
    }

    [Fact]
    public async Task GetLimits_reads_the_image_aspect_ratio_range()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"maxMediaAttachments\":10,\"imageMinAspectRatio\":0.8,\"imageMaxAspectRatio\":1.91}");
        var limits = await New(handler).GetLimitsAsync(Ctx(), TestContext.Current.CancellationToken);

        Assert.Equal(0.8, limits!.ImageMinAspectRatio);
        Assert.Equal(1.91, limits.ImageMaxAspectRatio);
    }

    [Fact]
    public async Task Deliver_sends_the_authors_chosen_default_image_flag()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true}");
        var post = Post([
            new MediaRef("media", "u1/x/pic.png", "image/png", "a cat"),
            new MediaRef("media", "u1/y/pic2.png", "image/png", "a dog", IsDefault: true),
        ]);
        await New(handler).DeliverAsync(Ctx(), post, TestContext.Current.CancellationToken);

        Assert.Contains("\"isDefault\":false", handler.LastBody);
        Assert.Contains("\"isDefault\":true", handler.LastBody);
    }

    [Fact]
    public async Task Deliver_sends_content_rating_as_a_stable_string()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true}");
        await New(handler).DeliverAsync(Ctx(), Post() with { Rating = ContentRating.Extreme }, TestContext.Current.CancellationToken);

        Assert.Contains("\"rating\":\"extreme\"", handler.LastBody);
    }

    [Fact]
    public async Task Deliver_failure_maps_error()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":false,\"error\":\"login failed\"}");
        var result = await New(handler).DeliverAsync(Ctx(), Post(), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal("login failed", result.Error);
    }

    [Fact]
    public async Task Non_success_http_reports_unavailable()
    {
        var handler = new StubHttpHandler(HttpStatusCode.InternalServerError, "boom");
        var result = await New(handler).DeliverAsync(Ctx(), Post(), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Contains("unavailable", result.Error);
    }

    [Fact]
    public async Task IsAuthenticated_parses_response()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"isAuthenticated\":true}");
        Assert.True((await New(handler).IsAuthenticatedAsync(Ctx(), TestContext.Current.CancellationToken)).IsAuthenticated);
    }

    [Fact]
    public async Task ListTargets_parses_array()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"targets\":[{\"id\":\"a\",\"name\":\"Blog A\"}]}");
        var targets = await New(handler).ListTargetsAsync(Ctx(), TestContext.Current.CancellationToken);
        Assert.Single(targets);
        Assert.Equal("Blog A", targets[0].Name);
    }

    [Fact]
    public async Task Repost_success_maps_external_id_and_url_and_posts_to_the_repost_route()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true,\"externalId\":\"at://y\",\"externalUrl\":\"https://bsky.app/r\"}");
        var result = await New(handler).RepostAsync(Ctx(), "at://x", ct: TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("at://y", result.ExternalId);
        Assert.Equal("https://bsky.app/r", result.ExternalUrl);
        Assert.EndsWith("/connectors/BlueSky/repost", handler.LastRequest!.RequestUri!.ToString());
        Assert.Contains("\"externalId\":\"at://x\"", handler.LastBody);
    }

    [Fact]
    public async Task Repost_from_another_account_sends_the_source_url()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true}");
        await New(handler).RepostAsync(Ctx(), "42", "https://other.example/@bob/42", TestContext.Current.CancellationToken);

        Assert.Contains("\"sourceUrl\":\"https://other.example/@bob/42\"", handler.LastBody);
    }

    [Fact]
    public async Task Repost_failure_maps_error()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":false,\"error\":\"not found\"}");
        var result = await New(handler).RepostAsync(Ctx(), "at://x", ct: TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal("not found", result.Error);
    }

    [Fact]
    public async Task Comments_posts_the_batch_and_maps_each_post_and_the_rate_limit()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, """
            {"posts":[
              {"externalId":"a","comments":[{"id":"c1","authorName":"Bob","authorUrl":"https://x/bob","text":"hi","url":"https://x/c1","postedAt":"2026-12-17T10:00:00Z"}]},
              {"externalId":"b","comments":[],"gone":true},
              {"externalId":"c","comments":[],"error":"forbidden"}
            ],"rateLimited":true,"retryAfterSeconds":90}
            """);

        var result = await New(handler).FetchCommentsAsync(Ctx(),
            [new CommentsRequest("a", "https://x/a"), new CommentsRequest("b", null), new CommentsRequest("c", null), new CommentsRequest("d", null)],
            TestContext.Current.CancellationToken);

        Assert.EndsWith("/connectors/BlueSky/comments", handler.LastRequest!.RequestUri!.ToString());
        Assert.Contains("\"posts\":[{\"externalId\":\"a\",\"externalUrl\":\"https://x/a\"}", handler.LastBody);
        Assert.True(result.RateLimited);
        Assert.Equal(TimeSpan.FromSeconds(90), result.RetryAfter);
        Assert.Equal(3, result.Posts.Count);
        Assert.Equal(new RemoteComment("c1", "Bob", "https://x/bob", "hi", "https://x/c1", new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero)),
            Assert.Single(result.Posts[0].Comments));
        Assert.True(result.Posts[1].Gone);
        Assert.Equal("forbidden", result.Posts[2].Error);
    }

    [Fact]
    public async Task Comments_reports_an_unreachable_node_service_as_a_batch_error()
    {
        var handler = new StubHttpHandler(HttpStatusCode.BadGateway, "{\"error\":\"boom\"}");

        var result = await New(handler).FetchCommentsAsync(Ctx(), [new CommentsRequest("a", null)], TestContext.Current.CancellationToken);

        Assert.Equal("connectors-node unavailable", result.Error);
        Assert.Empty(result.Posts);
    }

    [Fact]
    public async Task Delete_success_posts_to_the_delete_route()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true}");
        var deleted = await New(handler).DeleteRemoteAsync(Ctx(), "at://x", TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.EndsWith("/connectors/BlueSky/delete", handler.LastRequest!.RequestUri!.ToString());
        Assert.Contains("\"externalId\":\"at://x\"", handler.LastBody);
    }

    [Fact]
    public async Task Delete_failure_returns_false()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":false,\"error\":\"gone\"}");
        Assert.False(await New(handler).DeleteRemoteAsync(Ctx(), "at://x", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Tumblr_forwards_operational_credentials_from_the_secret_provider()
    {
        var services = new ServiceCollection();
        services.AddInMemorySecretsProvider();
        services.AddScoped<OperationalSecretService>();
        await using var provider = services.BuildServiceProvider();
        var secrets = provider.GetRequiredService<ISecretsProvider>();
        await secrets.SetSecretAsync(OperationalSecretService.TumblrConsumerKey, "vault-key", TestContext.Current.CancellationToken);
        await secrets.SetSecretAsync(OperationalSecretService.TumblrConsumerSecret, "vault-secret", TestContext.Current.CancellationToken);

        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"isAuthenticated\":true}");
        var connector = new HttpConnector(
            "Tumblr",
            new ConnectorDescriptor("Tumblr", "Tumblr", true, true, false, null, SupportsOAuth: true),
            new StubHttpClientFactory(handler),
            Options.Create(new NodeConnectorsOptions { BaseUrl = "http://node:8090", InternalToken = "tok" }),
            NullLogger<HttpConnector>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>());

        await connector.IsAuthenticatedAsync(Ctx(), TestContext.Current.CancellationToken);

        Assert.NotNull(handler.LastBody);
        using var payload = JsonDocument.Parse(handler.LastBody);
        var operational = payload.RootElement.GetProperty("operationalSecretJson").GetString();
        Assert.Contains("\"consumerKey\":\"vault-key\"", operational);
        Assert.Contains("\"consumerSecret\":\"vault-secret\"", operational);
    }

    [Fact]
    public async Task SoFurry_forwards_operational_credentials_from_the_secret_provider()
    {
        var services = new ServiceCollection();
        services.AddInMemorySecretsProvider();
        services.AddScoped<OperationalSecretService>();
        await using var provider = services.BuildServiceProvider();
        var secrets = provider.GetRequiredService<ISecretsProvider>();
        await secrets.SetSecretAsync(OperationalSecretService.SofurryClientId, "vault-client", TestContext.Current.CancellationToken);
        await secrets.SetSecretAsync(OperationalSecretService.SofurryClientSecret, "vault-secret", TestContext.Current.CancellationToken);

        var handler = new StubHttpHandler(HttpStatusCode.OK,
            "{\"authorizeUrl\":\"https://api.sofurry.com/oauth/authorize\",\"requestToken\":\"s\",\"requestTokenSecret\":\"{}\"}");
        var connector = new HttpConnector(
            "SoFurry",
            new ConnectorDescriptor("SoFurry", "SoFurry", true, true, false, 2000, SupportsOAuth: true),
            new StubHttpClientFactory(handler),
            Options.Create(new NodeConnectorsOptions { BaseUrl = "http://node:8090", InternalToken = "tok" }),
            NullLogger<HttpConnector>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>());

        await connector.StartAuthorizationAsync("https://app/cb", null, TestContext.Current.CancellationToken);

        Assert.EndsWith("/connectors/SoFurry/oauth/request-token", handler.LastRequest!.RequestUri!.ToString());
        using var payload = JsonDocument.Parse(handler.LastBody!);
        var operational = payload.RootElement.GetProperty("operationalSecretJson").GetString();
        Assert.Contains("\"clientId\":\"vault-client\"", operational);
        Assert.Contains("\"clientSecret\":\"vault-secret\"", operational);
    }

    [Fact]
    public async Task SoFurry_sends_no_operational_credentials_until_both_are_set()
    {
        var services = new ServiceCollection();
        services.AddInMemorySecretsProvider();
        services.AddScoped<OperationalSecretService>();
        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<ISecretsProvider>()
            .SetSecretAsync(OperationalSecretService.SofurryClientId, "vault-client", TestContext.Current.CancellationToken);

        var json = await provider.GetRequiredService<OperationalSecretService>().ConnectorCredentialsJsonAsync("SoFurry", TestContext.Current.CancellationToken);

        Assert.Null(json);
    }

    [Fact]
    public async Task DeviantArt_sends_operational_credentials_only_once_both_are_set()
    {
        var services = new ServiceCollection();
        services.AddInMemorySecretsProvider();
        services.AddScoped<OperationalSecretService>();
        await using var provider = services.BuildServiceProvider();
        var secrets = provider.GetRequiredService<ISecretsProvider>();
        var operational = provider.GetRequiredService<OperationalSecretService>();

        await secrets.SetSecretAsync(OperationalSecretService.DeviantartClientId, "vault-client", TestContext.Current.CancellationToken);
        Assert.Null(await operational.ConnectorCredentialsJsonAsync("DeviantArt", TestContext.Current.CancellationToken));

        await secrets.SetSecretAsync(OperationalSecretService.DeviantartClientSecret, "vault-secret", TestContext.Current.CancellationToken);
        var json = await operational.ConnectorCredentialsJsonAsync("DeviantArt", TestContext.Current.CancellationToken);
        Assert.Contains("\"clientId\":\"vault-client\"", json);
        Assert.Contains("\"clientSecret\":\"vault-secret\"", json);
    }

    private static (HttpConnector connector, ISecretsProvider secrets, ServiceProvider provider) WithSecrets(StubHttpHandler handler)
    {
        var services = new ServiceCollection();
        services.AddInMemorySecretsProvider();
        services.AddScoped<OperationalSecretService>();
        var provider = services.BuildServiceProvider();
        var connector = new HttpConnector(
            "BlueSky",
            new ConnectorDescriptor("BlueSky", "Bluesky", false, true, true, 300, SupportsOAuth: true),
            new StubHttpClientFactory(handler),
            Options.Create(new NodeConnectorsOptions { BaseUrl = "http://node:8090", InternalToken = "tok" }),
            NullLogger<HttpConnector>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>());
        return (connector, provider.GetRequiredService<ISecretsProvider>(), provider);
    }

    [Fact]
    public async Task Bluesky_oauth_client_key_is_generated_once_and_signs_ES256()
    {
        var services = new ServiceCollection();
        services.AddInMemorySecretsProvider();
        services.AddScoped<OperationalSecretService>();
        await using var provider = services.BuildServiceProvider();
        var operational = provider.GetRequiredService<OperationalSecretService>();

        var first = await operational.ConnectorCredentialsJsonAsync("BlueSky", TestContext.Current.CancellationToken);
        var second = await operational.ConnectorCredentialsJsonAsync("BlueSky", TestContext.Current.CancellationToken);

        Assert.NotNull(first);
        Assert.Equal(first, second);
        var jwk = JsonDocument.Parse(JsonDocument.Parse(first!).RootElement.GetProperty("privateJwk").GetString()!).RootElement;
        Assert.Equal("EC", jwk.GetProperty("kty").GetString());
        Assert.Equal("P-256", jwk.GetProperty("crv").GetString());
        Assert.Equal("ES256", jwk.GetProperty("alg").GetString());
        Assert.StartsWith("postyfox-", jwk.GetProperty("kid").GetString());
        using var ec = System.Security.Cryptography.ECDsa.Create(new System.Security.Cryptography.ECParameters
        {
            Curve = System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
            Q = new System.Security.Cryptography.ECPoint
            {
                X = System.Buffers.Text.Base64Url.DecodeFromChars(jwk.GetProperty("x").GetString()),
                Y = System.Buffers.Text.Base64Url.DecodeFromChars(jwk.GetProperty("y").GetString()),
            },
            D = System.Buffers.Text.Base64Url.DecodeFromChars(jwk.GetProperty("d").GetString()),
        });
        var data = "postyfox"u8.ToArray();
        Assert.True(ec.VerifyData(data, ec.SignData(data, System.Security.Cryptography.HashAlgorithmName.SHA256), System.Security.Cryptography.HashAlgorithmName.SHA256));
        Assert.Contains(await operational.ListAsync(TestContext.Current.CancellationToken), s => s.Key == OperationalSecretService.BlueskyOAuthClientKey && s.Configured);
    }

    [Fact]
    public async Task Deliver_persists_a_secret_refreshed_by_the_connector()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"success\":true,\"externalId\":\"x\",\"secretJson\":\"{\\\"Did\\\":\\\"did:plc:a\\\"}\"}");
        var (connector, secrets, provider) = WithSecrets(handler);
        await using var _ = provider;
        var ctx = Ctx();

        var result = await connector.DeliverAsync(ctx, Post(), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Equal("{\"Did\":\"did:plc:a\"}", await secrets.GetSecretAsync(UserConnectorService.SecretName(ctx.ConnectorId, ctx.UserId), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Operations_without_a_refreshed_secret_leave_the_stored_one_alone()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"isAuthenticated\":true,\"success\":true}");
        var (connector, secrets, provider) = WithSecrets(handler);
        await using var _ = provider;
        var ctx = Ctx();
        var name = UserConnectorService.SecretName(ctx.ConnectorId, ctx.UserId);
        await secrets.SetSecretAsync(name, "original", TestContext.Current.CancellationToken);

        await connector.IsAuthenticatedAsync(ctx, TestContext.Current.CancellationToken);
        await connector.DeleteRemoteAsync(ctx, "x", TestContext.Current.CancellationToken);

        Assert.Equal("original", await secrets.GetSecretAsync(name, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CompleteAuthorization_forwards_the_callback_issuer()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"secretJson\":\"{}\"}");
        var (connector, _, provider) = WithSecrets(handler);
        await using var __ = provider;

        await connector.CompleteAuthorizationAsync("state", "{}", "code", "https://bsky.social", TestContext.Current.CancellationToken);

        using var payload = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("https://bsky.social", payload.RootElement.GetProperty("issuer").GetString());
        Assert.Equal("code", payload.RootElement.GetProperty("verifier").GetString());
    }

    [Fact]
    public async Task OAuth_client_documents_are_fetched_from_connectors_node_as_raw_json()
    {
        var handler = new StubHttpHandler(HttpStatusCode.OK, "{\"keys\":[{\"kty\":\"EC\"}]}");
        var (connector, _, provider) = WithSecrets(handler);
        await using var __ = provider;

        var json = await connector.GetOAuthClientDocumentAsync("jwks", TestContext.Current.CancellationToken);

        Assert.Equal("{\"keys\":[{\"kty\":\"EC\"}]}", json);
        Assert.EndsWith("/connectors/BlueSky/oauth/client-document/jwks", handler.LastRequest!.RequestUri!.ToString());
        using var payload = JsonDocument.Parse(handler.LastBody!);
        Assert.Contains("\"privateJwk\"", payload.RootElement.GetProperty("operationalSecretJson").GetString());
    }

    [Fact]
    public async Task LinkedIn_sends_operational_credentials_only_once_both_are_set()
    {
        var services = new ServiceCollection();
        services.AddInMemorySecretsProvider();
        services.AddScoped<OperationalSecretService>();
        await using var provider = services.BuildServiceProvider();
        var secrets = provider.GetRequiredService<ISecretsProvider>();
        var operational = provider.GetRequiredService<OperationalSecretService>();

        await secrets.SetSecretAsync(OperationalSecretService.LinkedinClientId, "li-client", TestContext.Current.CancellationToken);
        Assert.Null(await operational.ConnectorCredentialsJsonAsync("LinkedIn", TestContext.Current.CancellationToken));

        await secrets.SetSecretAsync(OperationalSecretService.LinkedinClientSecret, "li-secret", TestContext.Current.CancellationToken);
        var json = await operational.ConnectorCredentialsJsonAsync("LinkedIn", TestContext.Current.CancellationToken);
        Assert.Contains("\"clientId\":\"li-client\"", json);
        Assert.Contains("\"clientSecret\":\"li-secret\"", json);
    }

    [Fact]
    public async Task Delivery_outlasts_the_interactive_limit()
    {
        var connector = Slow(TimeSpan.FromSeconds(2), new() { TimeoutSeconds = 1, DeliveryTimeoutSeconds = 30 });

        Assert.True((await connector.DeliverAsync(Ctx(), Post(), TestContext.Current.CancellationToken)).Success);
        await Assert.ThrowsAsync<TimeoutException>(() => connector.IsAuthenticatedAsync(Ctx(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delivery_past_its_limit_names_the_operation()
    {
        var connector = Slow(Timeout.InfiniteTimeSpan, new() { DeliveryTimeoutSeconds = 1 });

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => connector.DeliverAsync(Ctx(), Post(), TestContext.Current.CancellationToken));
        Assert.Equal("connectors-node did not finish deliver for FurAffinity within 1s", ex.Message);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_a_timeout()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Slow(Timeout.InfiniteTimeSpan, new()).DeliverAsync(Ctx(), Post(), cts.Token));
    }

    private static HttpConnector Slow(TimeSpan delay, NodeConnectorsOptions options) => new(
        "FurAffinity",
        new ConnectorDescriptor("FurAffinity", "FurAffinity", true, true, true, null),
        new StubHttpClientFactory(new SlowHandler(delay)),
        Options.Create(options),
        NullLogger<HttpConnector>.Instance);

    private sealed class SlowHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(delay, ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}") };
        }
    }
}
