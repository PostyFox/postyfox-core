import { randomUUID } from "node:crypto";
import type { OAuthCompleteResult, OAuthProvider, OAuthStartResult } from "../types.js";
import { fetchWithUserAgent } from "../user-agent.js";

// From learn.microsoft.com/linkedin/shared/authentication/authorization-code-flow and
// .../self-serve/sign-in-with-linkedin-v2. LinkedIn documents no PKCE for this flow.
const AUTHORIZE_URL = "https://www.linkedin.com/oauth/v2/authorization";
const TOKEN_URL = "https://www.linkedin.com/oauth/v2/accessToken";
export const USERINFO_URL = "https://api.linkedin.com/v2/userinfo";
// `openid profile` (Sign In with LinkedIn using OpenID Connect) identify the member; `w_member_social`
// (Share on LinkedIn) posts and deletes as them. Both products are self-serve.
const SCOPES = "openid profile w_member_social";

export interface LinkedinAppCredentials {
  clientId: string;
  clientSecret: string;
}

/**
 * Secret persisted for a LinkedIn connector. Tokens last 60 days and self-serve apps get no refresh
 * token, so the user reconnects when it lapses. The expiry is deliberately not named `ExpiresAt`:
 * that field opts a connector into core's refresh sweeper, which has nothing to refresh here.
 */
export interface LinkedinSecret {
  AccessToken: string;
  /** ISO-8601 access-token expiry. */
  TokenExpiresAt?: string;
  /** The member's id (`sub`), used as `urn:li:person:{id}`. */
  PersonId: string;
  Name?: string;
}

interface TokenResponse {
  access_token?: string;
  expires_in?: number;
}

/** LinkedIn's OAuth 2.0 authorization-code flow for a confidential client. */
export class LinkedinOAuth2Provider implements OAuthProvider {
  constructor(
    private readonly app: LinkedinAppCredentials,
    private readonly fetchImpl: typeof fetch = fetchWithUserAgent,
  ) {}

  async startAuthorization({ callbackUrl }: { callbackUrl: string }): Promise<OAuthStartResult> {
    const state = randomUUID();
    const url = new URL(AUTHORIZE_URL);
    url.searchParams.set("response_type", "code");
    url.searchParams.set("client_id", this.app.clientId);
    url.searchParams.set("redirect_uri", callbackUrl);
    url.searchParams.set("scope", SCOPES);
    url.searchParams.set("state", state);
    // The token exchange must repeat the redirect_uri; core keeps requestTokenSecret server-side.
    return { authorizeUrl: url.toString(), requestToken: state, requestTokenSecret: JSON.stringify({ callbackUrl }) };
  }

  async completeAuthorization({
    requestTokenSecret,
    verifier,
  }: {
    requestTokenSecret: string;
    verifier: string;
  }): Promise<OAuthCompleteResult> {
    const { callbackUrl } = JSON.parse(requestTokenSecret) as { callbackUrl: string };
    const res = await this.fetchImpl(TOKEN_URL, {
      method: "POST",
      headers: { "content-type": "application/x-www-form-urlencoded", accept: "application/json" },
      body: new URLSearchParams({
        grant_type: "authorization_code",
        code: verifier,
        redirect_uri: callbackUrl,
        client_id: this.app.clientId,
        client_secret: this.app.clientSecret,
      }),
    });
    const text = await res.text();
    if (!res.ok) throw new Error(`LinkedIn token request failed (${res.status}): ${text.slice(0, 500)}`);
    const token = JSON.parse(text) as TokenResponse;
    if (!token.access_token) throw new Error("LinkedIn token response had no access token");

    // Resolve the member once here, so delivery needs no extra call to find its author URN.
    const member = await fetchMember(this.fetchImpl, token.access_token);
    const secret: LinkedinSecret = {
      AccessToken: token.access_token,
      TokenExpiresAt:
        typeof token.expires_in === "number" ? new Date(Date.now() + token.expires_in * 1000).toISOString() : undefined,
      PersonId: member.sub,
      Name: member.name,
    };
    return { secretJson: JSON.stringify(secret) };
  }
}

/** The authenticated member from OpenID Connect userinfo. */
export async function fetchMember(fetchImpl: typeof fetch, accessToken: string): Promise<{ sub: string; name?: string }> {
  const res = await fetchImpl(USERINFO_URL, { headers: { authorization: `Bearer ${accessToken}` } });
  const text = await res.text();
  if (res.status === 401) throw new Error("LinkedIn rejected the access token; reconnect the account");
  if (!res.ok) throw new Error(`LinkedIn userinfo failed with HTTP ${res.status}: ${text.slice(0, 300)}`);
  const member = JSON.parse(text) as { sub?: string; name?: string };
  if (!member.sub) throw new Error("LinkedIn userinfo returned no member id");
  return { sub: member.sub, name: member.name };
}
