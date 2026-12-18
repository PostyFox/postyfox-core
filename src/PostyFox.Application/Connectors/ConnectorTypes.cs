using System.Text.RegularExpressions;
using PostyFox.Domain.Enums;

namespace PostyFox.Application.Connectors;

/// <summary>
/// Everything a PostyFox Connect browser client needs to hand a website session to a connector:
/// where the cookies live, where to send the user to log in, and which cookie names are required.
/// Declaring this server-side (rather than a bare capability flag) keeps site-specific knowledge out
/// of the extension, so a newly supported site needs no extension release.
/// </summary>
/// <param name="CookieNames">
/// Must all be present or pairing fails outright (<see cref="ConnectorCookiePairOutcome.InvalidCookies"/>).
/// Reserve this for cookies that exist whenever the user is logged in.
/// </param>
/// <param name="OptionalCookieNames">
/// Collected and stored when present, never required. For a value like a Cloudflare
/// <c>cf_clearance</c> token that only exists after the browser has solved a challenge recently:
/// gating pairing on it would break every user who hasn't been challenged lately.
/// </param>
public sealed record CookiePairingSpec(
    string SiteUrl,
    string LoginUrl,
    IReadOnlyList<string> CookieNames,
    IReadOnlyList<string> OptionalCookieNames);

/// <summary>
/// A risk the user must see before connecting a platform, e.g. that PostyFox posts through their
/// browser session and the site's terms may not allow it. <paramref name="Href"/> links to the
/// source for it (the site's terms); the link is shown only when both it and
/// <paramref name="LinkText"/> are set.
/// </summary>
public sealed record ConnectorWarning(string Text, string? Href = null, string? LinkText = null);

/// <summary>Describes a connector's capabilities and identity.</summary>
public sealed record ConnectorDescriptor(
    string Platform,
    string DisplayName,
    bool SupportsTitle,
    bool SupportsMedia,
    bool SupportsThreads,
    int? MaxContentLength,
    /// <summary>True when the connector exposes an interactive OAuth "connect" flow (see <see cref="IOAuthConnector"/>).</summary>
    bool SupportsOAuth = false,
    /// <summary>
    /// The platform's media constraints. Connectors that normalise media in-process (Discord,
    /// Telegram) declare one so images/video are resized to fit before upload; connectors delegated
    /// to the Node service normalise there and leave this null.
    /// </summary>
    MediaSpec? MediaSpec = null,
    /// <summary>
    /// Set when authentication is handed off from PostyFox Connect browser clients; carries the site
    /// and cookie names the client needs. Null for connectors that authenticate some other way.
    /// </summary>
    CookiePairingSpec? CookiePairing = null,
    /// <summary>True when authored content ratings can be represented by the platform.</summary>
    bool SupportsRating = false,
    /// <summary>True when delivery must include an explicit author-supplied content rating.</summary>
    bool RequiresRating = false,
    /// <summary>
    /// Field-descriptor JSON (same format as <see cref="Domain.Entities.ServiceDefinition.ConfigSchema"/>)
    /// for choices the platform takes <em>per submission</em> rather than per account: FurAffinity's
    /// category, species, gender and gallery folders. The compose form renders these per selected
    /// target; the values are stored on the <see cref="Domain.Entities.PostTarget"/> and applied over
    /// the connector's config at delivery. Null when the platform has no per-submission choices.
    /// </summary>
    string? PostOptionsSchema = null,
    /// <summary>
    /// True when a single connector login can fan out to several independently selectable delivery
    /// destinations (e.g. one Telegram MTProto login reaching many chats/channels): see
    /// <see cref="Domain.Entities.ConnectorDestination"/>. The compose UI then lets the author pick
    /// individual exposed destinations rather than the connector itself. False (the default) keeps
    /// the legacy 1:1 connector-to-destination behaviour every other platform uses.
    /// </summary>
    bool SupportsMultipleTargets = false,
    /// <summary>
    /// True when the platform has a native tags field/mechanism the connector sends tags through
    /// directly (Tumblr, FurAffinity). False means the platform has no such field: tags can only
    /// reach it by being woven into the body text, either at an author-placed <c>{tags}</c> template
    /// token or, failing that, appended to the end. The default (true) matches most platforms having
    /// been built with an assumed tags field; every connector explicitly declares this.
    /// </summary>
    bool SupportsTags = true,
    /// <summary>
    /// True when a delivery must include at least one tag (FurAffinity). Forces "include tags" on for
    /// every post to this platform: the compose UI cannot turn it off, and intake rejects a post
    /// with no tags for a target that requires them.
    /// </summary>
    bool RequiresTags = false,
    /// <summary>
    /// True when the platform can hide a post's body behind a click-to-reveal warning (Mastodon-style
    /// "content warning" / "CW", surfaced as <c>spoiler_text</c> by every Fediverse driver this app
    /// uses). Purely informational: drives the "Content warning" capability badge in the connector
    /// list; the actual per-submission text lives in <see cref="PostOptionsSchema"/> like FurAffinity's
    /// category/species/gender, so it is authored per post rather than assumed from the title.
    /// </summary>
    bool SupportsContentWarning = false,
    /// <summary>
    /// True when the connector can repost/reblog/boost one of its own already-delivered posts (see
    /// <see cref="IRepostConnector"/>). Drives whether post automation (issue #323) offers "repost
    /// after X hours" for this platform.
    /// </summary>
    bool SupportsRepost = false,
    /// <summary>
    /// True when the connector can delete one of its own already-delivered posts from the platform
    /// (see <see cref="IDeleteConnector"/>). Drives whether post automation (issue #323) offers
    /// "delete after X hours" for this platform.
    /// </summary>
    bool SupportsDelete = false,
    /// <summary>
    /// True when a delivery to this platform must include at least one media attachment (Instagram:
    /// the Content Publishing API has no text-only post type). Enforced the same way as
    /// <see cref="RequiresTags"/>: <c>PostIntakeService</c> rejects a target with no media attached
    /// at intake, and the compose form surfaces it before the post is even queued.
    /// </summary>
    bool RequiresMedia = false,
    /// <summary>
    /// True when a post with no media is delivered as a text-only post (FurAffinity journals). Such a
    /// post is exempt from <see cref="RequiresTags"/> and <see cref="RequiresRating"/>, which then
    /// apply only when media is attached.
    /// </summary>
    bool SupportsTextOnly = false,
    /// <summary>Risk shown to the user in the connect UI before they connect (see <see cref="ConnectorWarning"/>). Null for none.</summary>
    ConnectorWarning? Warning = null,
    /// <summary>
    /// The fewest tags a delivery must carry when <see cref="RequiresTags"/> applies (Artconomy rejects a
    /// submission with fewer than five). Null means one. Enforced alongside <see cref="RequiresTags"/>,
    /// with the same text-only exemption: <c>PostIntakeService</c> rejects a short tag list at intake,
    /// and the compose form surfaces it before the post is queued.
    /// </summary>
    int? MinTags = null,
    /// <summary>
    /// Connectors on the same network can repost each other's posts from another account (all
    /// Fediverse platforms share one). Null when a repost can only come from the account that posted.
    /// </summary>
    string? RepostNetwork = null,
    /// <summary>
    /// False when this connector can repost another account's post only on its own platform, not from
    /// any public link on its <see cref="RepostNetwork"/> (Studiofed boosts only posts its server holds).
    /// Such a connector is offered as a reposter only for targets on the same platform.
    /// </summary>
    bool RepostsByUrl = true,
    /// <summary>
    /// How many hours after delivery the comment poller keeps reading comments on this platform's
    /// posts (see <see cref="ICommentsConnector"/>). Null when it doesn't read them.
    /// </summary>
    int? CommentWatchHours = null)
{
    /// <summary>True when authentication is handed off from PostyFox Connect browser clients.</summary>
    public bool SupportsCookiePairing => CookiePairing is not null;

    /// <summary>The fewest tags a delivery needs when tags are required: <see cref="MinTags"/>, or one.</summary>
    public int RequiredTagCount => RequiresTags ? Math.Max(MinTags ?? 1, 1) : 0;
}

/// <summary>
/// Optional capability for connectors that can repost/reblog/boost one of their own
/// already-delivered posts (see <see cref="ConnectorDescriptor.SupportsRepost"/>). Used by post
/// automation (issue #323): "repost after X hours".
/// </summary>
public interface IRepostConnector
{
    /// <param name="sourceUrl">
    /// Set when the post belongs to another account (see <see cref="ConnectorDescriptor.RepostNetwork"/>):
    /// its public link, for platforms that must look the post up first.
    /// </param>
    Task<DeliveryResult> RepostAsync(ConnectorContext context, string externalId, string? sourceUrl = null, CancellationToken ct = default);
}

/// <summary>
/// Optional capability for connectors that can delete one of their own already-delivered posts from
/// the platform (see <see cref="ConnectorDescriptor.SupportsDelete"/>). Used by post automation
/// (issue #323): "delete after X hours".
/// </summary>
public interface IDeleteConnector
{
    Task<bool> DeleteRemoteAsync(ConnectorContext context, string externalId, CancellationToken ct = default);
}

/// <summary>
/// Optional capability for connectors that can read the comments on their own delivered posts (see
/// <see cref="ConnectorDescriptor.CommentWatchHours"/>). Takes every due post of one account at once,
/// so the account is signed in once and a rate limit stops the rest of the batch.
/// </summary>
public interface ICommentsConnector
{
    Task<CommentsBatchResult> FetchCommentsAsync(ConnectorContext context, IReadOnlyList<CommentsRequest> posts, CancellationToken ct = default);
}

/// <summary>One delivered post to read comments for: its stored external id and link.</summary>
public sealed record CommentsRequest(string ExternalId, string? ExternalUrl);

/// <summary>A comment as a connector reports it. <see cref="Text"/> is plain text.</summary>
public sealed record RemoteComment(string Id, string AuthorName, string? AuthorUrl, string Text, string? Url, DateTimeOffset? PostedAt);

/// <summary>
/// The comments for one requested post. <see cref="Gone"/>: the post no longer exists, so stop
/// watching it. <see cref="Error"/>: this read failed; the next poll tries again.
/// </summary>
public sealed record PostComments(string ExternalId, IReadOnlyList<RemoteComment> Comments, bool Gone = false, string? Error = null);

/// <summary>
/// Results for the posts the connector reached, in request order. When the platform rate-limited the
/// account, <see cref="RateLimited"/> is set and the posts it didn't reach are missing from
/// <see cref="Posts"/>; <see cref="RetryAfter"/> is the platform's own wait, when it gave one.
/// <see cref="Error"/> fails the whole batch (no posts read).
/// </summary>
public sealed record CommentsBatchResult(
    IReadOnlyList<PostComments> Posts,
    bool RateLimited = false,
    TimeSpan? RetryAfter = null,
    string? Error = null);

/// <summary>
/// Optional capability for connectors whose access token needs periodic renewal ahead of a hard
/// expiry (Instagram's long-lived token: refreshable once ≥24h old, must be refreshed within 60
/// days or the connector stops working). Driven by a background sweeper
/// (<c>ConnectorTokenRefreshSweeper</c> in PostyFox.Infrastructure), not user-initiated.
/// </summary>
public interface IRefreshableConnector
{
    /// <summary>Refreshes the stored token; returns the new secret JSON to persist, or null if the
    /// refresh failed (the caller leaves the existing secret in place and the user must reconnect).</summary>
    Task<string?> RefreshTokenAsync(ConnectorContext context, CancellationToken ct = default);
}

/// <summary>Result of beginning an OAuth authorisation for a connector.</summary>
public sealed record OAuthStart(string AuthorizeUrl, string RequestToken, string RequestTokenSecret);

/// <summary>
/// Optional capability for connectors that support an interactive OAuth flow (e.g. Tumblr's
/// OAuth 1.0a). The token exchange itself lives in the connector implementation; core orchestrates
/// the browser redirect, correlates the callback, and persists the resulting secret.
/// </summary>
public interface IOAuthConnector
{
    /// <summary>
    /// Begins authorisation; returns the provider URL to send the user to + the request token pair.
    /// <paramref name="configJson"/> carries the connector's non-secret config for providers whose
    /// authorisation is instance-scoped (e.g. Fediverse instance URL); OAuth1 providers ignore it.
    /// </summary>
    Task<OAuthStart?> StartAuthorizationAsync(string callbackUrl, string? configJson, CancellationToken ct = default);

    /// <summary>
    /// Completes authorisation after the user returns; returns the secret JSON to persist.
    /// <paramref name="issuer"/> is the callback's <c>iss</c> parameter (RFC 9207), which atproto requires.
    /// </summary>
    Task<string?> CompleteAuthorizationAsync(string requestToken, string requestTokenSecret, string verifier, string? issuer = null, CancellationToken ct = default);
}

/// <summary>
/// A connector whose OAuth flow needs public documents on the web: atproto authorisation servers fetch
/// the client metadata (the client_id is its URL) and the JWKS that verifies the client's signatures.
/// </summary>
public interface IOAuthClientDocuments
{
    /// <summary>Returns the document as JSON, or null if the connector has none by that name.</summary>
    Task<string?> GetOAuthClientDocumentAsync(string document, CancellationToken ct = default);
}

/// <summary>A destination within a connected account (a Telegram chat, Tumblr blog, etc.).</summary>
public sealed record ConnectorTarget(string Id, string Name);

/// <summary>
/// Live, per-connector-instance limits. Fediverse instances each configure their own caps, so these
/// are read from the instance rather than assumed per platform. Null means "not reported".
/// <see cref="ImageSizeLimit"/> / <see cref="VideoSizeLimit"/> are in bytes;
/// <see cref="ImageMaxWidth"/>/<see cref="ImageMaxHeight"/>/<see cref="VideoMaxWidth"/>/
/// <see cref="VideoMaxHeight"/> are in pixels. A file within the byte cap can still exceed the
/// dimension cap (a small, high-resolution image) and get resized regardless — both must be checked.
/// <see cref="ImageMinAspectRatio"/>/<see cref="ImageMaxAspectRatio"/> are width ÷ height bounds the
/// platform rejects images outside of (issue #39); null means no bound.
/// </summary>
public sealed record ConnectorLimits(
    int? MaxContentLength,
    int? MaxMediaAttachments,
    IReadOnlyList<string>? SupportedMimeTypes = null,
    long? ImageSizeLimit = null,
    long? VideoSizeLimit = null,
    int? ImageMaxWidth = null,
    int? ImageMaxHeight = null,
    int? VideoMaxWidth = null,
    int? VideoMaxHeight = null,
    double? ImageMinAspectRatio = null,
    double? ImageMaxAspectRatio = null);

/// <summary>
/// Optional capability for connectors that can report live per-instance limits (e.g. Fediverse
/// character/attachment caps from the instance config). Connectors without it fall back to the
/// static <see cref="ConnectorDescriptor.MaxContentLength"/>.
/// </summary>
public interface ILimitsConnector
{
    Task<ConnectorLimits?> GetLimitsAsync(ConnectorContext context, CancellationToken ct = default);
}

/// <summary>Authentication state for a user's connector.</summary>
public sealed record AuthState(bool IsAuthenticated, string? Detail = null);

/// <summary>Content rendered for a specific platform, ready to deliver.</summary>
public sealed record RenderedPost(
    string? Title,
    string Body,
    IReadOnlyList<string> Tags,
    IReadOnlyList<MediaRef> Media,
    ContentRating? Rating = null,
    /// <summary>
    /// How many tags were dropped from an inline <c>#hashtag</c> interpolation (see
    /// <see cref="ConnectorDescriptor.SupportsTags"/> = false) to keep the rendered body within the
    /// platform's <see cref="ConnectorDescriptor.MaxContentLength"/>. Always 0 for platforms with a
    /// native tags field, or when no trimming was needed.
    /// </summary>
    int TagsOmitted = 0,
    /// <summary>
    /// The rest of a thread split from an over-long body (see <see cref="RenderRequest.SplitIntoThread"/>),
    /// each posted as a reply to the one before. <see cref="Body"/> is the first post. Null for a single post.
    /// </summary>
    IReadOnlyList<string>? Replies = null);

/// <summary>
/// Reference to a stored media object (carried on the post / in the manifest and passed to
/// connectors). Connectors fetch the bytes from the object store themselves; media is never
/// shipped inline. <see cref="Alt"/> is optional accessibility text used where platforms support it.
/// <see cref="IsDefault"/> marks the author's chosen "primary" image when a post carries several:
/// platforms limited to a single attachment (FurAffinity) submit this one instead of rejecting a
/// multi-image post; platforms that accept multiple images ignore the flag and send everything.
/// <see cref="Framing"/> is the author's choice for fitting a still image into a platform's accepted
/// aspect-ratio range (issue #39); null means no choice was made. <see cref="FocalPoint"/> is the spot
/// platforms that crop previews themselves (Fediverse) should keep in view; null means their default.
/// </summary>
public sealed record MediaRef(string Container, string Key, string ContentType, string? Alt = null, bool IsDefault = false, MediaFraming? Framing = null, FocalPoint? FocalPoint = null);

/// <summary>A point on an image as fractions (0..1) of the auto-oriented image, origin top-left.</summary>
public sealed record FocalPoint(double X, double Y);

/// <summary>How an image outside a platform's accepted aspect-ratio range is brought within it.</summary>
public enum MediaFramingMode
{
    /// <summary>Extend the canvas on the short sides with <see cref="MediaFraming.Background"/>.</summary>
    Pad = 0,
    /// <summary>Cut the image down to <see cref="MediaFraming.Crop"/>.</summary>
    Crop = 1,
}

/// <summary>A crop rectangle as fractions (0..1) of the auto-oriented image, origin top-left.</summary>
public sealed record CropRegion(double X, double Y, double Width, double Height);

/// <summary>
/// The author's framing choice for one image (issue #39). It is applied only on platforms whose
/// spec declares an aspect-ratio range the image falls outside, or that recrop images to a shared
/// shape (Instagram carousels); elsewhere the image is sent as-is.
/// <see cref="Background"/> is a "#rrggbb" padding colour, or null for transparent (which becomes
/// white where the output format has no alpha). <see cref="Crop"/> is required for
/// <see cref="MediaFramingMode.Crop"/>. <see cref="AspectRatio"/> is the width ÷ height the author
/// chose: padding extends to it, or to the nearest accepted shape when null. A crop region already has it.
/// </summary>
public sealed record MediaFraming(MediaFramingMode Mode, string? Background = null, CropRegion? Crop = null, double? AspectRatio = null);

/// <summary>Media bytes resolved from the object store by a connector at delivery time.</summary>
/// <remarks>
/// <see cref="Width"/>, <see cref="Height"/> and <see cref="DurationSeconds"/> are set for video once
/// probed during normalisation (Telegram needs them to send a playable video), and null otherwise.
/// <see cref="Framing"/> is carried over from the <see cref="MediaRef"/> for the image normaliser.
/// </remarks>
public sealed record MediaContent(
    string FileName, string ContentType, byte[] Data, string? Alt = null,
    int? Width = null, int? Height = null, double? DurationSeconds = null, MediaFraming? Framing = null);

public static class MediaContainers
{
    public const string Media = "media";

    /// <summary>
    /// Normalised copies connectors-node stages for platforms that fetch media by URL (Instagram).
    /// Served anonymously by GET /api/media/staged/{key}; connectors-node deletes them after delivery.
    /// </summary>
    public const string Staging = "instagram-staging";
}

public static partial class MediaRefValidation
{
    /// <summary>True when a <see cref="MediaRef"/> points at an object this user actually owns.</summary>
    public static bool IsOwnedBy(this MediaRef media, string userId) =>
        media.Container == MediaContainers.Media && media.Key.StartsWith($"{userId}/", StringComparison.Ordinal)
        && !media.Key.Split('/').Contains("..");

    /// <summary>True when <see cref="MediaRef.Framing"/> is absent or well-formed.</summary>
    public static bool HasValidFraming(this MediaRef media) => media.Framing switch
    {
        null => true,
        { AspectRatio: < 0.01 or > 100 } => false,
        { Mode: MediaFramingMode.Pad, Background: var bg } => bg is null || HexColour().IsMatch(bg),
        { Mode: MediaFramingMode.Crop, Crop: { } c } =>
            c.X >= 0 && c.Y >= 0 && c.Width > 0 && c.Height > 0 && c.X + c.Width <= 1.0001 && c.Y + c.Height <= 1.0001,
        _ => false,
    };

    /// <summary>True when <see cref="MediaRef.FocalPoint"/> is absent or inside the image.</summary>
    public static bool HasValidFocalPoint(this MediaRef media) =>
        media.FocalPoint is null or { X: >= 0 and <= 1, Y: >= 0 and <= 1 };

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexColour();
}

/// <summary>
/// Outcome of a delivery attempt. <paramref name="Retryable"/> is false when the platform rejected the
/// content itself, so sending it again can't succeed.
/// </summary>
public sealed record DeliveryResult(bool Success, string? ExternalId, string? ExternalUrl, string? Error, bool Retryable = true)
{
    public static DeliveryResult Ok(string? externalId, string? externalUrl = null) => new(true, externalId, externalUrl, null);
    public static DeliveryResult Fail(string error, bool retryable = true) => new(false, null, null, error, retryable);
}

/// <summary>
/// Runtime context handed to a connector: the resolved non-secret config and the resolved
/// secret config for the user's connector instance.
/// </summary>
public sealed record ConnectorContext(
    Guid ConnectorId,
    string UserId,
    string ConfigJson,
    string? SecretJson,
    string? TargetId);
