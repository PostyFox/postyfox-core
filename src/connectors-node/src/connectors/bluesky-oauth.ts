import { Agent } from "@atproto/api";
import {
  JoseKey,
  NodeOAuthClient,
  requestLocalLock,
  type NodeSavedSession,
  type NodeSavedState,
} from "@atproto/oauth-client-node";
import { fetchWithUserAgent } from "../user-agent.js";
import type { OAuthCompleteResult, OAuthProvider, OAuthStartResult } from "../types.js";

/**
 * Least-privilege atproto permissions for what the Bluesky connector does: create/delete posts,
 * repost (deleting an earlier repost so it can be repeated), gate replies and quotes, read replies, upload images and video. Video goes through Bluesky's video
 * service, which needs a service-auth token for the account's PDS (any PDS, hence `aud=*`).
 */
export const BLUESKY_OAUTH_SCOPE = [
  "atproto",
  "repo:app.bsky.feed.post",
  "repo:app.bsky.feed.repost?action=create&action=delete",
  "repo:app.bsky.feed.threadgate?action=create",
  "repo:app.bsky.feed.postgate?action=create",
  "blob:image/*",
  "blob:video/*",
  "rpc:com.atproto.repo.uploadBlob?aud=*",
  // Reading replies for the comment poller, proxied by the PDS to the AppView.
  "rpc:app.bsky.feed.getPostThread?aud=*",
].join(" ");

const CALLBACK_PATH = "/api/connectors/oauth/callback";
const METADATA_PATH = "/api/connectors/oauth/bluesky/client-metadata.json";
const JWKS_PATH = "/api/connectors/oauth/bluesky/jwks.json";

/** The connector secret for an OAuth connection. `ExpiresAt` (access token) drives core's refresh. */
export interface BlueskyOAuthSecret {
  Did: string;
  Session: NodeSavedSession;
  ExpiresAt?: string;
}

export function isBlueskyOAuthSecret(secret: unknown): secret is BlueskyOAuthSecret {
  const s = secret as Partial<BlueskyOAuthSecret> | null;
  return !!s && typeof s.Did === "string" && !!s.Session?.tokenSet;
}

/** A restored OAuth session as the connector uses it. */
export interface BlueskyOAuthUse {
  agent: Agent;
  did: string;
  pdsUrl: URL;
  /** The secret to persist when tokens were refreshed during this use, otherwise undefined. */
  updatedSecretJson(): string | undefined;
}

export interface BlueskyOAuthSessions {
  open(secret: BlueskyOAuthSecret, operationalSecretJson: string | null | undefined): Promise<BlueskyOAuthUse>;
  /** Forces a token refresh. Returns the new secret, or null if the session is gone. */
  refresh(secret: BlueskyOAuthSecret, operationalSecretJson: string | null | undefined): Promise<string | null>;
}

/**
 * Newest known session per DID. Refresh tokens are single-use, so a session refreshed by one request
 * must win over the older copy a concurrent request was handed by core before the refresh was
 * persisted. This only holds within one process: connectors-node runs as a single replica.
 */
const sessions = new Map<string, NodeSavedSession>();
const pendingStates = new Map<string, NodeSavedState>();
const clients = new Map<string, Promise<NodeOAuthClient>>();

function publicBaseUrl(env: NodeJS.ProcessEnv = process.env): string {
  const raw = env.PUBLIC_BASE_URL?.trim();
  if (!raw) throw new Error("Bluesky OAuth needs PUBLIC_BASE_URL");
  const url = new URL(raw);
  // atproto client_ids must be https with no port; plain-http local stacks use an app password.
  if (url.protocol !== "https:" || url.port)
    throw new Error("Bluesky OAuth needs an https PUBLIC_BASE_URL without a port; use an app password locally");
  return url.origin;
}

function clientFor(operationalSecretJson: string | null | undefined): Promise<NodeOAuthClient> {
  const privateJwk = (operationalSecretJson ? JSON.parse(operationalSecretJson) : null)?.privateJwk as
    | string
    | undefined;
  if (!privateJwk) throw new Error("Bluesky OAuth client key is not configured");
  const base = publicBaseUrl();
  const cacheKey = `${base}\n${privateJwk}`;
  let client = clients.get(cacheKey);
  if (!client) {
    client = (async () =>
      new NodeOAuthClient({
        clientMetadata: {
          client_id: `${base}${METADATA_PATH}`,
          client_name: "PostyFox",
          client_uri: base,
          redirect_uris: [`${base}${CALLBACK_PATH}`],
          grant_types: ["authorization_code", "refresh_token"],
          response_types: ["code"],
          scope: BLUESKY_OAUTH_SCOPE,
          application_type: "web",
          token_endpoint_auth_method: "private_key_jwt",
          token_endpoint_auth_signing_alg: "ES256",
          dpop_bound_access_tokens: true,
          jwks_uri: `${base}${JWKS_PATH}`,
        },
        keyset: [await JoseKey.fromJWK(privateJwk)],
        stateStore: {
          set: async (key, state) => void pendingStates.set(key, state),
          get: async (key) => pendingStates.get(key),
          del: async (key) => void pendingStates.delete(key),
        },
        sessionStore: {
          set: async (sub, session) => void sessions.set(sub, session),
          get: async (sub) => sessions.get(sub),
          del: async (sub) => void sessions.delete(sub),
        },
        requestLock: requestLocalLock,
        fetch: fetchWithUserAgent,
      }))();
    client.catch(() => clients.delete(cacheKey));
    clients.set(cacheKey, client);
  }
  return client;
}

function serializeSecret(did: string, session: NodeSavedSession): string {
  const secret: BlueskyOAuthSecret = { Did: did, Session: session, ExpiresAt: session.tokenSet.expires_at };
  return JSON.stringify(secret);
}

/** Keeps whichever of the cached and incoming sessions was issued last. */
function adopt(secret: BlueskyOAuthSecret): void {
  const cached = sessions.get(secret.Did);
  const incoming = secret.Session.tokenSet.expires_at ?? "";
  if (!cached || (cached.tokenSet.expires_at ?? "") < incoming) sessions.set(secret.Did, secret.Session);
}

export const defaultBlueskyOAuthSessions: BlueskyOAuthSessions = {
  async open(secret, operationalSecretJson) {
    const client = await clientFor(operationalSecretJson);
    adopt(secret);
    const before = sessions.get(secret.Did);
    const session = await client.restore(secret.Did);
    const { aud } = await session.getTokenInfo(false);
    return {
      agent: new Agent(session),
      did: session.did,
      pdsUrl: new URL(aud),
      updatedSecretJson() {
        const after = sessions.get(secret.Did);
        return after && after !== before && after !== secret.Session ? serializeSecret(secret.Did, after) : undefined;
      },
    };
  },
  async refresh(secret, operationalSecretJson) {
    const client = await clientFor(operationalSecretJson);
    adopt(secret);
    await client.restore(secret.Did, true);
    const after = sessions.get(secret.Did);
    return after ? serializeSecret(secret.Did, after) : null;
  },
};

/** atproto OAuth "connect" flow, plus the public client documents core serves for it. */
export class BlueskyOAuthProvider implements OAuthProvider {
  async startAuthorization(input: {
    callbackUrl: string;
    operationalSecretJson?: string | null;
    configJson?: string;
  }): Promise<OAuthStartResult> {
    const client = await clientFor(input.operationalSecretJson);
    const expected = `${publicBaseUrl()}${CALLBACK_PATH}`;
    if (input.callbackUrl !== expected)
      throw new Error(`Bluesky OAuth callback ${input.callbackUrl} does not match PUBLIC_BASE_URL (${expected})`);
    const handle = (JSON.parse(input.configJson || "{}") as { Handle?: string }).Handle?.trim();
    if (!handle) throw new Error("missing Bluesky Handle in config");

    // The authorise URL carries only a PAR request_uri, so find the state the client stored through
    // our own correlation value. Core keeps the state server-side until the callback.
    const correlation = crypto.randomUUID();
    const url = await client.authorize(handle, { scope: BLUESKY_OAUTH_SCOPE, state: correlation });
    const entry = [...pendingStates].find(([, state]) => state.appState === correlation);
    if (!entry) throw new Error("Bluesky OAuth did not record its authorization state");
    pendingStates.delete(entry[0]);
    return { authorizeUrl: url.toString(), requestToken: entry[0], requestTokenSecret: JSON.stringify(entry[1]) };
  }

  async completeAuthorization(input: {
    requestToken: string;
    requestTokenSecret: string;
    verifier: string;
    operationalSecretJson?: string | null;
    issuer?: string | null;
  }): Promise<OAuthCompleteResult> {
    const client = await clientFor(input.operationalSecretJson);
    pendingStates.set(input.requestToken, JSON.parse(input.requestTokenSecret) as NodeSavedState);
    const params = new URLSearchParams({ state: input.requestToken, code: input.verifier });
    if (input.issuer) params.set("iss", input.issuer);
    const { session } = await client.callback(params);
    const saved = sessions.get(session.did);
    if (!saved) throw new Error("Bluesky OAuth produced no session");
    return { secretJson: serializeSecret(session.did, saved) };
  }

  async clientDocument(name: string, operationalSecretJson?: string | null): Promise<unknown> {
    const client = await clientFor(operationalSecretJson);
    if (name === "client-metadata") return client.clientMetadata;
    if (name === "jwks") return client.jwks;
    throw new Error(`unknown OAuth client document '${name}'`);
  }
}
