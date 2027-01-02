using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Trace;
using PostyFox.Infrastructure.Connectors;
using Xunit;

namespace PostyFox.Infrastructure.Tests;

public class WebhookUrlTelemetryTests
{
    private sealed class Spans : BaseProcessor<Activity>
    {
        public ConcurrentQueue<string?> Urls { get; } = new();
        public override void OnEnd(Activity data) => Urls.Enqueue(data.GetTagItem("url.full") as string);
    }

    private sealed class Lines : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> All { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel l, EventId e, TState state, Exception? ex, Func<TState, Exception?, string> f) => All.Enqueue(f(state, ex));
    }

    [Fact]
    public async Task A_webhooks_token_stays_out_of_logs_and_spans()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = FreePort();
        using var server = new HttpListener { Prefixes = { $"http://localhost:{port}/" } };
        server.Start();
        _ = Task.Run(async () => { while (true) (await server.GetContextAsync()).Response.Close(); }, ct);

        var spans = new Spans();
        var lines = new Lines();
        var services = new ServiceCollection();
        services.AddLogging(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(lines));
        services.AddInfrastructure(new ConfigurationBuilder().Build());
        // As the hosts do it: after AddInfrastructure, with the exporter last.
        services.AddOpenTelemetry().WithTracing(t => t.AddHttpClientInstrumentation().AddProcessor(spans));
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<TracerProvider>();

        var http = provider.GetRequiredService<IHttpClientFactory>();
        await http.CreateClient(nameof(DiscordWebhookConnector)).GetAsync($"http://localhost:{port}/api/webhooks/1/tok/messages/9", ct);
        await http.CreateClient("other").GetAsync($"http://localhost:{port}/other", ct);

        Assert.Equal([$"http://localhost:{port}/api/webhooks/1/…", $"http://localhost:{port}/other"], spans.Urls);
        Assert.Contains(lines.All, l => l.Contains("/other"));
        Assert.DoesNotContain(lines.All, l => l.Contains("tok"));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
