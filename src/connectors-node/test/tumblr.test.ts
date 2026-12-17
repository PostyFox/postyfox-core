import { test } from "node:test";
import assert from "node:assert/strict";
import { TumblrConnector, type TumblrClientLike } from "../src/connectors/tumblr.js";
import type { MediaStore } from "../src/media-store.js";
import type { ConnectorContext, Post } from "../src/types.js";

/** Consumer (app) credentials, supplied explicitly in tests instead of from the environment. */
const consumer = { consumerKey: "ck", consumerSecret: "cs" };

/** Fake media store returning known bytes, recording the ref it was asked for. */
function fakeMediaStore(
  bytes: Buffer,
): MediaStore & { calls: { container: string; key: string }[] } {
  const calls: { container: string; key: string }[] = [];
  return {
    calls,
    async fetch(container, key) {
      calls.push({ container, key });
      return bytes;
    },
    async put() {},
    async delete() {},
  };
}

const ctx: ConnectorContext = {
  connectorId: "c",
  userId: "u",
  configJson: JSON.stringify({ Username: "myblog" }),
  secretJson: JSON.stringify({ OAuthToken: "ot", OAuthTokenSecret: "ots" }),
  targetId: null,
};

const post: Post = { title: "Title", body: "hello", tags: ["a", "b"], media: [] };

function fakeClient(over: Partial<TumblrClientLike> = {}): TumblrClientLike {
  return {
    async userInfo() {
      return {
        user: {
          blogs: [
            { name: "myblog", title: "My Blog" },
            { name: "second", title: "" },
          ],
        },
      };
    },
    async createTextPost() {
      return { id_string: "789", post_url: "https://myblog.tumblr.com/post/789" };
    },
    async createPhotoPost() {
      return { id_string: "790", post_url: "https://myblog.tumblr.com/post/790" };
    },
    async deletePost() {
      return {};
    },
    ...over,
  };
}

function buildConnector(client: TumblrClientLike, store?: MediaStore): TumblrConnector {
  return new TumblrConnector(() => client, store, consumer);
}

test("tumblr list-targets maps blogs", async () => {
  const result = await buildConnector(fakeClient()).listTargets(ctx);
  assert.deepEqual(result.targets, [
    { id: "myblog", name: "My Blog" },
    { id: "second", name: "second" },
  ]);
});

test("tumblr getLimits reports the platform's fixed media caps", async () => {
  const limits = await buildConnector(fakeClient()).getLimits();
  assert.deepEqual(limits, {
    maxContentLength: null,
    maxMediaAttachments: 10,
    supportedMimeTypes: ["image/jpeg", "image/png", "image/webp", "image/gif", "video/mp4"],
    imageSizeLimit: 20_971_520,
    videoSizeLimit: 524_288_000,
    imageMaxWidth: 2560,
    imageMaxHeight: 2560,
    videoMaxWidth: 1920,
    videoMaxHeight: 1080,
    imageMinAspectRatio: null,
    imageMaxAspectRatio: null,
  });
});

test("tumblr is-authenticated true on userInfo success", async () => {
  const result = await buildConnector(fakeClient()).isAuthenticated(ctx);
  assert.equal(result.isAuthenticated, true);
});

test("tumblr deliver success returns id + url", async () => {
  const result = await buildConnector(fakeClient()).deliver(ctx, post);
  assert.equal(result.success, true);
  assert.equal(result.externalId, "789");
  assert.equal(result.externalUrl, "https://myblog.tumblr.com/post/789");
});

test("tumblr deliver with media fetches bytes and creates a photo post with alt", async () => {
  const rawBytes = Buffer.from("fake-image-bytes");
  let receivedBlog: string | undefined;
  let receivedParams:
    | { title?: string; body: string; tags?: string[]; media: { bytes: Buffer; alt: string }[] }
    | undefined;

  const store = fakeMediaStore(rawBytes);
  const connector = buildConnector(
    fakeClient({
      async createPhotoPost(blog, params) {
        receivedBlog = blog;
        receivedParams = params;
        return { id_string: "790", post_url: "https://myblog.tumblr.com/post/790" };
      },
      async createTextPost() {
        throw new Error("should not create a text post when media is present");
      },
    }),
    store,
  );

  const mediaPost: Post = {
    title: "Title",
    body: "hello",
    tags: ["a", "b"],
    media: [{ container: "media", key: "u1/abc/pic.jpg", contentType: "image/jpeg", alt: "a cat" }],
  };

  const result = await connector.deliver(ctx, mediaPost);
  assert.equal(result.success, true);
  assert.equal(result.externalId, "790");
  assert.deepEqual(store.calls, [{ container: "media", key: "u1/abc/pic.jpg" }]);
  assert.equal(receivedBlog, "myblog");
  assert.equal(receivedParams?.media.length, 1);
  assert.deepEqual(receivedParams?.media[0].bytes, rawBytes);
  assert.equal(receivedParams?.media[0].alt, "a cat");
});

test("tumblr deliver fails with a missing OAuth token", async () => {
  const badCtx: ConnectorContext = { ...ctx, secretJson: JSON.stringify({ OAuthToken: "ot" }) };
  const result = await buildConnector(fakeClient()).deliver(badCtx, post);
  assert.equal(result.success, false);
  assert.ok(result.error && result.error.includes("OAuth token"));
});

test("tumblr deliver fails when secret is null", async () => {
  const badCtx: ConnectorContext = { ...ctx, secretJson: null };
  const result = await buildConnector(fakeClient()).deliver(badCtx, post);
  assert.equal(result.success, false);
});

test("tumblr deliver fails when consumer credentials are not configured", async () => {
  // No operational consumer creds → connector cannot post or begin OAuth.
  const connector = new TumblrConnector(() => fakeClient(), undefined, undefined);
  const result = await connector.deliver(ctx, post);
  assert.equal(result.success, false);
  assert.ok(result.error && result.error.includes("consumer credentials"));
  await assert.rejects(
    async () => connector.oauth.startAuthorization({ callbackUrl: "https://app/cb" }),
    /operational secret store/,
  );
});

test("tumblr deleteRemote deletes the given post id from the configured blog", async () => {
  let seen: { blog?: string; id?: string } = {};
  const client = fakeClient({
    async deletePost(blog, id) {
      seen = { blog, id };
      return {};
    },
  });
  const result = await buildConnector(client).deleteRemote!(ctx, "789");

  assert.equal(result.success, true);
  assert.deepEqual(seen, { blog: "myblog", id: "789" });
});

test("tumblr deleteRemote failure when the client throws", async () => {
  const client = fakeClient({
    async deletePost() {
      throw new Error("post not found");
    },
  });
  const result = await buildConnector(client).deleteRemote!(ctx, "789");
  assert.equal(result.success, false);
  assert.equal(result.error, "post not found");
});

test("tumblr uses operational consumer credentials from connector context", async () => {
  const operationalCtx: ConnectorContext = {
    ...ctx,
    operationalSecretJson: JSON.stringify({ consumerKey: "vault-key", consumerSecret: "vault-secret" }),
  };
  const connector = new TumblrConnector(() => fakeClient(), undefined, undefined);

  assert.equal((await connector.isAuthenticated(operationalCtx)).isAuthenticated, true);
});

test("tumblr oauth start returns an authorize URL + request token", async () => {
  const connector = buildConnector(fakeClient());
  const origFetch = globalThis.fetch;
  globalThis.fetch = async () =>
    new Response("oauth_token=rt&oauth_token_secret=rts&oauth_callback_confirmed=true");
  try {
    const start = await connector.oauth!.startAuthorization({ callbackUrl: "https://app/cb" });
    assert.equal(start.requestToken, "rt");
    assert.equal(start.requestTokenSecret, "rts");
    assert.ok(start.authorizeUrl.includes("oauth/authorize?oauth_token=rt"));
  } finally {
    globalThis.fetch = origFetch;
  }
});

test("tumblr oauth complete exchanges verifier for the stored token pair", async () => {
  const connector = buildConnector(fakeClient());
  const origFetch = globalThis.fetch;
  globalThis.fetch = async () => new Response("oauth_token=at&oauth_token_secret=ats");
  try {
    const done = await connector.oauth!.completeAuthorization({
      requestToken: "rt",
      requestTokenSecret: "rts",
      verifier: "v123",
    });
    assert.deepEqual(JSON.parse(done.secretJson), { OAuthToken: "at", OAuthTokenSecret: "ats" });
  } finally {
    globalThis.fetch = origFetch;
  }
});

test("tumblr passes a video through as video and refuses a second one", async () => {
  let received: { contentType: string }[] | undefined;
  const connector = buildConnector(
    fakeClient({
      async createPhotoPost(_blog, params) {
        received = params.media;
        return { id_string: "791", post_url: "https://myblog.tumblr.com/post/791" };
      },
    }),
    // Unprobeable bytes pass through normalisation untouched.
    fakeMediaStore(Buffer.from("not-a-real-video")),
  );
  const clip = { container: "media", key: "u1/abc/clip.mp4", contentType: "video/mp4", alt: null };

  const one = await connector.deliver(ctx, { title: null, body: "b", tags: [], media: [clip] });
  assert.equal(one.success, true, one.error);
  assert.equal(received?.[0].contentType, "video/mp4");

  const two = await connector.deliver(ctx, { title: null, body: "b", tags: [], media: [clip, { ...clip, key: "u1/def/b.mp4" }] });
  assert.equal(two.success, false);
  assert.match(two.error ?? "", /at most one uploaded video/);
});

test("tumblr comments keeps reply notes from the configured blog's post", async () => {
  let seen: { blog?: string; id?: string } = {};
  const client = fakeClient({
    async notes(blog, id) {
      seen = { blog, id };
      return {
        notes: [
          { type: "reply", timestamp: 1765965600, blog_name: "bob", blog_uuid: "t:bob", blog_url: "https://bob.tumblr.com/", reply_text: "so good" },
          { type: "reblog", timestamp: 1765965500, blog_name: "carol" },
        ],
      };
    },
  });

  const result = await buildConnector(client).comments!(ctx, [{ externalId: "789" }]);

  assert.deepEqual(seen, { blog: "myblog", id: "789" });
  assert.deepEqual(result.posts[0].comments, [
    { id: "t:bob:1765965600", authorName: "bob", authorUrl: "https://bob.tumblr.com/", text: "so good", postedAt: "2025-12-17T10:00:00.000Z" },
  ]);
});

test("tumblr comments stops the batch on tumblr.js's 429", async () => {
  const client = fakeClient({
    async notes() {
      throw new Error("API error: 429 Limit Exceeded");
    },
  });

  const result = await buildConnector(client).comments!(ctx, [{ externalId: "1" }, { externalId: "2" }]);

  assert.deepEqual(result, { posts: [], rateLimited: true });
});
