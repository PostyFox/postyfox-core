using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PostyFox.Application;
using PostyFox.Application.Connectors;
using PostyFox.Infrastructure.Media;

namespace PostyFox.Infrastructure.Connectors;

/// <summary>
/// Delivers posts to a Discord channel via an incoming webhook. Config JSON: { "Webhook": "&lt;url&gt;" }.
/// Media is fetched from the object store, resized/transcoded to Discord's limits by the media
/// resolver, and attached as multipart files.
/// </summary>
public sealed class DiscordWebhookConnector(IHttpClientFactory httpFactory, IMediaResolver mediaResolver, ILogger<DiscordWebhookConnector> logger) : IConnector, IDeleteConnector
{
    public const string PlatformKey = "DiscordWH";
    private const int MaxContentLength = 2000;

    public ConnectorDescriptor Describe() =>
        new(PlatformKey, "Discord Web Hook", SupportsTitle: true, SupportsMedia: true, SupportsThreads: false, MaxContentLength,
            MediaSpec: PlatformMediaSpecs.Discord, SupportsTags: false,
            // No SupportsRepost: a webhook has no "boost" concept. Deleting a webhook message is a
            // plain DELETE against Discord's webhook-messages endpoint (see DeleteRemoteAsync).
            SupportsDelete: true);

    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext context, CancellationToken ct = default) =>
        Task.FromResult(new AuthState(!string.IsNullOrWhiteSpace(GetWebhook(context.ConfigJson))));

    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext context, CancellationToken ct = default)
    {
        var webhook = GetWebhook(context.ConfigJson);
        IReadOnlyList<ConnectorTarget> targets = string.IsNullOrWhiteSpace(webhook)
            ? []
            : [new ConnectorTarget(webhook, "Discord Webhook")];
        return Task.FromResult(targets);
    }

    public async Task<DeliveryResult> DeliverAsync(ConnectorContext context, RenderedPost post, CancellationToken ct = default)
    {
        var webhook = GetWebhook(context.ConfigJson);
        if (string.IsNullOrWhiteSpace(webhook))
            return DeliveryResult.Fail("No Discord webhook configured");

        var content = string.IsNullOrEmpty(post.Title) ? post.Body : $"**{post.Title}**\n{post.Body}";
        if (content.Length > MaxContentLength) content = content[..MaxContentLength];

        var media = await mediaResolver.ResolveAsync(post.Media, Describe().MediaSpec ?? MediaSpec.Unconstrained, ct);
        var client = httpFactory.CreateClient(nameof(DiscordWebhookConnector));
        // wait=true asks Discord to return the created message so we can capture its id.
        var url = webhook.Contains('?') ? $"{webhook}&wait=true" : $"{webhook}?wait=true";

        HttpResponseMessage response;
        if (media.Count == 0)
        {
            response = await client.PostAsJsonAsync(url, new { content }, ct);
        }
        else
        {
            // Discord multipart: payload_json + files[n] parts.
            using var form = new MultipartFormDataContent
            {
                { new StringContent(Json.Serialize(new { content })), "payload_json" }
            };
            for (var i = 0; i < media.Count; i++)
            {
                var file = new ByteArrayContent(media[i].Data);
                if (MediaTypeHeaderValue.TryParse(media[i].ContentType, out var mt)) file.Headers.ContentType = mt;
                form.Add(file, $"files[{i}]", media[i].FileName);
            }
            response = await client.PostAsync(url, form, ct);
        }

        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(ct);
            logger.LogWarning("Discord webhook returned {Status}: {Detail}", response.StatusCode, detail);
            return DeliveryResult.Fail($"Discord webhook HTTP {(int)response.StatusCode}");
        }

        string? id = null, channelId = null;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("id", out var idEl)) id = idEl.GetString();
            if (doc.RootElement.TryGetProperty("channel_id", out var channelEl)) channelId = channelEl.GetString();
        }
        catch (JsonException) { /* empty body (204), no id available */ }

        var link = id is not null && channelId is not null
            ? await MessageLinkAsync(client, webhook, channelId, id, ct)
            : null;
        return DeliveryResult.Ok(id, link);
    }

    /// <summary>
    /// The link to a delivered message. The message carries no guild id, so it is read from the webhook.
    /// The message has already been sent, so a failure here only costs the link.
    /// </summary>
    private async Task<string?> MessageLinkAsync(HttpClient client, string webhook, string channelId, string messageId, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await client.GetStringAsync(webhook.Split('?')[0], ct));
            return doc.RootElement.TryGetProperty("guild_id", out var guild) && guild.GetString() is { } guildId
                ? $"https://discord.com/channels/{guildId}/{channelId}/{messageId}"
                : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read the Discord webhook's guild; message link unavailable");
            return null;
        }
    }

    /// <summary>Deletes a previously sent webhook message (issue #323's "delete after X hours").</summary>
    public async Task<bool> DeleteRemoteAsync(ConnectorContext context, string externalId, CancellationToken ct = default)
    {
        var webhook = GetWebhook(context.ConfigJson);
        if (string.IsNullOrWhiteSpace(webhook)) return false;

        var client = httpFactory.CreateClient(nameof(DiscordWebhookConnector));
        // Discord path-parameterizes the message id under the webhook's own URL; the query string
        // (if any, e.g. ?thread_id=) has to stay attached for a webhook posting into a thread.
        var baseUrl = webhook.Split('?')[0].TrimEnd('/');
        var query = webhook.Contains('?') ? webhook[webhook.IndexOf('?')..] : "";
        var url = $"{baseUrl}/messages/{externalId}{query}";
        var response = await client.DeleteAsync(url, ct);
        if (!response.IsSuccessStatusCode)
            logger.LogWarning("Discord webhook delete returned {Status}", response.StatusCode);
        return response.IsSuccessStatusCode;
    }

    private static string? GetWebhook(string configJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(configJson);
            return doc.RootElement.TryGetProperty("Webhook", out var w) ? w.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
