using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Neillans.Adapters.Secrets.InMemory;
using PostyFox.Application;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;
using PostyFox.Domain.Entities;
using PostyFox.Infrastructure.Persistence;

namespace PostyFox.Worker.Posting.Tests.Support;

/// <summary>Dispatches published messages synchronously to the registered handler (delay ignored).</summary>
public sealed class InProcessBus(IServiceScopeFactory scopes) : IMessageBus
{
    /// <summary>When set, drops delayed messages, as if their delay hadn't elapsed yet.</summary>
    public bool HoldDelayed { get; set; }

    public async Task PublishAsync<T>(T message, TimeSpan? delay = null, CancellationToken ct = default) where T : class
    {
        if (HoldDelayed && delay is not null) return;
        await using var scope = scopes.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetService<IMessageHandler<T>>();
        if (handler is not null) await handler.HandleAsync(message, ct);
    }
}

public sealed class FakeObjectStore : IObjectStore
{
    public Task PutAsync(string c, string k, Stream s, string ct, CancellationToken t = default) => Task.CompletedTask;
    public Task PutTextAsync(string c, string k, string content, string ct = "text/plain", CancellationToken t = default) => Task.CompletedTask;
    public Task<Stream> GetAsync(string c, string k, CancellationToken t = default) => Task.FromResult<Stream>(new MemoryStream());
    public Task<string> GetTextAsync(string c, string k, CancellationToken t = default) => Task.FromResult("");
    public Task<bool> ExistsAsync(string c, string k, CancellationToken t = default) => Task.FromResult(false);
    public IAsyncEnumerable<StoredObject> ListAsync(string c, CancellationToken t = default) => AsyncEnumerable.Empty<StoredObject>();
    public Task DeleteAsync(string c, string k, CancellationToken t = default) => Task.CompletedTask;
}

public sealed class ProgrammableConnector(
    string platform, bool succeed, string? postOptionsSchema = null, bool supportsMultipleTargets = false,
    bool supportsRepost = false, bool supportsDelete = false, string? repostNetwork = null,
    bool supportsThreads = false, int? maxContentLength = null) : IConnector, IRepostConnector, IDeleteConnector, ILimitsConnector
{
    /// <summary>A live character cap to report, as a Fediverse instance would; null reports no limits.</summary>
    public int? LiveMaxContentLength { get; init; }
    /// <summary>Makes the live limits lookup throw.</summary>
    public bool LimitsFail { get; init; }
    public Task<ConnectorLimits?> GetLimitsAsync(ConnectorContext c, CancellationToken t = default) =>
        LimitsFail
            ? throw new HttpRequestException("instance down")
            : Task.FromResult(LiveMaxContentLength is { } max ? new ConnectorLimits(max, null) : null);

    public int Calls { get; private set; }
    /// <summary>Whether a programmed failure is worth retrying.</summary>
    public bool Retryable { get; init; } = true;
    public ConnectorDescriptor Describe() =>
        new(platform, platform, true, false, supportsThreads, maxContentLength, PostOptionsSchema: postOptionsSchema, SupportsMultipleTargets: supportsMultipleTargets,
            SupportsRepost: supportsRepost, SupportsDelete: supportsDelete, RepostNetwork: repostNetwork);
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public int LastMediaCount { get; private set; }
    /// <summary>The config the pipeline resolved for the last delivery (account config + post options).</summary>
    public string? LastConfigJson { get; private set; }
    /// <summary>The destination (chat/channel) id the pipeline resolved for the last delivery, if any.</summary>
    public string? LastTargetId { get; private set; }
    public RenderedPost? LastPost { get; private set; }
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
    {
        Calls++;
        LastPost = post;
        LastMediaCount = post.Media.Count;
        LastConfigJson = c.ConfigJson;
        LastTargetId = c.TargetId;
        return Task.FromResult(succeed ? DeliveryResult.Ok($"ext-{Calls}", "http://x") : DeliveryResult.Fail("boom", Retryable));
    }

    public int RepostCalls { get; private set; }
    public string? LastRepostExternalId { get; private set; }
    public string? LastRepostSourceUrl { get; private set; }
    public Guid? LastRepostConnectorId { get; private set; }
    public Task<DeliveryResult> RepostAsync(ConnectorContext c, string externalId, string? sourceUrl = null, CancellationToken t = default)
    {
        RepostCalls++;
        LastRepostExternalId = externalId;
        LastRepostSourceUrl = sourceUrl;
        LastRepostConnectorId = c.ConnectorId;
        return Task.FromResult(succeed ? DeliveryResult.Ok($"repost-{RepostCalls}", "http://x/repost") : DeliveryResult.Fail("repost boom"));
    }

    public int DeleteCalls { get; private set; }
    public string? LastDeleteExternalId { get; private set; }
    public Task<bool> DeleteRemoteAsync(ConnectorContext c, string externalId, CancellationToken t = default)
    {
        DeleteCalls++;
        LastDeleteExternalId = externalId;
        return Task.FromResult(succeed);
    }
}

/// <summary>Wires the real pipeline (handlers, template engine, EF/SQLite) with fakes for I/O.</summary>
public sealed class PipelineHarness : IDisposable
{
    private readonly SqliteConnection _connection;
    public ServiceProvider Services { get; }

    public PipelineHarness(params IConnector[] connectors)
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplication();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(_connection));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddSingleton<IObjectStore, FakeObjectStore>();
        services.AddInMemorySecretsProvider();
        services.AddSingleton<IMessageBus, InProcessBus>();
        foreach (var c in connectors) services.AddSingleton(c);
        services.AddSingleton<IEnumerable<IConnector>>(sp => connectors);

        Services = services.BuildServiceProvider();
        using var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreated();
    }

    public async Task<Guid> SeedConnectorAsync(
        string userId, string platform, bool enabled = true, string configJson = "{}")
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!db.ServiceDefinitions.Any(s => s.Id == platform))
            db.ServiceDefinitions.Add(new ServiceDefinition { Id = platform, Name = platform, Platform = platform, Enabled = true });
        var id = Guid.NewGuid();
        db.UserConnectors.Add(new UserConnector
        {
            Id = id, UserId = userId, ServiceDefinitionId = platform, DisplayName = platform,
            ConfigJson = configJson, Enabled = enabled
        });
        await db.SaveChangesAsync();
        return id;
    }

    public async Task<Guid> SeedDestinationAsync(Guid connectorId, string externalId, string name)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var id = Guid.NewGuid();
        db.ConnectorDestinations.Add(new ConnectorDestination
        {
            Id = id, ConnectorId = connectorId, ExternalId = externalId, Name = name
        });
        await db.SaveChangesAsync();
        return id;
    }

    public async Task<T> InScopeAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        using var scope = Services.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public void Dispose()
    {
        Services.Dispose();
        _connection.Dispose();
    }
}
