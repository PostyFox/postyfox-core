using PostyFox.Application.Connectors;
using PostyFox.Domain.Enums;

namespace PostyFox.Application.Dtos;

public sealed record ApiKeyDto(Guid Id, string Prefix, string? Name, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);

/// <summary>Returned once at creation; the plaintext key is never retrievable again.</summary>
public sealed record ApiKeyCreatedDto(Guid Id, string ApiKey, string Prefix);

// ---------------------------------------------------------------------------
// Account delegation (issue #409: invite other users to manage your account)
// ---------------------------------------------------------------------------

/// <summary>An invite the current user sent, or one addressed to them awaiting acceptance.</summary>
public sealed record AccountInviteDto(
    Guid Id,
    string OwnerEmail,
    string InviteeEmail,
    InviteStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AcceptedAt,
    bool IsExpired);

/// <summary>An account the current user can act as: themselves, or an owner who's granted them access.</summary>
public sealed record AccountAccessDto(string UserId, string? Email, bool IsSelf);

/// <summary>A member with delegated access to the current user's (owner's) account.</summary>
public sealed record AccountMemberDto(string MemberUserId, string MemberEmail, DateTimeOffset CreatedAt);

public sealed record ServiceDefinitionDto(
    string Id,
    string Name,
    bool Enabled,
    string ConfigSchema,
    string? SecureConfigSchema,
    string Platform,
    bool SupportsTitle,
    bool SupportsMedia,
    bool SupportsThreads,
    int? MaxContentLength,
    bool SupportsOAuth,
    bool SupportsCookiePairing,
    bool SupportsRating,
    bool RequiresRating,
    /// <summary>True when the platform has a native tags field (see <see cref="Connectors.ConnectorDescriptor.SupportsTags"/>).</summary>
    bool SupportsTags,
    /// <summary>True when a delivery to this platform must include at least one tag.</summary>
    bool RequiresTags,
    /// <summary>
    /// Field descriptors for choices this platform takes per submission rather than per account (see
    /// <see cref="Connectors.ConnectorDescriptor.PostOptionsSchema"/>). Same format as
    /// <see cref="ConfigSchema"/>; null when the platform has none. Rendered by the compose form once
    /// per selected target, and submitted as <see cref="CreatePostRequest.TargetOptions"/>.
    /// </summary>
    string? PostOptionsSchema,
    /// <summary>
    /// True when one connector login can fan out to several independently selectable delivery
    /// destinations (see <see cref="Connectors.ConnectorDescriptor.SupportsMultipleTargets"/>). The
    /// compose UI lists each of the connector's exposed <c>ConnectorDestination</c>s as its own
    /// selectable target instead of the connector itself.
    /// </summary>
    bool SupportsMultipleTargets = false,
    /// <summary>
    /// True when the platform supports a click-to-reveal content warning (see
    /// <see cref="Connectors.ConnectorDescriptor.SupportsContentWarning"/>). Drives the "Content
    /// warning" capability badge; the field itself (when present) travels in <see cref="PostOptionsSchema"/>.
    /// </summary>
    bool SupportsContentWarning = false,
    /// <summary>True when the platform can repost/reblog/boost an already-delivered post (see <see cref="Connectors.ConnectorDescriptor.SupportsRepost"/>).</summary>
    bool SupportsRepost = false,
    /// <summary>True when the platform can delete an already-delivered post (see <see cref="Connectors.ConnectorDescriptor.SupportsDelete"/>).</summary>
    bool SupportsDelete = false,
    /// <summary>True when a delivery to this platform must include at least one media attachment (see <see cref="Connectors.ConnectorDescriptor.RequiresMedia"/>).</summary>
    bool RequiresMedia = false,
    /// <summary>True when a post with no media is delivered as text-only, exempt from required tags and rating (see <see cref="Connectors.ConnectorDescriptor.SupportsTextOnly"/>).</summary>
    bool SupportsTextOnly = false,
    /// <summary>Risk to show the user before they connect (see <see cref="Connectors.ConnectorDescriptor.Warning"/>); null for none.</summary>
    Connectors.ConnectorWarning? Warning = null,
    /// <summary>
    /// The fewest tags a delivery needs when <see cref="RequiresTags"/> applies (see
    /// <see cref="Connectors.ConnectorDescriptor.MinTags"/>); 0 when tags aren't required.
    /// </summary>
    int MinTags = 0,
    /// <summary>See <see cref="Connectors.ConnectorDescriptor.RepostNetwork"/>.</summary>
    string? RepostNetwork = null,
    /// <summary>See <see cref="Connectors.ConnectorDescriptor.RepostsByUrl"/>.</summary>
    bool RepostsByUrl = true,
    /// <summary>
    /// How long after delivery comments are read back (see
    /// <see cref="Connectors.ConnectorDescriptor.CommentWatchHours"/>); null when they aren't.
    /// </summary>
    int? CommentWatchHours = null);

public sealed record UserConnectorDto(
    Guid Id, string ServiceDefinitionId, string Platform, string DisplayName, string ConfigJson, bool Enabled,
    /// <summary>
    /// This connector's default "include tags" value for a new post target (see
    /// <see cref="Domain.Entities.UserConnector.DefaultIncludeTags"/>), pre-filling the compose form's
    /// per-target toggle unless the author overrides it for that post.
    /// </summary>
    bool DefaultIncludeTags = true,
    /// <summary>See <see cref="Domain.Entities.UserConnector.DefaultRating"/>.</summary>
    ContentRating? DefaultRating = null,
    /// <summary>See <see cref="Domain.Entities.UserConnector.CredentialSource"/>.</summary>
    CredentialSource? CredentialSource = null);

/// <summary>
/// A destination the user has chosen to expose for posting under one connector login (e.g. one
/// Telegram chat/channel reachable from a single MTProto login). See
/// <see cref="Domain.Entities.ConnectorDestination"/>.
/// </summary>
public sealed record ConnectorDestinationDto(Guid Id, Guid ConnectorId, string ExternalId, string Name);

/// <summary>
/// A <see cref="ConnectorDestinationDto"/> flattened with its owning connector's identity, for the
/// "every destination across every connector" listing the compose form uses to build its full set
/// of selectable delivery targets.
/// </summary>
public sealed record ConnectorDestinationSummaryDto(
    Guid Id,
    Guid ConnectorId,
    string Platform,
    string ConnectorDisplayName,
    string ExternalId,
    string Name);

/// <summary>One destination to expose, as chosen from a connector's live <c>ListTargetsAsync</c> results.</summary>
public sealed record ConnectorDestinationInput(string ExternalId, string Name);

/// <summary>
/// Replaces the full set of destinations exposed for a connector (add/update/remove in one call).
/// Simpler for the client than issuing individual add/remove requests as checkboxes are toggled.
/// </summary>
public sealed record SetConnectorDestinationsRequest(IReadOnlyList<ConnectorDestinationInput> Destinations);

/// <summary>
/// A site the signed-in user can hand a browser session to. One entry per cookie-pairing platform:
/// <see cref="ConnectorId"/> names the connector to update, or is null when the user has none yet
/// (pairing then creates one). The cookie details let a browser client read the right cookies and
/// point the user at the right login page without hard-coding either.
/// </summary>
public sealed record CookiePairingTargetDto(
    Guid? ConnectorId,
    string ServiceDefinitionId,
    string Platform,
    string DisplayName,
    string SiteUrl,
    string LoginUrl,
    IReadOnlyList<string> CookieNames,
    /// <summary>Collected and stored when present; pairing does not fail without them. See <see cref="Connectors.CookiePairingSpec.OptionalCookieNames"/>.</summary>
    IReadOnlyList<string> OptionalCookieNames);

public sealed record UserConnectorUpsertRequest(
    Guid? Id,
    string ServiceDefinitionId,
    string DisplayName,
    string ConfigJson,
    string? SecureConfigJson,
    bool Enabled,
    /// <summary>See <see cref="UserConnectorDto.DefaultIncludeTags"/>.</summary>
    bool DefaultIncludeTags = true,
    /// <summary>See <see cref="UserConnectorDto.DefaultRating"/>.</summary>
    ContentRating? DefaultRating = null);

public sealed record TemplateDto(Guid Id, string Title, string MarkdownBody);
public sealed record TemplateUpsertRequest(Guid? Id, string Title, string MarkdownBody);

/// <summary>A named, reusable set of post tags (see <see cref="Domain.Entities.TagPreset"/>).</summary>
public sealed record TagPresetDto(Guid Id, string Name, IReadOnlyList<string> Tags);
public sealed record TagPresetUpsertRequest(Guid? Id, string Name, IReadOnlyList<string> Tags);

/// <summary>
/// A reusable, named text snippet (see <see cref="Domain.Entities.TextTemplate"/>), referenced inline
/// in a post's title/description as <c>{{tt:Name}}</c> and resolved per delivery target: the entry in
/// <see cref="ConnectorValues"/> for that target's connector, falling back to <see cref="DefaultValue"/>,
/// falling back to an empty string. <c>{{tt:...}}</c> substitution runs exactly once, so a resolved
/// value can never reference another text template (no cycles); it is otherwise spliced into the post
/// like any other author text, so it still passes through ordinary <c>{variable}</c> substitution and
/// platform formatting.
/// </summary>
public sealed record TextTemplateDto(
    Guid Id,
    string Name,
    string DefaultValue,
    /// <summary>Per-connector override values, keyed by <see cref="Domain.Entities.UserConnector"/> id.</summary>
    IReadOnlyDictionary<Guid, string> ConnectorValues);

public sealed record TextTemplateUpsertRequest(
    Guid? Id,
    string Name,
    string DefaultValue,
    IReadOnlyDictionary<Guid, string> ConnectorValues);

public sealed record UserSettingsDto(bool IncludeAdvertisingLine, bool UseGravatar);

public sealed record UserSettingsUpdateRequest(bool IncludeAdvertisingLine, bool UseGravatar = false);

public sealed record TermsDto(int Version, string Content, DateTimeOffset PublishedAt);

/// <summary>
/// <see cref="Current"/> is null when no terms are in force. <see cref="OwnerAccepted"/> covers the
/// account being acted as (issue #409) and equals <see cref="Accepted"/> when acting as yourself.
/// </summary>
public sealed record TermsStatusDto(TermsDto? Current, bool Accepted, bool OwnerAccepted);

public sealed record CreatePostRequest(
    /// <summary>
    /// Ids of the destinations to deliver to. Each entry is either a <see cref="Domain.Entities.UserConnector"/> id
    /// (the legacy 1:1 behaviour: the connector's own configured destination is used), or a
    /// <see cref="ConnectorDestinationDto"/> id for a connector that declares
    /// <see cref="Connectors.ConnectorDescriptor.SupportsMultipleTargets"/> (Telegram), in which case
    /// delivery goes to that specific exposed chat/channel rather than the connector's default.
    /// </summary>
    IReadOnlyList<Guid> Targets,
    string? Title,
    string? Description,
    string? HtmlDescription,
    IReadOnlyList<string>? Tags,
    IReadOnlyList<MediaRef>? Media,
    Guid? TemplateId,
    IReadOnlyDictionary<string, string>? Variables,
    DateTimeOffset? PostAt,
    /// <summary>
    /// Per-submission platform choices, keyed by the same id used in <see cref="Targets"/>:
    /// FurAffinity's category, species, gender and folders. Validated against that platform's
    /// <see cref="ServiceDefinitionDto.PostOptionsSchema"/>; anything it does not declare is dropped.
    /// Entries for connectors outside <see cref="Targets"/> are ignored.
    /// </summary>
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>>? TargetOptions = null,
    /// <summary>
    /// Per-target "include tags" choice, keyed by the same id used in <see cref="Targets"/>. Absent
    /// entries fall back to the connector's own <see cref="UserConnectorDto.DefaultIncludeTags"/>.
    /// Ignored (forced true) for a target whose platform declares
    /// <see cref="Connectors.ConnectorDescriptor.RequiresTags"/>.
    /// </summary>
    IReadOnlyDictionary<Guid, bool>? TargetIncludeTags = null,
    /// <summary>
    /// Per-target content rating, keyed by the same id used in <see cref="Targets"/>, on platforms
    /// that can represent one (<see cref="ServiceDefinitionDto.SupportsRating"/>). Unlike
    /// <see cref="TargetIncludeTags"/> this is stored exactly as sent: intake applies no fallback to
    /// the connector's own <see cref="UserConnectorDto.DefaultRating"/> itself, so a caller that wants
    /// that default persisted (the compose form does) must resolve and send it explicitly. An absent
    /// entry means "no rating for this target". Entries for connectors outside <see cref="Targets"/>
    /// are ignored.
    /// </summary>
    IReadOnlyDictionary<Guid, ContentRating>? TargetRating = null,
    /// <summary>
    /// Post-delivery automation rules per target (issue #323), keyed by the same id used in
    /// <see cref="Targets"/>: repost/reblog or delete a delivered target after an author-chosen
    /// delay. Rejected with <see cref="Connectors.ConnectorValidationException"/> if the target's
    /// platform doesn't declare the requested action (<see cref="ServiceDefinitionDto.SupportsRepost"/>/
    /// <see cref="ServiceDefinitionDto.SupportsDelete"/>). Entries for connectors outside
    /// <see cref="Targets"/> are ignored.
    /// </summary>
    IReadOnlyDictionary<Guid, IReadOnlyList<AutomationRequest>>? TargetAutomations = null,
    /// <summary>
    /// True to save this as a draft instead of submitting it: no targets are resolved/validated and
    /// nothing is enqueued for delivery. <see cref="Targets"/> and <see cref="TargetOptions"/> are
    /// still stored as-authored so the draft can be edited and eventually published. Also the request
    /// body accepted by the draft update endpoint (which ignores this flag: a post's draft status
    /// only changes via publish).
    /// </summary>
    bool IsDraft = false,
    /// <summary>A sequence (issue #36) whose steps are attached to the post as follow-ups once it is submitted.</summary>
    Guid? SequenceId = null);

public sealed record CreatePostResponse(Guid PostId, PostRootStatus RootStatus);

/// <summary>
/// One "do X after Y hours" automation rule requested for a target (issue #323): repost/reblog it,
/// or delete it from the platform, once it's been delivered that long.
/// </summary>
/// <param name="ByConnectorId">
/// Repost from another of the user's connectors on the same <see cref="Connectors.ConnectorDescriptor.RepostNetwork"/>
/// instead of the target's own. Repost only.
/// </param>
public sealed record AutomationRequest(AutomationAction Action, double DelayHours, Guid? ByConnectorId = null);

/// <summary>A requested automation rule and its current state (see <see cref="Domain.Entities.PostTargetAutomation"/>).</summary>
public sealed record PostTargetAutomationDto(
    Guid Id,
    AutomationAction Action,
    double DelayHours,
    /// <summary>When this becomes due; null until the target it's attached to actually delivers.</summary>
    DateTimeOffset? DueAt,
    AutomationStatus Status,
    string? Error,
    DateTimeOffset? ExecutedAt,
    /// <summary>The connector reposting from another account, or null for the target's own.</summary>
    Guid? ByConnectorId = null);

/// <summary>One follow-up step (issue #36). Delay and repeats count from the parent post's delivery.</summary>
public sealed record SequenceStep(
    SequenceStepAction Action,
    double DelayHours,
    string? Title = null,
    /// <summary>Post steps: the bodies to use, one per run, in rotation.</summary>
    IReadOnlyList<string>? Bodies = null,
    /// <summary>Post steps: empty means the parent's tags.</summary>
    IReadOnlyList<string>? Tags = null,
    /// <summary>Post steps: empty means the parent's targets.</summary>
    IReadOnlyList<Guid>? Targets = null,
    /// <summary>Post steps: attach a copy of the parent's media.</summary>
    bool IncludeParentMedia = false,
    /// <summary>Hours between runs. Null runs once.</summary>
    double? RepeatHours = null,
    /// <summary>Stop after this many runs. Null means no limit.</summary>
    int? MaxRuns = null,
    /// <summary>No runs after this time. Null means no limit.</summary>
    DateTimeOffset? EndAt = null);

/// <summary>A reusable set of follow-up steps (see <see cref="Domain.Entities.Sequence"/>).</summary>
public sealed record SequenceDto(Guid Id, string Name, IReadOnlyList<SequenceStep> Steps);
public sealed record SequenceUpsertRequest(Guid? Id, string Name, IReadOnlyList<SequenceStep> Steps);

/// <summary>Attaches follow-ups to a post: a saved sequence's steps, or a single step.</summary>
/// <summary>A new title for a finished post. Only PostyFox's record changes, not what was posted.</summary>
public sealed record RenamePostRequest(string? Title);

public sealed record AddFollowUpsRequest(Guid? SequenceId = null, SequenceStep? Step = null);

/// <summary>A follow-up attached to a post and its current state.</summary>
public sealed record PostFollowUpDto(
    Guid Id, SequenceStep Step, FollowUpStatus Status, DateTimeOffset? NextRunAt, int RunCount, Guid? LastPostId, string? Error);

/// <summary>Outcome of an action restricted to draft posts (edit/publish).</summary>
public enum DraftActionOutcome
{
    /// <summary>No such post for this user.</summary>
    NotFound,
    /// <summary>Post exists but is no longer a draft (already published).</summary>
    NotADraft,
    /// <summary>Publish only: the draft's stored target selection resolved to nothing postable.</summary>
    NoValidTargets,
    Success
}

/// <summary>Result of publishing a draft: the outcome, and the resulting post/status when successful.</summary>
public sealed record PublishDraftResult(DraftActionOutcome Outcome, CreatePostResponse? Response);

public sealed record PostTargetStatusDto(
    Guid TargetId, string Platform, TargetStatus Status, string? ExternalId, string? ExternalUrl, string? Error, int Attempts,
    /// <summary>Whether tags were included for this target.</summary>
    bool IncludeTags = true,
    /// <summary>
    /// How many tags were dropped to keep an inline hashtag interpolation under the platform's
    /// character limit (see <see cref="Connectors.RenderedPost.TagsOmitted"/>); 0 once rendered
    /// unless trimming was needed, or if generation hasn't happened yet.
    /// </summary>
    int TagsOmitted = 0,
    /// <summary>The content rating actually stored for this target (see <see cref="Domain.Entities.PostTarget.Rating"/>).</summary>
    ContentRating? Rating = null,
    /// <summary>This target's post-delivery automation rules (issue #323), if any.</summary>
    IReadOnlyList<PostTargetAutomationDto>? Automations = null,
    /// <summary>Comments read back from the platform, oldest first.</summary>
    IReadOnlyList<PostTargetCommentDto>? Comments = null,
    /// <summary>When comments are next checked; null when they aren't (or are no longer) watched.</summary>
    DateTimeOffset? CommentsNextPollAt = null,
    /// <summary>Why the last comment check failed, if it did.</summary>
    string? CommentsError = null);

/// <summary>A comment someone left on a delivered target (see <see cref="Domain.Entities.PostTargetComment"/>).</summary>
public sealed record PostTargetCommentDto(Guid Id, string AuthorName, string? AuthorUrl, string Text, string? Url, DateTimeOffset? PostedAt);

/// <summary>A page of the comments across all of a user's posts, most recently fetched first.</summary>
public sealed record CommentInboxDto(
    IReadOnlyList<CommentInboxItemDto> Items,
    /// <summary>How many comments match the filters, across every page.</summary>
    int Total,
    /// <summary>Comments fetched after this are unread; null when the caller has never marked any read.</summary>
    DateTimeOffset? ViewedAt,
    /// <summary>The newest fetch time regardless of filters: what to send to mark everything read.</summary>
    DateTimeOffset? NewestFetchedAt,
    /// <summary>Every platform with comments, regardless of filters.</summary>
    IReadOnlyList<string> Platforms,
    /// <summary>Every post with comments, regardless of filters.</summary>
    IReadOnlyList<CommentedPostDto> Posts);

public sealed record CommentInboxItemDto(
    Guid Id, Guid PostId, string PostTitle, string Platform, string AuthorName, string? AuthorUrl, string Text, string? Url,
    DateTimeOffset? PostedAt, DateTimeOffset FetchedAt);

public sealed record CommentedPostDto(Guid PostId, string Title);

public sealed record UnreadCommentsDto(int Count);

/// <summary>Body of <c>POST /api/posts/comments/viewed</c>.</summary>
public sealed record MarkCommentsViewedRequest(DateTimeOffset UpTo);

public sealed record PostStatusDto(Guid PostId, PostRootStatus RootStatus, IReadOnlyList<PostTargetStatusDto> Targets,
    Guid? ParentPostId = null,
    IReadOnlyList<PostFollowUpDto>? FollowUps = null,
    string? Title = null,
    /// <summary>Nothing of this post has started going out, so it can be edited (replaced).</summary>
    bool CanEdit = false);

/// <summary>The user-authored content of a post, shaped to re-seed the compose form ("post again").</summary>
public sealed record PostContentDto(
    string? Title,
    string? Description,
    string? HtmlDescription,
    IReadOnlyList<string> Tags,
    IReadOnlyList<MediaRef> Media,
    Guid? TemplateId,
    IReadOnlyDictionary<string, string> Variables,
    IReadOnlyList<Guid> ConnectorIds,
    DateTimeOffset? PostAt,
    /// <summary>
    /// The per-submission platform choices this post was created with, keyed by connector id, so
    /// "post again" re-seeds them rather than silently reverting to platform defaults.
    /// </summary>
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string>> TargetOptions,
    /// <summary>The per-target "include tags" choices this post was created with, keyed by connector id.</summary>
    IReadOnlyDictionary<Guid, bool> TargetIncludeTags,
    /// <summary>The per-target content ratings this post was created with, keyed by connector id.</summary>
    IReadOnlyDictionary<Guid, ContentRating> TargetRating,
    /// <summary>The per-target automation rules (issue #323) this post was created with, keyed by connector id.</summary>
    IReadOnlyDictionary<Guid, IReadOnlyList<AutomationRequest>> TargetAutomations,
    /// <summary>A draft's chosen sequence (issue #36).</summary>
    Guid? SequenceId = null);

/// <summary>Lightweight row for the post list / activity view (no per-target detail).</summary>
public sealed record PostSummaryDto(
    Guid PostId,
    PostRootStatus RootStatus,
    string Title,
    IReadOnlyList<string> Platforms,
    int TargetCount,
    int DeliveredCount,
    int FailedCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? PostAt,
    /// <summary>How many of this post's automation rules (issue #323) are still pending, for a small "reposts/deletes in Xh" indicator.</summary>
    int PendingAutomationCount = 0,
    /// <summary>This post's pending automation rules with when each should run, for the calendar view.</summary>
    IReadOnlyList<PendingAutomationDto>? PendingAutomations = null,
    /// <summary>Nothing of this post has started going out, so it can be edited (replaced).</summary>
    bool CanEdit = false,
    /// <summary>How many comments have been read back across this post's targets.</summary>
    int CommentCount = 0);

/// <summary>A pending automation rule placed on the calendar.</summary>
public sealed record PendingAutomationDto(
    AutomationAction Action,
    string Platform,
    DateTimeOffset DueAt,
    /// <summary>
    /// True when the target hasn't delivered yet, so <see cref="DueAt"/> is the post's scheduled
    /// (or creation) time plus the rule's delay rather than a fixed due time.
    /// </summary>
    bool Estimated);

/// <summary>Result of <c>DELETE /api/posts/history</c>: how many posts were removed.</summary>
public sealed record DeleteHistoryResponse(int DeletedCount);

/// <summary>
/// Global media-upload limits reported by <c>GET /api/media/limits</c>. Mirrors the gateway's own
/// configured cap (see <see cref="PostyFox.Application.Options.MediaOptions"/>) rather than
/// introspecting it, so the frontend can reject an oversized file before attempting the upload.
/// </summary>
public sealed record MediaLimitsDto(long? MaxUploadSizeBytes);

/// <summary>
/// What <c>GET /api/media/info</c> reports about an already-uploaded file, so a reopened post gets the
/// same platform checks as a fresh upload. <see cref="Width"/>/<see cref="Height"/> are the upright
/// image's pixel size, null for anything that isn't a decodable image.
/// </summary>
public sealed record MediaInfoDto(long Size, int? Width, int? Height);

/// <summary>
/// Request body for the media-check endpoint. <see cref="Width"/>/<see cref="Height"/> are the
/// decoded pixel dimensions of an image file (null for a non-image, or one the client couldn't
/// decode): without them, a small but high-resolution image that trips a platform's dimension cap
/// rather than its byte cap would silently pass this check yet still get resized at delivery.
/// </summary>
public sealed record MediaCheckRequest(
    IReadOnlyList<Guid> ConnectorIds,
    long FileSize,
    string MimeType,
    int? Width = null,
    int? Height = null);

/// <summary>
/// Per-connector result of a media pre-flight check. <see cref="WillResize"/> is true when the file
/// exceeds the connector's size OR dimension limit and the backend will resize/transcode it before
/// delivery. <see cref="ImageSizeLimit"/> and <see cref="VideoSizeLimit"/> are in bytes;
/// <see cref="ImageMaxWidth"/>/<see cref="ImageMaxHeight"/>/<see cref="VideoMaxWidth"/>/
/// <see cref="VideoMaxHeight"/> are in pixels — all null means the connector reports no cap for that
/// axis. <see cref="MaxMediaAttachments"/> is the connector's cap on the number of files a single post
/// can carry; null means no reported cap. <see cref="NeedsFraming"/> is true when the image's aspect
/// ratio falls outside <see cref="ImageMinAspectRatio"/>..<see cref="ImageMaxAspectRatio"/>, so the
/// author must choose to pad or crop it (issue #39) before the platform will accept it.
/// <see cref="SupportedMimeTypes"/> lists the image and video formats the platform takes (null means
/// no restriction reported); one with no video format is image-only (issue #40).
/// </summary>
public sealed record MediaCheckResultItem(
    Guid ConnectorId,
    string Platform,
    string DisplayName,
    bool WillResize,
    long? ImageSizeLimit,
    long? VideoSizeLimit,
    int? MaxMediaAttachments = null,
    int? ImageMaxWidth = null,
    int? ImageMaxHeight = null,
    int? VideoMaxWidth = null,
    int? VideoMaxHeight = null,
    double? ImageMinAspectRatio = null,
    double? ImageMaxAspectRatio = null,
    bool NeedsFraming = false,
    IReadOnlyList<string>? SupportedMimeTypes = null);

public sealed record TriggerRegistrationRequest(
    string SourceType,
    string ExternalAccount,
    Guid? TemplateId,
    Guid TargetConnectorId,
    int NotifyFrequencyHrs);

public sealed record TriggerDto(
    Guid Id,
    string SourceType,
    string ExternalAccount,
    Guid? TemplateId,
    Guid? TargetConnectorId,
    int NotifyFrequencyHrs,
    DateTimeOffset? LastFiredAt);
