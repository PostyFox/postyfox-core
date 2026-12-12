using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Messaging;

namespace PostyFox.Application.Tests.Support;

public sealed class FixedClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;
}

public sealed record Published(object Message, TimeSpan? Delay);

public sealed class FakeBus : IMessageBus
{
    public List<Published> Messages { get; } = new();
    public IEnumerable<T> Of<T>() => Messages.Select(m => m.Message).OfType<T>();

    public Task PublishAsync<T>(T message, TimeSpan? delay = null, CancellationToken ct = default) where T : class
    {
        Messages.Add(new Published(message, delay));
        return Task.CompletedTask;
    }
}

public sealed record SentEmail(string To, string Subject, string Body);

public sealed class FakeEmailSender : IEmailSender
{
    public List<SentEmail> Sent { get; } = new();
    /// <summary>Set to make SendAsync throw, exercising the "delivery failed" path.</summary>
    public bool ThrowOnSend { get; set; }

    public Task SendAsync(string to, string subject, string bodyText, CancellationToken ct = default)
    {
        if (ThrowOnSend) throw new InvalidOperationException("SMTP unavailable");
        Sent.Add(new SentEmail(to, subject, bodyText));
        return Task.CompletedTask;
    }
}

public sealed class FakeObjectStore : IObjectStore
{
    public Dictionary<string, string> Text { get; } = new();
    public Dictionary<string, byte[]> Blobs { get; } = new();
    public async Task PutAsync(string c, string k, Stream s, string ct, CancellationToken t = default)
    {
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, t);
        Blobs[$"{c}/{k}"] = ms.ToArray();
    }
    public Task PutTextAsync(string c, string k, string content, string ct = "text/plain", CancellationToken t = default)
    { Text[$"{c}/{k}"] = content; return Task.CompletedTask; }
    public Task<Stream> GetAsync(string c, string k, CancellationToken t = default) =>
        Task.FromResult<Stream>(new MemoryStream(Blobs.GetValueOrDefault($"{c}/{k}", [])));
    public Task<string> GetTextAsync(string c, string k, CancellationToken t = default) => Task.FromResult(Text.GetValueOrDefault($"{c}/{k}", ""));
    public Task<bool> ExistsAsync(string c, string k, CancellationToken t = default) => Task.FromResult(Text.ContainsKey($"{c}/{k}") || Blobs.ContainsKey($"{c}/{k}"));
    /// <summary>When each blob was written; absent means long ago.</summary>
    public Dictionary<string, DateTimeOffset> Modified { get; } = new();
    public HashSet<string> UndeletableKeys { get; } = [];
    public IAsyncEnumerable<StoredObject> ListAsync(string c, CancellationToken t = default) =>
        Blobs.Keys.Where(k => k.StartsWith($"{c}/")).ToList().ToAsyncEnumerable()
            .Select(k => new StoredObject(k[(c.Length + 1)..], Modified.GetValueOrDefault(k)));
    public Task DeleteAsync(string c, string k, CancellationToken t = default) { if (UndeletableKeys.Contains(k)) throw new IOException("denied"); Text.Remove($"{c}/{k}"); Blobs.Remove($"{c}/{k}"); return Task.CompletedTask; }
}

public sealed class FakeConnector(
    string platform, Func<RenderedPost, DeliveryResult>? deliver = null, bool supportsTags = true, bool requiresTags = false,
    int? maxContentLength = null, bool supportsRepost = false, bool supportsDelete = false, bool requiresMedia = false, bool supportsTextOnly = false,
    int? minTags = null, string? repostNetwork = null, bool repostsByUrl = true) : IConnector
{
    public int DeliverCount { get; private set; }
    public ConnectorDescriptor Describe() => new(platform, platform, true, false, false, maxContentLength,
        SupportsTags: supportsTags, RequiresTags: requiresTags, SupportsRepost: supportsRepost, SupportsDelete: supportsDelete,
        RequiresMedia: requiresMedia, SupportsTextOnly: supportsTextOnly, MinTags: minTags, RepostNetwork: repostNetwork, RepostsByUrl: repostsByUrl);
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
    { DeliverCount++; return Task.FromResult(deliver?.Invoke(post) ?? DeliveryResult.Ok("ext-1", "http://x/1")); }
}

/// <summary>An OAuth connector whose flow always succeeds, yielding <paramref name="secretJson"/>.</summary>
public sealed class FakeOAuthConnector(string platform, string secretJson = "{\"Token\":\"t\"}") : IConnector, IOAuthConnector
{
    public ConnectorDescriptor Describe() => new(platform, platform, true, false, false, null, SupportsOAuth: true);
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
        => Task.FromResult(DeliveryResult.Ok("ext-1", "http://x/1"));
    public Task<OAuthStart?> StartAuthorizationAsync(string callbackUrl, string? configJson, CancellationToken ct = default)
        => Task.FromResult<OAuthStart?>(new OAuthStart("https://provider/authorize", "request-token", "{}"));
    public Task<string?> CompleteAuthorizationAsync(string requestToken, string requestTokenSecret, string verifier, string? issuer = null, CancellationToken ct = default)
        => Task.FromResult<string?>(secretJson);
}

public sealed class FakeConnectorWithMediaSpec(string platform, MediaSpec mediaSpec) : IConnector
{
    public ConnectorDescriptor Describe() => new(platform, platform, true, true, false, null, MediaSpec: mediaSpec);
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
        => Task.FromResult(DeliveryResult.Ok("ext-1"));
}

/// <summary>A connector reporting live limits (as connectors-node ones do), e.g. an aspect-ratio range.</summary>
public sealed class FakeConnectorWithLimits(string platform, ConnectorLimits limits) : IConnector, ILimitsConnector
{
    public ConnectorDescriptor Describe() => new(platform, platform, true, true, false, null);
    public Task<ConnectorLimits?> GetLimitsAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult<ConnectorLimits?>(limits);
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
        => Task.FromResult(DeliveryResult.Ok("ext-1"));
}

/// <summary>A connector for platforms exposing multiple user-selectable destinations (e.g. Telegram).</summary>
public sealed class FakeMultiTargetConnector(string platform) : IConnector
{
    public ConnectorDescriptor Describe() => new(platform, platform, true, false, false, null, SupportsMultipleTargets: true);
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
        => Task.FromResult(DeliveryResult.Ok("ext-1"));
}

/// <summary>A connector that authenticates from a handed-over website session (see FurAffinity).</summary>
public sealed class FakeCookiePairingConnector(string platform, params string[] cookieNames) : IConnector
{
    /// <summary>Mutable so a test can opt a fake platform into optional (e.g. cf_clearance-style) cookies.</summary>
    public string[] OptionalCookieNames { get; init; } = [];

    public ConnectorDescriptor Describe() => new(platform, platform, true, true, false, null,
        CookiePairing: new CookiePairingSpec(
            $"https://{platform.ToLowerInvariant()}.test/",
            $"https://{platform.ToLowerInvariant()}.test/login",
            cookieNames,
            OptionalCookieNames));
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
        => Task.FromResult(DeliveryResult.Ok("ext-1"));
}

/// <summary>A connector whose access token needs periodic renewal (see Instagram's long-lived token).</summary>
public sealed class FakeRefreshableConnector(string platform, Func<ConnectorContext, string?>? refresh = null) : IConnector, IRefreshableConnector
{
    public int RefreshCount { get; private set; }
    public ConnectorDescriptor Describe() => new(platform, platform, false, true, false, null, RequiresMedia: true);
    public Task<AuthState> IsAuthenticatedAsync(ConnectorContext c, CancellationToken t = default) => Task.FromResult(new AuthState(true));
    public Task<IReadOnlyList<ConnectorTarget>> ListTargetsAsync(ConnectorContext c, CancellationToken t = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> DeliverAsync(ConnectorContext c, RenderedPost post, CancellationToken t = default)
        => Task.FromResult(DeliveryResult.Ok("ext-1"));
    public Task<string?> RefreshTokenAsync(ConnectorContext context, CancellationToken ct = default)
    {
        RefreshCount++;
        // Note: refresh may legitimately return null (a declined refresh), so it must be
        // distinguished from "no override supplied" rather than folded together with ??.
        return Task.FromResult(refresh is not null
            ? refresh(context)
            : """{"AccessToken":"new","ExpiresAt":"2999-01-01T00:00:00Z"}""");
    }
}

public sealed class FakeRegistry(params IConnector[] connectors) : IConnectorRegistry
{
    private readonly ConnectorRegistry _inner = new(connectors);
    public bool TryGet(string platform, out IConnector connector) => _inner.TryGet(platform, out connector);
    public IReadOnlyCollection<IConnector> All => _inner.All;
}

public sealed class FakeSecretStore : ISecretsProvider
{
    public Dictionary<string, string> Store { get; } = new();
    public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(Store.GetValueOrDefault(key));
    public Task<IDictionary<string, string?>> GetSecretsAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default) =>
        Task.FromResult<IDictionary<string, string?>>(keys.ToDictionary(k => k, k => Store.GetValueOrDefault(k)));
    public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken = default) { Store[key] = value; return Task.CompletedTask; }
    public Task DeleteSecretAsync(string key, CancellationToken cancellationToken = default) { Store.Remove(key); return Task.CompletedTask; }
    public Task<IEnumerable<string>> ListSecretsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IEnumerable<string>>(Store.Keys.ToList());
}

public sealed class FakeTelegramGateway : ITelegramGateway
{
    public Queue<TelegramLoginStep> Steps { get; } = new();
    public Task<bool> IsAuthenticatedAsync(string u, string p, CancellationToken ct = default) => Task.FromResult(true);
    public Task<IReadOnlyList<ConnectorTarget>> ListChatsAsync(string u, string p, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ConnectorTarget>>([]);
    public Task<DeliveryResult> SendAsync(string u, string p, string c, string b, IReadOnlyList<MediaRef> media, MediaSpec mediaSpec, CancellationToken ct = default)
        => Task.FromResult(DeliveryResult.Ok("m"));
    public Task<bool> DeleteMessageAsync(string u, string p, string c, int messageId, CancellationToken ct = default) => Task.FromResult(true);
    public Task<TelegramLoginStep> LoginAsync(string u, string p, string? v, CancellationToken ct = default)
        => Task.FromResult(Steps.Count > 0 ? Steps.Dequeue() : new TelegramLoginStep(TelegramLoginStep.Complete));
}
