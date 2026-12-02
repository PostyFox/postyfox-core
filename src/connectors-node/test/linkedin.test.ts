import { test } from "node:test";
import assert from "node:assert/strict";
import sharp from "sharp";
import { LINKEDIN_VERSION, LinkedinConnector, toLittleText } from "../src/connectors/linkedin.js";
import type { MediaStore } from "../src/media-store.js";
import type { ConnectorContext, Post } from "../src/types.js";

interface Call {
  url: string;
  method: string;
  headers: Record<string, string>;
  body: RequestInit["body"];
}

/** Answers each request with the next queued response, recording what was sent. */
function fakeFetch(responses: { status: number; body?: unknown; headers?: Record<string, string> }[]) {
  const calls: Call[] = [];
  const impl = (async (input: string | URL | Request, init?: RequestInit) => {
    calls.push({
      url: String(input),
      method: init?.method ?? "GET",
      headers: (init?.headers ?? {}) as Record<string, string>,
      body: init?.body,
    });
    const next = responses.shift();
    if (!next) throw new Error(`unexpected request to ${String(input)}`);
    const text = next.body === undefined ? null : JSON.stringify(next.body);
    return new Response(text, { status: next.status, headers: next.headers });
  }) as typeof fetch;
  return { calls, impl };
}

const operational = JSON.stringify({ clientId: "client-1", clientSecret: "secret-1" });
const secret = { AccessToken: "access-1", TokenExpiresAt: "2099-01-01T00:00:00Z", PersonId: "abc123", Name: "Ada Fox" };

const context: ConnectorContext = {
  connectorId: "connector-1",
  userId: "user-1",
  configJson: "{}",
  secretJson: JSON.stringify(secret),
  operationalSecretJson: operational,
  targetId: null,
};

const textPost: Post = { title: null, body: "Hello (world) #fox", tags: [], media: [] };

async function png(): Promise<Buffer> {
  return sharp({ create: { width: 20, height: 20, channels: 3, background: "#0a66c2" } }).png().toBuffer();
}

const mediaStore = (bytes: Buffer): MediaStore => ({
  fetch: async () => bytes,
  async put() {},
  async delete() {},
});

const created = { status: 201, headers: { "x-restli-id": "urn:li:share:6844785523593134080" } };
const imageInit = (n: number) => ({
  status: 200,
  body: { value: { uploadUrl: `https://www.linkedin.com/dms-uploads/${n}`, image: `urn:li:image:${n}` } },
});

test("linkedin connect sends the user to LinkedIn and stores the token with the member id", async () => {
  const { calls, impl } = fakeFetch([
    { status: 200, body: { access_token: "tok", expires_in: 5184000 } },
    { status: 200, body: { sub: "abc123", name: "Ada Fox" } },
  ]);
  const connector = new LinkedinConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const start = await connector.oauth.startAuthorization({ callbackUrl: "https://app/cb", operationalSecretJson: operational });
  const url = new URL(start.authorizeUrl);
  assert.equal(url.origin + url.pathname, "https://www.linkedin.com/oauth/v2/authorization");
  assert.equal(url.searchParams.get("client_id"), "client-1");
  assert.equal(url.searchParams.get("redirect_uri"), "https://app/cb");
  assert.equal(url.searchParams.get("scope"), "openid profile w_member_social");
  assert.equal(url.searchParams.get("state"), start.requestToken);

  const { secretJson } = await connector.oauth.completeAuthorization({
    requestToken: start.requestToken,
    requestTokenSecret: start.requestTokenSecret,
    verifier: "the-code",
    operationalSecretJson: operational,
  });

  const form = new URLSearchParams(String(calls[0].body));
  assert.equal(calls[0].url, "https://www.linkedin.com/oauth/v2/accessToken");
  assert.equal(form.get("grant_type"), "authorization_code");
  assert.equal(form.get("code"), "the-code");
  assert.equal(form.get("redirect_uri"), "https://app/cb");
  assert.equal(form.get("client_secret"), "secret-1");
  assert.equal(calls[1].url, "https://api.linkedin.com/v2/userinfo");
  const stored = JSON.parse(secretJson);
  assert.equal(stored.AccessToken, "tok");
  assert.equal(stored.PersonId, "abc123");
  assert.equal(stored.Name, "Ada Fox");
  assert.equal("ExpiresAt" in stored, false, "LinkedIn has no refresh token, so it must stay out of core's sweeper");
  assert.ok(Date.parse(stored.TokenExpiresAt) > Date.now() + 59 * 24 * 3600 * 1000);
});

test("linkedin posts text to the member feed with the versioned headers", async () => {
  const { calls, impl } = fakeFetch([created]);
  const connector = new LinkedinConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const result = await connector.deliver(context, textPost);

  assert.deepEqual(result, {
    success: true,
    externalId: "urn:li:share:6844785523593134080",
    externalUrl: "https://www.linkedin.com/feed/update/urn:li:share:6844785523593134080/",
  });
  assert.equal(calls[0].url, "https://api.linkedin.com/rest/posts");
  assert.equal(calls[0].headers["LinkedIn-Version"], LINKEDIN_VERSION);
  assert.equal(calls[0].headers["X-Restli-Protocol-Version"], "2.0.0");
  assert.equal(calls[0].headers.authorization, "Bearer access-1");
  const body = JSON.parse(String(calls[0].body));
  assert.equal(body.author, "urn:li:person:abc123");
  assert.equal(body.commentary, "Hello \\(world\\) {hashtag|\\#|fox}");
  assert.equal(body.visibility, "PUBLIC");
  assert.equal(body.lifecycleState, "PUBLISHED");
  assert.deepEqual(body.distribution, { feedDistribution: "MAIN_FEED", targetEntities: [], thirdPartyDistributionChannels: [] });
  assert.equal(body.content, undefined);
});

test("linkedin uploads one image and attaches it with its alt text", async () => {
  const { calls, impl } = fakeFetch([imageInit(1), { status: 201 }, created]);
  const connector = new LinkedinConnector({ fetch: impl, mediaStore: mediaStore(await png()) });

  const result = await connector.deliver(context, {
    ...textPost,
    media: [{ container: "media", key: "u/a.png", contentType: "image/png", alt: "A fox" }],
  });

  assert.equal(result.success, true, result.error);
  assert.equal(calls[0].url, "https://api.linkedin.com/rest/images?action=initializeUpload");
  assert.deepEqual(JSON.parse(String(calls[0].body)), { initializeUploadRequest: { owner: "urn:li:person:abc123" } });
  assert.equal(calls[1].url, "https://www.linkedin.com/dms-uploads/1");
  assert.equal(calls[1].method, "PUT");
  assert.deepEqual(JSON.parse(String(calls[2].body)).content, { media: { id: "urn:li:image:1", altText: "A fox" } });
});

test("linkedin sends several images as a multi-image post", async () => {
  const { calls, impl } = fakeFetch([imageInit(1), { status: 201 }, imageInit(2), { status: 201 }, created]);
  const connector = new LinkedinConnector({ fetch: impl, mediaStore: mediaStore(await png()) });

  await connector.deliver(context, {
    ...textPost,
    media: [
      { container: "media", key: "u/a.png", contentType: "image/png", alt: null },
      { container: "media", key: "u/b.png", contentType: "image/png", alt: "Second" },
    ],
  });

  assert.deepEqual(JSON.parse(String(calls[4].body)).content, {
    multiImage: { images: [{ id: "urn:li:image:1" }, { id: "urn:li:image:2", altText: "Second" }] },
  });
});

test("linkedin rejects video, empty posts and an expired token before calling LinkedIn", async () => {
  const { calls, impl } = fakeFetch([]);
  const connector = new LinkedinConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });
  const expired = { ...context, secretJson: JSON.stringify({ ...secret, TokenExpiresAt: "2020-01-01T00:00:00Z" }) };

  const video = await connector.deliver(context, {
    ...textPost,
    media: [{ container: "media", key: "u/a.mp4", contentType: "video/mp4", alt: null }],
  });
  const empty = await connector.deliver(context, { ...textPost, body: "  " });
  const stale = await connector.deliver(expired, textPost);
  const staleAuth = await connector.isAuthenticated(expired);

  assert.match(video.error ?? "", /images only/);
  assert.match(empty.error ?? "", /require text or an image/);
  assert.match(stale.error ?? "", /expired.*reconnect/);
  assert.equal(staleAuth.isAuthenticated, false);
  assert.equal(calls.length, 0);
});

test("linkedin reports API errors with LinkedIn's message", async () => {
  const { impl } = fakeFetch([{ status: 422, body: { message: "Content is a duplicate" } }]);
  const connector = new LinkedinConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const result = await connector.deliver(context, textPost);

  assert.equal(result.success, false);
  assert.equal(result.error, "LinkedIn POST /posts failed with HTTP 422: Content is a duplicate");
});

test("linkedin deletes a post by its encoded URN", async () => {
  const { calls, impl } = fakeFetch([{ status: 204 }]);
  const connector = new LinkedinConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const result = await connector.deleteRemote(context, "urn:li:share:6844785523593134080");

  assert.deepEqual(result, { success: true });
  assert.equal(calls[0].method, "DELETE");
  assert.equal(calls[0].url, "https://api.linkedin.com/rest/posts/urn%3Ali%3Ashare%3A6844785523593134080");
});

test("linkedin checks the connection with userinfo and lists the member as its target", async () => {
  const { impl } = fakeFetch([{ status: 200, body: { sub: "abc123", name: "Ada Fox" } }]);
  const connector = new LinkedinConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  assert.deepEqual(await connector.isAuthenticated(context), { isAuthenticated: true, detail: "Ada Fox" });
  assert.deepEqual(await connector.listTargets(context), { targets: [{ id: "abc123", name: "LinkedIn: Ada Fox" }] });
});

test("linkedin fails closed without app credentials", async () => {
  const connector = new LinkedinConnector({ fetch: fakeFetch([]).impl, mediaStore: mediaStore(Buffer.alloc(0)) });
  await assert.rejects(connector.oauth.startAuthorization({ callbackUrl: "https://app/cb" }), /app credentials not configured/);
});

test("little text escapes every reserved character and keeps mid-word # literal", () => {
  assert.equal(toLittleText("a|b{c}d@e[f]g(h)i<j>k\\l*m_n~o"), "a\\|b\\{c\\}d\\@e\\[f\\]g\\(h\\)i\\<j\\>k\\\\l\\*m\\_n\\~o");
  assert.equal(toLittleText("#start and C# and #snake_case"), "{hashtag|\\#|start} and C\\# and {hashtag|\\#|snake\\_case}");
});
