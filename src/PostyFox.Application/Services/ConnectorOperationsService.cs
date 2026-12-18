using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Neillans.Adapters.Secrets.Core;
using PostyFox.Application.Abstractions;
using PostyFox.Application.Connectors;
using PostyFox.Application.Dtos;
using PostyFox.Domain.Enums;

namespace PostyFox.Application.Services;

/// <summary>
/// Runs connector operations (auth check, target listing, Telegram login) for a user's
/// configured connector: resolving its config + secret and dispatching to the connector impl.
/// </summary>
public sealed partial class ConnectorOperationsService(
    IAppDbContext db,
    ISecretsProvider secrets,
    IConnectorRegistry registry,
    ITelegramGateway telegram,
    ConnectorTokenRefreshService tokens)
{
    public async Task<AuthState?> IsAuthenticatedAsync(string userId, Guid connectorId, CancellationToken ct = default)
    {
        var built = await BuildAsync(userId, connectorId, ct);
        if (built is null) return null;
        var (platform, context) = built.Value;
        return registry.TryGet(platform, out var connector)
            ? await connector.IsAuthenticatedAsync(context, ct)
            : new AuthState(false, $"No connector for platform '{platform}'");
    }

    public async Task<IReadOnlyList<ConnectorTarget>?> ListTargetsAsync(string userId, Guid connectorId, CancellationToken ct = default)
    {
        var built = await BuildAsync(userId, connectorId, ct);
        if (built is null) return null;
        var (platform, context) = built.Value;
        return registry.TryGet(platform, out var connector)
            ? await connector.ListTargetsAsync(context, ct)
            : [];
    }

    /// <summary>
    /// Reports a connector's limits (character + attachment caps, image/video size caps). Uses live
    /// per-instance values when the connector supports it (Fediverse), otherwise falls back to the
    /// static descriptor values including any <see cref="MediaSpec"/> declared on the connector.
    /// Returns null only when the connector doesn't exist.
    /// </summary>
    public async Task<ConnectorLimits?> GetLimitsAsync(string userId, Guid connectorId, CancellationToken ct = default)
    {
        var built = await BuildAsync(userId, connectorId, ct);
        if (built is null) return null;
        var (platform, context) = built.Value;
        if (!registry.TryGet(platform, out var connector)) return null;

        if (connector is ILimitsConnector limitsConnector
            && await limitsConnector.GetLimitsAsync(context, ct) is { } live)
            return live;

        // In-process connectors (Discord, Telegram) don't implement ILimitsConnector but declare a
        // MediaSpec on their descriptor. Expose its byte AND dimension caps so the frontend can
        // surface resize warnings before the user submits a post — a small file can still be
        // oversized on width/height alone (see MediaProcessing's image/video normalisers).
        var descriptor = connector.Describe();
        return new ConnectorLimits(
            descriptor.MaxContentLength,
            descriptor.MediaSpec?.MaxAttachments,
            descriptor.MediaSpec is { } spec ? [.. spec.Image.AllowedMimeTypes, .. spec.Video.AllowedMimeTypes] : null,
            descriptor.MediaSpec?.Image.MaxBytes,
            descriptor.MediaSpec?.Video.MaxBytes,
            descriptor.MediaSpec?.Image.MaxWidth,
            descriptor.MediaSpec?.Image.MaxHeight,
            descriptor.MediaSpec?.Video.MaxWidth,
            descriptor.MediaSpec?.Video.MaxHeight,
            descriptor.MediaSpec?.Image.MinAspectRatio,
            descriptor.MediaSpec?.Image.MaxAspectRatio);
    }

    /// <summary>
    /// For a given file (size, MIME type, and — for images — pixel dimensions), reports per-connector
    /// whether the file exceeds the platform's size OR dimension limit and will therefore be resized
    /// before delivery, plus the platform's attachment-count cap. A small, high-resolution image can
    /// be well under a platform's byte cap yet still exceed its max width/height (see
    /// MediaProcessing's image normaliser), so both checks matter; a caller with no dimensions (e.g. a
    /// non-image file, or one it couldn't decode) simply skips the dimension check. Takes only the
    /// file's size/type/dimensions, not its bytes, so the frontend can call this the moment a file is
    /// selected — before uploading it — to surface resize / "too many attachments" warnings ahead of
    /// the (potentially slow) upload itself.
    /// </summary>
    public async Task<IReadOnlyList<MediaCheckResultItem>> CheckMediaAsync(
        string userId, IReadOnlyList<Guid> connectorIds, long fileSize, string mimeType,
        int? width = null, int? height = null, CancellationToken ct = default)
    {
        var result = new List<MediaCheckResultItem>(connectorIds.Count);
        foreach (var connectorId in connectorIds)
        {
            var uc = await db.UserConnectors.Include(c => c.ServiceDefinition)
                .FirstOrDefaultAsync(c => c.UserId == userId && c.Id == connectorId, ct);
            if (uc?.ServiceDefinition is null) continue;

            var limits = await GetLimitsAsync(userId, connectorId, ct);
            if (limits is null) continue;

            var isImage = mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            var isVideo = mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

            var exceedsSize =
                (isImage && limits.ImageSizeLimit is { } imgLimit && fileSize > imgLimit) ||
                (isVideo && limits.VideoSizeLimit is { } vidLimit && fileSize > vidLimit);
            var exceedsDimensions =
                (isImage && width is { } iw && limits.ImageMaxWidth is { } imw && iw > imw) ||
                (isImage && height is { } ih && limits.ImageMaxHeight is { } imh && ih > imh) ||
                (isVideo && width is { } vw && limits.VideoMaxWidth is { } vmw && vw > vmw) ||
                (isVideo && height is { } vh && limits.VideoMaxHeight is { } vmh && vh > vmh);
            var needsFraming = isImage && width is { } fw && height is { } fh && fh > 0 &&
                (fw / (double)fh < limits.ImageMinAspectRatio || fw / (double)fh > limits.ImageMaxAspectRatio);

            result.Add(new MediaCheckResultItem(
                connectorId,
                uc.ServiceDefinition.Platform,
                uc.DisplayName,
                exceedsSize || exceedsDimensions,
                limits.ImageSizeLimit,
                limits.VideoSizeLimit,
                limits.MaxMediaAttachments,
                limits.ImageMaxWidth,
                limits.ImageMaxHeight,
                limits.VideoMaxWidth,
                limits.VideoMaxHeight,
                limits.ImageMinAspectRatio,
                limits.ImageMaxAspectRatio,
                needsFraming,
                limits.SupportedMimeTypes));
        }
        return result;
    }

    /// <summary>Advances the Telegram interactive login for the connector's configured phone number.</summary>
    public async Task<TelegramLoginStep?> TelegramLoginAsync(string userId, Guid connectorId, string? value, CancellationToken ct = default)
    {
        var uc = await db.UserConnectors.FirstOrDefaultAsync(c => c.UserId == userId && c.Id == connectorId, ct);
        if (uc is null) return null;
        var phone = Field(uc.ConfigJson, "PhoneNumber");
        if (string.IsNullOrWhiteSpace(phone)) return null;
        return await telegram.LoginAsync(userId, phone!, value, ct);
    }

    /// <summary>
    /// Begins an OAuth "connect" flow for the connector, returning the provider URL to redirect the
    /// user to. The request-token secret is stashed transiently, keyed by the request token, so the
    /// callback can complete the exchange. Returns null if the connector doesn't support OAuth.
    /// <paramref name="callerUserId"/> is the signed-in person when acting as another account; the
    /// provider's callback is a plain browser navigation without X-Act-As, so it is matched on that.
    /// </summary>
    public async Task<string?> StartOAuthAsync(string userId, Guid connectorId, string callbackUrl, string? callerUserId = null, CancellationToken ct = default)
    {
        var uc = await db.UserConnectors.Include(c => c.ServiceDefinition)
            .FirstOrDefaultAsync(c => c.UserId == userId && c.Id == connectorId, ct);
        if (uc?.ServiceDefinition is null) return null;
        if (!registry.TryGet(uc.ServiceDefinition.Platform, out var connector)
            || connector is not IOAuthConnector oauth
            || !connector.Describe().SupportsOAuth)
            return null;

        var start = await oauth.StartAuthorizationAsync(callbackUrl, uc.ConfigJson, ct);
        if (start is null) return null;

        var pending = JsonSerializer.Serialize(new PendingOAuth(userId, connectorId, start.RequestTokenSecret, callerUserId ?? userId));
        await secrets.SetSecretAsync(PendingKey(start.RequestToken), pending, ct);
        return start.AuthorizeUrl;
    }

    /// <summary>
    /// Completes an OAuth flow from the provider's callback: looks up the pending request by token,
    /// verifies it was started by the signed-in person (<paramref name="callerUserId"/>), exchanges for
    /// the access token, and persists it as the connector's secret on the account the flow was started
    /// for. Returns false if the request is unknown/expired or doesn't match.
    /// </summary>
    public async Task<bool> CompleteOAuthAsync(string callerUserId, string requestToken, string verifier, string? issuer = null, CancellationToken ct = default)
    {
        var pendingJson = await secrets.GetSecretAsync(PendingKey(requestToken), ct);
        if (pendingJson is null) return false;
        var pending = JsonSerializer.Deserialize<PendingOAuth>(pendingJson);
        if (pending is null || (pending.CallerUserId ?? pending.UserId) != callerUserId) return false;
        var userId = pending.UserId;
        // Acting as another account: the access must still hold when the provider returns.
        if (userId != callerUserId
            && !await db.AccountMembers.AnyAsync(m => m.OwnerUserId == userId && m.MemberUserId == callerUserId, ct))
            return false;

        var uc = await db.UserConnectors.Include(c => c.ServiceDefinition)
            .FirstOrDefaultAsync(c => c.UserId == userId && c.Id == pending.ConnectorId, ct);
        if (uc?.ServiceDefinition is null) return false;
        if (!registry.TryGet(uc.ServiceDefinition.Platform, out var connector) || connector is not IOAuthConnector oauth)
            return false;

        var secretJson = await oauth.CompleteAuthorizationAsync(requestToken, pending.RequestTokenSecret, verifier, issuer, ct);
        if (secretJson is null) return false;

        await secrets.SetSecretAsync(UserConnectorService.SecretName(pending.ConnectorId, userId), secretJson, ct);
        uc.CredentialSource = CredentialSource.OAuth;
        await db.SaveChangesAsync(ct);
        await secrets.TryDeleteSecretAsync(PendingKey(requestToken), ct);
        return true;
    }

    // Some secret stores (Azure Key Vault) allow only letters, digits and '-' in names. UUID tokens
    // pass through unchanged; others (atproto's base64url state) are hashed into a safe name.
    private static string PendingKey(string requestToken) =>
        $"oauth-pending-{(SafeSecretName().IsMatch(requestToken) ? requestToken : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(requestToken))))}";

    [GeneratedRegex("^[A-Za-z0-9-]+$")]
    private static partial Regex SafeSecretName();

    // UserId is the account the connector belongs to; CallerUserId the person who started the flow
    // (null in entries written before it was recorded).
    private sealed record PendingOAuth(string UserId, Guid ConnectorId, string RequestTokenSecret, string? CallerUserId = null);

    private async Task<(string platform, ConnectorContext context)?> BuildAsync(string userId, Guid connectorId, CancellationToken ct)
    {
        var uc = await db.UserConnectors
            .Include(c => c.ServiceDefinition)
            .FirstOrDefaultAsync(c => c.UserId == userId && c.Id == connectorId, ct);
        if (uc?.ServiceDefinition is null) return null;
        var secret = await secrets.GetSecretAsync(UserConnectorService.SecretName(connectorId, userId), ct);
        var context = new ConnectorContext(connectorId, userId, uc.ConfigJson, secret, null);
        if (registry.TryGet(uc.ServiceDefinition.Platform, out var connector))
            context = context with { SecretJson = await tokens.RefreshIfExpiredAsync(connector, context, ct) };
        return (uc.ServiceDefinition.Platform, context);
    }

    private static string? Field(string? json, string name)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v)
                ? v.GetString() : null;
        }
        catch (JsonException) { return null; }
    }
}
