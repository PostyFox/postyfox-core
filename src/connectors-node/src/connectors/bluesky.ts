import { basename } from "node:path";
import { AtpAgent } from "@atproto/api";
import { TID } from "@atproto/common-web";
import {
  BlueskyOAuthProvider,
  defaultBlueskyOAuthSessions,
  isBlueskyOAuthSecret,
  type BlueskyOAuthSessions,
} from "./bluesky-oauth.js";
import { buildRichText } from "./bluesky-richtext.js";
import { describeError } from "./errors.js";
import { mediaStoreFromEnv, type MediaStore } from "../media-store.js";
import { instanceFetch } from "../outbound.js";
import { fetchWithUserAgent } from "../user-agent.js";
import { normalizeMedia } from "../media/normalize.js";
import { BLUESKY_SPEC, limitsFromSpec } from "../media/specs.js";
import { collectComments, type FetchedComments } from "./comments.js";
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
  Post,
  RemoteComment,
} from "../types.js";

/** Reference to an uploaded blob as returned by the atproto agent. */
export interface BlueskyBlobRef {
  [key: string]: unknown;
}

/** Minimal surface of the atproto agent that this connector relies on. */
export interface BlueskyAgentLike {
  login(opts: { identifier: string; password: string }): Promise<unknown>;
  uploadBlob(
    bytes: Uint8Array,
    opts: { encoding: string },
  ): Promise<{ data: { blob: BlueskyBlobRef } }>;
  post(record: BlueskyPostRecord): Promise<{ uri: string; cid: string }>;
  repost(uri: string, cid: string): Promise<{ uri: string; cid: string }>;
  deleteRepost(repostUri: string): Promise<void>;
  deletePost(postUri: string): Promise<void>;
  /** Set once logged in: the account and its PDS, which a video upload is authorised against. */
  readonly session?: { did: string };
  readonly pdsUrl?: URL;
  com: {
    atproto: {
      server: {
        getServiceAuth(params: { aud: string; lxm: string; exp: number }): Promise<{ data: { token: string } }>;
      };
      repo?: {
        listRecords?(params: { repo: string; collection: string; limit: number; cursor?: string }): Promise<{
          data: { cursor?: string; records: { uri: string; value: Record<string, unknown> }[] };
        }>;
        applyWrites(input: {
          repo: string;
          writes: { $type: string; collection: string; rkey: string; value: Record<string, unknown> }[];
        }): Promise<{ data: { results?: { uri?: string; cid?: string }[] } }>;
      };
    };
  };
  /** The AppView's thread read, proxied by the PDS. Used to read replies. */
  app?: {
    bsky: {
      feed: {
        getPostThread(params: { uri: string; depth?: number; parentHeight?: number }): Promise<{ data: { thread: unknown } }>;
      };
    };
  };
}

interface BlueskyPostRecord {
  text: string;
  facets?: unknown;
  embed?: unknown;
  labels?: {
    $type: "com.atproto.label.defs#selfLabels";
    values: { val: string }[];
  };
  langs?: string[];
  createdAt?: string;
  reply?: { root: StrongRef; parent: StrongRef };
}

interface StrongRef {
  uri: string;
  cid: string;
}

/** An authenticated agent for one operation, from either an app password or an OAuth session. */
interface OpenedSession {
  agent: BlueskyAgentLike;
  handle: string;
  did?: string;
  pdsUrl?: URL;
  /** Set when an OAuth session refreshed its tokens; core must persist it. */
  updatedSecretJson(): string | undefined;
}

/** The video service's processing job, as `uploadVideo` and `getJobStatus` report it. */
interface VideoJobStatus {
  jobId?: string;
  state?: string;
  blob?: BlueskyBlobRef;
  error?: string;
  message?: string;
}

/** Bluesky permits at most 4 images per post. */
const MAX_IMAGES = 4;

/** Factory that produces a fresh agent per operation (stateless service). */
export type BlueskyAgentFactory = () => BlueskyAgentLike;

/** Connector config. Languages, Replies and Quotes are also post options, which override it. */
interface BlueskyConfig {
  Handle: string;
  /** Comma-separated BCP-47 tags, at most three (the post lexicon's limit). */
  Languages?: string;
  /** Who may reply: "nobody", or a comma list of "mentioned", "following", "followers". Unset: everyone. */
  Replies?: string;
  /** "disabled" stops other posts quoting this one. */
  Quotes?: string;
}

interface BlueskySecret {
  AppPassword?: string;
}

const MAX_LANGS = 3;
const REPLY_RULES: Record<string, string> = {
  mentioned: "app.bsky.feed.threadgate#mentionRule",
  following: "app.bsky.feed.threadgate#followingRule",
  followers: "app.bsky.feed.threadgate#followerRule",
};

const DEFAULT_SERVICE = "https://bsky.social";
// Bluesky's recommended video flow (docs.bsky.app, "Uploading video"): the video service processes
// the upload and writes the result to the account's PDS before the post exists.
const VIDEO_SERVICE = "https://video.bsky.app";
const VIDEO_POLL_INTERVAL_MS = 1000;
const VIDEO_POLL_TIMEOUT_MS = 5 * 60 * 1000;

// Once logged in, the agent talks to the account's own PDS.
const defaultAgentFactory: BlueskyAgentFactory = () =>
  new AtpAgent({ service: DEFAULT_SERVICE, fetch: instanceFetch }) as unknown as BlueskyAgentLike;

/** The PDS rejected the record itself (over-long text, say): the same record will always be rejected. */
function isInvalidRequest(err: unknown): boolean {
  const e = err as { status?: unknown; error?: unknown } | null;
  return e?.status === 400 && e.error === "InvalidRequest";
}

export class BlueskyConnector implements Connector {
  readonly oauth = new BlueskyOAuthProvider();

  constructor(
    private readonly agentFactory: BlueskyAgentFactory = defaultAgentFactory,
    private readonly mediaStore: MediaStore = mediaStoreFromEnv(),
    private readonly fetchImpl: typeof fetch = fetchWithUserAgent,
    /** Injectable so tests don't wait out real video-processing polls. */
    private readonly videoPollIntervalMs: number = VIDEO_POLL_INTERVAL_MS,
    private readonly oauthSessions: BlueskyOAuthSessions = defaultBlueskyOAuthSessions,
  ) {}

  private parseConfig(ctx: ConnectorContext): BlueskyConfig {
    const config = JSON.parse(ctx.configJson) as BlueskyConfig;
    if (!config?.Handle) throw new Error("missing Bluesky Handle in config");
    return config;
  }

  /** Authenticates with whichever credential the secret holds: an OAuth session or an app password. */
  private async open(ctx: ConnectorContext): Promise<OpenedSession> {
    const { Handle: handle } = this.parseConfig(ctx);
    if (ctx.secretJson === null) throw new Error("Bluesky is not connected: connect it, or set an app password");
    const secret = JSON.parse(ctx.secretJson) as unknown;
    if (isBlueskyOAuthSecret(secret)) {
      const use = await this.oauthSessions.open(secret, ctx.operationalSecretJson);
      return {
        agent: use.agent as unknown as BlueskyAgentLike,
        handle,
        did: use.did,
        pdsUrl: use.pdsUrl,
        updatedSecretJson: () => use.updatedSecretJson(),
      };
    }
    const appPassword = (secret as BlueskySecret | null)?.AppPassword;
    if (!appPassword) throw new Error("missing Bluesky AppPassword in secret");
    const agent = this.agentFactory();
    await agent.login({ identifier: handle, password: appPassword });
    return { agent, handle, did: agent.session?.did, pdsUrl: agent.pdsUrl, updatedSecretJson: () => undefined };
  }

  async isAuthenticated(ctx: ConnectorContext): Promise<IsAuthenticatedResult> {
    let session: OpenedSession | undefined;
    try {
      session = await this.open(ctx);
      return withSecret({ isAuthenticated: true }, session);
    } catch (err) {
      return withSecret({ isAuthenticated: false, detail: describeError(err) }, session);
    }
  }

  /** Renews an OAuth session's tokens ahead of use (core's refresh); app passwords have none. */
  async refresh(ctx: ConnectorContext): Promise<{ secretJson: string } | null> {
    const secret = ctx.secretJson ? (JSON.parse(ctx.secretJson) as unknown) : null;
    if (!isBlueskyOAuthSecret(secret)) return null;
    try {
      const secretJson = await this.oauthSessions.refresh(secret, ctx.operationalSecretJson);
      return secretJson ? { secretJson } : null;
    } catch {
      return null;
    }
  }

  async listTargets(ctx: ConnectorContext): Promise<ListTargetsResult> {
    try {
      const config = JSON.parse(ctx.configJson) as BlueskyConfig;
      const handle = config?.Handle;
      if (!handle) return { targets: [] };
      return { targets: [{ id: handle, name: `Bluesky: ${handle}` }] };
    } catch {
      return { targets: [] };
    }
  }

  // Bluesky's caps are fixed (not per-instance), so this needs no network call — it just exposes
  // BLUESKY_SPEC in the shape the frontend's pre-flight media check expects.
  async getLimits(): Promise<ConnectorLimits> {
    return limitsFromSpec(BLUESKY_SPEC);
  }

  async deliver(ctx: ConnectorContext, post: Post): Promise<DeliverResult> {
    let session: OpenedSession | undefined;
    let creating = false;
    try {
      session = await this.open(ctx);
      const { agent, handle } = session;
      const config = this.parseConfig(ctx);

      // Bluesky has no separate tags field; core weaves any tags into `post.body` as `#hashtag`s
      // before it reaches here (see TemplateEngine, this connector declares `SupportsTags: false`),
      // so `post.tags` normally arrives empty. buildRichText detects those hashtags as "tag" facets,
      // and turns the body's markdown links into link facets over their display text.
      const { text, facets } = await buildRichText(post.body, agent);

      // Each item is resized/transcoded to Bluesky's limits (images ≤2000px, ≤~976 KB blob; video
      // and animated GIF become MP4) before upload. A post carries either up to 4 images (extras are
      // ignored) as an app.bsky.embed.images embed, or a single video as app.bsky.embed.video.
      let embed: unknown | undefined;
      const cap = BLUESKY_SPEC.maxAttachments ?? MAX_IMAGES;
      const media = (post.media ?? []).slice(0, cap);
      const normalized = [];
      for (const item of media) {
        const raw = await this.mediaStore.fetch(item.container, item.key);
        normalized.push({ item, ...(await normalizeMedia(raw, item.contentType, BLUESKY_SPEC, item.framing)) });
      }
      // Without aspectRatio the Bluesky app lays the media out as a square (issue #39).
      const aspectRatio = ({ width, height }: { width?: number; height?: number }) =>
        width && height ? { aspectRatio: { width, height } } : {};
      const video = normalized.find((n) => n.contentType.startsWith("video/"));
      if (video) {
        if (normalized.length > 1) throw new Error("Bluesky posts take one video or up to four images, not both");
        embed = {
          $type: "app.bsky.embed.video",
          video: await this.uploadVideo(session, video.bytes, basename(video.item.key) || "video.mp4"),
          ...(video.item.alt ? { alt: video.item.alt } : {}),
          ...aspectRatio(video),
          // An animated GIF plays like one: looped and muted.
          ...(video.item.contentType.toLowerCase() === "image/gif" ? { presentation: "gif" } : {}),
        };
      } else if (normalized.length > 0) {
        const images: { image: BlueskyBlobRef; alt: string; aspectRatio?: { width: number; height: number } }[] = [];
        for (const n of normalized) {
          const uploaded = await agent.uploadBlob(n.bytes, { encoding: n.contentType });
          images.push({ image: uploaded.data.blob, alt: n.item.alt ?? "", ...aspectRatio(n) });
        }
        embed = { $type: "app.bsky.embed.images", images };
      }

      const record: BlueskyPostRecord = {
        text,
        facets,
        embed,
        labels: this.labelsForRating(post.rating),
        langs: parseLanguages(config.Languages),
        createdAt: new Date().toISOString(),
      };
      creating = true;
      const result = await this.createPost(session, record, config);
      const replies = await this.postReplies(session, post.replies ?? [], record, result, config);

      const rkey = result.uri.split("/").pop() ?? "";
      const externalUrl = `https://bsky.app/profile/${handle}/post/${rkey}`;
      // A repost needs both the record's at:// uri *and* its content-hash cid (atproto's
      // `repost(uri, cid)`), which `post()` only ever returns here at creation time — so both are
      // carried in externalId rather than the bare uri. Opaque to everything else that reads it
      // (core stores/passes it back verbatim; externalUrl above is what's ever shown to a user).
      // A thread's replies ride along so deleting the post removes the whole thread.
      return withSecret({ success: true, externalId: encodeRef(result.uri, result.cid, replies), externalUrl }, session);
    } catch (err) {
      return withSecret(
        {
          success: false,
          error: describeError(err),
          ...(creating && isInvalidRequest(err) ? { retryable: false as const } : {}),
        },
        session,
      );
    }
  }

  /**
   * Creates the post. With reply or quote controls, the post and its threadgate/postgate are written
   * in one applyWrites call, so a post never exists without the gate its author asked for. Both gate
   * records share the post's rkey, as the lexicons require.
   */
  private async createPost(
    session: OpenedSession,
    record: BlueskyPostRecord,
    config: BlueskyConfig,
  ): Promise<{ uri: string; cid: string }> {
    const allow = parseReplies(config.Replies);
    const disableQuotes = config.Quotes === "disabled";
    if (!allow && !disableQuotes) return session.agent.post(record);

    const repo = session.agent.com.atproto.repo;
    if (!session.did || !repo) throw new Error("Bluesky did not report the account's DID; cannot gate the post");
    const rkey = TID.nextStr();
    const postUri = `at://${session.did}/app.bsky.feed.post/${rkey}`;
    const create = (collection: string, value: Record<string, unknown>) => ({
      $type: "com.atproto.repo.applyWrites#create",
      collection,
      rkey,
      value: { $type: collection, ...value },
    });
    const writes = [create("app.bsky.feed.post", { ...record })];
    if (allow) writes.push(create("app.bsky.feed.threadgate", { post: postUri, allow, createdAt: record.createdAt }));
    if (disableQuotes)
      writes.push(
        create("app.bsky.feed.postgate", {
          post: postUri,
          embeddingRules: [{ $type: "app.bsky.feed.postgate#disableRule" }],
          createdAt: record.createdAt,
        }),
      );
    const { data } = await repo.applyWrites({ repo: session.did, writes });
    const created = data.results?.[0];
    if (!created?.uri || !created.cid) throw new Error("Bluesky did not return the created post");
    return { uri: created.uri, cid: created.cid };
  }

  /**
   * Posts the rest of a thread as a chain of replies under `root`, returning their uris. Each reply
   * keeps the root's labels, languages and quote setting; the threadgate is written once, on the root,
   * which governs the whole thread. If a reply fails, everything already posted (root included) is
   * deleted so a retry starts clean, then the error is rethrown.
   */
  private async postReplies(
    session: OpenedSession,
    bodies: string[],
    rootRecord: BlueskyPostRecord,
    root: StrongRef,
    config: BlueskyConfig,
  ): Promise<string[]> {
    const posted: string[] = [];
    let parent = root;
    try {
      for (const body of bodies) {
        const { text, facets } = await buildRichText(body, session.agent);
        const record: BlueskyPostRecord = {
          text,
          facets,
          labels: rootRecord.labels,
          langs: rootRecord.langs,
          createdAt: new Date().toISOString(),
          reply: { root: { uri: root.uri, cid: root.cid }, parent: { uri: parent.uri, cid: parent.cid } },
        };
        parent = await this.createPost(session, record, { ...config, Replies: undefined });
        posted.push(parent.uri);
      }
    } catch (err) {
      for (const uri of [...posted].reverse().concat(root.uri))
        await session.agent.deletePost(uri).catch(() => undefined);
      throw err;
    }
    return posted;
  }

  /** Reposts a record this connector previously delivered (issue #323). */
  async repost(ctx: ConnectorContext, externalId: string): Promise<DeliverResult> {
    let session: OpenedSession | undefined;
    try {
      const { uri, cid } = decodeRef(externalId);
      session = await this.open(ctx);
      // Bluesky counts one repost per account and post, so a repeat only shows up if the earlier one goes.
      const earlier = await this.findRepost(session, uri);
      if (earlier) await session.agent.deleteRepost(earlier);
      const result = await session.agent.repost(uri, cid);
      return withSecret({ success: true, externalId: encodeRef(result.uri, result.cid) }, session);
    } catch (err) {
      return withSecret({ success: false, error: describeError(err) }, session);
    }
  }

  /** The account's existing repost of a post, looked for among its latest 500. */
  private async findRepost({ agent, did }: OpenedSession, postUri: string): Promise<string | undefined> {
    const repo = agent.com.atproto.repo;
    if (!did || !repo?.listRecords) return undefined;
    let cursor: string | undefined;
    for (let page = 0; page < 5; page++) {
      const { data } = await repo.listRecords({ repo: did, collection: "app.bsky.feed.repost", limit: 100, cursor });
      const match = data.records.find((r) => (r.value.subject as { uri?: string } | undefined)?.uri === postUri);
      if (match) return match.uri;
      cursor = data.cursor;
      if (!cursor) break;
    }
    return undefined;
  }

  /**
   * Reads the replies under posts this connector delivered, from anyone but the post's own thread
   * parts. Needs the getPostThread rpc permission in BLUESKY_OAUTH_SCOPE: an OAuth connection made
   * before it was added gets a per-post error until the user reconnects.
   */
  async comments(ctx: ConnectorContext, posts: CommentsPost[]): Promise<CommentsResult> {
    let session: OpenedSession | undefined;
    try {
      session = await this.open(ctx);
    } catch (err) {
      return withSecret({ posts: [], error: describeError(err) }, session);
    }
    const feed = session.agent.app?.bsky.feed;
    if (!feed) return withSecret({ posts: [], error: "Bluesky agent cannot read threads" }, session);
    const result = await collectComments(posts, async (post) => {
      const { uri, replies } = decodeRef(post.externalId);
      try {
        const { data } = await feed.getPostThread({ uri, depth: THREAD_DEPTH, parentHeight: 0 });
        return threadReplies(data.thread, new Set([uri, ...replies]));
      } catch (err) {
        // The AppView answers a deleted post with 400 NotFound rather than a 404.
        if ((err as { error?: unknown }).error === "NotFound") return "gone";
        throw err;
      }
    });
    return withSecret(result, session);
  }

  /** Deletes a record this connector previously delivered (issue #323). */
  async deleteRemote(ctx: ConnectorContext, externalId: string): Promise<DeleteResult> {
    let session: OpenedSession | undefined;
    try {
      const { uri, replies } = decodeRef(externalId);
      session = await this.open(ctx);
      // A thread goes from its last reply back to the root.
      for (const reply of [...replies].reverse()) await session.agent.deletePost(reply);
      await session.agent.deletePost(uri);
      return withSecret({ success: true }, session);
    } catch (err) {
      return withSecret({ success: false, error: describeError(err) }, session);
    }
  }

  /**
   * Uploads a video through Bluesky's video service and waits for it to be processed, returning the
   * blob it stored on the account's PDS. A video the service has already processed comes back as
   * a failed job that still carries the earlier blob, so any blob ends the wait.
   */
  private async uploadVideo(session: OpenedSession, bytes: Buffer, name: string): Promise<BlueskyBlobRef> {
    const { agent, did, pdsUrl: pds } = session;
    if (!did || !pds) throw new Error("Bluesky did not report the account's PDS; cannot upload video");
    const { data } = await agent.com.atproto.server.getServiceAuth({
      aud: `did:web:${pds.hostname}`,
      lxm: "com.atproto.repo.uploadBlob",
      exp: Math.floor(Date.now() / 1000) + 30 * 60,
    });

    const upload = new URL("/xrpc/app.bsky.video.uploadVideo", VIDEO_SERVICE);
    upload.searchParams.set("did", did);
    upload.searchParams.set("name", name);
    const res = await this.fetchImpl(upload, {
      method: "POST",
      headers: { authorization: `Bearer ${data.token}`, "content-type": "video/mp4" },
      body: bytes,
    });
    let job = await readJob(res);
    if (!job.jobId && !job.blob)
      throw new Error(`Bluesky video upload failed with HTTP ${res.status}${job.message ? `: ${job.message}` : ""}`);

    const deadline = Date.now() + VIDEO_POLL_TIMEOUT_MS;
    while (!job.blob) {
      if (job.state === "JOB_STATE_FAILED")
        throw new Error(`Bluesky video processing failed: ${job.message ?? job.error ?? "unknown error"}`);
      if (Date.now() > deadline) throw new Error("Bluesky video processing timed out");
      await new Promise((resolve) => setTimeout(resolve, this.videoPollIntervalMs));
      const status = new URL("/xrpc/app.bsky.video.getJobStatus", VIDEO_SERVICE);
      status.searchParams.set("jobId", job.jobId!);
      job = await readJob(await this.fetchImpl(status));
    }
    return job.blob;
  }

  private labelsForRating(
    rating: Post["rating"],
  ):
    | {
        $type: "com.atproto.label.defs#selfLabels";
        values: { val: string }[];
      }
    | undefined {
    let value: string | undefined;
    switch (rating) {
      case "mature":
        value = "sexual";
        break;
      case "adult":
        value = "porn";
        break;
      case "extreme":
        value = "graphic-media";
        break;
    }
    return value
      ? {
          $type: "com.atproto.label.defs#selfLabels",
          values: [{ val: value }],
        }
      : undefined;
  }
}

/** Adds a refreshed OAuth secret to a result, so core persists it. */
/** How far below a post replies are read: enough for a long thread of our own plus replies under it. */
const THREAD_DEPTH = 20;

interface ThreadNode {
  $type?: string;
  post?: {
    uri: string;
    author: { handle: string; displayName?: string };
    record: { text?: string; createdAt?: string };
    indexedAt?: string;
  };
  replies?: ThreadNode[];
}

/** Every post in a thread view's reply tree except `own` (the post and its thread parts). */
function threadReplies(thread: unknown, own: Set<string>): FetchedComments {
  const root = thread as ThreadNode;
  if (root?.$type === "app.bsky.feed.defs#notFoundPost") return "gone";
  const found: RemoteComment[] = [];
  const walk = (node: ThreadNode) => {
    for (const reply of node.replies ?? []) {
      const post = reply.post;
      if (!post) continue; // blocked or not-found replies carry no post
      if (!own.has(post.uri)) {
        const profile = `https://bsky.app/profile/${post.author.handle}`;
        found.push({
          id: post.uri,
          authorName: post.author.displayName || post.author.handle,
          authorUrl: profile,
          text: post.record.text ?? "",
          url: `${profile}/post/${post.uri.split("/").pop()}`,
          postedAt: post.record.createdAt ?? post.indexedAt ?? null,
        });
      }
      walk(reply);
    }
  };
  walk(root);
  return found;
}

function withSecret<T extends object>(result: T, session: OpenedSession | undefined): T & { secretJson?: string } {
  const secretJson = session?.updatedSecretJson();
  return secretJson ? { ...result, secretJson } : result;
}

/** Splits the comma-separated language tags; the lexicon allows at most three. */
function parseLanguages(value: string | undefined): string[] | undefined {
  const langs = (value ?? "")
    .split(",")
    .map((l) => l.trim())
    .filter(Boolean);
  return langs.length ? langs.slice(0, MAX_LANGS) : undefined;
}

/** The threadgate's allow rules, [] for "nobody", or undefined when anyone may reply. */
function parseReplies(value: string | undefined): { $type: string }[] | undefined {
  const choice = (value ?? "").trim().toLowerCase();
  if (!choice || choice === "everyone") return undefined;
  if (choice === "nobody") return [];
  const rules = choice
    .split(",")
    .map((c) => REPLY_RULES[c.trim()])
    .filter((rule): rule is string => !!rule);
  if (!rules.length) throw new Error(`unknown Bluesky reply setting '${value}'`);
  return rules.map(($type) => ({ $type }));
}

/** Reads a job status, which the video service returns either bare or wrapped in `jobStatus`. */
async function readJob(res: Response): Promise<VideoJobStatus> {
  const text = await res.text();
  try {
    const body = JSON.parse(text) as VideoJobStatus & { jobStatus?: VideoJobStatus };
    return body.jobStatus ?? body;
  } catch {
    return { message: text.slice(0, 200) };
  }
}

/**
 * Packs a record's uri+cid into the opaque string this connector stores as `externalId`, with the
 * uris of any thread replies posted under it.
 */
function encodeRef(uri: string, cid: string, replies: string[] = []): string {
  return JSON.stringify(replies.length ? { uri, cid, replies } : { uri, cid });
}

/** Unpacks a ref encoded by {@link encodeRef}. Throws on anything else (a stale/foreign externalId). */
function decodeRef(externalId: string): { uri: string; cid: string; replies: string[] } {
  const parsed = JSON.parse(externalId) as { uri?: string; cid?: string; replies?: string[] };
  if (!parsed.uri || !parsed.cid) throw new Error("malformed Bluesky post reference");
  return { uri: parsed.uri, cid: parsed.cid, replies: parsed.replies ?? [] };
}
