import { basename } from "node:path";
import { describeError } from "./errors.js";
import { mediaStoreFromEnv, type MediaStore } from "../media-store.js";
import { fetchWithUserAgent } from "../user-agent.js";
import { INKBUNNY_SPEC, limitsFromSpec } from "../media/specs.js";
import { mediaBlob } from "../media/blob.js";
import type {
  Connector,
  ConnectorContext,
  ConnectorLimits,
  DeleteResult,
  DeliverResult,
  IsAuthenticatedResult,
  ListTargetsResult,
  Post,
} from "../types.js";

const API_URL = "https://inkbunny.net";
// Inkbunny says a session ID stays valid "for several days after [its] last use" without giving a
// number. ExpiresAt is a conservative stand-in that keeps the session inside the token sweeper's
// renewal window, so every sweep makes one authenticated call and the session never goes idle.
const SESSION_LIFETIME_MS = 2 * 24 * 60 * 60 * 1000;
const DEFAULT_TYPE = 1; // Picture/Pinup
const IMAGE_TYPES = [1, 2, 3, 4, 5, 13, 14];
// The API's error codes for a missing or an invalid/expired session ID.
const SESSION_ERRORS = [1, 2];

/** Content tags (tag[n]) that each PostyFox rating stands for when no tag is chosen per post. */
const RATING_TAGS: Record<NonNullable<Post["rating"]>, number[]> = {
  general: [],
  mature: [2],
  adult: [4],
  extreme: [4, 5],
};

/** Per-post tag options (see inkbunny-post-options.schema.json) and the tag[n] each one sets. */
const TAG_OPTIONS = [
  ["Nudity", 2],
  ["Violence", 3],
  ["SexualThemes", 4],
  ["StrongViolence", 5],
] as const;

/** Account config plus per-submission options; option values arrive as strings. */
interface InkbunnyConfig {
  Username?: string;
  Type?: string;
  Scraps?: string;
  NotifyWatchers?: string;
  FriendsOnly?: string;
  BlockGuests?: string;
  Nudity?: string;
  Violence?: string;
  SexualThemes?: string;
  StrongViolence?: string;
}

/**
 * The user enters a password; the first operation swaps it for a session ID, and from then on the
 * secret holds only the session ID, as Inkbunny's API docs ask of clients.
 */
interface InkbunnySecret {
  Password?: string;
  Sid?: string;
  ExpiresAt?: string;
}

class InkbunnyApiError extends Error {
  constructor(
    message: string,
    readonly code: number | null,
  ) {
    super(message);
  }
}

export interface InkbunnyConnectorOptions {
  mediaStore?: MediaStore;
  fetch?: typeof fetch;
  now?: () => Date;
}

/**
 * Inkbunny's documented API (wiki.inkbunny.net/wiki/API). A post becomes one submission: upload
 * every image in one request, which creates a non-public submission, then set its details, which
 * makes it public.
 */
export class InkbunnyConnector implements Connector {
  private readonly mediaStore: MediaStore;
  private readonly fetchImpl: typeof fetch;
  private readonly now: () => Date;

  constructor(options: InkbunnyConnectorOptions = {}) {
    this.mediaStore = options.mediaStore ?? mediaStoreFromEnv();
    this.fetchImpl = options.fetch ?? fetchWithUserAgent;
    this.now = options.now ?? (() => new Date());
  }

  async isAuthenticated(ctx: ConnectorContext): Promise<IsAuthenticatedResult> {
    try {
      const sid = await this.session(ctx);
      await this.touch(sid);
      return { isAuthenticated: true, detail: parseConfig(ctx).Username, secretJson: this.secretFor(sid) };
    } catch (error) {
      return { isAuthenticated: false, detail: describeError(error) };
    }
  }

  async listTargets(ctx: ConnectorContext): Promise<ListTargetsResult> {
    const username = parseConfig(ctx).Username?.trim();
    return { targets: username ? [{ id: username, name: `Inkbunny: ${username}` }] : [] };
  }

  async getLimits(): Promise<ConnectorLimits> {
    return limitsFromSpec(INKBUNNY_SPEC);
  }

  async deliver(ctx: ConnectorContext, post: Post): Promise<DeliverResult> {
    let sid: string | undefined;
    try {
      const config = parseConfig(ctx);
      const input = validate(post, config);
      sid = await this.session(ctx);

      const form = new FormData();
      form.set("sid", sid);
      for (const media of post.media) {
        const bytes = await this.mediaStore.fetch(media.container, media.key);
        form.append("uploadedfile[]", mediaBlob(bytes, media.contentType), basename(media.key) || "image");
      }
      const upload = await this.api<{ submission_id?: string | number }>("api_upload.php", form);
      if (!upload.submission_id) throw new Error("Inkbunny created no submission id");
      const submissionId = String(upload.submission_id);

      const details: Record<string, string> = {
        sid,
        submission_id: submissionId,
        title: input.title,
        desc: post.body,
        keywords: input.keywords,
        type: String(input.type),
        scraps: yesNo(config.Scraps === "true"),
        friends_only: yesNo(config.FriendsOnly === "true"),
        guest_block: yesNo(config.BlockGuests === "true"),
        visibility: config.NotifyWatchers === "false" ? "yes_nowatch" : "yes",
      };
      for (const [, tag] of TAG_OPTIONS) details[`tag[${tag}]`] = yesNo(input.tags.includes(tag));
      try {
        await this.api("api_editsubmission.php", details);
      } catch (error) {
        // The upload left a non-public submission behind; remove it so a retry doesn't duplicate it.
        await this.api("api_delsubmission.php", { sid, submission_id: submissionId }).catch(() => undefined);
        throw error;
      }

      return {
        success: true,
        externalId: submissionId,
        externalUrl: `${API_URL}/s/${submissionId}`,
        secretJson: this.secretFor(sid),
      };
    } catch (error) {
      return { success: false, error: describeError(error), secretJson: this.keepSession(sid, error) };
    }
  }

  async deleteRemote(ctx: ConnectorContext, externalId: string): Promise<DeleteResult> {
    let sid: string | undefined;
    try {
      sid = await this.session(ctx);
      await this.api("api_delsubmission.php", { sid, submission_id: externalId });
      return { success: true, secretJson: this.secretFor(sid) };
    } catch (error) {
      return { success: false, error: describeError(error), secretJson: this.keepSession(sid, error) };
    }
  }

  /** Keeps the session alive (see the core token-refresh sweeper). Null means it expired: re-enter the password. */
  async refresh(ctx: ConnectorContext): Promise<{ secretJson: string } | null> {
    const sid = ctx.secretJson === null ? undefined : (JSON.parse(ctx.secretJson) as InkbunnySecret)?.Sid;
    if (!sid) return null;
    try {
      await this.touch(sid);
      return { secretJson: this.secretFor(sid) };
    } catch (error) {
      if (error instanceof InkbunnyApiError && error.code !== null && SESSION_ERRORS.includes(error.code)) return null;
      throw error;
    }
  }

  /** The stored session ID, or a new one from the password the user entered. */
  private async session(ctx: ConnectorContext): Promise<string> {
    if (ctx.secretJson === null) throw new Error("missing Inkbunny credentials: enter your password in the connector settings");
    const secret = JSON.parse(ctx.secretJson) as InkbunnySecret;
    if (secret?.Sid) return secret.Sid;
    if (!secret?.Password) throw new Error("missing Inkbunny credentials: enter your password in the connector settings");
    const username = parseConfig(ctx).Username?.trim();
    if (!username) throw new Error("missing Inkbunny username");
    const login = await this.api<{ sid?: string }>("api_login.php", { username, password: secret.Password });
    if (!login.sid) throw new Error("Inkbunny returned no session ID");
    return login.sid;
  }

  /** A cheap authenticated call, which also counts as using the session. */
  private async touch(sid: string): Promise<void> {
    await this.api("api_watchlist.php", { sid, limit: "1" });
  }

  private secretFor(sid: string): string {
    return JSON.stringify({ Sid: sid, ExpiresAt: new Date(this.now().getTime() + SESSION_LIFETIME_MS).toISOString() });
  }

  /** A failed operation still persists a working session (so a just-entered password is swapped out). */
  private keepSession(sid: string | undefined, error: unknown): string | undefined {
    if (!sid) return undefined;
    if (error instanceof InkbunnyApiError && error.code !== null && SESSION_ERRORS.includes(error.code)) return undefined;
    return this.secretFor(sid);
  }

  private async api<T = unknown>(path: string, fields: Record<string, string> | FormData): Promise<T> {
    const res = await this.fetchImpl(`${API_URL}/${path}`, {
      method: "POST",
      headers: { accept: "application/json" },
      body: fields instanceof FormData ? fields : new URLSearchParams(fields),
    });
    const text = await res.text();
    let body: (T & { error_code?: number | string; error_message?: string }) | undefined;
    try {
      body = text ? JSON.parse(text) : undefined;
    } catch {
      body = undefined;
    }
    if (body?.error_code !== undefined) throw apiError(path, Number(body.error_code), body.error_message);
    if (!res.ok || body === undefined) throw new InkbunnyApiError(`Inkbunny ${path} failed with HTTP ${res.status}`, null);
    return body;
  }
}

function apiError(path: string, code: number, message: string | undefined): InkbunnyApiError {
  if (path === "api_login.php" && code === 0)
    return new InkbunnyApiError(
      "Inkbunny rejected the username or password, or API access is off: turn on \"Enable API Access\" in your Inkbunny account settings",
      code,
    );
  if (SESSION_ERRORS.includes(code))
    return new InkbunnyApiError("Inkbunny session expired: enter your password again in the connector settings", code);
  return new InkbunnyApiError(`Inkbunny ${path} failed: ${message ?? "unknown error"} (error ${code})`, code);
}

/** Checks everything that would fail after the upload, so a bad post fails before anything is created. */
function validate(post: Post, config: InkbunnyConfig) {
  const title = post.title?.trim() ?? "";
  if (!title) throw new Error("Inkbunny submissions require a title");
  if (post.media.length === 0) throw new Error("Inkbunny submissions require at least one image");
  if (post.media.length > (INKBUNNY_SPEC.maxAttachments ?? 0))
    throw new Error(`Inkbunny submissions take at most ${INKBUNNY_SPEC.maxAttachments} images`);
  for (const media of post.media)
    if (!INKBUNNY_SPEC.image.allowedMimeTypes.includes(media.contentType.toLowerCase()))
      throw new Error("Inkbunny integration currently supports JPEG, PNG and GIF image uploads");

  const chosen = TAG_OPTIONS.filter(([option]) => config[option] === "true").map(([, tag]) => tag);
  if (chosen.length === 0 && !post.rating) throw new Error("Inkbunny requires a content rating");
  const tags = chosen.length > 0 ? chosen : RATING_TAGS[post.rating!];

  const type = config.Type ? Number(config.Type) : DEFAULT_TYPE;
  if (!IMAGE_TYPES.includes(type)) throw new Error(`invalid Inkbunny type '${config.Type}'`);

  // Keywords are comma-separated; Inkbunny joins the words of one keyword with underscores.
  const keywords = [...new Set(post.tags.map((tag) => tag.trim().replace(/[\s,]+/g, "_")).filter(Boolean))].join(", ");

  return { title, tags, type, keywords };
}

function parseConfig(ctx: ConnectorContext): InkbunnyConfig {
  try {
    return JSON.parse(ctx.configJson || "{}") as InkbunnyConfig;
  } catch {
    throw new Error("invalid Inkbunny config JSON");
  }
}

function yesNo(value: boolean): string {
  return value ? "yes" : "no";
}
