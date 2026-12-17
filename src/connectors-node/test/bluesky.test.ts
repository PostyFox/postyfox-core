import { test } from "node:test";
import assert from "node:assert/strict";
import sharp from "sharp";
import { BlueskyConnector, type BlueskyAgentLike } from "../src/connectors/bluesky.js";
import type { MediaStore } from "../src/media-store.js";
import type { ConnectorContext, Post } from "../src/types.js";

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
  configJson: JSON.stringify({ Handle: "alice.bsky.social" }),
  secretJson: JSON.stringify({ AppPassword: "app-pass" }),
  targetId: null,
};

const post: Post = { title: null, body: "hello world", tags: [], media: [] };

function fakeAgent(over: Partial<BlueskyAgentLike> = {}): BlueskyAgentLike {
  return {
    async login() {
      return {};
    },
    async uploadBlob() {
      return { data: { blob: { $type: "blob", ref: "blob-ref" } } };
    },
    async post() {
      return { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" };
    },
    async repost() {
      return { uri: "at://did:plc:abc/app.bsky.feed.repost/r1", cid: "cid2" };
    },
    async deleteRepost() {},
    async deletePost() {},
    session: { did: "did:plc:abc" },
    pdsUrl: new URL("https://pds.example.com"),
    com: { atproto: { server: { async getServiceAuth() { return { data: { token: "service-token" } }; } } } },
    ...over,
  };
}

test("bluesky list-targets returns single handle target", async () => {
  const connector = new BlueskyConnector(() => fakeAgent());
  const result = await connector.listTargets(ctx);
  assert.deepEqual(result, {
    targets: [{ id: "alice.bsky.social", name: "Bluesky: alice.bsky.social" }],
  });
});

test("bluesky is-authenticated true on successful login", async () => {
  const connector = new BlueskyConnector(() => fakeAgent());
  const result = await connector.isAuthenticated(ctx);
  assert.equal(result.isAuthenticated, true);
});

test("bluesky deliver success returns a uri+cid ref and url", async () => {
  const connector = new BlueskyConnector(() => fakeAgent());
  const result = await connector.deliver(ctx, post);
  assert.equal(result.success, true);
  // externalId carries both uri and cid (JSON-encoded): repost() needs the cid too, and delivery is
  // the only place atproto ever returns it.
  assert.deepEqual(JSON.parse(result.externalId!), {
    uri: "at://did:plc:abc/app.bsky.feed.post/xyz123",
    cid: "cid1",
  });
  assert.equal(
    result.externalUrl,
    "https://bsky.app/profile/alice.bsky.social/post/xyz123",
  );
});

test("bluesky maps content ratings to AT Protocol self-labels", async () => {
  const cases = [
    [undefined, undefined],
    ["general", undefined],
    ["mature", "sexual"],
    ["adult", "porn"],
    ["extreme", "graphic-media"],
  ] as const;

  for (const [rating, expected] of cases) {
    let postedRecord:
      | {
          labels?: {
            $type: string;
            values: { val: string }[];
          };
        }
      | undefined;
    const connector = new BlueskyConnector(() =>
      fakeAgent({
        async post(record) {
          postedRecord = record;
          return { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" };
        },
      }),
    );

    const result = await connector.deliver(ctx, { ...post, rating });
    assert.equal(result.success, true);
    if (expected === undefined) {
      assert.equal(postedRecord?.labels, undefined);
    } else {
      assert.deepEqual(postedRecord?.labels, {
        $type: "com.atproto.label.defs#selfLabels",
        values: [{ val: expected }],
      });
    }
  }
});

test("bluesky deliver with media fetches, uploads blob and attaches images embed", async () => {
  const rawBytes = Buffer.from("fake-png-bytes");
  let uploadedBytes: Uint8Array | undefined;
  let uploadedEncoding: string | undefined;
  let postedRecord: { text: string; embed?: unknown } | undefined;

  const store = fakeMediaStore(rawBytes);
  const connector = new BlueskyConnector(
    () =>
      fakeAgent({
        async uploadBlob(bytes, opts) {
          uploadedBytes = bytes;
          uploadedEncoding = opts.encoding;
          return { data: { blob: { $type: "blob", ref: "blob-ref" } } };
        },
        async post(record) {
          postedRecord = record;
          return { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" };
        },
      }),
    store,
  );

  const mediaPost: Post = {
    title: null,
    body: "with image",
    tags: [],
    media: [
      {
        container: "media",
        key: "u1/abc/pic.png",
        contentType: "image/png",
        alt: "a red square",
      },
    ],
  };

  const result = await connector.deliver(ctx, mediaPost);
  assert.equal(result.success, true);

  // Media store fetched with the ref's container + key.
  assert.deepEqual(store.calls, [{ container: "media", key: "u1/abc/pic.png" }]);

  // Uploaded with the fetched bytes + correct encoding.
  assert.ok(uploadedBytes);
  assert.deepEqual(Buffer.from(uploadedBytes!), rawBytes);
  assert.equal(uploadedEncoding, "image/png");

  // Record carries an app.bsky.embed.images embed with the uploaded blob + alt.
  const embed = postedRecord?.embed as {
    $type: string;
    images: { image: unknown; alt: string }[];
  };
  assert.equal(embed.$type, "app.bsky.embed.images");
  assert.equal(embed.images.length, 1);
  assert.deepEqual(embed.images[0].image, { $type: "blob", ref: "blob-ref" });
  assert.equal(embed.images[0].alt, "a red square");
});

test("bluesky deliver caps media at 4 images", async () => {
  let uploadCount = 0;
  let postedRecord: { embed?: unknown } | undefined;
  const connector = new BlueskyConnector(
    () =>
      fakeAgent({
        async uploadBlob() {
          uploadCount++;
          return { data: { blob: { $type: "blob", ref: `ref-${uploadCount}` } } };
        },
        async post(record) {
          postedRecord = record;
          return { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" };
        },
      }),
    fakeMediaStore(Buffer.from("x")),
  );

  const item = {
    container: "media",
    key: "a.png",
    contentType: "image/png",
    alt: null,
  };
  const mediaPost: Post = {
    title: null,
    body: "many",
    tags: [],
    media: [item, item, item, item, item, item],
  };

  const result = await connector.deliver(ctx, mediaPost);
  assert.equal(result.success, true);
  assert.equal(uploadCount, 4);
  const embed = postedRecord?.embed as { images: unknown[] };
  assert.equal(embed.images.length, 4);
});

test("bluesky deliver resizes an oversized image before uploading the blob", async () => {
  const big = await sharp({ create: { width: 4000, height: 4000, channels: 3, background: "#3366aa" } })
    .png()
    .toBuffer();
  let uploaded: Uint8Array | undefined;
  let encoding: string | undefined;
  const connector = new BlueskyConnector(
    () =>
      fakeAgent({
        async uploadBlob(bytes, opts) {
          uploaded = bytes;
          encoding = opts.encoding;
          return { data: { blob: { $type: "blob", ref: "blob-ref" } } };
        },
      }),
    fakeMediaStore(big),
  );

  const mediaPost: Post = {
    title: null,
    body: "big",
    tags: [],
    media: [{ container: "media", key: "big.png", contentType: "image/png", alt: null }],
  };

  const result = await connector.deliver(ctx, mediaPost);
  assert.equal(result.success, true);
  assert.ok(uploaded);
  // Bluesky rejects blobs over ~976 KB; the resized blob must fit.
  assert.ok(uploaded!.length <= 976_560, `blob is ${uploaded!.length} bytes`);
  const meta = await sharp(Buffer.from(uploaded!)).metadata();
  assert.ok((meta.width ?? 0) <= 2000 && (meta.height ?? 0) <= 2000, `got ${meta.width}x${meta.height}`);
  assert.ok(encoding === "image/png" || encoding === "image/jpeg" || encoding === "image/webp");
});

test("bluesky getLimits reports the platform's fixed media caps", async () => {
  const connector = new BlueskyConnector(() => fakeAgent());
  const limits = await connector.getLimits();
  assert.deepEqual(limits, {
    maxContentLength: null,
    maxMediaAttachments: 4,
    supportedMimeTypes: ["image/jpeg", "image/png", "image/webp", "video/mp4"],
    imageSizeLimit: 976_560,
    videoSizeLimit: 314_572_800,
    imageMaxWidth: 2000,
    imageMaxHeight: 2000,
    videoMaxWidth: 1920,
    videoMaxHeight: 1080,
    imageMinAspectRatio: null,
    imageMaxAspectRatio: null,
  });
});

test("bluesky deliver failure when login throws", async () => {
  const connector = new BlueskyConnector(() =>
    fakeAgent({
      async login() {
        throw new Error("invalid app password");
      },
    }),
  );
  const result = await connector.deliver(ctx, post);
  assert.equal(result.success, false);
  assert.equal(result.error, "invalid app password");
  assert.equal(result.externalId, undefined);
});

const ref = JSON.stringify({ uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" });

test("bluesky repost sends the decoded uri and cid", async () => {
  let seen: { uri: string; cid: string } | undefined;
  const connector = new BlueskyConnector(() =>
    fakeAgent({
      async repost(uri, cid) {
        seen = { uri, cid };
        return { uri: "at://did:plc:abc/app.bsky.feed.repost/r1", cid: "cid2" };
      },
    }),
  );

  const result = await connector.repost!(ctx, ref);

  assert.equal(result.success, true);
  assert.deepEqual(seen, { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" });
  assert.deepEqual(JSON.parse(result.externalId!), { uri: "at://did:plc:abc/app.bsky.feed.repost/r1", cid: "cid2" });
});

test("bluesky repost deletes the earlier repost of the same post first", async () => {
  const calls: string[] = [];
  const agent = fakeAgent({
    async repost() {
      calls.push("repost");
      return { uri: "at://did:plc:abc/app.bsky.feed.repost/r2", cid: "cid3" };
    },
    async deleteRepost(uri) {
      calls.push(`delete ${uri}`);
    },
  });
  agent.com.atproto.repo = {
    async applyWrites() {
      return { data: {} };
    },
    async listRecords({ cursor }) {
      return cursor
        ? { data: { records: [{ uri: "at://did:plc:abc/app.bsky.feed.repost/r1", value: { subject: { uri: JSON.parse(ref).uri } } }] } }
        : { data: { cursor: "next", records: [{ uri: "at://did:plc:abc/app.bsky.feed.repost/other", value: { subject: { uri: "at://x" } } }] } };
    },
  };

  const result = await new BlueskyConnector(() => agent).repost!(ctx, ref);

  assert.equal(result.success, true);
  assert.deepEqual(calls, ["delete at://did:plc:abc/app.bsky.feed.repost/r1", "repost"]);
});

test("bluesky repost failure when the agent throws", async () => {
  const connector = new BlueskyConnector(() =>
    fakeAgent({
      async repost() {
        throw new Error("post not found");
      },
    }),
  );
  const result = await connector.repost!(ctx, ref);
  assert.equal(result.success, false);
  assert.equal(result.error, "post not found");
});

test("bluesky repost fails clearly on a malformed reference", async () => {
  const connector = new BlueskyConnector(() => fakeAgent());
  const result = await connector.repost!(ctx, "at://not-a-ref");
  assert.equal(result.success, false);
});

test("bluesky deleteRemote deletes the decoded uri", async () => {
  let seen: string | undefined;
  const connector = new BlueskyConnector(() =>
    fakeAgent({
      async deletePost(uri) {
        seen = uri;
      },
    }),
  );

  const result = await connector.deleteRemote!(ctx, ref);

  assert.equal(result.success, true);
  assert.equal(seen, "at://did:plc:abc/app.bsky.feed.post/xyz123");
});

test("bluesky deleteRemote failure when the agent throws", async () => {
  const connector = new BlueskyConnector(() =>
    fakeAgent({
      async deletePost() {
        throw new Error("gone");
      },
    }),
  );
  const result = await connector.deleteRemote!(ctx, ref);
  assert.equal(result.success, false);
  assert.equal(result.error, "gone");
});

test("bluesky deliver posts markdown links as link facets over their text", async () => {
  let postedRecord: { text: string; facets?: unknown } | undefined;
  const connector = new BlueskyConnector(() =>
    fakeAgent({
      async post(record) {
        postedRecord = record;
        return { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" };
      },
    }),
  );

  const result = await connector.deliver(ctx, {
    ...post,
    body: "Sent using [PostyFox](https://postyfox.com)",
  });
  assert.equal(result.success, true);
  assert.equal(postedRecord?.text, "Sent using PostyFox");
  assert.deepEqual(postedRecord?.facets, [
    {
      $type: "app.bsky.richtext.facet",
      index: { byteStart: 11, byteEnd: 19 },
      features: [{ $type: "app.bsky.richtext.facet#link", uri: "https://postyfox.com" }],
    },
  ]);
});

test("bluesky deliver sends each image's aspect ratio so the app doesn't square-crop it", async () => {
  const png = await sharp({ create: { width: 300, height: 600, channels: 3, background: "#123456" } }).png().toBuffer();
  let postedRecord: { embed?: unknown } | undefined;
  const connector = new BlueskyConnector(
    () =>
      fakeAgent({
        async post(record) {
          postedRecord = record;
          return { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" };
        },
      }),
    fakeMediaStore(png),
  );

  const result = await connector.deliver(ctx, {
    title: null,
    body: "tall",
    tags: [],
    media: [{ container: "media", key: "u1/a/tall.png", contentType: "image/png", alt: null }],
  });
  assert.equal(result.success, true);
  const embed = postedRecord?.embed as { images: { aspectRatio?: { width: number; height: number } }[] };
  assert.deepEqual(embed.images[0].aspectRatio, { width: 300, height: 600 });
});

/** Answers the video service's upload and status calls in turn, recording each request. */
function fakeVideoService(responses: [number, unknown][]) {
  const calls: { url: string; init?: RequestInit }[] = [];
  const impl = (async (input: string | URL | Request, init?: RequestInit) => {
    calls.push({ url: String(input), init });
    const [status, body] = responses.shift()!;
    return new Response(JSON.stringify(body), { status });
  }) as typeof fetch;
  return { calls, impl };
}

const video = { container: "media", key: "u/1/clip.mp4", contentType: "video/mp4", alt: "a clip" };

test("bluesky uploads a video through the video service and embeds it", async () => {
  let record: Record<string, unknown> | undefined;
  let auth: unknown;
  const agent = fakeAgent({
    async post(r) {
      record = r as Record<string, unknown>;
      return { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" };
    },
    com: { atproto: { server: { async getServiceAuth(params) { auth = params; return { data: { token: "service-token" } }; } } } },
  });
  // Unprobeable bytes pass through normalisation untouched, as video/mp4.
  const service = fakeVideoService([
    [200, { jobId: "job-1", state: "JOB_STATE_CREATED" }],
    [200, { jobStatus: { jobId: "job-1", state: "JOB_STATE_ENCODING" } }],
    [200, { jobStatus: { jobId: "job-1", state: "JOB_STATE_COMPLETED", blob: { ref: "video-blob" } } }],
  ]);
  const connector = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.from("not-a-real-video")), service.impl, 0);

  const result = await connector.deliver(ctx, { ...post, media: [video] });

  assert.equal(result.success, true, result.error);
  assert.equal((auth as { aud: string }).aud, "did:web:pds.example.com");
  assert.equal((auth as { lxm: string }).lxm, "com.atproto.repo.uploadBlob");
  const upload = new URL(service.calls[0].url);
  assert.equal(upload.origin + upload.pathname, "https://video.bsky.app/xrpc/app.bsky.video.uploadVideo");
  assert.equal(upload.searchParams.get("did"), "did:plc:abc");
  assert.equal(upload.searchParams.get("name"), "clip.mp4");
  assert.equal((service.calls[0].init?.headers as Record<string, string>).authorization, "Bearer service-token");
  assert.equal(new URL(service.calls[1].url).searchParams.get("jobId"), "job-1");
  assert.deepEqual(record?.embed, { $type: "app.bsky.embed.video", video: { ref: "video-blob" }, alt: "a clip" });
});

test("bluesky uses the earlier blob when the video was already processed", async () => {
  const service = fakeVideoService([[409, { jobId: "job-2", state: "JOB_STATE_FAILED", error: "already_exists", blob: { ref: "old" } }]]);
  const connector = new BlueskyConnector(() => fakeAgent(), fakeMediaStore(Buffer.from("x")), service.impl, 0);
  const result = await connector.deliver(ctx, { ...post, media: [video] });
  assert.equal(result.success, true, result.error);
  assert.equal(service.calls.length, 1);
});

test("bluesky reports a failed video job", async () => {
  const service = fakeVideoService([
    [200, { jobId: "job-3", state: "JOB_STATE_CREATED" }],
    [200, { jobStatus: { jobId: "job-3", state: "JOB_STATE_FAILED", message: "too long" } }],
  ]);
  const connector = new BlueskyConnector(() => fakeAgent(), fakeMediaStore(Buffer.from("x")), service.impl, 0);
  const result = await connector.deliver(ctx, { ...post, media: [video] });
  assert.equal(result.success, false);
  assert.match(result.error ?? "", /video processing failed: too long/);
});

test("bluesky refuses a video mixed with images", async () => {
  const png = await sharp({ create: { width: 4, height: 4, channels: 3, background: "#000" } }).png().toBuffer();
  const connector = new BlueskyConnector(() => fakeAgent(), fakeMediaStore(png), fakeVideoService([]).impl, 0);
  const result = await connector.deliver(ctx, {
    ...post,
    media: [video, { container: "media", key: "u/2/a.png", contentType: "image/png", alt: null }],
  });
  assert.equal(result.success, false);
  assert.match(result.error ?? "", /one video or up to four images/);
});

function recordingAgent() {
  const posts: Record<string, unknown>[] = [];
  const writes: { repo: string; writes: { $type: string; collection: string; rkey: string; value: Record<string, unknown> }[] }[] = [];
  const agent = fakeAgent({
    async post(record) {
      posts.push(record as unknown as Record<string, unknown>);
      return { uri: "at://did:plc:abc/app.bsky.feed.post/xyz123", cid: "cid1" };
    },
    com: {
      atproto: {
        server: { async getServiceAuth() { return { data: { token: "t" } }; } },
        repo: {
          async applyWrites(input) {
            writes.push(input);
            const rkey = input.writes[0].rkey;
            return { data: { results: [{ uri: `at://did:plc:abc/app.bsky.feed.post/${rkey}`, cid: "cid-gated" }] } };
          },
        },
      },
    },
  });
  return { agent, posts, writes };
}

const ctxWith = (config: Record<string, string>): ConnectorContext => ({
  ...ctx,
  configJson: JSON.stringify({ Handle: "alice.bsky.social", ...config }),
});

test("bluesky deliver tags the post with up to three configured languages", async () => {
  const { agent, posts } = recordingAgent();
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)));

  const result = await c.deliver(ctxWith({ Languages: "en, de ,fr,es" }), post);

  assert.equal(result.success, true);
  assert.deepEqual(posts[0].langs, ["en", "de", "fr"]);
});

test("bluesky deliver omits langs when none are configured", async () => {
  const { agent, posts } = recordingAgent();
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)));

  await c.deliver(ctx, post);

  assert.equal("langs" in posts[0] ? posts[0].langs : undefined, undefined);
});

test("bluesky deliver writes the post and a no-replies threadgate atomically under one rkey", async () => {
  const { agent, posts, writes } = recordingAgent();
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)));

  const result = await c.deliver(ctxWith({ Replies: "nobody" }), post);

  assert.equal(result.success, true, result.error);
  assert.equal(posts.length, 0, "a gated post goes through applyWrites, not post()");
  const [call] = writes;
  assert.equal(call.repo, "did:plc:abc");
  assert.deepEqual(call.writes.map((w) => w.collection), ["app.bsky.feed.post", "app.bsky.feed.threadgate"]);
  const rkey = call.writes[0].rkey;
  assert.ok(call.writes.every((w) => w.rkey === rkey));
  assert.equal(call.writes[0].value.$type, "app.bsky.feed.post");
  assert.equal(call.writes[0].value.text, "hello world");
  assert.equal(call.writes[1].value.post, `at://did:plc:abc/app.bsky.feed.post/${rkey}`);
  assert.deepEqual(call.writes[1].value.allow, []);
  assert.equal(JSON.parse(result.externalId!).cid, "cid-gated");
  assert.match(result.externalUrl!, new RegExp(`/post/${rkey}$`));
});

test("bluesky deliver maps reply rules and disables quotes with a postgate", async () => {
  const { agent, writes } = recordingAgent();
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)));

  await c.deliver(ctxWith({ Replies: "mentioned,followers", Quotes: "disabled" }), post);

  const [, threadgate, postgate] = writes[0].writes;
  assert.deepEqual(threadgate.value.allow, [
    { $type: "app.bsky.feed.threadgate#mentionRule" },
    { $type: "app.bsky.feed.threadgate#followerRule" },
  ]);
  assert.equal(postgate.collection, "app.bsky.feed.postgate");
  assert.deepEqual(postgate.value.embeddingRules, [{ $type: "app.bsky.feed.postgate#disableRule" }]);
});

test("bluesky deliver rejects an unknown reply setting", async () => {
  const { agent } = recordingAgent();
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)));

  const result = await c.deliver(ctxWith({ Replies: "friends" }), post);

  assert.equal(result.success, false);
  assert.match(result.error ?? "", /unknown Bluesky reply setting/);
});

const oauthSecret = {
  Did: "did:plc:abc",
  Session: { dpopJwk: {}, authMethod: "legacy", tokenSet: { sub: "did:plc:abc", expires_at: "2026-12-01T00:00:00Z" } },
  ExpiresAt: "2026-12-01T00:00:00Z",
};
const oauthCtx: ConnectorContext = { ...ctx, secretJson: JSON.stringify(oauthSecret), operationalSecretJson: "{\"privateJwk\":\"k\"}" };

function fakeOAuthSessions(agent: BlueskyAgentLike, refreshed?: string) {
  const calls: { op: string; operational: string | null | undefined }[] = [];
  return {
    calls,
    sessions: {
      async open(_secret: unknown, operational: string | null | undefined) {
        calls.push({ op: "open", operational });
        return {
          agent: agent as never,
          did: "did:plc:abc",
          pdsUrl: new URL("https://pds.example.com"),
          updatedSecretJson: () => refreshed,
        };
      },
      async refresh(_secret: unknown, operational: string | null | undefined) {
        calls.push({ op: "refresh", operational });
        if (refreshed === "throw") throw new Error("revoked");
        return refreshed ?? null;
      },
    },
  };
}

test("bluesky uses the OAuth session instead of logging in, and returns refreshed tokens", async () => {
  let loggedIn = false;
  const { agent } = recordingAgent();
  agent.login = async () => {
    loggedIn = true;
    return {};
  };
  const oauth = fakeOAuthSessions(agent, "{\"Did\":\"did:plc:abc\",\"rotated\":true}");
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)), undefined, 1, oauth.sessions);

  const delivered = await c.deliver(oauthCtx, post);
  const authed = await c.isAuthenticated(oauthCtx);

  assert.equal(loggedIn, false);
  assert.equal(delivered.success, true);
  assert.equal(delivered.secretJson, "{\"Did\":\"did:plc:abc\",\"rotated\":true}");
  assert.equal(authed.isAuthenticated, true);
  assert.equal(authed.secretJson, delivered.secretJson);
  assert.equal(oauth.calls[0].operational, "{\"privateJwk\":\"k\"}");
});

test("bluesky still returns refreshed tokens when the operation fails", async () => {
  const { agent } = recordingAgent();
  agent.deletePost = async () => {
    throw new Error("gone");
  };
  const oauth = fakeOAuthSessions(agent, "{\"rotated\":true}");
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)), undefined, 1, oauth.sessions);

  const result = await c.deleteRemote(oauthCtx, JSON.stringify({ uri: "at://x/app.bsky.feed.post/1", cid: "c" }));

  assert.equal(result.success, false);
  assert.equal(result.secretJson, "{\"rotated\":true}");
});

test("bluesky refresh renews OAuth sessions only", async () => {
  const { agent } = recordingAgent();
  const ok = fakeOAuthSessions(agent, "{\"new\":true}");
  const revoked = fakeOAuthSessions(agent, "throw");

  assert.deepEqual(
    await new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)), undefined, 1, ok.sessions).refresh(oauthCtx),
    { secretJson: "{\"new\":true}" },
  );
  assert.equal(await new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)), undefined, 1, ok.sessions).refresh(ctx), null);
  assert.equal(
    await new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)), undefined, 1, revoked.sessions).refresh(oauthCtx),
    null,
  );
  assert.equal(ok.calls.filter((c) => c.op === "refresh").length, 1);
});

test("bluesky deliver marks only a rejected record as not retryable", async () => {
  const xrpc = (status: number, error: string) => Object.assign(new Error("grapheme too big"), { status, error });
  const deliver = (over: Partial<BlueskyAgentLike>) => new BlueskyConnector(() => fakeAgent(over)).deliver(ctx, post);

  const rejected = await deliver({ async post() { throw xrpc(400, "InvalidRequest"); } });
  assert.equal(rejected.success, false);
  assert.equal(rejected.retryable, false);

  const unavailable = await deliver({ async post() { throw xrpc(502, "UpstreamFailure"); } });
  assert.equal(unavailable.retryable, undefined);

  // Same error before the record is written (e.g. signing in) isn't about the content.
  const login = await deliver({ async login() { throw xrpc(400, "InvalidRequest"); } });
  assert.equal(login.retryable, undefined);
});

/** An agent whose posts get sequential uris, recording each record and every delete. */
function threadAgent(failOn?: number) {
  const records: Record<string, unknown>[] = [];
  const deleted: string[] = [];
  const agent = fakeAgent({
    async post(record) {
      if (records.length + 1 === failOn) throw new Error("reply rejected");
      records.push(record as unknown as Record<string, unknown>);
      return { uri: `at://did:plc:abc/app.bsky.feed.post/p${records.length}`, cid: `c${records.length}` };
    },
    async deletePost(uri) {
      deleted.push(uri);
    },
  });
  return { agent, records, deleted };
}

test("bluesky deliver posts a thread as a chain of replies under the root", async () => {
  const { agent, records } = threadAgent();
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)));
  const result = await c.deliver(ctx, { ...post, body: "one", rating: "mature", replies: ["two", "three"] });

  assert.equal(result.success, true);
  assert.deepEqual(records.map((r) => r.text), ["one", "two", "three"]);
  const root = { uri: "at://did:plc:abc/app.bsky.feed.post/p1", cid: "c1" };
  assert.equal(records[0].reply, undefined);
  assert.deepEqual(records[1].reply, { root, parent: root });
  assert.deepEqual(records[2].reply, { root, parent: { uri: "at://did:plc:abc/app.bsky.feed.post/p2", cid: "c2" } });
  assert.deepEqual(records[2].labels, records[0].labels);
  assert.deepEqual(JSON.parse(result.externalId!), {
    ...root,
    replies: ["at://did:plc:abc/app.bsky.feed.post/p2", "at://did:plc:abc/app.bsky.feed.post/p3"],
  });
  assert.match(result.externalUrl!, /\/post\/p1$/);
});

test("bluesky deliver gates only a thread's root, and disables quotes on every part", async () => {
  const { agent, writes } = recordingAgent();
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)));
  await c.deliver(ctxWith({ Replies: "nobody", Quotes: "disabled" }), { ...post, replies: ["two"] });

  assert.deepEqual(writes[0].writes.map((w) => w.collection), [
    "app.bsky.feed.post",
    "app.bsky.feed.threadgate",
    "app.bsky.feed.postgate",
  ]);
  assert.deepEqual(writes[1].writes.map((w) => w.collection), ["app.bsky.feed.post", "app.bsky.feed.postgate"]);
  assert.equal(writes[1].writes[0].value.text, "two");
});

test("bluesky deliver deletes a half-posted thread when a reply fails", async () => {
  const { agent, deleted } = threadAgent(3);
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)));
  const result = await c.deliver(ctx, { ...post, replies: ["two", "three"] });

  assert.equal(result.success, false);
  assert.deepEqual(deleted, ["at://did:plc:abc/app.bsky.feed.post/p2", "at://did:plc:abc/app.bsky.feed.post/p1"]);
});

test("bluesky deleteRemote removes a whole thread, last reply first", async () => {
  const { agent, deleted } = threadAgent();
  const c = new BlueskyConnector(() => agent);
  const externalId = JSON.stringify({ uri: "at://r", cid: "c", replies: ["at://a", "at://b"] });
  const result = await c.deleteRemote!(ctx, externalId);

  assert.equal(result.success, true);
  assert.deepEqual(deleted, ["at://b", "at://a", "at://r"]);
});

const reply = (uri: string, handle: string, text: string, replies: unknown[] = []) => ({
  $type: "app.bsky.feed.defs#threadViewPost",
  post: { uri, author: { handle, displayName: handle === "bob.test" ? "Bob" : "" }, record: { text, createdAt: "2026-12-17T10:00:00Z" } },
  replies,
});

test("bluesky comments walks the reply tree and leaves out the post's own thread parts", async () => {
  const root = "at://did:plc:abc/app.bsky.feed.post/root";
  const part = "at://did:plc:abc/app.bsky.feed.post/part2";
  const seen: unknown[] = [];
  const thread = {
    ...reply(root, "alice.bsky.social", "root"),
    replies: [
      reply(part, "alice.bsky.social", "part 2", [reply("at://did:plc:bob/app.bsky.feed.post/r2", "carol.test", "under part 2")]),
      reply("at://did:plc:bob/app.bsky.feed.post/r1", "bob.test", "nice", [{ $type: "app.bsky.feed.defs#blockedPost" }]),
    ],
  };
  const c = new BlueskyConnector(() =>
    fakeAgent({
      app: { bsky: { feed: { async getPostThread(params) { seen.push(params); return { data: { thread } }; } } } },
    }),
  );

  const result = await c.comments!(ctx, [{ externalId: JSON.stringify({ uri: root, cid: "c", replies: [part] }) }]);

  assert.deepEqual(seen, [{ uri: root, depth: 20, parentHeight: 0 }]);
  assert.deepEqual(result.posts[0].comments, [
    {
      id: "at://did:plc:bob/app.bsky.feed.post/r2",
      authorName: "carol.test",
      authorUrl: "https://bsky.app/profile/carol.test",
      text: "under part 2",
      url: "https://bsky.app/profile/carol.test/post/r2",
      postedAt: "2026-12-17T10:00:00Z",
    },
    {
      id: "at://did:plc:bob/app.bsky.feed.post/r1",
      authorName: "Bob",
      authorUrl: "https://bsky.app/profile/bob.test",
      text: "nice",
      url: "https://bsky.app/profile/bob.test/post/r1",
      postedAt: "2026-12-17T10:00:00Z",
    },
  ]);
});

test("bluesky comments marks a deleted post gone", async () => {
  const c = new BlueskyConnector(() =>
    fakeAgent({
      app: { bsky: { feed: { async getPostThread() { throw Object.assign(new Error("Post not found"), { status: 400, error: "NotFound" }); } } } },
    }),
  );

  const result = await c.comments!(ctx, [{ externalId: ref }]);

  assert.deepEqual(result.posts, [{ externalId: ref, comments: [], gone: true }]);
});

test("bluesky comments reports a sign-in failure for the whole batch", async () => {
  const c = new BlueskyConnector(() =>
    fakeAgent({
      async login() {
        throw new Error("bad password");
      },
    }),
  );

  const result = await c.comments!(ctx, [{ externalId: ref }]);

  assert.deepEqual(result, { posts: [], error: "bad password" });
});

test("bluesky comments returns refreshed OAuth tokens", async () => {
  const agent = fakeAgent({ app: { bsky: { feed: { async getPostThread() { return { data: { thread: { replies: [] } } }; } } } } });
  const oauth = fakeOAuthSessions(agent, "{\"rotated\":true}");
  const c = new BlueskyConnector(() => agent, fakeMediaStore(Buffer.alloc(0)), undefined, 1, oauth.sessions);

  const result = await c.comments!(oauthCtx, [{ externalId: ref }]);

  assert.equal(result.secretJson, "{\"rotated\":true}");
  assert.deepEqual(result.posts, [{ externalId: ref, comments: [] }]);
});
