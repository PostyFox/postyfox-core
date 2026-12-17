import { test } from "node:test";
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import sharp from "sharp";
import { StudiofedConnector } from "../src/connectors/studiofed.js";
import { resolveConnector, createDefaultRegistry } from "../src/connectors/index.js";
import type { MediaStore } from "../src/media-store.js";
import type { ConnectorContext, Post } from "../src/types.js";

interface Call {
  url: string;
  method: string;
  headers: Headers;
  body: RequestInit["body"];
}

/** Answers each request with the next queued response, recording what was sent. */
function fakeFetch(responses: [number, unknown][]) {
  const calls: Call[] = [];
  const impl = (async (input: string | URL | Request, init?: RequestInit) => {
    calls.push({
      url: String(input),
      method: init?.method ?? "GET",
      headers: new Headers(init?.headers),
      body: init?.body,
    });
    const next = responses.shift();
    if (!next) throw new Error(`unexpected request to ${String(input)}`);
    const [status, body] = next;
    if (status === 204) return new Response(null, { status });
    return new Response(body === undefined ? null : JSON.stringify(body), {
      status,
      headers: { "content-type": "application/json" },
    });
  }) as typeof fetch;
  return { calls, impl };
}

async function png(): Promise<Buffer> {
  return sharp({ create: { width: 20, height: 20, channels: 3, background: "#336699" } }).png().toBuffer();
}

const mediaStore = (bytes: Buffer): MediaStore => ({
  fetch: async () => bytes,
  async put() {},
  async delete() {},
});

const secret = {
  AccessToken: "access-1",
  RefreshToken: "refresh-1",
  ExpiresAt: "2027-01-01T00:00:00.000Z",
  ClientId: "client-1",
  ClientSecret: "secret-1",
};

function context(config: Record<string, string> = {}): ConnectorContext {
  return {
    connectorId: "connector-1",
    userId: "user-1",
    configJson: JSON.stringify({ InstanceUrl: "photos.example", ...config }),
    secretJson: JSON.stringify(secret),
    targetId: null,
  };
}

const limits = { maxImagesPerPost: 10, maxFileBytes: 20_000_000, maxCaptionLength: 2200, maxAltTextLength: 1500 };

const post: Post = {
  title: null,
  body: "Sunset over the bay",
  tags: ["sunset", "#bay", " "],
  media: [{ container: "media", key: "u/one.png", contentType: "image/png", alt: "The bay at dusk" }],
};

test("studiofed is registered", () => {
  assert.ok(resolveConnector(createDefaultRegistry(mediaStore(Buffer.alloc(0))), "Studiofed") instanceof StudiofedConnector);
});

test("studiofed oauth registers an app on the instance and sends PKCE and state", async () => {
  const { calls, impl } = fakeFetch([
    [200, { id: "1", name: "PostyFox", scopes: ["profile", "write:posts"], redirect_uris: ["https://pf/cb"], client_id: "cid", client_secret: "csecret" }],
  ]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const start = await connector.oauth.startAuthorization({
    callbackUrl: "https://pf/cb",
    configJson: JSON.stringify({ InstanceUrl: "photos.example/" }),
  });

  assert.equal(calls[0].url, "https://photos.example/api/v1/apps");
  assert.deepEqual(JSON.parse(String(calls[0].body)), {
    client_name: "PostyFox",
    redirect_uris: ["https://pf/cb"],
    scopes: "read write:posts write:boosts",
    website: "https://postyfox.com",
  });
  const url = new URL(start.authorizeUrl);
  assert.equal(url.origin + url.pathname, "https://photos.example/oauth/authorize");
  assert.equal(url.searchParams.get("client_id"), "cid");
  assert.equal(url.searchParams.get("redirect_uri"), "https://pf/cb");
  assert.equal(url.searchParams.get("scope"), "read write:posts write:boosts");
  assert.equal(url.searchParams.get("state"), start.requestToken);
  assert.equal(url.searchParams.get("code_challenge_method"), "S256");

  const pending = JSON.parse(start.requestTokenSecret);
  const challenge = createHash("sha256").update(pending.codeVerifier).digest("base64url");
  assert.equal(url.searchParams.get("code_challenge"), challenge);
  assert.equal(pending.server, "https://photos.example");
});

test("studiofed oauth exchanges the code with the stored verifier and keeps the app credentials", async () => {
  const { calls, impl } = fakeFetch([[200, { access_token: "a", refresh_token: "r", expires_in: 3600, scope: "profile write:posts" }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });
  const pending = { server: "https://photos.example", clientId: "cid", clientSecret: "cs", codeVerifier: "ver", callbackUrl: "https://pf/cb" };

  const before = Date.now();
  const { secretJson } = await connector.oauth.completeAuthorization({
    requestToken: "state",
    requestTokenSecret: JSON.stringify(pending),
    verifier: "code-1",
  });

  assert.equal(calls[0].url, "https://photos.example/oauth/token");
  const form = new URLSearchParams(String(calls[0].body));
  assert.equal(form.get("grant_type"), "authorization_code");
  assert.equal(form.get("code"), "code-1");
  assert.equal(form.get("code_verifier"), "ver");
  assert.equal(form.get("client_id"), "cid");
  assert.equal(form.get("client_secret"), "cs");
  assert.equal(form.get("redirect_uri"), "https://pf/cb");
  const stored = JSON.parse(secretJson);
  assert.equal(stored.AccessToken, "a");
  assert.equal(stored.RefreshToken, "r");
  assert.equal(stored.ClientId, "cid");
  assert.equal(stored.ClientSecret, "cs");
  assert.ok(Date.parse(stored.ExpiresAt) >= before + 3600_000);
});

test("studiofed authenticates and names the account as its target", async () => {
  const { calls, impl } = fakeFetch([
    [200, { id: "u1", username: "terra", defaultLicense: "cc-by", markSensitiveByDefault: false }],
    [200, { id: "u1", username: "terra", defaultLicense: "cc-by", markSensitiveByDefault: false }],
  ]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  assert.deepEqual(await connector.isAuthenticated(context()), { isAuthenticated: true, detail: "terra" });
  assert.deepEqual(await connector.listTargets(context()), {
    targets: [{ id: "https://photos.example/@terra", name: "@terra@photos.example" }],
  });
  assert.equal(calls[0].url, "https://photos.example/api/auth/me");
  assert.equal(calls[0].headers.get("authorization"), "Bearer access-1");
});

test("studiofed never spends the refresh token inside an operation", async () => {
  const { calls, impl } = fakeFetch([[401, { error: "invalid_token" }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const result = await connector.isAuthenticated(context());

  assert.equal(result.isAuthenticated, false);
  assert.equal(calls.length, 1);
});

test("studiofed delivers images with caption, tags, options and alt text", async () => {
  const { calls, impl } = fakeFetch([
    [200, limits],
    [201, { id: "p1" }],
    [200, { id: "p1" }],
  ]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(await png()) });

  const result = await connector.deliver(
    context({ Visibility: "unlisted", License: "cc-by-nc", ContentWarning: " Flashing lights " }),
    { ...post, rating: "mature" },
  );

  assert.deepEqual(result, { success: true, externalId: "p1", externalUrl: "https://photos.example/posts/p1" });
  assert.equal(calls[0].url, "https://photos.example/api/images/limits");
  assert.equal(calls[1].url, "https://photos.example/api/images");
  assert.equal(calls[1].method, "POST");
  const form = calls[1].body as FormData;
  assert.equal(form.get("caption"), "Sunset over the bay");
  assert.deepEqual(form.getAll("tags"), ["sunset", "bay"]);
  assert.deepEqual(form.getAll("altTexts"), ["The bay at dusk"]);
  assert.equal(form.get("visibility"), "unlisted");
  assert.equal(form.get("license"), "cc-by-nc");
  assert.equal(form.get("sensitive"), "true");
  assert.equal(form.get("contentWarning"), "Flashing lights");
  const file = form.get("files") as File;
  assert.equal(file.name, "one.png");
  assert.equal(file.type, "image/png");
});

test("studiofed leaves account defaults alone when no options or rating are set", async () => {
  const { calls, impl } = fakeFetch([[200, limits], [201, { id: "p2" }], [200, { id: "p2" }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(await png()) });

  const result = await connector.deliver(context(), post);

  assert.equal(result.success, true);
  const form = calls[1].body as FormData;
  for (const field of ["visibility", "license", "sensitive", "contentWarning"]) assert.equal(form.get(field), null);
});

test("studiofed maps a general rating to not sensitive", async () => {
  const { calls, impl } = fakeFetch([[200, limits], [201, { id: "p3" }], [200, { id: "p3" }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(await png()) });

  await connector.deliver(context(), { ...post, rating: "general" });

  assert.equal((calls[1].body as FormData).get("sensitive"), "false");
});

test("studiofed rejects posts it can't submit before uploading anything", async () => {
  const cases: [Post, Record<string, string>, RegExp, number][] = [
    [{ ...post, body: "  " }, {}, /require a caption/, 0],
    [{ ...post, media: [] }, {}, /at least one image/, 0],
    [post, { Visibility: "everyone" }, /unknown Studiofed visibility/, 0],
    [post, { License: "gpl" }, /unknown Studiofed licence/, 0],
    [{ ...post, body: "x".repeat(2201) }, {}, /limited to 2200 characters/, 1],
    [{ ...post, media: Array(11).fill(post.media[0]) }, {}, /at most 10 images/, 1],
    [{ ...post, media: [{ container: "m", key: "v.mp4", contentType: "video/mp4", alt: null }] }, {}, /images only/, 1],
  ];
  for (const [p, config, error, requests] of cases) {
    const { calls, impl } = fakeFetch([[200, limits]]);
    const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });
    const result = await connector.deliver(context(config), p);
    assert.equal(result.success, false);
    assert.match(result.error ?? "", error);
    assert.equal(calls.length, requests);
  }
});

test("studiofed marks a server validation refusal as not retryable", async () => {
  const { impl } = fakeFetch([[200, limits], [400, { title: "caption and at least one non-empty file are required." }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(await png()) });

  const result = await connector.deliver(context(), post);

  assert.equal(result.success, false);
  assert.equal(result.retryable, false);
  assert.match(result.error ?? "", /caption and at least one non-empty file/);
});

test("studiofed marks a token missing a permission as not retryable", async () => {
  const { impl } = fakeFetch([[403, { error: "insufficient_scope", scope: "read" }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(await png()) });

  const result = await connector.deliver(context(), post);

  assert.equal(result.success, false);
  assert.equal(result.retryable, false);
  assert.match(result.error ?? "", /insufficient_scope/);
});

test("studiofed leaves server errors retryable", async () => {
  const { impl } = fakeFetch([[200, limits], [503, {}]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(await png()) });

  const result = await connector.deliver(context(), post);

  assert.equal(result.success, false);
  assert.equal(result.retryable, undefined);
});

test("studiofed reports the server's live limits once connected", async () => {
  const { impl } = fakeFetch([[200, { ...limits, maxImagesPerPost: 4, maxFileBytes: 5_000_000 }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const live = await connector.getLimits(context());
  const offline = await connector.getLimits({ ...context(), secretJson: null });

  assert.equal(live.maxMediaAttachments, 4);
  assert.equal(live.imageSizeLimit, 5_000_000);
  assert.equal(live.maxContentLength, 2200);
  assert.equal(offline.maxMediaAttachments, 10);
  assert.equal(offline.maxContentLength, 2200);
});

test("studiofed deletes a delivered post", async () => {
  const { calls, impl } = fakeFetch([[204, undefined]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  assert.deepEqual(await connector.deleteRemote(context(), "p1"), { success: true });
  assert.equal(calls[0].url, "https://photos.example/api/images/p1");
  assert.equal(calls[0].method, "DELETE");
});

const POST_ID = "6f1c2d3e-4a5b-4c6d-8e7f-0123456789ab";

test("studiofed boosts its own delivered post, undoing an earlier boost first", async () => {
  const { calls, impl } = fakeFetch([
    [404, { error: "not_found" }],
    [200, { boostCount: 1, boostedByMe: true }],
  ]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const result = await connector.repost(context(), POST_ID);

  assert.deepEqual(result, { success: true, externalUrl: `https://photos.example/posts/${POST_ID}` });
  assert.equal(calls[0].url, `https://photos.example/api/images/${POST_ID}/boost`);
  assert.equal(calls[0].method, "DELETE");
  assert.equal(calls[1].url, `https://photos.example/api/images/${POST_ID}/boost`);
  assert.equal(calls[1].method, "POST");
  assert.equal(calls[1].headers.get("authorization"), "Bearer access-1");
});

test("studiofed boosts another account's post on its own server by its link", async () => {
  for (const link of [`https://photos.example/posts/${POST_ID}`, `https://photos.example/photo/${POST_ID}`]) {
    const { calls, impl } = fakeFetch([
      [204, undefined],
      [200, { boostCount: 2, boostedByMe: true }],
    ]);
    const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

    const result = await connector.repost(context(), "ignored", link);

    assert.equal(result.success, true);
    assert.equal(calls[1].url, `https://photos.example/api/images/${POST_ID}/boost`);
  }
});

test("studiofed refuses to boost a post from another server without calling it", async () => {
  const { calls, impl } = fakeFetch([]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  for (const link of [`https://other.example/posts/${POST_ID}`, "https://mastodon.example/@a/123", "not a url"]) {
    const result = await connector.repost(context(), "ignored", link);
    assert.equal(result.success, false);
    assert.match(result.error ?? "", /only boost posts on https:\/\/photos\.example/);
  }
  assert.equal(calls.length, 0);
});

test("studiofed asks for a reconnect when the token predates the boost permission", async () => {
  const { impl } = fakeFetch([
    [204, undefined],
    [403, { error: "insufficient_scope", error_description: "needs write:boosts" }],
  ]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const result = await connector.repost(context(), POST_ID);

  assert.equal(result.success, false);
  assert.match(result.error ?? "", /reconnect/);
});

test("studiofed refresh rotates both tokens and keeps the app credentials", async () => {
  const { calls, impl } = fakeFetch([[200, { access_token: "access-2", refresh_token: "refresh-2", expires_in: 3600 }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const result = await connector.refresh(context());

  const form = new URLSearchParams(String(calls[0].body));
  assert.equal(calls[0].url, "https://photos.example/oauth/token");
  assert.equal(form.get("grant_type"), "refresh_token");
  assert.equal(form.get("refresh_token"), "refresh-1");
  assert.equal(form.get("client_id"), "client-1");
  assert.equal(form.get("client_secret"), "secret-1");
  const next = JSON.parse(result!.secretJson);
  assert.equal(next.AccessToken, "access-2");
  assert.equal(next.RefreshToken, "refresh-2");
  assert.equal(next.ClientId, "client-1");
  assert.equal(next.ClientSecret, "secret-1");
});

test("studiofed refresh reports a spent refresh token as declined", async () => {
  const { impl } = fakeFetch([[400, { error: "invalid_grant", error_description: "The refresh token is not valid." }]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  assert.equal(await connector.refresh(context()), null);
});

test("studiofed refresh rethrows transient failures so the sweeper retries", async () => {
  const { impl } = fakeFetch([[503, {}]]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  await assert.rejects(connector.refresh(context()));
});

test("studiofed comments lists each post's comments as text", async () => {
  const { calls, impl } = fakeFetch([
    [200, [{
      id: "c1", kind: "remote", handle: "bob@example.social", username: null, displayName: "Bob",
      avatarUrl: null, profileUrl: "https://example.social/@bob", content: "<p>Love the colours</p>",
      contentWarning: null, url: "https://example.social/@bob/9", createdUtc: "2026-12-17T10:00:00Z",
    }]],
    [404, { error: "not_found" }],
  ]);
  const connector = new StudiofedConnector({ fetch: impl, mediaStore: mediaStore(Buffer.alloc(0)) });

  const result = await connector.comments!(context(), [{ externalId: "p1" }, { externalId: "p2" }]);

  assert.equal(calls[0].url, "https://photos.example/api/images/p1/comments");
  assert.deepEqual(result.posts, [
    {
      externalId: "p1",
      comments: [{
        id: "c1", authorName: "Bob", authorUrl: "https://example.social/@bob", text: "Love the colours",
        url: "https://example.social/@bob/9", postedAt: "2026-12-17T10:00:00Z",
      }],
    },
    { externalId: "p2", comments: [], gone: true },
  ]);
});
