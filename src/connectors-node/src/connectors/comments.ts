import { parse } from "node-html-parser";
import { describeError } from "./errors.js";
import type { CommentsPost, CommentsResult, PostCommentsResult, RemoteComment } from "../types.js";

/**
 * An error carrying the HTTP response's status and headers, for connectors calling a platform with
 * plain fetch, so a rate limit or a removed post can be told apart. The message stays as written.
 */
export class HttpStatusError extends Error {
  constructor(
    message: string,
    readonly httpStatus: number,
    readonly httpHeaders?: Headers,
  ) {
    super(message);
  }
}

/** What a connector's per-post read returns: the comments, or "gone" when the post no longer exists. */
export type FetchedComments = RemoteComment[] | "gone";

/**
 * Reads each post's comments in turn with `fetchOne`. Sequential on purpose: one account's batch
 * should not burst at its platform. A 429 stops the batch there, so the platform's limit isn't hit
 * again for the rest; core defers the posts left out. A 404/410 marks the post gone; any other error
 * is reported against that post only.
 */
export async function collectComments(
  posts: CommentsPost[],
  fetchOne: (post: CommentsPost) => Promise<FetchedComments>,
): Promise<CommentsResult> {
  const results: PostCommentsResult[] = [];
  for (const post of posts) {
    try {
      const comments = await fetchOne(post);
      results.push(comments === "gone"
        ? { externalId: post.externalId, comments: [], gone: true }
        : { externalId: post.externalId, comments });
    } catch (err) {
      const status = errorStatus(err);
      if (status === 429) {
        const retryAfterSeconds = retryAfter(err);
        return { posts: results, rateLimited: true, ...(retryAfterSeconds ? { retryAfterSeconds } : {}) };
      }
      if (status === 404 || status === 410) results.push({ externalId: post.externalId, comments: [], gone: true });
      else results.push({ externalId: post.externalId, comments: [], error: describeError(err) });
    }
  }
  return { posts: results };
}

/** Plain text from a platform's HTML (Mastodon statuses, DeviantArt comments), keeping line breaks. */
export function htmlToText(html: string): string {
  return parse(html).structuredText.trim();
}

/**
 * The HTTP status behind an error from any of the connectors' clients: axios (megalodon), atproto's
 * XRPCError, StudiofedError, {@link HttpStatusError}, or tumblr.js's "API error: <status> …" message.
 */
export function errorStatus(err: unknown): number | undefined {
  if (!err || typeof err !== "object") return undefined;
  if (err instanceof HttpStatusError) return err.httpStatus;
  const e = err as { response?: { status?: unknown }; status?: unknown; message?: unknown };
  if (typeof e.response?.status === "number") return e.response.status;
  if (typeof e.status === "number") return e.status;
  const match = typeof e.message === "string" ? /^API error: (\d{3})\b/.exec(e.message) : null;
  return match ? Number(match[1]) : undefined;
}

/**
 * Seconds to wait, from the response's headers: `retry-after` (seconds or a date), else a reset time
 * (`ratelimit-reset` in epoch seconds, as atproto sends; `x-ratelimit-reset` as a date, as Mastodon does).
 */
function retryAfter(err: unknown): number | undefined {
  const e = err as { response?: { headers?: unknown }; headers?: unknown; httpHeaders?: unknown };
  const headers = (e.response?.headers ?? e.headers ?? e.httpHeaders) as Record<string, unknown> | Headers | undefined;
  if (!headers) return undefined;
  const get = (name: string): string | undefined => {
    const value = headers instanceof Headers ? headers.get(name) : headers[name];
    return typeof value === "string" ? value : typeof value === "number" ? String(value) : undefined;
  };
  const now = Date.now();
  const retry = get("retry-after");
  if (retry) {
    const seconds = Number(retry);
    if (Number.isFinite(seconds)) return Math.max(0, seconds);
    const at = Date.parse(retry);
    if (!Number.isNaN(at)) return Math.max(0, Math.ceil((at - now) / 1000));
  }
  const epoch = Number(get("ratelimit-reset"));
  if (Number.isFinite(epoch) && epoch > 0) return Math.max(0, Math.ceil(epoch - now / 1000));
  const reset = get("x-ratelimit-reset");
  const at = reset ? Date.parse(reset) : NaN;
  return Number.isNaN(at) ? undefined : Math.max(0, Math.ceil((at - now) / 1000));
}
