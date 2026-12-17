import { randomUUID } from "node:crypto";
import { createReadStream } from "node:fs";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import generator, { detector } from "megalodon";
import { collectComments, htmlToText } from "./comments.js";
import { describeError } from "./errors.js";
import { mediaStoreFromEnv, type MediaStore } from "../media-store.js";
import { fetchWithUserAgent } from "../user-agent.js";
import { normalizeMedia } from "../media/normalize.js";
import { FEDIVERSE_SPEC, mergeLiveLimits } from "../media/specs.js";
import type {
  CommentsPost,
  CommentsResult,
  Connector,
  ConnectorContext,
  ConnectorLimits,
  DeleteResult,
  DeliverResult,
  IsAuthenticatedResult,
  ListTargetsResult,
  OAuthCompleteResult,
  OAuthProvider,
  OAuthStartResult,
  Post,
  PostMedia,
} from "../types.js";

/** SNS types megalodon's `generator` accepts. Iceshrimp is served by the `firefish` driver. */
export type MegalodonSns =
  | "mastodon"
  | "pleroma"
  | "friendica"
  | "firefish"
  | "gotosocial"
  | "pixelfed";

/** Minimal surface of the megalodon client this connector relies on. */
export interface MegalodonClientLike {
  registerApp(
    clientName: string,
    options: { scopes?: string[]; redirect_uris?: string; website?: string },
  ): Promise<{
    client_id: string;
    client_secret: string;
    url: string | null;
    session_token: string | null;
  }>;
  fetchAccessToken(
    clientId: string | null,
    clientSecret: string,
    codeOrSessionToken: string,
    redirectUri?: string,
  ): Promise<{ access_token: string }>;
  verifyAccountCredentials(): Promise<{ data: { acct?: string; username?: string; url?: string } }>;
  uploadMedia(
    file: unknown,
    options?: { description?: string; focus?: string },
  ): Promise<{ data: { id: string } }>;
  /**
   * Sets a drive file's alt text (`comment`). Present only on the firefish (Iceshrimp) client:
   * megalodon's firefish uploadMedia/updateMedia both drop the description, so alt text has
   * to be applied via /api/drive/files/update directly. Mastodon-style clients set it at upload
   * time and leave this undefined.
   */
  setMediaComment?(fileId: string, comment: string): Promise<void>;
  postStatus(
    status: string,
    options?: {
      media_ids?: string[];
      spoiler_text?: string;
      sensitive?: boolean;
      visibility?: string;
      in_reply_to_id?: string;
    },
  ): Promise<{ data: { id?: string; url?: string | null; uri?: string | null } }>;
  getInstance(): Promise<{
    data: MegalodonInstance;
  }>;
  reblogStatus(id: string): Promise<{ data: { id?: string; url?: string | null; uri?: string | null } }>;
  /**
   * Looks up a status from any instance by its public URL, fetching it into this instance if need
   * be, and returns its local id (undefined when it can't be found). Set by the client factory.
   */
  resolveStatus?(url: string): Promise<string | undefined>;
  unreblogStatus(id: string): Promise<unknown>;
  deleteStatus(id: string): Promise<unknown>;
  /** The statuses above and below one; `descendants` are its replies, at any depth. */
  getStatusContext(id: string): Promise<{ data: { descendants: MegalodonStatus[] } }>;
}

/** The fields of a megalodon status that comment reading uses. */
export interface MegalodonStatus {
  id: string;
  uri: string;
  url?: string | null;
  content: string;
  created_at: string;
  account: { acct: string; display_name?: string; url?: string };
}

export interface MegalodonInstance {
  configuration?: {
    statuses?: { max_characters?: number; max_media_attachments?: number };
    media_attachments?: {
      supported_mime_types?: string[];
      image_size_limit?: number;
      video_size_limit?: number;
    };
  };
}

/** Produces a megalodon client for an SNS + instance, optionally authenticated. */
export type MegalodonClientFactory = (
  sns: MegalodonSns,
  baseUrl: string,
  accessToken?: string | null,
) => MegalodonClientLike;

/** Resolves an instance URL to its SNS type (megalodon's nodeinfo probe). */
export type SnsDetector = (url: string) => Promise<MegalodonSns>;

const APP_NAME = "PostyFox";
const APP_WEBSITE = "https://postyfox.com";
/** Coarse Mastodon-style OAuth2 scopes (Mastodon, Pleroma, Friendica, GoToSocial, Pixelfed). */
const MASTODON_SCOPES = ["read", "write"];

/**
 * Misskey-family instances (e.g. Iceshrimp) authorise *granular* permissions via MiAuth. The coarse
 * Mastodon "read"/"write" strings are not recognised as Misskey permissions, so an app registered
 * with them cannot create notes: /api/notes/create returns PERMISSION_DENIED. This mirrors
 * megalodon's firefish DEFAULT_SCOPE (the permission set its endpoints expect); "write:notes" and
 * "read/write:drive" are what posting + media upload actually need.
 */
const FIREFISH_SCOPES = [
  "read:account",
  "write:account",
  "read:blocks",
  "write:blocks",
  "read:drive",
  "write:drive",
  "read:favorites",
  "write:favorites",
  "read:following",
  "write:following",
  "read:mutes",
  "write:mutes",
  "write:notes",
  "read:notifications",
  "write:notifications",
  "read:reactions",
  "write:reactions",
  "write:votes",
];

/** MiAuth (firefish) needs granular permissions; Mastodon-style OAuth2 uses coarse scopes. */
function scopesForSns(sns: MegalodonSns): string[] {
  return sns === "firefish" ? FIREFISH_SCOPES : MASTODON_SCOPES;
}

interface MegalodonConfig {
  InstanceUrl: string;
  /**
   * Author-chosen content warning text for this submission (per-submission choice, see
   * `ConnectorDescriptor.PostOptionsSchema`), not the post title. Blank/absent means no CW: the
   * status posts without one rather than falling back to anything else.
   */
  ContentWarning?: string;
}

interface MegalodonSecret {
  AccessToken: string;
  /** SNS resolved during the connect flow, so delivery need not re-probe the instance. */
  Sns?: MegalodonSns;
}

/** Transient blob round-tripped through the OAuth "connect" flow (carried in requestTokenSecret). */
interface PendingConnect {
  instanceUrl: string;
  sns: MegalodonSns;
  clientId: string;
  clientSecret: string;
  /** Misskey-family (MiAuth): the session token is the credential exchanged for the access token. */
  sessionToken: string | null;
  callbackUrl: string;
}

const defaultClientFactory: MegalodonClientFactory = (sns, baseUrl, accessToken) => {
  const generated = generator(sns, baseUrl, accessToken ?? null);
  const client = generated as unknown as MegalodonClientLike;
  client.resolveStatus = async (url) => {
    const res = await generated.search(url, { type: "statuses", resolve: true, limit: 1 });
    return res.data.statuses[0]?.id;
  };
  if (sns === "firefish") {
    // megalodon's firefish driver silently drops the alt text on both uploadMedia and updateMedia,
    // so set the drive file's `comment` via the Misskey-native endpoint (uses the same write:drive
    // permission the upload needed). Only wired up for firefish; other drivers honour the upload
    // description and leave setMediaComment undefined.
    const apiBase = baseUrl.replace(/\/+$/, "");
    client.setMediaComment = async (fileId, comment) => {
      const resp = await fetchWithUserAgent(`${apiBase}/api/drive/files/update`, {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({ i: accessToken, fileId, comment }),
      });
      if (!resp.ok) {
        const body = await resp.text().catch(() => "");
        throw new Error(`drive/files/update failed: HTTP ${resp.status}${body ? `: ${body}` : ""}`);
      }
    };
    // The firefish driver's search is a text search that never fetches a remote note, so ask the
    // Misskey-native endpoint to resolve the URL instead.
    client.resolveStatus = async (url) => {
      const resp = await fetchWithUserAgent(`${apiBase}/api/ap/show`, {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({ i: accessToken, uri: url }),
      });
      if (!resp.ok) return undefined;
      const body = (await resp.json()) as { type?: string; object?: { id?: string } };
      return body.type === "Note" ? body.object?.id : undefined;
    };
  }
  return client;
};

const defaultDetector: SnsDetector = (url) => detector(url) as Promise<MegalodonSns>;

type PixelfedInstanceFetcher = (instanceUrl: string) => Promise<MegalodonInstance>;

const defaultPixelfedInstanceFetcher: PixelfedInstanceFetcher = async (instanceUrl) => {
  const response = await fetchWithUserAgent(`${instanceUrl}/api/v1/instance`);
  if (!response.ok) {
    const body = await response.text();
    throw new Error(
      `Pixelfed instance limits request failed: HTTP ${response.status}${body ? `: ${body}` : ""}`,
    );
  }
  return response.json() as Promise<MegalodonInstance>;
};

/**
 * Generic Fediverse connector backed by megalodon. One instance serves a single Fediverse platform
 * (e.g. Iceshrimp → the `firefish` driver); the SNS is auto-detected at connect time and cached in
 * the secret. Authorisation spans two provider families that megalodon abstracts behind the same
 * calls but drive differently:
 *   - Mastodon-style OAuth2: the callback returns a `code` which is exchanged for a token.
 *   - Misskey-family MiAuth: `registerApp` yields a session token up front; after the user
 *     authorises, that same session token (not a callback code) is exchanged for a token.
 * The `oauth` flow captures both by carrying the session token (when present) through
 * `requestTokenSecret` and using it in place of a callback code.
 */
export class MegalodonConnector implements Connector {
  readonly oauth: OAuthProvider;

  constructor(
    /** Fallback SNS when nodeinfo detection fails (e.g. "firefish" for Iceshrimp). */
    private readonly defaultSns: MegalodonSns,
    private readonly mediaStore: MediaStore = mediaStoreFromEnv(),
    private readonly clientFactory: MegalodonClientFactory = defaultClientFactory,
    private readonly detect: SnsDetector = defaultDetector,
    private readonly pixelfedInstanceFetcher: PixelfedInstanceFetcher = defaultPixelfedInstanceFetcher,
  ) {
    this.oauth = {
      startAuthorization: (input) => this.startAuthorization(input),
      completeAuthorization: (input) => this.completeAuthorization(input),
    };
  }

  private async resolveSns(instanceUrl: string): Promise<MegalodonSns> {
    try {
      return await this.detect(instanceUrl);
    } catch {
      return this.defaultSns;
    }
  }

  private async startAuthorization({
    callbackUrl,
    configJson,
  }: {
    callbackUrl: string;
    configJson?: string;
  }): Promise<OAuthStartResult> {
    if (!configJson) throw new Error("missing connector config (InstanceUrl) for OAuth start");
    const config = JSON.parse(configJson) as MegalodonConfig;
    const instanceUrl = normalizeInstanceUrl(config?.InstanceUrl);
    if (!instanceUrl) throw new Error("missing InstanceUrl in config");

    const sns = await this.resolveSns(instanceUrl);
    const client = this.clientFactory(sns, instanceUrl);
    const app = await client.registerApp(APP_NAME, {
      scopes: scopesForSns(sns),
      redirect_uris: callbackUrl,
      website: APP_WEBSITE,
    });
    if (!app.url) throw new Error("provider did not return an authorisation URL");

    const sessionToken = app.session_token ?? null;
    // Correlation key surfaced to core: for MiAuth we key on the session token; otherwise a random
    // state we append to the authorise URL so the provider echoes it back on the callback.
    const requestToken = sessionToken ?? randomUUID();
    const authorizeUrl = sessionToken ? app.url : appendQueryParam(app.url, "state", requestToken);

    const pending: PendingConnect = {
      instanceUrl,
      sns,
      clientId: app.client_id,
      clientSecret: app.client_secret,
      sessionToken,
      callbackUrl,
    };
    return { authorizeUrl, requestToken, requestTokenSecret: JSON.stringify(pending) };
  }

  private async completeAuthorization({
    requestTokenSecret,
    verifier,
  }: {
    requestToken: string;
    requestTokenSecret: string;
    verifier: string;
  }): Promise<OAuthCompleteResult> {
    const pending = JSON.parse(requestTokenSecret) as PendingConnect;
    const client = this.clientFactory(pending.sns, pending.instanceUrl);
    // MiAuth exchanges the stored session token; OAuth2 exchanges the callback `code` (verifier).
    const credential = pending.sessionToken ?? verifier;
    if (!credential) throw new Error("no authorisation code or session token to exchange");
    const token = await client.fetchAccessToken(
      pending.clientId,
      pending.clientSecret,
      credential,
      pending.callbackUrl,
    );
    if (!token?.access_token) throw new Error("provider did not return an access token");
    const secret: MegalodonSecret = { AccessToken: token.access_token, Sns: pending.sns };
    return { secretJson: JSON.stringify(secret) };
  }

  private parse(
    ctx: ConnectorContext,
  ): { instanceUrl: string; token: string; sns: MegalodonSns; contentWarning?: string } {
    const config = JSON.parse(ctx.configJson) as MegalodonConfig;
    const instanceUrl = normalizeInstanceUrl(config?.InstanceUrl);
    if (!instanceUrl) throw new Error("missing InstanceUrl in config");
    if (ctx.secretJson === null) throw new Error("missing access token — reconnect the account");
    const secret = JSON.parse(ctx.secretJson) as MegalodonSecret;
    if (!secret?.AccessToken) throw new Error("missing access token — reconnect the account");
    return {
      instanceUrl,
      token: secret.AccessToken,
      sns: secret.Sns ?? this.defaultSns,
      contentWarning: config?.ContentWarning,
    };
  }

  async isAuthenticated(ctx: ConnectorContext): Promise<IsAuthenticatedResult> {
    try {
      const { instanceUrl, token, sns } = this.parse(ctx);
      const client = this.clientFactory(sns, instanceUrl, token);
      await client.verifyAccountCredentials();
      return { isAuthenticated: true };
    } catch (err) {
      return { isAuthenticated: false, detail: describeError(err) };
    }
  }

  async listTargets(ctx: ConnectorContext): Promise<ListTargetsResult> {
    try {
      const { instanceUrl, token, sns } = this.parse(ctx);
      const client = this.clientFactory(sns, instanceUrl, token);
      const me = await client.verifyAccountCredentials();
      const host = hostOf(instanceUrl);
      const acct = me.data.acct ?? me.data.username ?? host;
      const id = me.data.url ?? `${instanceUrl}/@${acct}`;
      return { targets: [{ id, name: `@${acct}@${host}` }] };
    } catch {
      return { targets: [] };
    }
  }

  /**
   * Reports the instance's live limits (character + attachment caps). Only needs the instance URL
   * (`/api/v1/instance` is public), so it works before the account is connected. The SNS driver is
   * taken from the stored secret when present, else the fallback.
   */
  async getLimits(ctx: ConnectorContext): Promise<ConnectorLimits> {
    const config = JSON.parse(ctx.configJson) as MegalodonConfig;
    const instanceUrl = normalizeInstanceUrl(config?.InstanceUrl);
    if (!instanceUrl) throw new Error("missing InstanceUrl in config");
    let sns = this.defaultSns;
    if (ctx.secretJson) {
      try {
        const secret = JSON.parse(ctx.secretJson) as MegalodonSecret;
        if (secret?.Sns) sns = secret.Sns;
      } catch {
        // Ignore an unparseable secret; the fallback SNS is fine for a public instance probe.
      }
    }
    return this.fetchLimits(this.clientFactory(sns, instanceUrl), sns, instanceUrl);
  }

  private async fetchLimits(
    client: MegalodonClientLike,
    sns: MegalodonSns,
    instanceUrl: string,
  ): Promise<ConnectorLimits> {
    // Megalodon's Pixelfed converter assumes contact_account is non-null and crashes on valid
    // responses where it is null. Reading the public JSON directly also preserves media limits
    // that the converter currently omits.
    const instance = sns === "pixelfed"
      ? await this.pixelfedInstanceFetcher(instanceUrl)
      : (await client.getInstance()).data;
    const config = instance.configuration;
    const statuses = config?.statuses;
    const media = config?.media_attachments;
    return {
      maxContentLength: statuses?.max_characters ?? null,
      maxMediaAttachments: statuses?.max_media_attachments ?? null,
      supportedMimeTypes: media?.supported_mime_types ?? null,
      imageSizeLimit: media?.image_size_limit ?? null,
      videoSizeLimit: media?.video_size_limit ?? null,
      // Mastodon-family instances report a total-pixel "matrix limit", not separate width/height caps,
      // so there is nothing live to surface here. Report the static baseline instead: mergeLiveLimits
      // never overrides these two fields from a live report, so this is exactly what delivery enforces.
      imageMaxWidth: FEDIVERSE_SPEC.image.maxWidth ?? null,
      imageMaxHeight: FEDIVERSE_SPEC.image.maxHeight ?? null,
      videoMaxWidth: FEDIVERSE_SPEC.video.maxWidth ?? null,
      videoMaxHeight: FEDIVERSE_SPEC.video.maxHeight ?? null,
      imageMinAspectRatio: null,
      imageMaxAspectRatio: null,
    };
  }

  async deliver(ctx: ConnectorContext, post: Post): Promise<DeliverResult> {
    try {
      const { instanceUrl, token, sns, contentWarning } = this.parse(ctx);
      const client = this.clientFactory(sns, instanceUrl, token);

      // Enforce the instance's real limits up front and fail clearly (before uploading media or
      // posting) so nothing is silently truncated or dropped.
      const media = post.media ?? [];
      const status = composeStatus(post);
      const replies = post.replies ?? [];
      const limits = await this.fetchLimits(client, sns, instanceUrl);
      for (const text of [status, ...replies]) {
        const length = [...text].length;
        if (limits.maxContentLength !== null && length > limits.maxContentLength) {
          throw new Error(
            `post is ${length} characters but this instance allows at most ${limits.maxContentLength}`,
          );
        }
      }
      if (limits.maxMediaAttachments !== null && media.length > limits.maxMediaAttachments) {
        throw new Error(
          `post has ${media.length} attachments but this instance allows at most ${limits.maxMediaAttachments}`,
        );
      }

      // Fetch + validate every item (MIME type, file size) before uploading any, so a rejected item
      // fails the whole delivery cleanly rather than leaving orphaned uploads on the instance.
      const resolved = await this.resolveMedia(media, limits);
      const mediaIds = await this.uploadResolved(client, resolved);
      // The content warning is an author-chosen, per-submission opt-in (see MegalodonConfig). The
      // post title is a distinct, unrelated field and must never be used as a stand-in for one.
      const spoiler = contentWarning?.trim() || undefined;
      const result = await client.postStatus(status, {
        media_ids: mediaIds.length > 0 ? mediaIds : undefined,
        spoiler_text: spoiler,
        visibility: "public",
      });

      const externalId = result.data.id !== undefined ? String(result.data.id) : undefined;
      const externalUrl = result.data.url ?? result.data.uri ?? undefined;
      if (replies.length === 0) return { success: true, externalId, externalUrl };

      // A thread: each part replies to the one before, under the same content warning. The ids are
      // kept comma-separated (status ids never contain commas) so deleting removes the whole thread.
      if (!externalId) throw new Error("the instance did not return the post's id, so the thread can't continue");
      const ids = [externalId];
      try {
        for (const text of replies) {
          const reply = await client.postStatus(text, {
            spoiler_text: spoiler,
            visibility: "public",
            in_reply_to_id: ids[ids.length - 1],
          });
          if (reply.data.id === undefined) throw new Error("the instance did not return a reply's id");
          ids.push(String(reply.data.id));
        }
      } catch (err) {
        // Remove what was posted so a retry starts clean.
        for (const id of ids.reverse()) await client.deleteStatus(id).catch(() => undefined);
        throw err;
      }
      return { success: true, externalId: ids.join(","), externalUrl };
    } catch (err) {
      return { success: false, error: describeError(err) };
    }
  }

  /**
   * Reposts/reblogs/boosts a status this connector previously delivered (issue #323), or with
   * `sourceUrl`, a status another account posted, possibly on another instance.
   */
  async repost(ctx: ConnectorContext, externalId: string, sourceUrl?: string): Promise<DeliverResult> {
    try {
      const { instanceUrl, token, sns } = this.parse(ctx);
      const client = this.clientFactory(sns, instanceUrl, token);
      // A thread is boosted by its first post.
      externalId = firstStatusId(externalId);
      if (sourceUrl) {
        const localId = await client.resolveStatus?.(sourceUrl);
        if (!localId) return { success: false, error: `Couldn't find ${sourceUrl} from ${instanceUrl}` };
        externalId = localId;
      }
      // A repeated boost is ignored while the earlier one stands. There usually isn't one, which some
      // servers report as an error.
      await client.unreblogStatus(externalId).catch(() => undefined);
      const result = await client.reblogStatus(externalId);
      const reblogId = result.data.id !== undefined ? String(result.data.id) : undefined;
      const reblogUrl = result.data.url ?? result.data.uri ?? undefined;
      return { success: true, externalId: reblogId, externalUrl: reblogUrl };
    } catch (err) {
      return { success: false, error: describeError(err) };
    }
  }

  /** Reads the replies to statuses this connector delivered, leaving out a thread's own parts. */
  async comments(ctx: ConnectorContext, posts: CommentsPost[]): Promise<CommentsResult> {
    let client: MegalodonClientLike;
    try {
      const { instanceUrl, token, sns } = this.parse(ctx);
      client = this.clientFactory(sns, instanceUrl, token);
    } catch (err) {
      return { posts: [], error: describeError(err) };
    }
    return collectComments(posts, async (post) => {
      const own = new Set(post.externalId.split(","));
      const { data } = await client.getStatusContext(firstStatusId(post.externalId));
      return data.descendants
        .filter((s) => !own.has(String(s.id)))
        .map((s) => ({
          id: String(s.id),
          authorName: s.account.display_name || s.account.acct,
          authorUrl: s.account.url ?? null,
          text: htmlToText(s.content ?? ""),
          url: s.url ?? s.uri,
          postedAt: s.created_at,
        }));
    });
  }

  /** Deletes a status this connector previously delivered (issue #323). */
  async deleteRemote(ctx: ConnectorContext, externalId: string): Promise<DeleteResult> {
    try {
      const { instanceUrl, token, sns } = this.parse(ctx);
      const client = this.clientFactory(sns, instanceUrl, token);
      // A thread goes from its last reply back to the first post.
      for (const id of externalId.split(",").reverse()) await client.deleteStatus(id);
      return { success: true };
    } catch (err) {
      return { success: false, error: describeError(err) };
    }
  }

  /**
   * Fetches each item, resizes/transcodes it to the instance's limits, then validates the result as
   * a final safety net. Resizing (rather than rejecting) means an oversized image is delivered
   * shrunk instead of failing the whole post; anything still outside the limits after normalisation
   * (e.g. an animated GIF over the instance's size cap) still fails clearly.
   */
  private async resolveMedia(
    media: PostMedia[],
    limits: ConnectorLimits,
  ): Promise<{ item: PostMedia; bytes: Buffer }[]> {
    const spec = mergeLiveLimits(FEDIVERSE_SPEC, limits);
    const resolved: { item: PostMedia; bytes: Buffer }[] = [];
    for (const item of media) {
      const raw = await this.mediaStore.fetch(item.container, item.key);
      const normalized = await normalizeMedia(raw, item.contentType, spec, item.framing);
      assertMediaAllowed(item, normalized.bytes, normalized.contentType, limits);
      resolved.push({ item, bytes: normalized.bytes });
    }
    return resolved;
  }

  /**
   * Stages each resolved item to a short-lived temp file and uploads it as a ReadStream: megalodon's
   * multipart upload needs a filename, which a bare Buffer would not carry. Always cleaned up.
   */
  private async uploadResolved(
    client: MegalodonClientLike,
    resolved: { item: PostMedia; bytes: Buffer }[],
  ): Promise<string[]> {
    if (resolved.length === 0) return [];
    const dir = await mkdtemp(join(tmpdir(), "megalodon-media-"));
    try {
      const ids: string[] = [];
      for (let i = 0; i < resolved.length; i++) {
        const { item, bytes } = resolved[i];
        const filePath = join(dir, basename(item.key) || `image-${i}`);
        await writeFile(filePath, bytes);
        const uploaded = await client.uploadMedia(createReadStream(filePath), {
          description: item.alt ?? undefined,
          focus: focusFor(item),
        });
        // Where the driver drops the upload description (firefish), apply alt text explicitly.
        if (item.alt && client.setMediaComment) {
          await client.setMediaComment(uploaded.data.id, item.alt);
        }
        ids.push(uploaded.data.id);
      }
      return ids;
    } finally {
      await rm(dir, { recursive: true, force: true });
    }
  }
}

/** Fails clearly when a (normalised) media item still violates the instance's MIME-type or size limits. */
function assertMediaAllowed(item: PostMedia, bytes: Buffer, type: string, limits: ConnectorLimits): void {
  if (limits.supportedMimeTypes && limits.supportedMimeTypes.length > 0
    && !limits.supportedMimeTypes.includes(type)) {
    throw new Error(`media type ${type} is not supported by this instance`);
  }
  // Mastodon groups audio under the video size limit; images use the image limit.
  const isVideoOrAudio = type.startsWith("video/") || type.startsWith("audio/");
  const sizeLimit = isVideoOrAudio ? limits.videoSizeLimit : limits.imageSizeLimit;
  if (sizeLimit !== null && bytes.length > sizeLimit) {
    const name = basename(item.key) || item.key;
    throw new Error(`media ${name} is ${bytes.length} bytes but this instance allows at most ${sizeLimit}`);
  }
}

/**
 * Fediverse has no separate tags field. Core already interpolates tags into the body as hashtags
 * before it reaches here (see TemplateEngine, connectors declaring `SupportsTags: false` get
 * an author-placed `{tags}` token replaced, or a hashtag line appended), so `post.tags` normally
 * arrives empty. This appends any tags reaching the connector directly (e.g. a caller bypassing
 * core) as a defensive fallback: it is a no-op for tags already woven into the body.
 */
/** The first status of a delivered post: the only one unless it was posted as a thread. */
function firstStatusId(externalId: string): string {
  return externalId.split(",")[0];
}

function composeStatus(post: Post): string {
  const tagLine = (post.tags ?? [])
    .map((t) => t.trim())
    .filter(Boolean)
    .map((t) => (t.startsWith("#") ? t : `#${t}`))
    .join(" ");
  return tagLine ? `${post.body}\n\n${tagLine}` : post.body;
}

function normalizeInstanceUrl(raw: string | undefined): string | undefined {
  if (!raw) return undefined;
  const trimmed = raw.trim().replace(/\/+$/, "");
  if (!trimmed) return undefined;
  return /^https?:\/\//i.test(trimmed) ? trimmed : `https://${trimmed}`;
}

function hostOf(instanceUrl: string): string {
  try {
    return new URL(instanceUrl).host;
  } catch {
    return instanceUrl.replace(/^https?:\/\//i, "");
  }
}

function appendQueryParam(url: string, key: string, value: string): string {
  const sep = url.includes("?") ? "&" : "?";
  return `${url}${sep}${encodeURIComponent(key)}=${encodeURIComponent(value)}`;
}

/**
 * Mastodon's focal point ("x,y", each -1..1, y pointing up) taken from the centre of the author's
 * crop (issue #39). Instances have no aspect-ratio limit, so the full image is uploaded and the
 * focus only steers how timeline previews crop it. Undefined when no crop was chosen.
 */
export function focusFor(item: PostMedia): string | undefined {
  const crop = item.framing?.mode === "crop" ? item.framing.crop : null;
  if (!crop) return undefined;
  const x = 2 * (crop.x + crop.width / 2) - 1;
  const y = 1 - 2 * (crop.y + crop.height / 2);
  return `${x.toFixed(2)},${y.toFixed(2)}`;
}
