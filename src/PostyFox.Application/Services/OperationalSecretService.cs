using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Resources;

namespace PostyFox.Application.Services;

public sealed record OperationalSecretStatus(
    string Key,
    string Component,
    string DisplayName,
    string Description,
    bool Configured);

public sealed class OperationalSecretService(ISecretsProvider secrets)
{
    public const string TelegramApiId = "TelegramApiID";
    public const string TelegramApiHash = "TelegramApiHash";
    public const string TumblrConsumerKey = "TumblrConsumerKey";
    public const string TumblrConsumerSecret = "TumblrConsumerSecret";
    public const string InstagramAppId = "InstagramAppId";
    public const string InstagramAppSecret = "InstagramAppSecret";
    public const string SofurryClientId = "SofurryClientId";
    public const string SofurryClientSecret = "SofurryClientSecret";
    public const string DeviantartClientId = "DeviantartClientId";
    public const string DeviantartClientSecret = "DeviantartClientSecret";
    public const string BlueskyOAuthClientKey = "BlueskyOAuthClientKey";
    public const string LinkedinClientId = "LinkedinClientId";
    public const string LinkedinClientSecret = "LinkedinClientSecret";

    private static readonly IReadOnlyList<Definition> Definitions =
    [
        new(TelegramApiId, "Telegram", "API ID", "Telegram application API ID used by MTProto."),
        new(TelegramApiHash, "Telegram", "API hash", "Telegram application API hash used by MTProto."),
        new(TumblrConsumerKey, "Tumblr", "Consumer key", "Tumblr OAuth application consumer key."),
        new(TumblrConsumerSecret, "Tumblr", "Consumer secret", "Tumblr OAuth application consumer secret."),
        new(InstagramAppId, "Instagram", "App ID", "Meta app ID configured for Instagram API with Business Login."),
        new(InstagramAppSecret, "Instagram", "App secret", "Meta app secret configured for Instagram API with Business Login."),
        new(SofurryClientId, "SoFurry", "Client ID", "SoFurry OAuth application client ID, from developer.sofurry.com/apps."),
        new(SofurryClientSecret, "SoFurry", "Client secret", "SoFurry OAuth application client secret, from developer.sofurry.com/apps."),
        new(DeviantartClientId, "DeviantArt", "Client ID", "DeviantArt OAuth application client_id, from deviantart.com/studio/apps."),
        new(DeviantartClientSecret, "DeviantArt", "Client secret", "DeviantArt OAuth application client_secret, from deviantart.com/studio/apps."),
        new(LinkedinClientId, "LinkedIn", "Client ID", "LinkedIn app client ID, from linkedin.com/developers/apps (Auth tab)."),
        new(LinkedinClientSecret, "LinkedIn", "Client secret", "LinkedIn app primary client secret, from linkedin.com/developers/apps (Auth tab)."),
        new(BlueskyOAuthClientKey, "Bluesky", "OAuth client key", "Private ES256 JWK that signs PostyFox's Bluesky OAuth requests. Generated automatically on first use; replacing or deleting it disconnects every Bluesky OAuth connection.")
    ];

    public async Task<IReadOnlyList<OperationalSecretStatus>> ListAsync(CancellationToken ct = default)
    {
        var values = await secrets.GetSecretsAsync(Definitions.Select(definition => definition.Key), ct);
        return Definitions.Select(definition => new OperationalSecretStatus(
            definition.Key,
            definition.Component,
            definition.DisplayName,
            definition.Description,
            values.TryGetValue(definition.Key, out var value) &&
            !string.IsNullOrWhiteSpace(value))).ToList();
    }

    public async Task<OperationalSecretStatus?> SetAsync(string key, string value, CancellationToken ct = default)
    {
        var definition = Find(key);
        if (definition is null) return null;
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException(Messages.SecretValueEmpty, nameof(value));

        await secrets.SetSecretAsync(definition.Key, value, ct);
        return new OperationalSecretStatus(
            definition.Key, definition.Component, definition.DisplayName, definition.Description, true);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken ct = default)
    {
        var definition = Find(key);
        if (definition is null) return false;
        await secrets.DeleteSecretAsync(definition.Key, ct);
        return true;
    }

    public async Task<string?> ConnectorCredentialsJsonAsync(string platform, CancellationToken ct = default)
    {
        if (platform.Equals("Tumblr", StringComparison.OrdinalIgnoreCase))
        {
            var values = await secrets.GetSecretsAsync([TumblrConsumerKey, TumblrConsumerSecret], ct);
            values.TryGetValue(TumblrConsumerKey, out var key);
            values.TryGetValue(TumblrConsumerSecret, out var secret);
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret)) return null;
            return JsonSerializer.Serialize(new { consumerKey = key, consumerSecret = secret });
        }

        if (platform.Equals("Instagram", StringComparison.OrdinalIgnoreCase))
        {
            var values = await secrets.GetSecretsAsync([InstagramAppId, InstagramAppSecret], ct);
            values.TryGetValue(InstagramAppId, out var appId);
            values.TryGetValue(InstagramAppSecret, out var appSecret);
            if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(appSecret)) return null;
            return JsonSerializer.Serialize(new { appId, appSecret });
        }

        if (platform.Equals("SoFurry", StringComparison.OrdinalIgnoreCase))
        {
            var values = await secrets.GetSecretsAsync([SofurryClientId, SofurryClientSecret], ct);
            values.TryGetValue(SofurryClientId, out var clientId);
            values.TryGetValue(SofurryClientSecret, out var clientSecret);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)) return null;
            return JsonSerializer.Serialize(new { clientId, clientSecret });
        }

        if (platform.Equals("BlueSky", StringComparison.OrdinalIgnoreCase))
        {
            // atproto confidential client: no operator setup, the key is created on first use.
            var privateJwk = await secrets.GetSecretAsync(BlueskyOAuthClientKey, ct);
            if (string.IsNullOrWhiteSpace(privateJwk))
            {
                await secrets.SetSecretAsync(BlueskyOAuthClientKey, NewEs256Jwk(), ct);
                // Re-read so concurrent first uses converge on whichever key was stored last.
                privateJwk = await secrets.GetSecretAsync(BlueskyOAuthClientKey, ct);
            }
            return string.IsNullOrWhiteSpace(privateJwk) ? null : JsonSerializer.Serialize(new { privateJwk });
        }

        if (platform.Equals("LinkedIn", StringComparison.OrdinalIgnoreCase))
        {
            var values = await secrets.GetSecretsAsync([LinkedinClientId, LinkedinClientSecret], ct);
            values.TryGetValue(LinkedinClientId, out var clientId);
            values.TryGetValue(LinkedinClientSecret, out var clientSecret);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)) return null;
            return JsonSerializer.Serialize(new { clientId, clientSecret });
        }

        if (platform.Equals("DeviantArt", StringComparison.OrdinalIgnoreCase))
        {
            var values = await secrets.GetSecretsAsync([DeviantartClientId, DeviantartClientSecret], ct);
            values.TryGetValue(DeviantartClientId, out var clientId);
            values.TryGetValue(DeviantartClientSecret, out var clientSecret);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)) return null;
            return JsonSerializer.Serialize(new { clientId, clientSecret });
        }

        return null;
    }

    /// <summary>A new P-256 private key as a JWK, the form atproto's client library imports.</summary>
    internal static string NewEs256Jwk()
    {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = ec.ExportParameters(includePrivateParameters: true);
        return JsonSerializer.Serialize(new
        {
            kty = "EC",
            crv = "P-256",
            x = Base64Url.EncodeToString(p.Q.X),
            y = Base64Url.EncodeToString(p.Q.Y),
            d = Base64Url.EncodeToString(p.D),
            kid = $"postyfox-{Guid.NewGuid():N}",
            alg = "ES256",
        });
    }

    private static Definition? Find(string key) =>
        Definitions.FirstOrDefault(definition =>
            definition.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    private sealed record Definition(string Key, string Component, string DisplayName, string Description);
}
