using System.Net;
using System.Net.Http.Json;
using PostyFox.Api.Core.Tests.Support;
using PostyFox.Application.Dtos;
using Xunit;

namespace PostyFox.Api.Core.Tests;

public class ServiceEndpointsTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public async Task Catalog_lists_seeded_definition()
    {
        var defs = await _client.GetFromJsonAsync<List<ServiceDefinitionDto>>("/api/services", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(defs!, d => d.Id == "DiscordWH");
    }

    [Fact]
    public async Task Catalog_exposes_connector_capabilities()
    {
        var defs = await _client.GetFromJsonAsync<List<ServiceDefinitionDto>>("/api/services", cancellationToken: TestContext.Current.CancellationToken);
        var discord = Assert.Single(defs!, d => d.Id == "DiscordWH");
        // Capabilities are surfaced from DiscordWebhookConnector.Describe().
        Assert.True(discord.SupportsTitle);
        Assert.True(discord.SupportsMedia);
        Assert.False(discord.SupportsThreads);
        Assert.Equal(2000, discord.MaxContentLength);

        var bluesky = Assert.Single(defs!, d => d.Id == "BlueSky");
        Assert.True(bluesky.SupportsRating);
        Assert.False(bluesky.RequiresRating);
        Assert.True(bluesky.SupportsOAuth);
        // Per post: languages (overriding the connector default), reply and quote controls.
        Assert.NotNull(bluesky.PostOptionsSchema);
        Assert.Contains("\"Languages\"", bluesky.PostOptionsSchema);
        Assert.Contains("\"Replies\"", bluesky.PostOptionsSchema);
        Assert.Contains("\"Quotes\"", bluesky.PostOptionsSchema);
        // Long posts can be split into a thread on Bluesky, the Fediverse and X.
        foreach (var id in new[] { "BlueSky", "Mastodon", "X" })
        {
            var threaded = Assert.Single(defs!, d => d.Id == id);
            Assert.True(threaded.SupportsThreads, id);
            using var schema = System.Text.Json.JsonDocument.Parse(threaded.PostOptionsSchema!);
            Assert.True(schema.RootElement.TryGetProperty("Thread", out _), id);
        }
        Assert.Null(bluesky.Warning); // an official API, nothing to warn about
        // Bluesky has no click-to-reveal content warning mechanism.
        Assert.False(bluesky.SupportsContentWarning);
        // Comments are read back for a week where the platform supports it, and not at all elsewhere.
        foreach (var (id, hours) in new (string, int?)[]
                 { ("BlueSky", 168), ("Mastodon", 168), ("Studiofed", 168), ("DeviantArt", 168), ("FurAffinity", null) })
            Assert.Equal(hours, Assert.Single(defs!, d => d.Id == id).CommentWatchHours);

        var furAffinity = Assert.Single(defs!, d => d.Id == "FurAffinity");
        Assert.True(furAffinity.SupportsCookiePairing);
        Assert.True(furAffinity.SupportsRating);
        Assert.True(furAffinity.RequiresRating);
        Assert.True(furAffinity.SupportsTextOnly);
        Assert.Equal("https://www.furaffinity.net/tos", furAffinity.Warning?.Href);
        Assert.Null(furAffinity.SecureConfigSchema);
        // The FurAffinity account itself carries no settings: category/species/gender/folders are
        // chosen per submission, so they reach the compose form as post options, not connector config.
        Assert.Equal("{}", furAffinity.ConfigSchema);
        Assert.NotNull(furAffinity.PostOptionsSchema);
        Assert.Contains("\"Species\"", furAffinity.PostOptionsSchema);
        Assert.False(furAffinity.SupportsContentWarning);

        var toyhouse = Assert.Single(defs!, d => d.Id == "Toyhouse");
        Assert.True(toyhouse.SupportsCookiePairing);
        Assert.True(toyhouse.SupportsRating);
        Assert.True(toyhouse.RequiresRating);
        Assert.True(toyhouse.RequiresMedia);
        Assert.Equal("https://toyhou.se/~tos", toyhouse.Warning?.Href);
        Assert.False(toyhouse.SupportsTitle); // images attach to character pages, not their own title
        Assert.False(toyhouse.SupportsTags); // no native tags field
        Assert.Null(toyhouse.SecureConfigSchema);
        Assert.Equal("{}", toyhouse.ConfigSchema);
        Assert.NotNull(toyhouse.PostOptionsSchema);
        Assert.Contains("\"CharacterIds\"", toyhouse.PostOptionsSchema);

        var x = Assert.Single(defs!, d => d.Id == "X");
        Assert.True(x.SupportsCookiePairing);
        Assert.True(x.SupportsMedia);
        Assert.False(x.SupportsTitle);
        Assert.False(x.SupportsTags);
        Assert.False(x.RequiresMedia); // text-only posts are fine
        Assert.Equal(280, x.MaxContentLength);
        Assert.Contains("terms of service", x.Warning?.Text);
        Assert.Equal("https://github.com/Rishikant181/Rettiwt-API#readme", x.Warning?.Href);
        Assert.Null(x.SecureConfigSchema);
        Assert.Equal("{}", x.ConfigSchema);

        var kofi = Assert.Single(defs!, d => d.Id == "Kofi");
        Assert.True(kofi.SupportsCookiePairing);
        Assert.True(kofi.SupportsTitle);
        Assert.True(kofi.SupportsMedia);
        Assert.False(kofi.SupportsRating);
        Assert.Null(kofi.SecureConfigSchema);
        Assert.Equal("{}", kofi.ConfigSchema);
        Assert.Contains("\"Audience\"", kofi.PostOptionsSchema);

        var artconomy = Assert.Single(defs!, d => d.Id == "Artconomy");
        Assert.True(artconomy.SupportsCookiePairing);
        Assert.True(artconomy.SupportsTitle);
        Assert.True(artconomy.SupportsMedia);
        Assert.True(artconomy.RequiresRating);
        Assert.True(artconomy.RequiresTags);
        Assert.Equal(5, artconomy.MinTags);
        Assert.True(artconomy.SupportsTextOnly); // journals
        Assert.Equal(2000, artconomy.MaxContentLength);
        Assert.Contains("\"CreditAsArtist\"", artconomy.PostOptionsSchema);

        var sofurry = Assert.Single(defs!, d => d.Id == "SoFurry");
        Assert.True(sofurry.SupportsOAuth);
        Assert.False(sofurry.SupportsCookiePairing);
        Assert.True(sofurry.SupportsTitle);
        Assert.True(sofurry.RequiresMedia);
        Assert.True(sofurry.RequiresRating);
        Assert.False(sofurry.RequiresTags);
        Assert.Equal(0, sofurry.MinTags);
        Assert.Equal(2000, sofurry.MaxContentLength);
        Assert.Contains("\"FolderIds\"", sofurry.PostOptionsSchema);

        var inkbunny = Assert.Single(defs!, d => d.Id == "Inkbunny");
        Assert.False(inkbunny.SupportsOAuth);
        Assert.False(inkbunny.SupportsCookiePairing);
        Assert.True(inkbunny.SupportsTitle);
        Assert.True(inkbunny.RequiresMedia);
        Assert.True(inkbunny.RequiresRating);
        Assert.False(inkbunny.RequiresTags);
        Assert.True(inkbunny.SupportsDelete);
        Assert.False(inkbunny.SupportsRepost);
        Assert.Null(inkbunny.MaxContentLength);
        Assert.Contains("\"SexualThemes\"", inkbunny.PostOptionsSchema);

        var deviantart = Assert.Single(defs!, d => d.Id == "DeviantArt");
        Assert.True(deviantart.SupportsOAuth);
        Assert.True(deviantart.SupportsTitle);
        Assert.True(deviantart.RequiresMedia);
        Assert.True(deviantart.RequiresRating);
        Assert.False(deviantart.RequiresTags);
        Assert.Null(deviantart.MaxContentLength);
        Assert.Contains("\"GalleryIds\"", deviantart.PostOptionsSchema);

        var linkedin = Assert.Single(defs!, d => d.Id == "LinkedIn");
        Assert.True(linkedin.SupportsOAuth);
        Assert.False(linkedin.SupportsTitle);
        Assert.False(linkedin.SupportsTags); // hashtags go in the body
        Assert.True(linkedin.SupportsDelete);
        Assert.False(linkedin.SupportsRepost);
        Assert.False(linkedin.RequiresMedia);
        Assert.Equal(3000, linkedin.MaxContentLength);
        Assert.Null(linkedin.SecureConfigSchema); // credentials come from the connect flow

        var studiofed = Assert.Single(defs!, d => d.Id == "Studiofed");
        Assert.True(studiofed.SupportsOAuth);
        Assert.False(studiofed.SupportsTitle);
        Assert.True(studiofed.SupportsTags);
        Assert.True(studiofed.SupportsRating);
        Assert.False(studiofed.RequiresRating);
        Assert.True(studiofed.RequiresMedia);
        Assert.True(studiofed.SupportsContentWarning);
        Assert.True(studiofed.SupportsDelete);
        Assert.True(studiofed.SupportsRepost);
        Assert.Equal("fediverse", studiofed.RepostNetwork);
        Assert.False(studiofed.RepostsByUrl); // boosts only posts on its own server
        Assert.True(Assert.Single(defs!, d => d.Id == "Mastodon").RepostsByUrl);
        Assert.Equal(2200, studiofed.MaxContentLength);
        Assert.Contains("\"License\"", studiofed.PostOptionsSchema);

        // A platform that requires tags without declaring a minimum needs one.
        Assert.Equal(1, Assert.Single(defs!, d => d.Id == "FurAffinity").MinTags);
        Assert.Equal(0, kofi.MinTags);

        // Every Fediverse platform supports a click-to-reveal content warning, authored per submission
        // (never the post title), see megalodon.ts.
        var mastodon = Assert.Single(defs!, d => d.Id == "Mastodon");
        Assert.True(mastodon.SupportsContentWarning);
        Assert.NotNull(mastodon.PostOptionsSchema);
        Assert.Contains("\"ContentWarning\"", mastodon.PostOptionsSchema);
    }

    [Fact]
    public async Task Connector_upsert_get_delete_roundtrip()
    {
        var upsert = await _client.PutAsJsonAsync("/api/connectors", new UserConnectorUpsertRequest(
            null, "DiscordWH", "My Discord", "{\"Webhook\":\"http://x\"}", "{\"secret\":\"s\"}", true), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, upsert.StatusCode);
        var dto = await upsert.Content.ReadFromJsonAsync<UserConnectorDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("DiscordWH", dto!.Platform);

        var got = await _client.GetFromJsonAsync<UserConnectorDto>($"/api/connectors/{dto.Id}", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(dto.Id, got!.Id);

        var del = await _client.DeleteAsync($"/api/connectors/{dto.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
    }

    [Fact]
    public async Task Connector_upsert_unknown_definition_is_bad_request()
    {
        var resp = await _client.PutAsJsonAsync("/api/connectors", new UserConnectorUpsertRequest(
            null, "DoesNotExist", "x", "{}", null, true), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }
}
