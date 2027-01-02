using System.Text.RegularExpressions;

namespace PostyFox.Infrastructure.Connectors;

/// <summary>The parts of a Discord webhook URL. Requests are built from these, never from the URL as entered.</summary>
internal sealed partial record DiscordWebhook(string Id, string Token, string? ThreadId)
{
    /// <summary>Also the "Webhook" field's pattern in the service definition, so it has to suit JavaScript and JSON too.</summary>
    public const string Pattern =
        "^https://(?:(?:ptb|canary)[.])?discord(?:app)?[.]com/api/(?:v[0-9]+/)?webhooks/([0-9]+)/([A-Za-z0-9_-]+)/?(?:[?].*)?$";

    public static DiscordWebhook? Parse(string? url)
    {
        if (url is null || WebhookUrl().Match(url.Trim()) is not { Success: true } match) return null;
        var thread = ThreadParameter().Match(url);
        return new(match.Groups[1].Value, match.Groups[2].Value, thread.Success ? thread.Groups[1].Value : null);
    }

    public string Url(string baseUrl) => $"{baseUrl.TrimEnd('/')}/api/webhooks/{Id}/{Token}";

    /// <summary>Posts and deletes name the thread, when the webhook posts into one.</summary>
    public string MessageUrl(string baseUrl, string path = "", bool wait = false)
    {
        string?[] query = [wait ? "wait=true" : null, ThreadId is null ? null : $"thread_id={ThreadId}"];
        var joined = string.Join('&', query.Where(q => q is not null));
        return Url(baseUrl) + path + (joined.Length == 0 ? "" : $"?{joined}");
    }

    [GeneratedRegex(Pattern)]
    private static partial Regex WebhookUrl();

    [GeneratedRegex(@"[?&]thread_id=([0-9]+)")]
    private static partial Regex ThreadParameter();
}
