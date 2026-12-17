import { basename } from "node:path";
import {
  Studiofed,
  StudiofedError,
  authorizationUrl,
  createPkce,
  createState,
  exchangeCode,
  refreshTokens,
  registerApp,
  type LicenseCode,
  type Scope,
  type Tokens,
  type Visibility,
} from "@studiofed/client";
import { collectComments, htmlToText } from "./comments.js";
import { describeError } from "./errors.js";
import { mediaStoreFromEnv, type MediaStore } from "../media-store.js";
import { fetchWithUserAgent } from "../user-agent.js";
import { normalizeMedia } from "../media/normalize.js";
import { STUDIOFED_SPEC, limitsFromSpec, mergeLiveLimits } from "../media/specs.js";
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
} from "../types.js";

const APP_NAME = "PostyFox";
const APP_WEBSITE = "https://postyfox.com";
/**
 * `read` covers the account for the target name and the read-back of a new post that `posts.create` does;
 * `write:posts` creates and deletes posts; `write:boosts` boosts them. Accounts connected before `read` was
 * added must reconnect to post.
 */
const SCOPES: Scope[] = ["read", "write:posts", "write:boosts"];
/** A post's address on a Studiofed server: its ActivityPub id (/posts/{id}) or its page (/photo/{id}). */
const POST_PATH = /^\/(?:posts|photo)\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\/?$/i;
// Studiofed's PostLimits.MaxCaptionLength. /api/images/limits reports the live value.
const MAX_CAPTION_LENGTH = 2200;
const VISIBILITIES: Visibility[] = ["public", "unlisted", "followers"];
const LICENSES: LicenseCode[] = [
  "all-rights-reserved",
  "public-domain",
  "cc0",
  "cc-by",
  "cc-by-sa",
  "cc-by-nc",
  "cc-by-nc-sa",
  "cc-by-nd",
  "cc-by-nc-nd",
];

/** Instance URL plus per-submission options (see the connector descriptor's PostOptionsSchema). */
interface StudiofedConfig {
  InstanceUrl?: string;
  Visibility?: string;
  License?: string;
  ContentWarning?: string;
}

/** Secret persisted for a Studiofed connector. The app is registered per connect, so its credentials live here. */
interface StudiofedSecret {
  AccessToken: string;
  RefreshToken?: string;
  /** ISO-8601, read by the core sweeper and the refresh-before-use check. */
  ExpiresAt?: string;
  ClientId: string;
  ClientSecret: string;
}

/** Transient blob round-tripped through the connect flow (carried in requestTokenSecret). */
interface PendingConnect {
  server: string;
  clientId: string;
  clientSecret: string;
  codeVerifier: string;
  callbackUrl: string;
}

export interface StudiofedConnectorOptions {
  mediaStore?: MediaStore;
  fetch?: typeof fetch;
}

/**
 * Studiofed (github.com/aneillans/Studiofed), through its own client library. Like the Fediverse
 * connector, the app is registered on the user's server at connect time, so there are no operator
 * credentials. Access tokens last an hour and refresh tokens are single-use, so this connector never
 * refreshes inside an operation: core refreshes before use and persists the result (see refresh()).
 */
export class StudiofedConnector implements Connector {
  readonly oauth: OAuthProvider;
  private readonly mediaStore: MediaStore;
  private readonly fetchImpl: typeof fetch;

  constructor(options: StudiofedConnectorOptions = {}) {
    this.mediaStore = options.mediaStore ?? mediaStoreFromEnv();
    this.fetchImpl = options.fetch ?? fetchWithUserAgent;
    this.oauth = {
      startAuthorization: (input) => this.startAuthorization(input),
      completeAuthorization: (input) => this.completeAuthorization(input),
    };
  }

  private async startAuthorization({
    callbackUrl,
    configJson,
  }: {
    callbackUrl: string;
    configJson?: string;
  }): Promise<OAuthStartResult> {
    const server = serverFrom(configJson);
    const app = await registerApp(server, {
      name: APP_NAME,
      redirectUris: callbackUrl,
      scopes: SCOPES,
      website: APP_WEBSITE,
      fetch: this.fetchImpl,
    });
    const pkce = await createPkce();
    const state = createState();
    const authorizeUrl = authorizationUrl(server, {
      clientId: app.clientId,
      redirectUri: callbackUrl,
      scopes: SCOPES,
      state,
      codeChallenge: pkce.challenge,
    });
    const pending: PendingConnect = {
      server,
      clientId: app.clientId,
      clientSecret: app.clientSecret,
      codeVerifier: pkce.verifier,
      callbackUrl,
    };
    return { authorizeUrl, requestToken: state, requestTokenSecret: JSON.stringify(pending) };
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
    if (!verifier) throw new Error("no authorisation code to exchange");
    const tokens = await exchangeCode(pending.server, {
      clientId: pending.clientId,
      clientSecret: pending.clientSecret,
      redirectUri: pending.callbackUrl,
      code: verifier,
      codeVerifier: pending.codeVerifier,
      fetch: this.fetchImpl,
    });
    return { secretJson: JSON.stringify(toSecret(tokens, pending.clientId, pending.clientSecret)) };
  }

  async isAuthenticated(ctx: ConnectorContext): Promise<IsAuthenticatedResult> {
    try {
      const me = await this.client(ctx).me();
      return { isAuthenticated: true, detail: me.username };
    } catch (err) {
      return { isAuthenticated: false, detail: describeError(err) };
    }
  }

  async listTargets(ctx: ConnectorContext): Promise<ListTargetsResult> {
    try {
      const client = this.client(ctx);
      const me = await client.me();
      const host = new URL(client.server).host;
      return { targets: [{ id: `${client.server}/@${me.username}`, name: `@${me.username}@${host}` }] };
    } catch {
      return { targets: [] };
    }
  }

  /** The server's live limits once connected; the static spec before then. */
  async getLimits(ctx: ConnectorContext): Promise<ConnectorLimits> {
    if (!ctx.secretJson) return { ...limitsFromSpec(STUDIOFED_SPEC), maxContentLength: MAX_CAPTION_LENGTH };
    return this.fetchLimits(this.client(ctx));
  }

  private async fetchLimits(client: Studiofed): Promise<ConnectorLimits> {
    const live = await client.limits();
    return {
      ...limitsFromSpec(STUDIOFED_SPEC),
      maxContentLength: live.maxCaptionLength,
      maxMediaAttachments: live.maxImagesPerPost,
      imageSizeLimit: live.maxFileBytes,
    };
  }

  async deliver(ctx: ConnectorContext, post: Post): Promise<DeliverResult> {
    try {
      const config = parseConfig(ctx);
      const client = this.client(ctx);
      const caption = post.body.trim();
      const media = post.media ?? [];
      const visibility = choice(config.Visibility, VISIBILITIES, "visibility");
      const license = choice(config.License, LICENSES, "licence");

      // Everything the server would refuse fails here, before any image is fetched or sent.
      if (!caption) throw new Error("Studiofed posts require a caption");
      if (media.length === 0) throw new Error("Studiofed posts require at least one image");
      const limits = await this.fetchLimits(client);
      if (limits.maxContentLength !== null && [...caption].length > limits.maxContentLength)
        throw new Error(`Studiofed captions are limited to ${limits.maxContentLength} characters`);
      if (limits.maxMediaAttachments !== null && media.length > limits.maxMediaAttachments)
        throw new Error(`Studiofed posts take at most ${limits.maxMediaAttachments} images`);
      if (media.some((m) => !m.contentType.toLowerCase().startsWith("image/")))
        throw new Error("Studiofed takes images only, not video");

      const spec = mergeLiveLimits(STUDIOFED_SPEC, limits);
      const images = [];
      for (const item of media) {
        const raw = await this.mediaStore.fetch(item.container, item.key);
        const normalized = await normalizeMedia(raw, item.contentType, spec, item.framing);
        images.push({
          data: new Uint8Array(normalized.bytes),
          type: normalized.contentType,
          filename: basename(item.key) || undefined,
          altText: item.alt ?? undefined,
        });
      }

      const contentWarning = config.ContentWarning?.trim() || undefined;
      const created = await client.posts.create({
        images,
        caption,
        tags: (post.tags ?? []).map((t) => t.trim().replace(/^#+/, "")).filter(Boolean),
        ...(visibility ? { visibility } : {}),
        ...(license ? { license } : {}),
        // No rating leaves the account's "mark sensitive by default"; a content warning implies sensitive.
        ...(post.rating ? { sensitive: post.rating !== "general" } : {}),
        ...(contentWarning ? { contentWarning } : {}),
      });
      return { success: true, externalId: created.id, externalUrl: postUrl(client.server, created.id) };
    } catch (err) {
      // A 400 is the server's validation refusing the post itself, and insufficient_scope a token that lacks a
      // permission: a retry changes neither.
      const rejected = err instanceof StudiofedError && (err.status === 400 || err.code === "insufficient_scope");
      return { success: false, error: describeError(err), ...(rejected ? { retryable: false as const } : {}) };
    }
  }

  /** Reads the comments on posts this connector delivered (the read scope covers it). */
  async comments(ctx: ConnectorContext, posts: CommentsPost[]): Promise<CommentsResult> {
    let client: Studiofed;
    try {
      client = this.client(ctx);
    } catch (err) {
      return { posts: [], error: describeError(err) };
    }
    return collectComments(posts, async (post) =>
      (await client.comments.list(post.externalId)).map((c) => ({
        id: c.id,
        authorName: c.displayName || c.username || c.handle,
        authorUrl: c.profileUrl,
        text: htmlToText(c.content ?? ""),
        url: c.url,
        postedAt: c.createdUtc,
      })),
    );
  }

  async deleteRemote(ctx: ConnectorContext, externalId: string): Promise<DeleteResult> {
    try {
      await this.client(ctx).posts.delete(externalId);
      return { success: true };
    } catch (err) {
      return { success: false, error: describeError(err) };
    }
  }

  /**
   * Boosts a delivered post to the account's followers. With `sourceUrl` the post belongs to another of the
   * user's accounts: Studiofed boosts only posts it holds by id and can't look one up by URL, so that works
   * for a post on this account's own server and fails clearly for any other.
   */
  async repost(ctx: ConnectorContext, externalId: string, sourceUrl?: string): Promise<DeliverResult> {
    try {
      const client = this.client(ctx);
      let id = externalId;
      if (sourceUrl) {
        const local = localPostId(client.server, sourceUrl);
        if (!local) return { success: false, error: `Studiofed can only boost posts on ${client.server}, not ${sourceUrl}` };
        id = local;
      }
      // A repeated boost keeps the earlier one in place; undoing it first puts the post back at the top.
      await client.posts.unboost(id).catch(() => undefined);
      await client.posts.boost(id);
      return { success: true, externalUrl: postUrl(client.server, id) };
    } catch (err) {
      if (err instanceof StudiofedError && err.code === "insufficient_scope")
        return { success: false, error: "boosting needs a newer Studiofed permission: reconnect the account" };
      return { success: false, error: describeError(err) };
    }
  }

  /** Swaps the refresh token for new tokens (both rotate). Null when the server refuses it: reconnect. */
  async refresh(ctx: ConnectorContext): Promise<{ secretJson: string } | null> {
    if (ctx.secretJson === null) return null;
    const secret = JSON.parse(ctx.secretJson) as Partial<StudiofedSecret>;
    if (!secret?.RefreshToken || !secret.ClientId || !secret.ClientSecret) return null;
    try {
      const tokens = await refreshTokens(serverFrom(ctx.configJson), {
        clientId: secret.ClientId,
        clientSecret: secret.ClientSecret,
        refreshToken: secret.RefreshToken,
        fetch: this.fetchImpl,
      });
      return { secretJson: JSON.stringify(toSecret(tokens, secret.ClientId, secret.ClientSecret, secret.RefreshToken)) };
    } catch (err) {
      if (err instanceof StudiofedError && (err.code === "invalid_grant" || err.code === "invalid_client")) return null;
      throw err;
    }
  }

  /** A client without clientId, so the library never spends the single-use refresh token itself. */
  private client(ctx: ConnectorContext): Studiofed {
    const server = serverFrom(ctx.configJson);
    if (ctx.secretJson === null) throw new Error("missing access token — reconnect the account");
    const secret = JSON.parse(ctx.secretJson) as Partial<StudiofedSecret>;
    if (!secret?.AccessToken) throw new Error("missing access token — reconnect the account");
    return new Studiofed({ server, accessToken: secret.AccessToken, fetch: this.fetchImpl });
  }
}

function toSecret(tokens: Tokens, clientId: string, clientSecret: string, previousRefreshToken?: string): StudiofedSecret {
  const refreshToken = tokens.refreshToken ?? previousRefreshToken;
  return {
    AccessToken: tokens.accessToken,
    ...(refreshToken ? { RefreshToken: refreshToken } : {}),
    ...(tokens.expiresAt !== undefined ? { ExpiresAt: new Date(tokens.expiresAt).toISOString() } : {}),
    ClientId: clientId,
    ClientSecret: clientSecret,
  };
}

/**
 * The post's ActivityPub id. A browser asking for it is redirected to the post's page, and Fediverse servers
 * can look it up, so another of the user's accounts can boost it by this link.
 */
function postUrl(server: string, id: string): string {
  return `${server}/posts/${id}`;
}

/** The post id when `url` is a post on `server`, else null. */
function localPostId(server: string, url: string): string | null {
  try {
    const parsed = new URL(url);
    if (parsed.origin !== server) return null;
    return POST_PATH.exec(parsed.pathname)?.[1] ?? null;
  } catch {
    return null;
  }
}

function parseConfig(ctx: ConnectorContext): StudiofedConfig {
  return (JSON.parse(ctx.configJson) as StudiofedConfig | null) ?? {};
}

/** The instance URL as an origin, https:// added when the scheme is left out. */
function serverFrom(configJson: string | undefined): string {
  if (!configJson) throw new Error("missing connector config (InstanceUrl)");
  const raw = (JSON.parse(configJson) as StudiofedConfig | null)?.InstanceUrl?.trim();
  if (!raw) throw new Error("missing InstanceUrl in config");
  const withScheme = /^[a-z][a-z0-9+.-]*:\/\//i.test(raw) ? raw : `https://${raw}`;
  return new URL(withScheme).origin;
}

function choice<T extends string>(value: string | undefined, allowed: readonly T[], name: string): T | undefined {
  const v = value?.trim();
  if (!v) return undefined;
  if (!(allowed as readonly string[]).includes(v)) throw new Error(`unknown Studiofed ${name} "${v}"`);
  return v as T;
}
