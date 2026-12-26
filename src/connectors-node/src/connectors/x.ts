import { Rettiwt } from "rettiwt-api";
import { describeError, solverDeliveryFailure } from "./errors.js";
import { CLEARANCE_COOKIE, challengeSolverFromEnv, type ChallengeSolver, type Clearance } from "../scraping/challenge-solver.js";
import { isCloudflareChallenge } from "../scraping/cloudflare.js";
import type { FetchLike } from "../scraping/http.js";
import { mediaStoreFromEnv, type MediaStore } from "../media-store.js";
import { normalizeMedia } from "../media/normalize.js";
import { limitsFromSpec, X_SPEC } from "../media/specs.js";
import type {
  Connector,
  ConnectorContext,
  ConnectorLimits,
  DeliverResult,
  IsAuthenticatedResult,
  ListTargetsResult,
  Post,
} from "../types.js";

const MAX_POST_LENGTH = 280;
const X_ORIGIN = "https://x.com";
// The cookies rettiwt-api builds its "API key" from; everything else in the header is dropped.
const REQUIRED_COOKIES = ["auth_token", "ct0", "twid"] as const;

interface XSecret {
  CookieHeader?: string;
  UserAgent?: string;
}

/** The slice of rettiwt-api's `Rettiwt` this connector uses, so tests can substitute a fake. */
export interface XClient {
  user: { details(): Promise<{ userName: string } | undefined> };
  tweet: {
    upload(media: ArrayBuffer): Promise<string>;
    post(options: { text?: string; media?: { id: string }[]; replyTo?: string }): Promise<string | undefined>;
    unpost(id: string): Promise<boolean>;
  };
}

export type XClientFactory = (apiKey: string, userAgent?: string) => XClient;

export interface XConnectorOptions {
  mediaStore?: MediaStore;
  clientFactory?: XClientFactory;
  /** Defaults to CF_SOLVER_URL; null disables challenge solving. */
  challengeSolver?: ChallengeSolver | null;
  /** Used only to check whether x.com is serving a Cloudflare challenge after a 403. */
  fetch?: FetchLike;
}

export class XConnector implements Connector {
  private readonly mediaStore: MediaStore;
  private readonly clientFactory: XClientFactory;
  private readonly solver: ChallengeSolver | undefined;
  private readonly fetchImpl: FetchLike;

  constructor(options: XConnectorOptions = {}) {
    this.mediaStore = options.mediaStore ?? mediaStoreFromEnv();
    this.solver = options.challengeSolver === null ? undefined : (options.challengeSolver ?? challengeSolverFromEnv());
    this.fetchImpl = options.fetch ?? fetch;
    this.clientFactory = options.clientFactory ??
      ((apiKey, userAgent) =>
        // Without a paired User-Agent the library's own browser default applies.
        new Rettiwt({ apiKey, ...(userAgent ? { headers: { "User-Agent": userAgent } } : {}) }) as XClient);
  }

  async isAuthenticated(ctx: ConnectorContext): Promise<IsAuthenticatedResult> {
    try {
      const user = await this.withClient(ctx, (client) => client.user.details());
      return user
        ? { isAuthenticated: true, detail: `@${user.userName}` }
        : { isAuthenticated: false, detail: "X session is not logged in" };
    } catch (error) {
      return { isAuthenticated: false, detail: describeError(error) };
    }
  }

  async listTargets(ctx: ConnectorContext): Promise<ListTargetsResult> {
    try {
      const user = await this.withClient(ctx, (client) => client.user.details());
      if (!user) return { targets: [] };
      return { targets: [{ id: user.userName, name: `X: @${user.userName}` }] };
    } catch {
      return { targets: [] };
    }
  }

  // Post length is reported via the static ServiceDefinition descriptor instead (see
  // ServiceCollectionExtensions), the same convention every other fixed-spec connector follows here.
  async getLimits(): Promise<ConnectorLimits> {
    return limitsFromSpec(X_SPEC);
  }

  async deliver(ctx: ConnectorContext, post: Post): Promise<DeliverResult> {
    try {
      // rettiwt-api switches to X's long-post endpoint above 280 characters, which only Premium
      // accounts may use, so reject up front rather than fail obscurely at X.
      const replies = post.replies ?? [];
      if ([post.body, ...replies].some((text) => text.length > MAX_POST_LENGTH))
        throw new Error(`X posts may not exceed ${MAX_POST_LENGTH} characters`);
      if (!post.body.trim() && post.media.length === 0)
        throw new Error("X posts require text or an image");
      if (post.media.length > (X_SPEC.maxAttachments ?? 4))
        throw new Error(`X posts accept at most ${X_SPEC.maxAttachments} images`);

      const buffers: ArrayBuffer[] = [];
      for (const item of post.media) {
        if (!item.contentType.toLowerCase().startsWith("image/"))
          throw new Error("X integration currently supports image attachments only");
        const raw = await this.mediaStore.fetch(item.container, item.key);
        const normalized = await normalizeMedia(raw, item.contentType, X_SPEC, item.framing);
        const bytes = normalized.bytes;
        // rettiwt-api takes an ArrayBuffer, not a Buffer view, which may sit inside a larger pool.
        buffers.push(bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) as ArrayBuffer);
      }

      // A challenge retry re-uploads: X discards unattached media on its own.
      const id = await this.withClient(ctx, async (client) => {
        const media: { id: string }[] = [];
        for (const buffer of buffers) media.push({ id: await client.tweet.upload(buffer) });
        const first = await client.tweet.post({ text: post.body, ...(media.length > 0 ? { media } : {}) });
        if (!first || replies.length === 0) return first;
        await postReplies(client, first, replies);
        return first;
      });
      if (!id) throw new Error("X did not return a post id");
      return { success: true, externalId: id, externalUrl: `https://x.com/i/status/${id}` };
    } catch (error) {
      return solverDeliveryFailure(error);
    }
  }

  /**
   * Runs `use` with a client, adding a solver clearance when one is held. rettiwt-api's errors keep
   * only the status, so on a 403 x.com itself is checked for a Cloudflare challenge; if it is one,
   * the challenge is solved and `use` runs once more with the new clearance and the solver's UA.
   */
  private async withClient<T>(ctx: ConnectorContext, use: (client: XClient) => Promise<T>): Promise<T> {
    const secret = this.parseSecret(ctx);
    const build = (clearance?: Clearance) =>
      this.clientFactory(
        apiKeyFromCookies(secret.CookieHeader, clearance?.value),
        clearance?.userAgent ?? secret.UserAgent,
      );
    if (!this.solver) return use(build());

    const held = this.solver.cached(X_ORIGIN);
    try {
      return await use(build(held));
    } catch (error) {
      if ((error as { status?: unknown })?.status !== 403) throw error;
      if (!(await this.isChallenged(held?.userAgent ?? secret.UserAgent, held))) throw error;
      if (held) this.solver.invalidate(X_ORIGIN, held);
      const clearance = await this.solver.solve(X_ORIGIN);
      try {
        return await use(build(clearance));
      } catch (retryError) {
        if ((retryError as { status?: unknown })?.status === 403) await this.solver.reset(X_ORIGIN);
        throw retryError;
      }
    }
  }

  private async isChallenged(userAgent: string | undefined, clearance: Clearance | undefined): Promise<boolean> {
    const headers = new Headers();
    if (userAgent) headers.set("user-agent", userAgent);
    if (clearance) headers.set("cookie", `${CLEARANCE_COOKIE}=${clearance.value}`);
    try {
      const response = await this.fetchImpl(`${X_ORIGIN}/`, {
        headers,
        redirect: "manual",
        signal: AbortSignal.timeout(15_000),
      });
      return isCloudflareChallenge({
        status: response.status,
        url: response.url,
        body: await response.text(),
        headers: response.headers,
      });
    } catch {
      return false;
    }
  }

  private parseSecret(ctx: ConnectorContext): { CookieHeader: string; UserAgent?: string } {
    if (!ctx.secretJson) throw new Error("missing X session cookies");
    let secret: XSecret;
    try {
      secret = JSON.parse(ctx.secretJson) as XSecret;
    } catch {
      throw new Error("invalid X session cookies");
    }
    if (!secret.CookieHeader) throw new Error("missing X session cookies");
    return { CookieHeader: secret.CookieHeader, UserAgent: secret.UserAgent?.trim() || undefined };
  }
}

/**
 * Posts the rest of a thread, each part replying to the one before. If one fails, everything already
 * posted (the first post included) is removed so a retry starts clean, then the error is rethrown.
 */
async function postReplies(client: XClient, firstId: string, replies: string[]): Promise<void> {
  const ids = [firstId];
  try {
    for (const text of replies) {
      const id = await client.tweet.post({ text, replyTo: ids[ids.length - 1] });
      if (!id) throw new Error("X did not return a reply's id");
      ids.push(id);
    }
  } catch (error) {
    for (const id of ids.reverse()) await client.tweet.unpost(id).catch(() => false);
    throw error;
  }
}

/**
 * rettiwt-api authenticates with a base64 "API key" of `name=value;` pairs (the trailing `;` is
 * required, it parses the user id out of `twid` with it).
 */
export function apiKeyFromCookies(cookieHeader: string, clearance?: string): string {
  const cookies = new Map<string, string>();
  for (const pair of cookieHeader.split(";")) {
    const at = pair.indexOf("=");
    if (at > 0) cookies.set(pair.slice(0, at).trim(), pair.slice(at + 1).trim());
  }
  const parts = REQUIRED_COOKIES.map((name) => {
    const value = cookies.get(name);
    if (!value) throw new Error(`missing X session cookie '${name}'`);
    return `${name}=${value};`;
  });
  // Only from the solver: a paired cf_clearance was solved from the user's browser IP.
  if (clearance) parts.push(`${CLEARANCE_COOKIE}=${clearance};`);
  return Buffer.from(parts.join("")).toString("base64");
}
