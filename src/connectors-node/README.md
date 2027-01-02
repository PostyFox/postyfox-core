# connectors-node

The **connectors-node** service is part of the PostyFox platform. It exposes
social-platform "connectors" behind a small, stateless HTTP contract that the
C# posting worker calls to delegate delivery for platforms whose best libraries
are Node-only:

- **Bluesky** via [`@atproto/api`](https://www.npmjs.com/package/@atproto/api)
- **Tumblr** via [`tumblr.js`](https://www.npmjs.com/package/tumblr.js)
- **FurAffinity** via its authenticated HTML forms
- **Toyhouse** via its authenticated HTML forms
- **X** via [`rettiwt-api`](https://github.com/Rishikant181/Rettiwt-API) and a paired browser session
- **Ko-fi** via its authenticated site forms
- **SoFurry** via its documented public API and an OAuth2 + PKCE connect flow
- **DeviantArt** via its documented API (Sta.sh submit + publish) and an OAuth2 + PKCE connect flow
- **Inkbunny** via its documented API, logging in with the account's password once and keeping only the session
- **LinkedIn** via the versioned Posts and Images APIs and an OAuth2 connect flow
- **Studiofed** via its `@studiofed/client` library and an OAuth2 + PKCE connect flow against the user's server
- **Artconomy** via the JSON API its own frontend uses, with a paired browser session
- **Instagram** via the Instagram Content Publishing API (Business Login for Instagram)
- **Fediverse** (Mastodon, Pleroma, Akkoma, Friendica, Iceshrimp, GoToSocial, Hometown, Pixelfed) via
  [`megalodon`](https://github.com/h3poteto/megalodon), one generic connector with an OAuth2 / MiAuth
  connect flow

The service is intentionally small and holds no state: every request carries
the credentials/config it needs.

## Stack

- TypeScript (NodeNext / ES2022, strict)
- [Fastify](https://fastify.dev/) HTTP server
- Node's built-in test runner (`node --test`) driven through `tsx`

## Environment variables

| Variable         | Default | Description                                                                 |
| ---------------- | ------- | --------------------------------------------------------------------------- |
| `PORT`           | `8090`  | TCP port the server binds to (`0.0.0.0`).                                    |
| `INTERNAL_TOKEN` | _unset_ | Shared secret. When set, all routes except `/health` require a match. When unset, auth is disabled (dev mode). |
| `OBJECT_STORE_SERVICE_URL` | _unset_ | S3-compatible endpoint used to fetch media bytes, e.g. `http://minio:9000`. Leave unset for real AWS S3. |
| `OBJECT_STORE_ACCESS_KEY`  | _unset_ | Object-store access key id. |
| `OBJECT_STORE_SECRET_KEY`  | _unset_ | Object-store secret access key. |
| `OBJECT_STORE_BUCKET`      | `postyfox` | Single bucket that holds every media container. |
| `OBJECT_STORE_FORCE_PATH_STYLE` | `true` | Path-style addressing (required by MinIO and most self-hosted stores). Set `false` for virtual-host style. |
| `OBJECT_STORE_REGION`      | `us-east-1` | S3 region. |
| `RATE_LIMIT_MAX` | `600` | Requests per client IP per minute; `/health` is exempt. Over the limit returns `429`. |
| `PUBLIC_BASE_URL` | _unset_ | Public edge URL. Instagram fetches staged media from `${PUBLIC_BASE_URL}/api/media/staged/{key}`; Instagram delivery fails without it. |
| `ALLOW_PRIVATE_INSTANCES` | `false` | Fediverse and Studiofed instances, and Bluesky PDSs, must be on a public address and use https. Set `true` to allow private addresses and plain http. |

### Media object store

`deliver` no longer receives inline base64 bytes. Each `post.media` item is a
**reference** into an S3-compatible object store. The service fetches the bytes
itself from the single bucket named by `OBJECT_STORE_BUCKET`, using the object
key `` `${container}/${key}` `` (e.g. container `media`, key `u1/abc/pic.png` →
S3 key `media/u1/abc/pic.png`). A fetch failure is caught and returned as
`{ "success": false, "error": "..." }`, it never crashes the request.

## Authentication

Every request except `GET /health` must send header
`X-Internal-Token: <INTERNAL_TOKEN>`. A missing or wrong token returns `401`.
If `INTERNAL_TOKEN` is not configured, all requests are allowed (dev only).

## HTTP contract

`:platform` is one of `BlueSky`, `Tumblr`, `FurAffinity`, `Toyhouse`, `X`, `Kofi`, `Artconomy`,
`SoFurry`, `DeviantArt`, `Inkbunny`, `LinkedIn`, `Studiofed`, `Instagram`, `Mastodon`, `Pleroma`, `Akkoma`, `Friendica`, `Iceshrimp`,
`GoToSocial`, `Hometown` or `Pixelfed` (case-insensitive). Unknown platforms return
`404 { "error": "unknown platform" }`. Optional routes (`limits`, `repost`, `delete`, `comments`, `refresh-token`,
`oauth/*`) return `400 { "error": "<capability> not supported" }` for a platform that lacks them, and
a thrown error returns `502 { "error": "..." }`.

The **context object** used by every endpoint:

```json
{
  "connectorId": "string",
  "userId": "string",
  "configJson": "string (JSON)",
  "secretJson": "string (JSON) | null",
  "operationalSecretJson": "string (JSON) | null",
  "targetId": "string | null"
}
```

`configJson`, `secretJson` and `operationalSecretJson` are JSON **strings** that the service parses.
`operationalSecretJson` carries operator-managed app credentials (e.g. Tumblr's consumer key), read
by core from the secret store.

### `GET /health`

```json
200 { "status": "ok" }
```

### `POST /connectors/:platform/is-authenticated`

Body: the context object.

```json
200 { "isAuthenticated": true, "detail": "optional string" }
```

### `POST /connectors/:platform/list-targets`

Body: the context object.

```json
200 { "targets": [ { "id": "string", "name": "string" } ] }
```

### `POST /connectors/:platform/limits`

Body: the context object. Every connector implements it; Fediverse connectors query the instance
live.

```json
200 {
  "maxContentLength": 500, "maxMediaAttachments": 4, "supportedMimeTypes": ["image/png"],
  "imageSizeLimit": 10485760, "videoSizeLimit": 41943040,
  "imageMaxWidth": null, "imageMaxHeight": null, "videoMaxWidth": null, "videoMaxHeight": null,
  "imageMinAspectRatio": null, "imageMaxAspectRatio": null
}
```

Sizes are bytes; `null` means not reported / no cap. The aspect-ratio bounds drive the frontend's
pad/crop prompt (issue #39).

### `POST /connectors/:platform/deliver`

Body:

```json
{
  "context": { ...context object... },
  "post": {
    "title": "string | null",
    "body": "string",
    "tags": ["string"],
    "rating": "general | mature | adult | extreme | null",
    "media": [ { "container": "string", "key": "string", "contentType": "string", "alt": "string | null",
                 "isDefault": "boolean?", "framing": "object?" } ]
  }
}
```

```json
200 { "success": true, "externalId": "string", "externalUrl": "string", "error": "string" }
```

`deliver` never throws on platform errors: it returns
`{ "success": false, "error": "..." }`.

> **Media:** each `post.media` item is an object-store reference. The service
> fetches the bytes from `OBJECT_STORE_BUCKET` at key `` `${container}/${key}` ``,
> **normalises them to the platform's limits** (see below), uploads them, and
> applies `alt` as the image's alt text. Bluesky attaches up to 4 images as an
> `app.bsky.embed.images` embed; Tumblr creates an NPF photo post. Text-only posts
> are unaffected, except on Instagram, which has no text-only post type and rejects
> a `deliver` call with empty `media` outright (see below). `isDefault` marks the
> image single-image platforms use; `framing` is the author's pad/crop choice.

### `POST /connectors/:platform/repost` and `POST /connectors/:platform/delete`

Body: `{ "context": { ...context object... }, "externalId": "string" }`, where `externalId` is what
`deliver` returned. Used by post automations (repost or delete after a delay).

```json
repost 200 { "success": true, "externalId": "string", "externalUrl": "string", "error": "string" }
delete 200 { "success": true, "error": "string" }
```

Repost: Bluesky, Fediverse, Studiofed. Delete: Bluesky, Tumblr, Fediverse, Inkbunny, Studiofed.

### `POST /connectors/:platform/comments`

Body: `{ "context": { ...context object... }, "posts": [{ "externalId": "string", "externalUrl": "string|null" }] }`:
one account's delivered posts. Read one after another; a 429 stops the batch and the posts not
reached are left out of `posts`. A post the platform no longer has comes back `gone`. `text` is
plain text; a thread's own parts are not comments.

```json
200 {
  "posts": [{ "externalId": "string", "comments": [{ "id": "string", "authorName": "string", "authorUrl": "string",
              "text": "string", "url": "string", "postedAt": "ISO-8601" }], "gone": false, "error": "string" }],
  "rateLimited": false, "retryAfterSeconds": 60, "error": "string", "secretJson": "string"
}
```

Bluesky (`getPostThread`), Fediverse (status context), Studiofed (`comments.list`), DeviantArt
(`/comments/deviation`, needs the `browse` scope) and Tumblr (reply notes).

### `POST /connectors/:platform/refresh-token`

Body: the context object. Implemented by connectors whose token expires (Instagram, SoFurry,
DeviantArt, Studiofed) and by Inkbunny, whose session lapses when idle; returns `400 { "error": "refresh not supported" }` for any other platform.

```json
200 { "secretJson": "string (JSON) | null" }
```

`secretJson: null` means the platform declined the refresh (the caller keeps the existing secret
and the user must reconnect); a thrown error still returns `502` like every other route. Driven by
a background sweeper on the core side (`ConnectorTokenRefreshSweeper`), never a user action. Core
also refreshes an already-expired token before use (`RefreshIfExpiredAsync`), which keeps DeviantArt's
one-hour tokens usable.

### `POST /connectors/:platform/oauth/request-token`

Body: `{ "callbackUrl": "string", "configJson": "string?", "operationalSecretJson": "string | null" }`.

```json
200 { "authorizeUrl": "string", "requestToken": "string", "requestTokenSecret": "string" }
```

`requestToken` correlates the callback (OAuth1 request token, OAuth2 `state`, or MiAuth session);
`requestTokenSecret` stays server-side in core until the callback (PKCE connectors keep the code
verifier there).

### `POST /connectors/:platform/oauth/access-token`

Body: `{ "requestToken": "string", "requestTokenSecret": "string", "verifier": "string",
"operationalSecretJson": "string | null" }`.

```json
200 { "secretJson": "string (JSON)" }
```

The returned `secretJson` is stored as the connector's secret. See
[docs/oauth-connectors.md](../../docs/oauth-connectors.md) for the per-platform flows.

### Media normalisation (mandatory core step)

Every connector **must** route fetched bytes through `normalizeMedia()` from
`src/media/` before uploading: this is a core building block, not per-connector
glue. It resizes/re-encodes still images (`sharp`) and transcodes video and
animated GIFs (`fluent-ffmpeg`) to the platform's `MediaSpec` (`src/media/specs.ts`):
max dimensions / bytes / duration, accepted formats and attachment count. Sources
in an unaccepted format are converted; media that can't be brought within the limits
fails that delivery cleanly. Fediverse connectors merge the instance's live limits
(`mergeLiveLimits`) over the static spec. Adding a new connector means calling
`normalizeMedia(bytes, contentType, spec)` right after `mediaStore.fetch`, never
upload raw bytes. The runtime image installs the `ffmpeg` binary for the video path.

Video reaches each platform in its own shape (issue #40): Bluesky embeds a single video as
`app.bsky.embed.video`, uploaded through Bluesky's video service (`video.bsky.app`) and polled until
processed, with an animated GIF presented as a GIF; a post takes one video or up to four images.
Tumblr sends it as an NPF `video` block, at most one per post.

Image-only platforms that accept GIF (FurAffinity, Toyhouse, Ko-fi, Artconomy, SoFurry, DeviantArt)
offer a `VideoAsGif` post option. When it is `"true"`, `withVideoAsGif` presents each video as the GIF
it will become, so the connector's own GIF checks apply, and `fetchMedia` converts it
(`videoToGif`): videos over 30 seconds are refused, then the GIF is built at 12 fps / 480px wide and
retried at 8 fps / 320px if it exceeds the platform's image byte cap. The audio is dropped, which is
why it is opt-in per target.

## Connector credential shapes

### Bluesky

- `configJson` → `{ "Handle": "alice.bsky.social", "Languages": "en" }`. `Languages` is the default;
  the post options `Languages`, `Replies` and `Quotes` arrive merged over config at delivery.
- `secretJson` is either an atproto OAuth session, `{ "Did", "Session", "ExpiresAt" }` (written by the
  connect flow, see `bluesky-oauth.ts`), or the fallback `{ "AppPassword": "xxxx-xxxx-xxxx-xxxx" }`.
- `operationalSecretJson` → `{ "privateJwk": "…" }`, the confidential-client signing key core
  generates (see [OAuth connectors](../../docs/oauth-connectors.md#bluesky)).
- OAuth sessions use single-use refresh tokens. Any operation that refreshes them returns the new
  session as `secretJson` and core persists it; `refresh-token` renews ahead of expiry. Sessions are
  cached per DID in-process so concurrent requests use the newest tokens, which relies on running a
  single connectors-node replica.
- `list-targets` returns a single target `{ id: handle, name: "Bluesky: <handle>" }`.
- `deliver` posts `post.body` with markdown links (`[text](https://url)`) and
  `**bold**` stripped to their visible text, link facets over that text and over
  any bare http(s) URL, plus atproto's mention/hashtag detection (unresolved
  mentions dropped). `Languages` (up to three BCP-47 tags) becomes the post's `langs`.
  `Replies` (`nobody`, or a comma list of `mentioned`, `following`, `followers`) adds a threadgate and
  `Quotes: disabled` a postgate; a gated post and its gates are written in one `applyWrites` under a
  shared rkey. Returns `externalId` = post `uri`+`cid`,
  `externalUrl` = `https://bsky.app/profile/<handle>/post/<rkey>`.

### Tumblr

- `configJson` → `{ "Username": "myblog" }` (blog identifier)
- `secretJson` → per-user OAuth1 credentials:
  `{ "OAuthToken": "", "OAuthTokenSecret": "" }`
- `operationalSecretJson` → Vault-sourced app credentials:
  `{ "consumerKey": "", "consumerSecret": "" }`
- `list-targets` returns the user's blogs as `{ id: blog.name, name: blog.title || blog.name }`.
- `deliver` creates an NPF post (text, photo, or one video block) and returns the post `id` and
  `post_url`. `delete` removes it.

### Instagram

- No `configJson` fields: Business Login for Instagram carries no per-account config, the connect
  flow itself determines which IG business/creator account is linked.
- `secretJson` → `{ "AccessToken": "", "IgUserId": "", "ExpiresAt": "2026-09-01T00:00:00Z" }`. The
  token is long-lived (~60 days); `ExpiresAt` is what the core token-refresh sweeper reads to decide
  when a refresh is due.
- `operationalSecretJson` → Vault-sourced app credentials: `{ "appId": "", "appSecret": "" }`.
- `list-targets` returns the single linked account as `{ id: IgUserId, name: "@username" }`
  (Business Login tokens are scoped to one IG user).
- `deliver` **requires at least one media item** (Instagram has no text-only post type) and
  publishes via the create-container-then-publish flow: a single image/video container, or one
  child container per item plus a parent `CAROUSEL` container for several. Every container is
  polled until Instagram finishes processing it before it is used or published. Unlike every other
  connector here, Instagram fetches media **by URL** rather than accepting a direct upload, so
  normalised bytes are written to the object store's `instagram-staging` container
  (`MediaStore.put`) and served anonymously by core-api at
  `${PUBLIC_BASE_URL}/api/media/staged/{key}`, then deleted once the attempt finishes. This only
  works when `PUBLIC_BASE_URL` is reachable from the public internet, so a local dev stack needs a
  tunnel.
- `refresh` exchanges the still-valid token for a new one, resetting the 60-day expiry.

### SoFurry

- Optional `configJson` fields (per-submission options): `Type` (an image type id, `11` Drawing by
  default; the category is the type rounded down to ten), `Privacy` (`3` Public by default, `2`
  Unlisted, `1` Private), `FolderIds` (comma-separated), `AllowComments` / `AllowDownloads`
  (`"false"` to turn off), `WorkInProgress` / `PixelPerfect` (`"true"` to turn on).
- `secretJson` → `{ "AccessToken": "", "RefreshToken": "", "ExpiresAt": "2026-11-01T00:00:00Z" }`, from
  the OAuth2 + PKCE connect flow. `refresh-token` renews it with the refresh-token grant.
- `operationalSecretJson` → Vault-sourced app credentials: `{ "clientId": "", "clientSecret": "" }`.
- `deliver` follows the [documented](https://developer.sofurry.com/dev-docs/) workflow: create an
  empty draft (`PUT /v1/submission`), attach each image (`POST /v1/submission/{id}/content`), then set
  the metadata, which publishes it (`POST /v1/submission/{id}`), and add it to any chosen folders.
  Needs a title (under 255 characters), a rating (Clean/Mature/Adult; Extreme maps to Adult) and
  1 to 10 JPEG, PNG, GIF or WebP images; at most 100 tags. Folder ids are checked against the
  account's folders before anything is posted, and a non-Clean rating is refused up front when the
  account has adult content off. `externalUrl` is `https://sofurry.com/s/<id>`.
- A failure after the draft is created leaves a private draft on the account; the API has no delete.

### Inkbunny

- `configJson` → `{ "Username": "" }`, plus optional per-submission options: `Type` (an image type id,
  `1` Picture/Pinup by default), `Nudity` / `Violence` / `SexualThemes` / `StrongViolence` (`"true"`
  sets the content tag), `Scraps` / `FriendsOnly` / `BlockGuests` (`"true"` to turn on) and
  `NotifyWatchers` (`"false"` publishes without notifying watchers).
- `secretJson` → `{ "Password": "" }` as entered, which the first operation swaps for
  `{ "Sid": "", "ExpiresAt": "…" }` (returned as `secretJson` for core to store). Inkbunny's API docs
  ask clients to keep the password only until they have a session ID. The account must have "Enable
  API Access" turned on.
- A session ID has no refresh token and lapses after several idle days. `ExpiresAt` is set two days
  ahead so the token sweeper calls `refresh-token` on every pass, which makes one authenticated call
  (`api_watchlist.php`) to keep it in use. An expired session (error 2) returns `null`, and the user
  enters the password again.
- `deliver` uploads every image in one `api_upload.php` request, which creates a non-public
  submission, then sets its details with `api_editsubmission.php`, which publishes it. If that second
  step fails, the submission is deleted so a retry doesn't duplicate it. Needs a title, 1 to 10 JPEG,
  PNG or GIF images, and a rating unless content tags are chosen. Ratings map onto content tags:
  General none, Mature nudity, Adult sexual themes, Extreme sexual themes and strong violence; tags
  chosen per post replace the mapping. Tags become comma-separated keywords with spaces turned into
  underscores. `externalUrl` is `https://inkbunny.net/s/<id>`.
- `delete` calls `api_delsubmission.php`.

### DeviantArt

- Optional `configJson` fields (per-submission options): `Mode` (`"stash"` uploads to Sta.sh without
  publishing), `GalleryIds` (comma-separated gallery folder UUIDs), `AllowComments` (`"false"` to turn
  off), `NoAi` / `AiGenerated` (`"true"`/`"false"`; omitted leaves the account default).
- `secretJson` → `{ "AccessToken": "", "RefreshToken": "", "ExpiresAt": "2026-11-01T00:00:00Z" }`, from
  the OAuth2 + PKCE connect flow (scopes `basic user stash publish`). Access tokens last an hour, so core
  calls `refresh-token` before use once `ExpiresAt` is near; refresh tokens last three months.
- `operationalSecretJson` → Vault-sourced app credentials: `{ "clientId": "", "clientSecret": "" }`.
- `deliver` uploads one image (the post's default, else the first; JPEG, PNG or GIF) with
  `POST /stash/submit`, then publishes it with `POST /stash/publish` unless `Mode` is `stash`. Needs a
  rating: General is not mature, Mature maps to `moderate`, Adult and Extreme to `strict`. Tags are
  reduced to letters, numbers and underscores (spaces become underscores). `externalUrl` is the
  deviation URL the API returns; a Sta.sh-only delivery returns the item id and no URL.
- A failure after the Sta.sh upload leaves the item in the account's Sta.sh.

### Fediverse (Mastodon, Pleroma, Akkoma, Friendica, Iceshrimp, GoToSocial, Hometown, Pixelfed)

- `configJson` → `{ "InstanceUrl": "https://mastodon.example" }`.
- `secretJson` → `{ "AccessToken": "", "Sns": "mastodon" }`, from the connect flow. The connector
  registers its own app on the instance at connect time, so there is no `operationalSecretJson`.
- The instance's software is detected from nodeinfo and mapped to a megalodon SNS driver; the registry
  value is the fallback (Akkoma uses `pleroma`, Hometown `mastodon`, Iceshrimp `firefish`).
- `limits` reads the instance's own caps (`getInstance()`); `deliver` merges them over the static
  media spec and fails clearly when a post exceeds them.
- `deliver` uploads media (alt text and the crop centre as focal point), then posts the status with
  the optional `ContentWarning` post option as its spoiler text. `repost` boosts and `delete` removes
  a delivered status.

### FurAffinity

- `secretJson` → `{ "CookieHeader": "a=…; b=…" }`. The cookie header must come from a currently
  logged-in `furaffinity.net` browser session and is stored by core's configured secret provider.
- Optional `configJson` fields: `Category`, `Theme`, `Species`, `Gender`, comma-separated
  `FolderIds`, and `Feature` (`"true"` features a journal). Missing values use FurAffinity's
  general-purpose defaults.
- Gallery delivery (a post with an image) currently accepts exactly one JPEG, PNG, or GIF, requires an
  explicit post `rating` plus at least three tags, and follows FurAffinity's upload/finalize forms.
- A post with no image is posted as a journal (`/controls/journal`): a title of at most 60 characters
  and a body, no rating or tags. The journal flow follows PostyBirb and has not been exercised against
  the live site.
- Run a single connectors-node replica while FurAffinity is enabled; its required per-account
  posting interval is coordinated in-process.
- Cloudflare challenges are solved by the `CF_SOLVER_URL` FlareSolverr (FurAffinity sanctions this;
  see ADR-019). The paired `cf_clearance` is ignored when a solver is configured: the solver's
  clearance and User-Agent are sent with the paired login cookies, a challenge triggers one fresh
  solve and a replay, and a challenge after that reports the clearance as rejected (usually the
  solver not sharing connectors-node's egress IP). Without `CF_SOLVER_URL`, a challenge means
  refreshing the imported browser cookies. Automated login is not attempted.

### Toyhouse

- `secretJson` → `{ "CookieHeader": "remember_web_59ba36addc2b2f9401580f014c7f58ea4e30989d=…", "UserAgent": "…" }`.
  The required cookie is Laravel's long-lived "remember me" cookie, not the short-lived
  `laravel_session` (which expires after 120 minutes of inactivity and is usually already purged from
  the jar by the time a user opens the pairing flow); see `CookiePairingSpec` in
  `ServiceCollectionExtensions` for why. The paired User-Agent is replayed on every request since
  Toyhou.se's own Cloudflare challenge binds to it (see
  `PostyFox.Application.Services.ConnectorCookiePairingService`).
- Required `configJson` field: comma-separated `CharacterIds` (at least one) and `ArtistName`.
  Optional: `OffSiteArtistUrl`, `AuthorizedViewers`, `PublicViewers`, `Watermark`, `ContentWarning`.
- Image delivery currently accepts exactly one JPEG, PNG, or GIF up to 4MB, requires an explicit post
  `rating`, and follows Toyhou.se's upload form (based on
  [PostyBirb](https://github.com/mvdicarlo/postybirb)'s driver for the same site).
- Cloudflare challenges are solved the same way as FurAffinity's (Toyhouse sanctions this; see
  ADR-019), so with `CF_SOLVER_URL` set the solver's User-Agent replaces the paired one. Automated
  login is not attempted: an expired login means re-pairing.

### LinkedIn

- `secretJson` → `{ "AccessToken", "TokenExpiresAt", "PersonId", "Name" }`, written by the connect
  flow (the member comes from OpenID Connect `userinfo`). No `configJson` fields.
- `operationalSecretJson` → `{ "clientId", "clientSecret" }` (`LinkedinClientId`/`LinkedinClientSecret`).
- `list-targets` returns the member as `{ id: PersonId, name: "LinkedIn: <name>" }`.
- `deliver` posts `post.body` to the member's feed (`POST /rest/posts`, `LinkedIn-Version` header).
  The body is converted to LinkedIn's Little Text Format: reserved characters are backslash-escaped and
  the `#hashtags` core weaves in become hashtag templates. Images (JPEG, PNG or GIF, up to 20) are
  registered with the Images API and uploaded first; one is attached as `content.media`, several as
  `content.multiImage`. Video is not supported. `externalId` is the post URN from the `x-restli-id`
  header, `externalUrl` its `linkedin.com/feed/update/<urn>/` page. `delete` removes it.
- No refresh: tokens last 60 days and self-serve apps get no refresh token, so an expired connection
  needs reconnecting.

### Studiofed

- `configJson` → `{ "InstanceUrl": "" }` (`https://` added when left out), plus optional per-submission
  options: `Visibility` (`public` by default, `unlisted` or `followers`), `License` (a Studiofed licence
  code; unset uses the account default) and `ContentWarning`.
- No operational secret: `oauth/request-token` registers PostyFox on the user's server
  (`POST /api/apps`, scopes `profile write:posts write:boosts`) and sends them to `/oauth/authorize` with PKCE and
  a random `state`, which is the `requestToken`. `oauth/access-token` swaps the code at `/oauth/token`.
- `secretJson` → `{ "AccessToken", "RefreshToken", "ExpiresAt", "ClientId", "ClientSecret" }`. Access
  tokens last an hour; refresh tokens are single-use and last 90 days unused. The connector never
  refreshes inside an operation, so a rotated refresh token can't be lost: core refreshes before use
  and the sweeper refreshes on every pass. A refused refresh (`invalid_grant`/`invalid_client`) returns
  `null` and the user reconnects.
- `list-targets` returns the account as `{ id: "<server>/@<username>", name: "@<username>@<host>" }`.
- `limits` reports the server's `/api/images/limits` once connected, the defaults (10 images, 20 MB,
  2200 characters) before.
- `deliver` needs a caption and 1 to the server's maximum of JPEG, PNG, GIF or WebP images; video is not
  supported. Tags go in Studiofed's tags field (the server keeps the first 10). A rating sets
  `sensitive` (General false, anything else true); no rating leaves the account's default, and a
  content warning always marks the post sensitive. A 400 from the server is returned as not
  retryable. `externalUrl` is `<server>/posts/<id>`, the post's ActivityPub id: a browser is redirected
  to `/photo/<id>`, and Fediverse servers can look it up, so their accounts can boost it by that link.
  `delete` removes the post.
- `repost` boosts the post (undoing an earlier boost first, so it returns to the top). With a
  `sourceUrl` (another of the user's accounts), only a `/posts/<id>` or `/photo/<id>` link on the
  account's own server can be boosted: Studiofed boosts posts it holds by id and can't look one up by
  URL. Core's descriptor marks this with `RepostsByUrl: false`. Accounts connected before boosts lack
  `write:boosts`; their boost fails asking for a reconnect.

### X

> **Terms of service:** X's terms prohibit automated access outside its paid official API, and
> `rettiwt-api` drives X's internal web API with a logged-in session. Its own README warns the
> account can be banned. Users must be told before they connect (the connect UI does).

- `secretJson` → `{ "CookieHeader": "auth_token=…; ct0=…; twid=…", "UserAgent": "…" }`, paired by PostyFox Connect. The
  connector rebuilds the three cookies into `rettiwt-api`'s base64 "API key" (see `apiKeyFromCookies`);
  any other cookie is ignored. When the secret carries a paired `UserAgent` it is sent as the
  `User-Agent` header, otherwise `rettiwt-api`'s own default applies. No `configJson` fields.
- `list-targets` returns the logged-in account as `{ id: userName, name: "X: @userName" }`.
- `deliver` posts `post.body` (at most 280 characters, the standard account limit) with up to four
  images (JPEG, PNG or WebP, normalised to 5MB and 4096px). A post needs text or an image. Video and
  alt text are not supported: `rettiwt-api`'s upload is unchunked and has no alt-text field.
  `externalUrl` is `https://x.com/i/status/<id>`.
- Not exercised against the live site: X changes its internal API and anti-automation checks often.
- With `CF_SOLVER_URL` set, a 403 from X triggers a check of `https://x.com/` for a Cloudflare
  challenge; if it is one, the solver's clearance is added to the API key, the solver's User-Agent
  replaces the paired one, and the call is retried once (ADR-019). x.com did not challenge the
  cluster when this was added, so that path is covered by unit tests only.

### Ko-fi

- `secretJson` → `{ "CookieHeader": "kofi_identity_cookie=…", "UserAgent": "…" }`. `kofi_identity_cookie`
  is the required login cookie; `kofiweb.session`, the ASP.NET antiforgery cookie and `cf_clearance` are
  paired when present.
- Optional `configJson` field: `Audience` (`public` default, `supporter`, `recurringSupporter`).
- Ko-fi has no posting API. A post with no media becomes an article (`/Blog/AddBlogPost`); a post with
  1 to 10 JPEG, PNG or GIF images becomes a gallery item (`/gallery-item/upload` then
  `/Gallery/AddGalleryItem`). A title is required. The antiforgery token is read from `/settings` and
  sent with each request. Endpoints and fields follow
  [PostyBirb](https://github.com/mvdicarlo/postybirb)'s Ko-fi module and are not yet verified against
  the live site. Ko-fi's Terms restrict automated interaction, so use is at the account holder's risk.
- No delete or repost support, and no Cloudflare challenge solving (refresh the imported cookies).
  The solver cannot help here: Ko-fi's Cloudflare rules reject Node's TLS fingerprint even with a
  valid clearance (ADR-019).

### Artconomy

- `secretJson` → `{ "CookieHeader": "sessionid=…; csrftoken=…", "UserAgent": "…" }`. Both cookies are
  required: Django's session authentication rejects any write without the `csrftoken` value echoed in
  an `X-CSRFToken` header. `cf_clearance` is paired when present, but with `CF_SOLVER_URL` set the
  solver's clearance and User-Agent replace it, as for FurAffinity (ADR-019).
- Optional `configJson` fields (per-submission options): `CreditAsArtist` (`"false"` puts the piece in
  the user's collection instead of crediting them), `Private` and `DisableComments` (`"true"`).
- Artconomy's frontend is a client of its own Django REST API, so the connector calls the same JSON
  endpoints rather than scraping HTML. A post with one JPEG, PNG, GIF or WebP image becomes a
  submission: the image is uploaded to `/api/lib/asset/`, then
  `/api/profiles/account/<username>/submissions/` creates it with the asset id. Only the session that
  uploaded an asset may reference it. A submission needs a content rating (General/Mature/Adult/Extreme,
  mapped one-to-one) and at least 5 distinct tags; tags are cleaned to the site's slug format first.
  More than one image is rejected. A post with no image becomes a journal (title required).
- `externalUrl` is `https://artconomy.com/submissions/<id>/` or
  `https://artconomy.com/profile/<username>/journals/<id>/`.
- Endpoints and fields follow [Artconomy's source](https://gitlab.com/artconomy/artconomy) and are not
  yet verified against the live site. No delete or repost support.

## Running

```bash
npm install
npm run build      # tsc -> dist/
npm start          # runs dist/index.js
npm run dev        # tsx watch (hot reload)
npm test           # node --test via tsx
```

## Docker

```bash
docker build -t connectors-node .
docker run -p 8090:8090 -e INTERNAL_TOKEN=changeme connectors-node
```

Multi-stage build: `node:26.15.1` compiles TypeScript, `node:26.15.1-slim` runs the
compiled `dist/`. Exposes port `8090`.
