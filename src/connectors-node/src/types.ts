import type { MediaFraming } from "./media/types.js";

/** Context object shared by all connector operations. */
export interface ConnectorContext {
  connectorId: string;
  userId: string;
  /** JSON *string* holding non-secret platform config. */
  configJson: string;
  /** JSON *string* holding secret credentials, or null. */
  secretJson: string | null;
  /** JSON *string* holding operator-managed platform credentials, or null. */
  operationalSecretJson?: string | null;
  targetId: string | null;
}

export interface PostMedia {
  /** Object-store container (logical bucket/prefix) the item lives in. */
  container: string;
  /** Object key within the container. */
  key: string;
  /** MIME type of the media item (e.g. "image/png"). */
  contentType: string;
  /** Alternative text describing the media, or null when not provided. */
  alt: string | null;
  /**
   * Author-chosen "primary" item among several attachments. Platforms limited to a single image
   * (FurAffinity) use this one instead of rejecting the post; platforms that accept multiple images
   * ignore it and attach everything. Undefined/false for every item means "no explicit choice": a
   * single-image connector then falls back to the first item.
   */
  isDefault?: boolean;
  /** Author's aspect-ratio framing choice (see media/types.ts), or null/undefined for none. */
  framing?: MediaFraming | null;
  /** Spot to keep in view when the platform crops previews, as fractions (0..1) from the top-left. */
  focalPoint?: { x: number; y: number } | null;
}

export interface Post {
  title: string | null;
  body: string;
  tags: string[];
  media: PostMedia[];
  /** Author-supplied classification. Scraped sites may require this field. */
  rating?: "general" | "mature" | "adult" | "extreme" | null;
  /**
   * The rest of a thread core split from an over-long body, each posted as a reply to the one before
   * (`body` is the first post). Only connectors whose descriptor declares SupportsThreads get these.
   */
  replies?: string[] | null;
}

export interface IsAuthenticatedResult {
  isAuthenticated: boolean;
  detail?: string;
  /** A replacement for the connector secret when the operation refreshed its tokens (single-use
   * refresh tokens must be persisted or the connection is lost). Core stores it. */
  secretJson?: string;
}

export interface Target {
  id: string;
  name: string;
}

export interface ListTargetsResult {
  targets: Target[];
}

export interface DeliverResult {
  success: boolean;
  externalId?: string;
  externalUrl?: string;
  error?: string;
  /** False when a retry cannot help (content rejected, Cloudflare challenge loop). Omitted: retryable. */
  retryable?: false;
  /** A replacement for the connector secret when the operation refreshed its tokens (single-use
   * refresh tokens must be persisted or the connection is lost). Core stores it. */
  secretJson?: string;
}

/**
 * Live, per-connector-instance limits. Fediverse instances each configure their own caps, so these
 * are fetched from the instance rather than assumed per platform. `null` means "not reported / no
 * client-side cap".
 */
export interface ConnectorLimits {
  maxContentLength: number | null;
  maxMediaAttachments: number | null;
  /** Accepted media MIME types; null means "not reported / no restriction". */
  supportedMimeTypes: string[] | null;
  /** Max image file size in bytes; null means "not reported / no cap". */
  imageSizeLimit: number | null;
  /** Max video (and audio) file size in bytes; null means "not reported / no cap". */
  videoSizeLimit: number | null;
  /**
   * Max image pixel dimensions; null means "not reported / no cap". A file well under
   * `imageSizeLimit` can still exceed these and get resized at delivery (see media/image.ts), so a
   * media pre-flight check needs both.
   */
  imageMaxWidth: number | null;
  imageMaxHeight: number | null;
  /** Max video pixel dimensions; null means "not reported / no cap". */
  videoMaxWidth: number | null;
  videoMaxHeight: number | null;
  /** Width ÷ height bounds images must fall within (issue #39); null means no bound. */
  imageMinAspectRatio: number | null;
  imageMaxAspectRatio: number | null;
}

/** Result of deleting an already-delivered post from its platform. */
export interface DeleteResult {
  success: boolean;
  error?: string;
  /** As {@link DeliverResult.secretJson}. */
  secretJson?: string;
}

/** A delivered post to read comments for: what `deliver` returned for it. */
export interface CommentsPost {
  externalId: string;
  externalUrl?: string | null;
}

/** A comment on a delivered post. `text` is plain text. */
export interface RemoteComment {
  id: string;
  authorName: string;
  authorUrl?: string | null;
  text: string;
  url?: string | null;
  /** ISO-8601. */
  postedAt?: string | null;
}

/** One post's comments. `gone`: the post no longer exists. `error`: this post's read failed. */
export interface PostCommentsResult {
  externalId: string;
  comments: RemoteComment[];
  gone?: boolean;
  error?: string;
}

/**
 * Comments for a batch of one account's posts, in request order. `rateLimited`: the platform refused
 * further reads, and the posts not reached are missing from `posts`. `error`: nothing could be read
 * (the account couldn't sign in, say).
 */
export interface CommentsResult {
  posts: PostCommentsResult[];
  rateLimited?: boolean;
  retryAfterSeconds?: number;
  error?: string;
  /** As {@link DeliverResult.secretJson}. */
  secretJson?: string;
}

/** Contract implemented by every platform connector. */
export interface Connector {
  isAuthenticated(ctx: ConnectorContext): Promise<IsAuthenticatedResult>;
  listTargets(ctx: ConnectorContext): Promise<ListTargetsResult>;
  deliver(ctx: ConnectorContext, post: Post): Promise<DeliverResult>;
  /** Present when the platform supports an interactive OAuth "connect" flow. */
  oauth?: OAuthProvider;
  /** Present when the connector can report live per-instance limits (e.g. Fediverse). */
  getLimits?(ctx: ConnectorContext): Promise<ConnectorLimits>;
  /**
   * Present when the connector can repost/reblog/boost one of its own already-delivered posts
   * (issue #323's "repost after X hours"). `externalId` is whatever `deliver` returned. With
   * `sourceUrl` (that delivery's public link), the post belongs to another account the user owns.
   */
  repost?(ctx: ConnectorContext, externalId: string, sourceUrl?: string): Promise<DeliverResult>;
  /**
   * Present when the connector can delete one of its own already-delivered posts from the platform
   * (issue #323's "delete after X hours"). `externalId` is whatever `deliver` returned.
   */
  deleteRemote?(ctx: ConnectorContext, externalId: string): Promise<DeleteResult>;
  /**
   * Present when the connector can read the comments (replies) on its own delivered posts. Gets one
   * account's due posts at once; see `collectComments` for how a batch is read.
   */
  comments?(ctx: ConnectorContext, posts: CommentsPost[]): Promise<CommentsResult>;
  /**
   * Present when the connector's access token needs periodic renewal ahead of a hard expiry
   * (Instagram's long-lived token: refreshable once ≥24h old, must be refreshed within 60 days).
   * Returns the new secret JSON to persist, or null if the stored token could not be refreshed
   * (e.g. it was revoked — the caller leaves the existing secret in place and the user must
   * reconnect).
   */
  refresh?(ctx: ConnectorContext): Promise<{ secretJson: string } | null>;
}

/** Result of beginning an OAuth1 authorization. */
export interface OAuthStartResult {
  /** URL to send the user's browser to, to grant access. */
  authorizeUrl: string;
  /** OAuth1 request token, echoed back by the provider on callback. */
  requestToken: string;
  /** OAuth1 request-token secret, the caller holds this between start and callback. */
  requestTokenSecret: string;
}

export interface OAuthCompleteResult {
  /** JSON string to persist as the connector's secret (platform-specific shape). */
  secretJson: string;
}

/**
 * Interactive OAuth flow a connector can expose. OAuth1.0a for Tumblr: begin → the user authorises
 * at `authorizeUrl` → the provider calls back with a verifier → complete exchanges for the token.
 */
export interface OAuthProvider {
  startAuthorization(input: {
    callbackUrl: string;
    operationalSecretJson?: string | null;
    /** JSON string of the connector's non-secret config. Needed by providers whose authorisation is
     * instance-scoped (e.g. Fediverse: the instance URL lives in config). OAuth1 providers ignore it. */
    configJson?: string;
  }): Promise<OAuthStartResult>;
  completeAuthorization(input: {
    requestToken: string;
    requestTokenSecret: string;
    verifier: string;
    operationalSecretJson?: string | null;
    /** The callback's `iss` parameter (RFC 9207), which atproto requires. */
    issuer?: string | null;
  }): Promise<OAuthCompleteResult>;
  /** Public documents the provider needs served on the web (atproto client metadata and JWKS). */
  clientDocument?(name: string, operationalSecretJson?: string | null): Promise<unknown>;
}
