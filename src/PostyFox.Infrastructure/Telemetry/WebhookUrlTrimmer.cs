using System.Diagnostics;
using OpenTelemetry;

namespace PostyFox.Infrastructure.Telemetry;

/// <summary>Leaves the token out of Discord webhook URLs on outbound request spans.</summary>
public sealed class WebhookUrlTrimmer : BaseProcessor<Activity>
{
    private const string Marker = "/webhooks/";

    public override void OnEnd(Activity data)
    {
        if (data.Kind != ActivityKind.Client || data.GetTagItem("url.full") is not string url) return;

        var start = url.IndexOf(Marker, StringComparison.Ordinal);
        if (start < 0) return;
        var token = url.IndexOf('/', start + Marker.Length);
        if (token >= 0) data.SetTag("url.full", $"{url[..token]}/…");
    }
}
