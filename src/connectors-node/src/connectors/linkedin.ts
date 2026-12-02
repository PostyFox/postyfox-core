import { describeError } from "./errors.js";
import {
  LinkedinOAuth2Provider,
  fetchMember,
  type LinkedinAppCredentials,
  type LinkedinSecret,
} from "./linkedin-oauth.js";
import { mediaStoreFromEnv, type MediaStore } from "../media-store.js";
import { normalizeMedia } from "../media/normalize.js";
import { LINKEDIN_SPEC, limitsFromSpec } from "../media/specs.js";
import { fetchWithUserAgent } from "../user-agent.js";
import type {
  Connector,
  ConnectorContext,
  ConnectorLimits,
  DeleteResult,
  DeliverResult,
  IsAuthenticatedResult,
  ListTargetsResult,
  OAuthProvider,
  Post,
} from "../types.js";

const API_URL = "https://api.linkedin.com/rest";
/** Versioned Marketing API release (YYYYMM). Each is supported for at least a year; bump it before sunset. */
export const LINKEDIN_VERSION = "202611";
// Little Text Format reserves these in post commentary; each must be backslash-escaped to appear as text.
const RESERVED = /[|{}@[\]()<>#\\*_~]/g;
// A hashtag as the template engine weaves it in: `#word` at the start or after whitespace.
const HASHTAG = /(^|\s)#([\p{L}\p{N}_]+)/gu;

export interface LinkedinConnectorOptions {
  /** Fallback app credentials; normally they come from the operational secret store per request. */
  app?: LinkedinAppCredentials;
  mediaStore?: MediaStore;
  fetch?: typeof fetch;
}

/**
 * Posts to the connected member's own feed through LinkedIn's versioned Posts API
 * (learn.microsoft.com/linkedin/marketing/community-management/shares/posts-api), authorised by an
 * OAuth2 connect flow with the self-serve `w_member_social` scope. Text, one image, or a multi-image
 * post of 2 to 20 images; video is not supported yet.
 */
export class LinkedinConnector implements Connector {
  readonly oauth: OAuthProvider;
  private readonly mediaStore: MediaStore;
  private readonly fetchImpl: typeof fetch;

  constructor(private readonly options: LinkedinConnectorOptions = {}) {
    this.mediaStore = options.mediaStore ?? mediaStoreFromEnv();
    this.fetchImpl = options.fetch ?? fetchWithUserAgent;
    this.oauth = {
      startAuthorization: async (input) => this.provider(input.operationalSecretJson).startAuthorization(input),
      completeAuthorization: async (input) => this.provider(input.operationalSecretJson).completeAuthorization(input),
    };
  }

  async isAuthenticated(ctx: ConnectorContext): Promise<IsAuthenticatedResult> {
    try {
      const member = await fetchMember(this.fetchImpl, parseSecret(ctx).AccessToken);
      return { isAuthenticated: true, detail: member.name };
    } catch (error) {
      return { isAuthenticated: false, detail: describeError(error) };
    }
  }

  async listTargets(ctx: ConnectorContext): Promise<ListTargetsResult> {
    try {
      const secret = parseSecret(ctx);
      return { targets: [{ id: secret.PersonId, name: `LinkedIn: ${secret.Name ?? secret.PersonId}` }] };
    } catch {
      return { targets: [] };
    }
  }

  async getLimits(): Promise<ConnectorLimits> {
    return limitsFromSpec(LINKEDIN_SPEC);
  }

  async deliver(ctx: ConnectorContext, post: Post): Promise<DeliverResult> {
    try {
      const secret = parseSecret(ctx);
      const author = `urn:li:person:${secret.PersonId}`;
      const media = post.media ?? [];
      if (media.length > (LINKEDIN_SPEC.maxAttachments ?? 20))
        throw new Error(`LinkedIn posts accept at most ${LINKEDIN_SPEC.maxAttachments} images`);
      if (media.some((m) => !m.contentType.toLowerCase().startsWith("image/")))
        throw new Error("LinkedIn integration currently supports images only, not video");
      if (!post.body.trim() && media.length === 0) throw new Error("LinkedIn posts require text or an image");

      const images: { id: string; altText?: string }[] = [];
      for (const item of media) {
        const raw = await this.mediaStore.fetch(item.container, item.key);
        const normalized = await normalizeMedia(raw, item.contentType, LINKEDIN_SPEC, item.framing);
        const id = await this.uploadImage(secret, author, normalized.bytes, normalized.contentType);
        images.push({ id, ...(item.alt ? { altText: item.alt } : {}) });
      }

      const body: Record<string, unknown> = {
        author,
        commentary: toLittleText(post.body),
        visibility: "PUBLIC",
        distribution: { feedDistribution: "MAIN_FEED", targetEntities: [], thirdPartyDistributionChannels: [] },
        lifecycleState: "PUBLISHED",
        isReshareDisabledByAuthor: false,
      };
      if (images.length === 1) body.content = { media: images[0] };
      else if (images.length > 1) body.content = { multiImage: { images } };

      const res = await this.api(secret, "/posts", { method: "POST", body: JSON.stringify(body) });
      // The created post's URN comes back in the x-restli-id header, not the body.
      const urn = res.headers.get("x-restli-id");
      if (!urn) throw new Error("LinkedIn did not return the created post id");
      return { success: true, externalId: urn, externalUrl: `https://www.linkedin.com/feed/update/${urn}/` };
    } catch (error) {
      return { success: false, error: describeError(error) };
    }
  }

  async deleteRemote(ctx: ConnectorContext, externalId: string): Promise<DeleteResult> {
    try {
      await this.api(parseSecret(ctx), `/posts/${encodeURIComponent(externalId)}`, { method: "DELETE" });
      return { success: true };
    } catch (error) {
      return { success: false, error: describeError(error) };
    }
  }

  /** Registers an upload with the Images API, then sends the bytes to the URL it returns. */
  private async uploadImage(secret: LinkedinSecret, owner: string, bytes: Buffer, contentType: string): Promise<string> {
    const init = await this.api(secret, "/images?action=initializeUpload", {
      method: "POST",
      body: JSON.stringify({ initializeUploadRequest: { owner } }),
    });
    const { value } = (await init.json()) as { value?: { uploadUrl?: string; image?: string } };
    if (!value?.uploadUrl || !value.image) throw new Error("LinkedIn did not return an image upload URL");
    const upload = await this.fetchImpl(value.uploadUrl, {
      method: "PUT",
      headers: { authorization: `Bearer ${secret.AccessToken}`, "content-type": contentType },
      body: bytes,
    });
    if (!upload.ok) throw new Error(`LinkedIn image upload failed with HTTP ${upload.status}`);
    return value.image;
  }

  private async api(secret: LinkedinSecret, path: string, init: { method: string; body?: string }): Promise<Response> {
    const res = await this.fetchImpl(`${API_URL}${path}`, {
      method: init.method,
      headers: {
        authorization: `Bearer ${secret.AccessToken}`,
        "LinkedIn-Version": LINKEDIN_VERSION,
        "X-Restli-Protocol-Version": "2.0.0",
        ...(init.body ? { "content-type": "application/json" } : {}),
      },
      body: init.body,
    });
    if (res.status === 401) throw new Error("LinkedIn rejected the access token; reconnect the account");
    if (!res.ok) {
      const text = await res.text();
      const message = (() => {
        try {
          return (JSON.parse(text) as { message?: string }).message;
        } catch {
          return undefined;
        }
      })();
      throw new Error(`LinkedIn ${init.method} ${path.split("?")[0]} failed with HTTP ${res.status}${message ? `: ${message}` : ""}`);
    }
    return res;
  }

  private provider(operationalSecretJson?: string | null): LinkedinOAuth2Provider {
    return new LinkedinOAuth2Provider(this.resolveApp(operationalSecretJson), this.fetchImpl);
  }

  private resolveApp(raw?: string | null): LinkedinAppCredentials {
    if (raw) {
      const parsed = JSON.parse(raw) as Partial<LinkedinAppCredentials>;
      if (parsed.clientId && parsed.clientSecret) return { clientId: parsed.clientId, clientSecret: parsed.clientSecret };
    }
    if (this.options.app) return this.options.app;
    throw new Error("LinkedIn app credentials not configured in the operational secret store");
  }
}

/**
 * Converts plain post text to LinkedIn's Little Text Format: reserved characters are escaped so they
 * show as typed, and `#word` hashtags (as core weaves tags into the body) become hashtag templates.
 */
export function toLittleText(text: string): string {
  const escape = (value: string) => value.replace(RESERVED, (c) => `\\${c}`);
  let out = "";
  let last = 0;
  for (const match of text.matchAll(HASHTAG)) {
    const [whole, lead, tag] = match;
    out += escape(text.slice(last, match.index)) + lead + `{hashtag|\\#|${escape(tag)}}`;
    last = match.index + whole.length;
  }
  return out + escape(text.slice(last));
}

function parseSecret(ctx: ConnectorContext): LinkedinSecret {
  if (ctx.secretJson === null) throw new Error("LinkedIn is not connected — connect the account");
  const secret = JSON.parse(ctx.secretJson) as Partial<LinkedinSecret>;
  if (!secret?.AccessToken || !secret.PersonId) throw new Error("missing LinkedIn credentials — reconnect the account");
  if (secret.TokenExpiresAt && Date.parse(secret.TokenExpiresAt) <= Date.now())
    throw new Error("LinkedIn access has expired (tokens last 60 days) — reconnect the account");
  return secret as LinkedinSecret;
}
