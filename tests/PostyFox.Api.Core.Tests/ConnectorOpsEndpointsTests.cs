using System.Net;
using System.Net.Http.Json;
using PostyFox.Api.Core.Tests.Support;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Application.Services;
using PostyFox.Domain.Entities;
using PostyFox.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace PostyFox.Api.Core.Tests;

public class ConnectorOpsEndpointsTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Authenticated_and_targets_dispatch_to_the_real_connector()
    {
        var dto = await (await _client.PutAsJsonAsync("/api/connectors", new UserConnectorUpsertRequest(
            null, "DiscordWH", "Disc", "{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}", null, true), cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<UserConnectorDto>(cancellationToken: TestContext.Current.CancellationToken);

        var auth = await _client.GetFromJsonAsync<AuthState>($"/api/connectors/{dto!.Id}/authenticated", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(auth!.IsAuthenticated); // Discord connector: webhook present ⇒ authenticated

        var targets = await _client.GetFromJsonAsync<List<ConnectorTarget>>($"/api/connectors/{dto.Id}/targets", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(targets!);
    }

    [Fact]
    public async Task Limits_exposes_image_size_cap_from_discord_media_spec()
    {
        var dto = await (await _client.PutAsJsonAsync("/api/connectors", new UserConnectorUpsertRequest(
            null, "DiscordWH", "Disc", "{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}", null, true), cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<UserConnectorDto>(cancellationToken: TestContext.Current.CancellationToken);

        var limits = await _client.GetFromJsonAsync<ConnectorLimits>($"/api/connectors/{dto!.Id}/limits", cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(limits);
        // Discord's PlatformMediaSpecs.Discord declares MaxBytes = 10 MB for images.
        Assert.Equal(10_485_760, limits!.ImageSizeLimit);
        Assert.Equal(10_485_760, limits.VideoSizeLimit);
        Assert.Equal(10, limits.MaxMediaAttachments);
    }

    [Fact]
    public async Task MediaCheck_returns_will_resize_true_when_image_exceeds_discord_cap()
    {
        var dto = await (await _client.PutAsJsonAsync("/api/connectors", new UserConnectorUpsertRequest(
            null, "DiscordWH", "My Discord", "{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}", null, true), cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<UserConnectorDto>(cancellationToken: TestContext.Current.CancellationToken);

        // Discord image cap is 10 MB; send 15 MB.
        var resp = await _client.PostAsJsonAsync("/api/connectors/media-check", new MediaCheckRequest(
            [dto!.Id], FileSize: 15_728_640, MimeType: "image/png"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var results = await resp.Content.ReadFromJsonAsync<List<MediaCheckResultItem>>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(results!);
        Assert.True(results![0].WillResize);
        Assert.Equal("My Discord", results[0].DisplayName);
        Assert.Equal(10, results[0].MaxMediaAttachments);
    }

    [Fact]
    public async Task MediaCheck_returns_will_resize_false_when_image_within_discord_cap()
    {
        var dto = await (await _client.PutAsJsonAsync("/api/connectors", new UserConnectorUpsertRequest(
            null, "DiscordWH", "Disc", "{\"Webhook\":\"https://discord.com/api/webhooks/1/tok\"}", null, true), cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<UserConnectorDto>(cancellationToken: TestContext.Current.CancellationToken);

        // Discord image cap is 10 MB; send 1 MB.
        var resp = await _client.PostAsJsonAsync("/api/connectors/media-check", new MediaCheckRequest(
            [dto!.Id], FileSize: 1_048_576, MimeType: "image/jpeg"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var results = await resp.Content.ReadFromJsonAsync<List<MediaCheckResultItem>>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(results!);
        Assert.False(results![0].WillResize);
    }

    [Fact]
    public async Task MediaCheck_with_empty_list_returns_empty_array()
    {
        var resp = await _client.PostAsJsonAsync("/api/connectors/media-check", new MediaCheckRequest(
            [], FileSize: 1_000_000, MimeType: "image/jpeg"), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var results = await resp.Content.ReadFromJsonAsync<List<MediaCheckResultItem>>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(results!);
    }

    [Fact]
    public async Task Cookie_pairing_connects_furaffinity_and_is_one_use()
    {
        var dto = await (await _client.PutAsJsonAsync("/api/connectors", new UserConnectorUpsertRequest(
            null, "FurAffinity", "FA", "{}", null, true), cancellationToken: TestContext.Current.CancellationToken))
            .Content.ReadFromJsonAsync<UserConnectorDto>(cancellationToken: TestContext.Current.CancellationToken);

        var startResponse = await _client.PostAsync($"/api/connectors/{dto!.Id}/cookie-pairing/start", content: null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);
        var start = await startResponse.Content.ReadFromJsonAsync<ConnectorCookiePairingStart>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(start);

        var payload = new
        {
            pairingToken = start!.PairingToken,
            cookies = new Dictionary<string, string>
            {
                ["a"] = "session-a",
                ["b"] = "session-b"
            }
        };
        var complete = await _client.PostAsJsonAsync("/api/connectors/cookie-pairing/complete", payload, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, complete.StatusCode);

        var replay = await _client.PostAsJsonAsync("/api/connectors/cookie-pairing/complete", payload, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task Cookie_pairing_completion_is_anonymous()
    {
        using var unauthenticatedFactory = new CustomWebApplicationFactory { DevMode = false };
        using var client = unauthenticatedFactory.CreateClient();

        ConnectorCookiePairingStart start;
        using (var scope = unauthenticatedFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var connectorId = Guid.NewGuid();
            db.UserConnectors.Add(new UserConnector
            {
                Id = connectorId,
                UserId = "owner",
                ServiceDefinitionId = "FurAffinity",
                DisplayName = "FA",
                ConfigJson = "{}",
                Enabled = true
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            start = (await scope.ServiceProvider
                .GetRequiredService<ConnectorCookiePairingService>()
                .StartAsync("owner", connectorId, TestContext.Current.CancellationToken))!;
        }

        var response = await client.PostAsJsonAsync("/api/connectors/cookie-pairing/complete", new
        {
            pairingToken = start.PairingToken,
            cookies = new Dictionary<string, string>
            {
                ["a"] = "session-a",
                ["b"] = "session-b"
            }
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    // The extension's whole flow: one GET to learn what to collect, one POST to hand it over. Each
    // test gets its own factory so connector counts are not affected by the class fixture's data.
    [Fact]
    public async Task Cookie_pairing_targets_describe_what_a_browser_client_should_collect()
    {
        using var isolated = new CustomWebApplicationFactory();
        using var client = isolated.CreateClient();

        var targets = await client.GetFromJsonAsync<List<CookiePairingTargetDto>>("/api/connectors/cookie-pairing/targets", cancellationToken: TestContext.Current.CancellationToken);

        // Two cookie-authenticated platforms are registered (FurAffinity, Toyhouse); each still gets
        // no connector yet since nothing is configured.
        Assert.All(targets!, t => Assert.Null(t.ConnectorId));
        var target = Assert.Single(targets!, t => t.Platform == "FurAffinity");
        Assert.Equal(["a", "b"], target.CookieNames);
        Assert.Equal("https://www.furaffinity.net/", target.SiteUrl);
        Assert.Equal("https://www.furaffinity.net/login", target.LoginUrl);
    }

    [Fact]
    public async Task Cookie_pairing_by_platform_creates_the_connector_and_connects_it()
    {
        using var isolated = new CustomWebApplicationFactory();
        using var client = isolated.CreateClient();

        var response = await client.PostAsJsonAsync("/api/connectors/cookie-pairing/pair", new
        {
            platform = "FurAffinity",
            cookies = new Dictionary<string, string> { ["a"] = "session-a", ["b"] = "session-b" }
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var connectors = await client.GetFromJsonAsync<List<UserConnectorDto>>("/api/connectors", cancellationToken: TestContext.Current.CancellationToken);
        var created = Assert.Single(connectors!);
        Assert.Equal("FurAffinity", created.Platform);

        var targets = await client.GetFromJsonAsync<List<CookiePairingTargetDto>>("/api/connectors/cookie-pairing/targets", cancellationToken: TestContext.Current.CancellationToken);
        var furAffinity = Assert.Single(targets!, t => t.Platform == "FurAffinity");
        Assert.Equal(created.Id, furAffinity.ConnectorId);
        // Toyhouse is unaffected: pairing one cookie-authenticated platform creates only its connector.
        Assert.Null(Assert.Single(targets!, t => t.Platform == "Toyhouse").ConnectorId);
    }

    [Fact]
    public async Task Cookie_pairing_rejects_an_incomplete_cookie_set()
    {
        using var isolated = new CustomWebApplicationFactory();
        using var client = isolated.CreateClient();

        var response = await client.PostAsJsonAsync("/api/connectors/cookie-pairing/pair", new
        {
            platform = "FurAffinity",
            cookies = new Dictionary<string, string> { ["a"] = "session-a" }
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<List<UserConnectorDto>>("/api/connectors", cancellationToken: TestContext.Current.CancellationToken))!);
    }

    [Fact]
    public async Task Cookie_pairing_requires_a_signed_in_user()
    {
        using var isolated = new CustomWebApplicationFactory { DevMode = false };
        using var client = isolated.CreateClient();

        var targets = await client.GetAsync("/api/connectors/cookie-pairing/targets", TestContext.Current.CancellationToken);
        var pair = await client.PostAsJsonAsync("/api/connectors/cookie-pairing/pair", new
        {
            platform = "FurAffinity",
            cookies = new Dictionary<string, string> { ["a"] = "session-a", ["b"] = "session-b" }
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, targets.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, pair.StatusCode);
    }

    [Fact]
    public async Task Cookie_pairing_site_metadata_is_anonymous()
    {
        using var isolated = new CustomWebApplicationFactory { DevMode = false };
        using var client = isolated.CreateClient();

        var response = await client.GetAsync("/api/connectors/cookie-pairing/sites", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sites = await response.Content.ReadFromJsonAsync<List<CookiePairingTargetDto>>(cancellationToken: TestContext.Current.CancellationToken);
        var site = Assert.Single(sites!, s => s.Platform == "FurAffinity");
        Assert.Equal(["a", "b"], site.CookieNames);
        Assert.Null(site.ConnectorId);
        // Toyhouse is the other cookie-authenticated platform this deployment supports anonymously.
        Assert.Contains(sites!, s => s.Platform == "Toyhouse");
        // X hands over the three cookies rettiwt-api builds its session from.
        var x = Assert.Single(sites!, s => s.Platform == "X");
        Assert.Equal(["auth_token", "ct0", "twid"], x.CookieNames);
        Assert.Equal("https://x.com/", x.SiteUrl);
    }

    [Fact]
    public async Task Bluesky_oauth_client_documents_are_anonymous_and_limited_to_two_names()
    {
        using var isolated = new CustomWebApplicationFactory { DevMode = false };
        using var client = isolated.CreateClient();

        // No connectors-node in tests: reaching the handler (503, not 401) proves the route is anonymous.
        var metadata = await client.GetAsync("/api/connectors/oauth/bluesky/client-metadata.json", TestContext.Current.CancellationToken);
        var jwks = await client.GetAsync("/api/connectors/oauth/bluesky/jwks.json", TestContext.Current.CancellationToken);
        var other = await client.GetAsync("/api/connectors/oauth/bluesky/secrets.json", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, metadata.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, jwks.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }
}
