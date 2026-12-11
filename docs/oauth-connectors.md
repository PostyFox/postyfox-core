# OAuth "connect" flow for connectors

Some platforms let a user connect by clicking a button and authorising in the provider's UI, rather
than pasting API tokens. Today this covers **Bluesky** (atproto OAuth), **Tumblr** (OAuth 1.0a), **Instagram** (OAuth2, Business
Login for Instagram), **LinkedIn** (OAuth2), **SoFurry**, **DeviantArt** and **Studiofed** (OAuth2 with PKCE) and the **Fediverse** platforms (Mastodon, Pleroma, Akkoma, Friendica,
Iceshrimp, GoToSocial, Hometown and Pixelfed), all served by one generic megalodon connector that
auto-detects the instance's software (nodeinfo → SNS) and runs whichever authorisation the instance
uses (OAuth2 for Mastodon-family, MiAuth for Iceshrimp/Misskey-family).

The same generic start/callback plumbing serves three authorisation families. The connector fills in
the `requestToken` / `requestTokenSecret` / `verifier` fields differently, but core treats them
opaquely:

| Family | `requestToken` (correlation) | `verifier` (from callback) | Exchange credential |
|--------|------------------------------|----------------------------|---------------------|
| OAuth 1.0a (Tumblr) | request token | `oauth_verifier` | request token + verifier |
| OAuth2 (Mastodon-style, Instagram, LinkedIn) | random `state` echoed back | `code` | authorisation `code` |
| OAuth2 + PKCE (SoFurry, DeviantArt) | random `state` echoed back | `code` | authorisation `code` + code verifier (held in `requestTokenSecret`) |
| MiAuth (Iceshrimp/Misskey-family) | session token | *(none)* | stored session token |

The callback route accepts `oauth_token`/`oauth_verifier`, `state`/`code`, or `token`/`session`, and
the verifier is optional (MiAuth carries no callback code: the session token minted at start is what
gets exchanged).

## How it works

```
Browser ──"Connect"──▶ core POST /api/connectors/{id}/oauth/start
                         → connectors-node /oauth/request-token builds the provider authorise URL
                         → core stashes the request-token secret, returns the authorise URL
Browser ──redirect──▶ provider authorise page ──user approves──▶
Browser ──callback──▶ core GET /api/connectors/oauth/callback?<correlation>&<verifier>
                         → connectors-node /oauth/access-token exchanges for the access token
                         → core stores it as the connector's secret; popup closes
```

- The frontend opens the authorise URL in a popup and refreshes on completion (falls back to a
  full-page redirect if popups are blocked).
- Tumblr's OAuth1 tokens are long-lived, so there is no refresh to manage. Its per-user secret
  holds only `{OAuthToken, OAuthTokenSecret}`; the app (consumer) credentials live in the configured
  operational secret store.
- Instagram, SoFurry and DeviantArt tokens expire and are refreshed by core (see each section).

## Operator setup (Tumblr)

1. **Register a Tumblr application** at <https://www.tumblr.com/oauth/apps>. Note the **OAuth
   Consumer Key** and **Consumer Secret**.
2. Set the app's **Default callback URL** (and OAuth2 redirect if asked) to:

   ```
   {OAUTH_CALLBACK_BASE_URL}/api/connectors/oauth/callback
   ```

   For the local full-stack (behind the edge) that is:

   ```
   http://localhost:4180/api/connectors/oauth/callback
   ```

   For a deployed environment, use the public edge host, e.g.
   `https://app.postyfox.com/api/connectors/oauth/callback`. It **must match exactly**.
3. Sign in with a Keycloak account carrying the `postyfox-admin` realm role, open
   **Administration**, and set the Tumblr consumer key and consumer secret. They are stored as
   `TumblrConsumerKey` and `TumblrConsumerSecret`.

4. Configure the callback base URL for core-api (`OAuth__CallbackBaseUrl`). This is the public base
   the provider redirects back to.

   The callback base is sourced per stack:
   - **Local full stack** (`docker-compose.yml`, bundled edge): `OAUTH_CALLBACK_BASE_URL`
     (defaults to `http://localhost:4180`).
   - **Deployed** (`docker-compose.server.yml`, external edge): reuses **`PUBLIC_BASE_URL`**, the
     same public edge URL you already configure in `.env`, so there is no extra variable to set.

   If either operational secret is missing, Tumblr OAuth and delivery fail closed with a
   configuration error.

## Operator setup (Instagram)

Instagram uses **Business Login for Instagram** (Meta's newer, direct-to-Instagram OAuth2 flow,
not the older Facebook-Login-based Instagram Graph API). Only Business and Creator accounts are
eligible; personal accounts cannot authorise at all.

1. Create a Meta app at <https://developers.facebook.com/apps/> and add the **Instagram** product,
   configured for **Instagram API with Business Login**. Note the app's **Instagram app ID** and
   **Instagram app secret** (these are distinct from the app's general Facebook app ID/secret).
2. Set the app's OAuth redirect URI to:

   ```
   {OAUTH_CALLBACK_BASE_URL}/api/connectors/oauth/callback
   ```

   Same callback base as Tumblr (see above); it **must match exactly**.
3. Sign in with a Keycloak account carrying the `postyfox-admin` realm role, open
   **Administration**, and set the Instagram app ID and app secret. They are stored as
   `InstagramAppId` and `InstagramAppSecret`.
4. The callback base URL (`OAuth__CallbackBaseUrl` / `PUBLIC_BASE_URL`) is the same one already
   configured for Tumblr, so nothing extra to set there.

   If either operational secret is missing, Instagram OAuth and delivery fail closed with a
   configuration error, same as Tumblr.

**Token lifetime.** The connect flow yields a long-lived token (~60 days) stored as
`{AccessToken, IgUserId, ExpiresAt}`. Unlike Tumblr's OAuth1 tokens, this one expires: a background
sweeper (`ConnectorTokenRefreshSweeper`, hosted in the posting worker) refreshes it automatically
once it's within `ConnectorRefresh:RefreshWithinDays` (default 10) days of expiring; no user action
needed under normal operation. If a token lapses anyway (the sweeper was down for an extended
period, or Instagram revoked it), `isAuthenticated` starts failing and the user needs to reconnect.

**Media delivery.** Unlike every other connector, Instagram's Content Publishing API fetches media
by public URL (`image_url`/`video_url`) rather than accepting a direct upload. The connector stages
normalised bytes in the object store's `instagram-staging` container, and core-api serves them
anonymously at `${PUBLIC_BASE_URL}/api/media/staged/{uuid}.{ext}` (oauth2-proxy's skip-auth routes
must include that path, and the proxy must be restarted when they change). The staged object is
deleted once the attempt finishes, successful or not. `PUBLIC_BASE_URL` must be reachable from the
public internet, so Instagram delivery cannot be exercised end-to-end against a local-only dev stack
without a tunnel (e.g. ngrok). Feed and carousel images must be 4:5 to 1.91:1; one outside that range
needs the author's pad/crop choice (see ARCHITECTURE.md, aspect-ratio framing).

## Operator setup (SoFurry)

SoFurry's public API is documented at <https://developer.sofurry.com/dev-docs/>; its OAuth2 server
details come from `https://api.sofurry.com/.well-known/openid-configuration` (authorisation code
with PKCE, refresh tokens).

1. Sign in to SoFurry and register an OAuth application at <https://developer.sofurry.com/apps>.
   Note its **client ID** and **client secret**.
2. Set the application's redirect URI to:

   ```
   {OAUTH_CALLBACK_BASE_URL}/api/connectors/oauth/callback
   ```

   Same callback base as Tumblr and Instagram; it **must match exactly**.
3. Sign in with a Keycloak account carrying the `postyfox-admin` realm role, open
   **Administration**, and set the SoFurry client ID and client secret. They are stored as
   `SofurryClientId` and `SofurryClientSecret`, and loaded from the secret store whenever the
   connector starts a connect, completes one, or refreshes a token.

   If either operational secret is missing, SoFurry OAuth and refresh fail closed with a
   configuration error, same as Tumblr and Instagram.

**PKCE.** The code verifier is generated at start and carried, together with the callback URL, in
the pending authorisation's `requestTokenSecret`, which core keeps server-side until the callback.
Nothing about it reaches the browser.

**Scopes.** SoFurry's configuration advertises no upload scope, so none is requested; a user token
reaches the user's whole public API. If a real connection turns out to need one, it goes in
`sofurry-oauth.ts`.

**Token lifetime.** The connect flow stores `{AccessToken, RefreshToken, ExpiresAt}`. The same
sweeper that refreshes Instagram tokens renews SoFurry's once `ExpiresAt` falls within
`ConnectorRefresh:RefreshWithinDays`, using the refresh-token grant and keeping the old refresh token
when the server issues no new one. A refused refresh (revoked or expired refresh token) is logged and
the user must reconnect. The sweeper runs every `ConnectorRefresh:SweepIntervalHours` (default 12),
so this assumes access tokens live comfortably longer than that. SoFurry doesn't document its token
lifetime; if tokens turn out to be short-lived, delivery will need to refresh on use.

## Operator setup (DeviantArt)

DeviantArt's API is documented at <https://deviantart.readme.io/docs/authentication>. New apps use
OAuth 2.1: authorisation code with mandatory PKCE (S256) and exact redirect-URI matching.

1. Register an application at <https://www.deviantart.com/developers/register> as a **confidential**
   client. Note its **client_id** and **client_secret**.
2. Add the redirect URI to the application's whitelist:

   ```
   {OAUTH_CALLBACK_BASE_URL}/api/connectors/oauth/callback
   ```

   Same callback base as the other OAuth connectors. It **must match exactly**.
3. Sign in with a Keycloak account carrying the `postyfox-admin` realm role, open
   **Administration**, and set the DeviantArt client ID and client secret. They are stored as
   `DeviantartClientId` and `DeviantartClientSecret`.

   If either operational secret is missing, DeviantArt OAuth and refresh fail closed with a
   configuration error.

**Scopes.** `basic user stash publish`: `user` for `/user/whoami`, `stash` for uploading, `publish` for
turning the Sta.sh item into a deviation.

**Token lifetime.** Access tokens last one hour and refresh tokens three months. The connect flow
stores `{AccessToken, RefreshToken, ExpiresAt}`. Before core uses the connector (auth check, target
listing, delivery, automations) it refreshes the token once `ExpiresAt` is within five minutes and
persists the result, including any rotated refresh token. The sweeper also refreshes it on every run,
which keeps the refresh token alive while the connector is idle. A refused refresh means the user
must reconnect.

**Terms acceptance.** `/stash/publish` can fail with "Must accept DA submission policy" or "Must
accept DA terms of service". The current API spec has no field to accept them, so PostyFox sends
none and surfaces the error; the user resolves it on DeviantArt.

## Operator setup (Bluesky)

Bluesky uses atproto OAuth (see <https://atproto.com/specs/oauth>) as a **confidential client**:
pushed authorisation requests, PKCE, DPoP-bound tokens, and client assertions signed with PostyFox's
own key. A public client would be simpler, but atproto caps public-client sessions at two weeks,
which would force every user to reconnect fortnightly.

**Nothing to register.** atproto has no app registry: the `client_id` is the URL of PostyFox's client
metadata, which authorisation servers fetch themselves. What the deployment needs:

1. **An https public base URL with no port** (`PUBLIC_BASE_URL` / `OAuth__CallbackBaseUrl`, already
   set for the other OAuth connectors). connectors-node reads it as `PUBLIC_BASE_URL`. A plain-http
   local stack can't use Bluesky OAuth; app passwords still work there.
2. **The two public documents reachable without a session.** core-api serves
   `/api/connectors/oauth/bluesky/client-metadata.json` and `/api/connectors/oauth/bluesky/jwks.json`;
   oauth2-proxy's skip-auth routes must include them (they do in the shipped Helm values, server
   compose and `oauth2-proxy.cfg`), and the proxy must be restarted when the list changes.
3. **The signing key**, `BlueskyOAuthClientKey`, is generated automatically the first time it is
   needed and kept in the operational secret store. It appears on the **Administration** page.
   Replacing or deleting it invalidates every Bluesky OAuth connection: sessions are bound to the key
   that started them, so every user must reconnect.

**Scopes.** Granular permissions rather than `transition:generic`: create and delete posts, create
reposts, threadgates and postgates, upload images and video, and a service-auth token for
`com.atproto.repo.uploadBlob` on any PDS (Bluesky's video service uploads through it). See
`BLUESKY_OAUTH_SCOPE` in `bluesky-oauth.ts`.

**Callback.** The redirect carries `state`, `code` and `iss`; the callback route forwards `iss`, which
atproto requires the client to check against the expected authorisation server. The pending request
is keyed by the client library's state value, hashed into the secret name because base64url isn't
valid in every secret store.

**Token lifetime.** Access tokens are short-lived (minutes) and refresh tokens single-use. The secret
stores the DPoP key and token set with `ExpiresAt` set to the access token's expiry, so core refreshes
before use and the sweeper keeps the session alive. A refresh during any other operation returns the
replacement secret, which `HttpConnector` persists. Concurrent refreshes are serialised in
connectors-node, which therefore must stay a single replica (it already is, for FurAffinity).

**App passwords** remain as a fallback: the secure schema still offers an optional app password, and a
connector whose secret holds one logs in with it as before.

## Operator setup (LinkedIn)

LinkedIn posts go to the connected member's own feed through the versioned Posts API
(<https://learn.microsoft.com/linkedin/marketing/community-management/shares/posts-api>).

1. Create an app at <https://www.linkedin.com/developers/apps> (LinkedIn requires a Company Page to
   associate it with). On the **Products** tab add **Share on LinkedIn** and **Sign In with LinkedIn
   using OpenID Connect**; both are self-serve.
2. On the **Auth** tab add the redirect URL:

   ```
   {OAUTH_CALLBACK_BASE_URL}/api/connectors/oauth/callback
   ```

   Same callback base as the other OAuth connectors. It **must match exactly**.
3. Sign in with a Keycloak account carrying the `postyfox-admin` realm role, open
   **Administration**, and set the LinkedIn client ID and client secret. They are stored as
   `LinkedinClientId` and `LinkedinClientSecret`.

   If either operational secret is missing, LinkedIn OAuth fails closed with a configuration error.

**Scopes.** `openid profile` to identify the member (their id becomes the post's
`urn:li:person:{id}` author) and `w_member_social` to post and delete. Company Pages need
`w_organization_social` from LinkedIn's Community Management API, which requires LinkedIn's approval,
so they aren't supported.

**Token lifetime.** Access tokens last 60 days and LinkedIn issues refresh tokens only to approved
Marketing Developer Platform partners, so there is nothing to refresh: the user reconnects when the
token lapses. The secret stores `{AccessToken, TokenExpiresAt, PersonId, Name}`. The expiry is
deliberately not called `ExpiresAt`, which would enlist the connector in the refresh sweeper; once it
passes, the connector reports the connection as expired.

**API version.** Requests send `LinkedIn-Version: 202611` (`LINKEDIN_VERSION` in `linkedin.ts`).
LinkedIn supports each monthly version for at least a year, so bump it before that version is sunset.

## Operator setup (Iceshrimp / Fediverse)

**Nothing to configure.** Unlike Tumblr, the Fediverse connector registers its own application on the
user's instance dynamically at connect time (`registerApp`), so there are no operator-provided
consumer credentials or environment variables. The only requirement is the shared callback base
(`OAuth__CallbackBaseUrl` / `PUBLIC_BASE_URL`, already set for Tumblr) so the instance can redirect
back to `{base}/api/connectors/oauth/callback`.

The user supplies their **instance URL** in the connector's config; the connect flow then detects the
instance's software (nodeinfo → megalodon SNS) and mints the app + session token per connect. The
per-user secret holds only `{AccessToken, Sns}`.

> **Note:** Misskey-family MiAuth redirects back to the registered callback and the exact query
> parameter carrying the session token can vary by instance software/version. The callback route
> accepts `token`/`session`/`state` as correlation candidates; verify against your target instance if
> a connect appears to succeed in the provider UI but does not complete.

## Operator setup (Studiofed)

**Nothing to configure.** Like the Fediverse connector, the Studiofed connector registers PostyFox on
the user's server at connect time (`POST /api/v1/apps`), so it needs only the shared callback base
(`OAuth__CallbackBaseUrl` / `PUBLIC_BASE_URL`). The user enters their server URL; the per-user secret
holds the tokens plus the app's client id and secret, which refreshing needs.

## Adding another OAuth connector

- **connectors-node**: implement an `OAuthProvider` (`startAuthorization` / `completeAuthorization`)
  and attach it to the connector's `oauth` property (see `connectors/tumblr-oauth.ts` for OAuth1,
  `connectors/instagram-oauth.ts` for a "static app credentials + OAuth2 code exchange" example, or
  `connectors/megalodon.ts` for instance-scoped OAuth2/MiAuth). `startAuthorization` receives the
  connector's `configJson` for instance-scoped providers.
- **core**: set `SupportsOAuth: true` on the connector's `ConnectorDescriptor`. The generic
  start/callback endpoints and `HttpConnector` forwarding handle the rest.
- The frontend needs no per-platform change: it shows the "Connect" button whenever
  `/api/services` reports `supportsOAuth: true`.
- **If the token expires** (Tumblr's and the Fediverse's don't; Instagram's does): implement
  `Connector.refresh` in connectors-node and have the connector class implement
  `IRefreshableConnector` on the core side (see `instagram.ts` / `HttpConnector.RefreshTokenAsync`).
  The connector's secret JSON must carry an `ExpiresAt` field: `ConnectorTokenRefreshService` reads
  it generically across every `IRefreshableConnector`, so a new expiring-token platform needs no
  sweeper changes, only the connector-level `refresh` implementation. An already-expired token is
  also refreshed before use (`ConnectorTokenRefreshService.RefreshIfExpiredAsync`), which is what
  keeps hour-long tokens such as DeviantArt's usable.
