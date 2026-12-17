import { test } from "node:test";
import assert from "node:assert/strict";
import sharp from "sharp";
import {
  MegalodonConnector,
  type MegalodonClientLike,
  type MegalodonInstance,
  type MegalodonSns,
} from "../src/connectors/megalodon.js";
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
  configJson: JSON.stringify({ InstanceUrl: "https://shrimp.example" }),
  secretJson: JSON.stringify({ AccessToken: "tok", Sns: "firefish" }),
  targetId: null,
};

const post: Post = { title: "CW", body: "hello world", tags: ["cats", "#dogs"], media: [] };

/** Context with an author-chosen content warning set alongside the instance URL. */
function ctxWithContentWarning(contentWarning: string): ConnectorContext {
  return {
    ...ctx,
    configJson: JSON.stringify({ InstanceUrl: "https://shrimp.example", ContentWarning: contentWarning }),
  };
}

function fakeClient(over: Partial<MegalodonClientLike> = {}): MegalodonClientLike {
  return {
    async registerApp() {
      return {
        client_id: "cid",
        client_secret: "csecret",
        url: "https://shrimp.example/auth/sess",
        session_token: "sess-tok",
      };
    },
    async fetchAccessToken() {
      return { access_token: "new-access-token" };
    },
    async verifyAccountCredentials() {
      return { data: { acct: "alice", username: "alice", url: "https://shrimp.example/@alice" } };
    },
    async uploadMedia() {
      return { data: { id: "media-1" } };
    },
    async postStatus() {
      return { data: { id: "42", url: "https://shrimp.example/notes/42" } };
    },
    async reblogStatus() {
      return { data: { id: "43", url: "https://shrimp.example/notes/43" } };
    },
    async unreblogStatus() {
      return undefined;
    },
    async deleteStatus() {
      return undefined;
    },
    async getInstance() {
      return {
        data: {
          configuration: {
            statuses: { max_characters: 5000, max_media_attachments: 4 },
            media_attachments: {
              supported_mime_types: ["image/jpeg", "image/png", "video/mp4"],
              image_size_limit: 10_485_760,
              video_size_limit: 41_943_040,
            },
          },
        },
      };
    },
    ...over,
  };
}

/** Builds a connector whose client factory + detector are stubbed for tests. */
function build(
  client: MegalodonClientLike,
  store?: MediaStore,
  detect: (url: string) => Promise<MegalodonSns> = async () => "firefish",
  fetchPixelfedInstance?: (instanceUrl: string) => Promise<MegalodonInstance>,
): MegalodonConnector {
  return new MegalodonConnector(
    "firefish",
    store ?? fakeMediaStore(Buffer.from("")),
    () => client,
    detect,
    fetchPixelfedInstance,
  );
}

test("megalodon is-authenticated true when credentials verify", async () => {
  const result = await build(fakeClient()).isAuthenticated(ctx);
  assert.equal(result.isAuthenticated, true);
});

test("megalodon is-authenticated false on verify failure", async () => {
  const result = await build(
    fakeClient({
      async verifyAccountCredentials() {
        throw new Error("401 unauthorized");
      },
    }),
  ).isAuthenticated(ctx);
  assert.equal(result.isAuthenticated, false);
  assert.ok(result.detail?.includes("401"));
});

test("megalodon list-targets returns the account handle", async () => {
  const result = await build(fakeClient()).listTargets(ctx);
  assert.deepEqual(result.targets, [
    { id: "https://shrimp.example/@alice", name: "@alice@shrimp.example" },
  ]);
});

test("megalodon deliver appends tags as hashtags and returns id + url", async () => {
  let receivedStatus: string | undefined;
  let receivedOptions: { spoiler_text?: string; media_ids?: string[] } | undefined;
  const result = await build(
    fakeClient({
      async postStatus(status, options) {
        receivedStatus = status;
        receivedOptions = options;
        return { data: { id: "42", url: "https://shrimp.example/notes/42" } };
      },
    }),
  ).deliver(ctx, post);

  assert.equal(result.success, true);
  assert.equal(result.externalId, "42");
  assert.equal(result.externalUrl, "https://shrimp.example/notes/42");
  assert.ok(receivedStatus?.includes("hello world"));
  assert.ok(receivedStatus?.includes("#cats"));
  assert.ok(receivedStatus?.includes("#dogs"));
  // The post's title ("CW") must never be used as the content warning: only an explicit
  // ContentWarning config value (see the test below) should ever populate spoiler_text.
  assert.equal(receivedOptions?.spoiler_text, undefined);
  assert.equal(receivedOptions?.media_ids, undefined);
});

test("megalodon deliver sends the author's chosen content warning, never the post title", async () => {
  let receivedOptions: { spoiler_text?: string } | undefined;
  const result = await build(
    fakeClient({
      async postStatus(_status, options) {
        receivedOptions = options;
        return { data: { id: "42", url: "https://shrimp.example/notes/42" } };
      },
    }),
  ).deliver(ctxWithContentWarning("Discussion of spiders"), post);

  assert.equal(result.success, true);
  assert.equal(receivedOptions?.spoiler_text, "Discussion of spiders");
});

test("megalodon deliver treats a blank content warning as none", async () => {
  let receivedOptions: { spoiler_text?: string } | undefined;
  await build(
    fakeClient({
      async postStatus(_status, options) {
        receivedOptions = options;
        return { data: { id: "42", url: "https://shrimp.example/notes/42" } };
      },
    }),
  ).deliver(ctxWithContentWarning("   "), post);

  assert.equal(receivedOptions?.spoiler_text, undefined);
});

test("megalodon deliver uploads media and attaches ids", async () => {
  const store = fakeMediaStore(Buffer.from("img-bytes"));
  let uploadCount = 0;
  let receivedMediaIds: string[] | undefined;
  const connector = build(
    fakeClient({
      async uploadMedia() {
        uploadCount++;
        return { data: { id: `media-${uploadCount}` } };
      },
      async postStatus(_status, options) {
        receivedMediaIds = options?.media_ids;
        return { data: { id: "43", url: "https://shrimp.example/notes/43" } };
      },
    }),
    store,
  );

  const mediaPost: Post = {
    title: null,
    body: "with pics",
    tags: [],
    media: [{ container: "media", key: "u1/a/pic.jpg", contentType: "image/jpeg", alt: "a cat" }],
  };

  const result = await connector.deliver(ctx, mediaPost);
  assert.equal(result.success, true);
  assert.equal(uploadCount, 1);
  assert.deepEqual(receivedMediaIds, ["media-1"]);
  assert.deepEqual(store.calls, [{ container: "media", key: "u1/a/pic.jpg" }]);
});

test("megalodon deliver resizes an oversized image under the instance limit instead of rejecting", async () => {
  // A real image that starts well above the instance's tiny image_size_limit.
  const raw = Buffer.alloc(1500 * 1500 * 3);
  for (let i = 0; i < raw.length; i++) raw[i] = (i * 37) & 0xff;
  const big = await sharp(raw, { raw: { width: 1500, height: 1500, channels: 3 } }).jpeg({ quality: 95 }).toBuffer();
  assert.ok(big.length > 60_000, "fixture should exceed the instance limit before resizing");

  let uploadCount = 0;
  const connector = build(
    fakeClient({
      async getInstance() {
        return {
          data: {
            configuration: {
              statuses: { max_characters: 5000, max_media_attachments: 4 },
              media_attachments: {
                supported_mime_types: ["image/jpeg", "image/png"],
                image_size_limit: 60_000,
                video_size_limit: 41_943_040,
              },
            },
          },
        };
      },
      async uploadMedia() {
        uploadCount++;
        return { data: { id: `media-${uploadCount}` } };
      },
    }),
    fakeMediaStore(big),
  );

  const mediaPost: Post = {
    title: null,
    body: "big pic",
    tags: [],
    media: [{ container: "media", key: "u1/a/big.jpg", contentType: "image/jpeg", alt: null }],
  };

  const result = await connector.deliver(ctx, mediaPost);
  // Previously this would have thrown in assertMediaAllowed (bytes > limit); now it is resized + delivered.
  assert.equal(result.success, true);
  assert.equal(uploadCount, 1);
});

test("megalodon deliver sets alt text via setMediaComment where the driver drops it (firefish)", async () => {
  const store = fakeMediaStore(Buffer.from("img-bytes"));
  const commentCalls: { fileId: string; comment: string }[] = [];
  const connector = build(
    fakeClient({
      async uploadMedia() {
        return { data: { id: "media-1" } };
      },
      async setMediaComment(fileId, comment) {
        commentCalls.push({ fileId, comment });
      },
    }),
    store,
  );

  const mediaPost: Post = {
    title: null,
    body: "with pics",
    tags: [],
    media: [{ container: "media", key: "u1/a/pic.jpg", contentType: "image/jpeg", alt: "a cat" }],
  };

  const result = await connector.deliver(ctx, mediaPost);
  assert.equal(result.success, true);
  assert.deepEqual(commentCalls, [{ fileId: "media-1", comment: "a cat" }]);
});

test("megalodon deliver skips setMediaComment when there is no alt text", async () => {
  const store = fakeMediaStore(Buffer.from("img-bytes"));
  let commentCalled = false;
  const connector = build(
    fakeClient({
      async uploadMedia() {
        return { data: { id: "media-1" } };
      },
      async setMediaComment() {
        commentCalled = true;
      },
    }),
    store,
  );

  const mediaPost: Post = {
    title: null,
    body: "with pics",
    tags: [],
    media: [{ container: "media", key: "u1/a/pic.jpg", contentType: "image/jpeg", alt: "" }],
  };

  const result = await connector.deliver(ctx, mediaPost);
  assert.equal(result.success, true);
  assert.equal(commentCalled, false);
});

test("megalodon deliver surfaces a failure to set alt text", async () => {
  const store = fakeMediaStore(Buffer.from("img-bytes"));
  const connector = build(
    fakeClient({
      async uploadMedia() {
        return { data: { id: "media-1" } };
      },
      async setMediaComment() {
        throw new Error("drive/files/update failed: HTTP 403");
      },
    }),
    store,
  );

  const mediaPost: Post = {
    title: null,
    body: "with pics",
    tags: [],
    media: [{ container: "media", key: "u1/a/pic.jpg", contentType: "image/jpeg", alt: "a cat" }],
  };

  const result = await connector.deliver(ctx, mediaPost);
  assert.equal(result.success, false);
  assert.ok(result.error?.includes("403"));
});

test("megalodon getLimits reports character, attachment, MIME and size caps", async () => {
  const limits = await build(fakeClient()).getLimits(ctx);
  assert.deepEqual(limits, {
    maxContentLength: 5000,
    maxMediaAttachments: 4,
    supportedMimeTypes: ["image/jpeg", "image/png", "video/mp4"],
    imageSizeLimit: 10_485_760,
    videoSizeLimit: 41_943_040,
    imageMaxWidth: 2048,
    imageMaxHeight: 2048,
    videoMaxWidth: 1920,
    videoMaxHeight: 1080,
    imageMinAspectRatio: null,
    imageMaxAspectRatio: null,
  });
});

test("megalodon getLimits returns nulls when the instance omits limits", async () => {
  const limits = await build(
    fakeClient({
      async getInstance() {
        return { data: {} };
      },
    }),
  ).getLimits(ctx);
  assert.deepEqual(limits, {
    maxContentLength: null,
    maxMediaAttachments: null,
    supportedMimeTypes: null,
    imageSizeLimit: null,
    videoSizeLimit: null,
    // Unlike the byte/mime caps above, width/height are never instance-reported (Mastodon-family
    // servers expose a total-pixel "matrix limit" instead): the static Fediverse baseline is reported
    // unconditionally, since that's what mergeLiveLimits actually enforces at delivery either way.
    imageMaxWidth: 2048,
    imageMaxHeight: 2048,
    videoMaxWidth: 1920,
    videoMaxHeight: 1080,
    imageMinAspectRatio: null,
    imageMaxAspectRatio: null,
  });
});

test("megalodon getLimits bypasses Pixelfed's null contact-account converter", async () => {
  let requestedUrl: string | undefined;
  const limits = await build(
    fakeClient({
      async getInstance() {
        throw new TypeError("Cannot read properties of null (reading 'id')");
      },
    }),
    undefined,
    async () => "pixelfed",
    async (instanceUrl) => {
      requestedUrl = instanceUrl;
      return {
        configuration: {
          statuses: { max_characters: 500, max_media_attachments: 10 },
          media_attachments: {
            supported_mime_types: ["image/jpeg", "image/png"],
            image_size_limit: 15_000_000,
            video_size_limit: 100_000_000,
          },
        },
      };
    },
  ).getLimits({
    ...ctx,
    secretJson: JSON.stringify({ AccessToken: "tok", Sns: "pixelfed" }),
  });

  assert.equal(requestedUrl, "https://shrimp.example");
  assert.deepEqual(limits, {
    maxContentLength: 500,
    maxMediaAttachments: 10,
    supportedMimeTypes: ["image/jpeg", "image/png"],
    imageSizeLimit: 15_000_000,
    videoSizeLimit: 100_000_000,
    imageMaxWidth: 2048,
    imageMaxHeight: 2048,
    videoMaxWidth: 1920,
    videoMaxHeight: 1080,
    imageMinAspectRatio: null,
    imageMaxAspectRatio: null,
  });
});

test("megalodon deliver fails clearly when a media type is unsupported", async () => {
  let uploaded = false;
  const connector = build(
    fakeClient({
      async uploadMedia() {
        uploaded = true;
        return { data: { id: "m" } };
      },
    }),
    fakeMediaStore(Buffer.from("gif-bytes")),
  );
  const gifPost: Post = {
    title: null,
    body: "pic",
    tags: [],
    media: [{ container: "media", key: "a.gif", contentType: "image/gif", alt: null }],
  };
  const result = await connector.deliver(ctx, gifPost);
  assert.equal(result.success, false);
  assert.ok(result.error?.includes("image/gif"));
  assert.equal(uploaded, false);
});

test("megalodon deliver fails clearly when a media item exceeds the size limit", async () => {
  let uploaded = false;
  const bigImage = Buffer.alloc(20); // 20 bytes, over the 10-byte limit below
  const connector = build(
    fakeClient({
      async getInstance() {
        return {
          data: {
            configuration: {
              statuses: { max_characters: 5000, max_media_attachments: 4 },
              media_attachments: { supported_mime_types: ["image/png"], image_size_limit: 10, video_size_limit: 10 },
            },
          },
        };
      },
      async uploadMedia() {
        uploaded = true;
        return { data: { id: "m" } };
      },
    }),
    fakeMediaStore(bigImage),
  );
  const pngPost: Post = {
    title: null,
    body: "pic",
    tags: [],
    media: [{ container: "media", key: "big.png", contentType: "image/png", alt: null }],
  };
  const result = await connector.deliver(ctx, pngPost);
  assert.equal(result.success, false);
  assert.ok(result.error?.includes("at most 10"));
  assert.equal(uploaded, false);
});

test("megalodon deliver fails clearly when the post exceeds the character limit", async () => {
  let posted = false;
  const connector = build(
    fakeClient({
      async getInstance() {
        return { data: { configuration: { statuses: { max_characters: 10, max_media_attachments: 4 } } } };
      },
      async postStatus() {
        posted = true;
        return { data: { id: "x" } };
      },
    }),
  );
  const result = await connector.deliver(ctx, { title: null, body: "way too long for ten", tags: [], media: [] });
  assert.equal(result.success, false);
  assert.ok(result.error?.includes("at most 10"));
  assert.equal(posted, false); // must not post when over the limit
});

test("megalodon deliver fails clearly when there are too many attachments", async () => {
  let uploaded = false;
  const store = fakeMediaStore(Buffer.from("img"));
  const connector = build(
    fakeClient({
      async getInstance() {
        return { data: { configuration: { statuses: { max_characters: 5000, max_media_attachments: 1 } } } };
      },
      async uploadMedia() {
        uploaded = true;
        return { data: { id: "m" } };
      },
    }),
    store,
  );
  const twoImages: Post = {
    title: null,
    body: "pics",
    tags: [],
    media: [
      { container: "media", key: "a.jpg", contentType: "image/jpeg", alt: null },
      { container: "media", key: "b.jpg", contentType: "image/jpeg", alt: null },
    ],
  };
  const result = await connector.deliver(ctx, twoImages);
  assert.equal(result.success, false);
  assert.ok(result.error?.includes("at most 1"));
  assert.equal(uploaded, false); // must not upload when over the limit
});

test("megalodon deliver fails when the access token is missing", async () => {
  const badCtx: ConnectorContext = { ...ctx, secretJson: null };
  const result = await build(fakeClient()).deliver(badCtx, post);
  assert.equal(result.success, false);
  assert.ok(result.error?.includes("access token"));
});

test("megalodon repost undoes an earlier boost first and ignores there being none", async () => {
  const calls: string[] = [];
  const client = fakeClient({
    async unreblogStatus(id) {
      calls.push(`undo ${id}`);
      throw new Error("not reblogged");
    },
    async reblogStatus(id) {
      calls.push(`boost ${id}`);
      return { data: { id: "43" } };
    },
  });
  const result = await build(client).repost!(ctx, "42");

  assert.equal(result.success, true);
  assert.deepEqual(calls, ["undo 42", "boost 42"]);
});

test("megalodon repost reblogs the given status id and returns the reblog's id + url", async () => {
  let seenId: string | undefined;
  const client = fakeClient({
    async reblogStatus(id) {
      seenId = id;
      return { data: { id: "43", url: "https://shrimp.example/notes/43" } };
    },
  });
  const result = await build(client).repost!(ctx, "42");

  assert.equal(result.success, true);
  assert.equal(seenId, "42");
  assert.equal(result.externalId, "43");
  assert.equal(result.externalUrl, "https://shrimp.example/notes/43");
});

test("megalodon repost failure when the client throws", async () => {
  const client = fakeClient({
    async reblogStatus() {
      throw new Error("status not found");
    },
  });
  const result = await build(client).repost!(ctx, "42");
  assert.equal(result.success, false);
  assert.equal(result.error, "status not found");
});

test("megalodon repost of another account's status boosts the id its URL resolves to here", async () => {
  const calls: string[] = [];
  const client = fakeClient({
    async resolveStatus(url) {
      calls.push(`resolve ${url}`);
      return "local-7";
    },
    async reblogStatus(id) {
      calls.push(`boost ${id}`);
      return { data: { id: "8" } };
    },
  });
  const result = await build(client).repost!(ctx, "42", "https://other.example/@bob/42");

  assert.equal(result.success, true);
  assert.deepEqual(calls, ["resolve https://other.example/@bob/42", "boost local-7"]);
});

test("megalodon repost of another account's status fails when its URL doesn't resolve", async () => {
  let boosted = false;
  const client = fakeClient({
    async resolveStatus() {
      return undefined;
    },
    async reblogStatus() {
      boosted = true;
      return { data: { id: "8" } };
    },
  });
  const result = await build(client).repost!(ctx, "42", "https://other.example/@bob/42");

  assert.equal(result.success, false);
  assert.ok(result.error?.includes("https://other.example/@bob/42"));
  assert.equal(boosted, false);
});

test("megalodon deleteRemote deletes the given status id", async () => {
  let seenId: string | undefined;
  const client = fakeClient({
    async deleteStatus(id) {
      seenId = id;
      return {};
    },
  });
  const result = await build(client).deleteRemote!(ctx, "42");

  assert.equal(result.success, true);
  assert.equal(seenId, "42");
});

test("megalodon deleteRemote failure when the client throws", async () => {
  const client = fakeClient({
    async deleteStatus() {
      throw new Error("already gone");
    },
  });
  const result = await build(client).deleteRemote!(ctx, "42");
  assert.equal(result.success, false);
  assert.equal(result.error, "already gone");
});

test("megalodon oauth start registers an app and carries the MiAuth session token", async () => {
  const start = await build(fakeClient()).oauth.startAuthorization({
    callbackUrl: "https://app/cb",
    configJson: JSON.stringify({ InstanceUrl: "shrimp.example" }),
  });
  // For MiAuth the correlation key is the session token, and the authorise URL is used verbatim.
  assert.equal(start.requestToken, "sess-tok");
  assert.equal(start.authorizeUrl, "https://shrimp.example/auth/sess");
  const pending = JSON.parse(start.requestTokenSecret);
  assert.equal(pending.instanceUrl, "https://shrimp.example");
  assert.equal(pending.sessionToken, "sess-tok");
  assert.equal(pending.clientSecret, "csecret");
});

test("megalodon oauth start requests granular write:notes permission for Iceshrimp (firefish driver)", async () => {
  // Regression: registering with coarse Mastodon "read"/"write" scopes yields an app that cannot
  // create notes on Iceshrimp: /api/notes/create returns PERMISSION_DENIED.
  let requested: string[] | undefined;
  const client = fakeClient({
    async registerApp(_name, options) {
      requested = options?.scopes;
      return { client_id: "cid", client_secret: "csecret", url: "https://shrimp.example/auth/sess", session_token: "sess-tok" };
    },
  });
  await build(client).oauth.startAuthorization({
    callbackUrl: "https://app/cb",
    configJson: JSON.stringify({ InstanceUrl: "shrimp.example" }),
  });
  assert.ok(requested, "registerApp should receive scopes");
  assert.ok(requested.includes("write:notes"), `expected granular Misskey permissions, got ${JSON.stringify(requested)}`);
  assert.ok(!requested.includes("write"), "should not send coarse Mastodon scopes to a Misskey-family instance");
});

test("megalodon oauth start requests coarse read/write scopes for Mastodon-style providers", async () => {
  let requested: string[] | undefined;
  const client = fakeClient({
    async registerApp(_name, options) {
      requested = options?.scopes;
      return { client_id: "cid", client_secret: "csecret", url: "https://mastodon.example/oauth/authorize?client_id=cid", session_token: null };
    },
  });
  const connector = new MegalodonConnector("mastodon", fakeMediaStore(Buffer.from("")), () => client, async () => "mastodon");
  await connector.oauth.startAuthorization({
    callbackUrl: "https://app/cb",
    configJson: JSON.stringify({ InstanceUrl: "https://mastodon.example" }),
  });
  assert.deepEqual(requested, ["read", "write"]);
});

test("megalodon oauth start (OAuth2, no session token) appends state to the authorize URL", async () => {
  // Mastodon-style: registerApp returns an authorise URL and no session token.
  const client = fakeClient({
    async registerApp() {
      return {
        client_id: "cid",
        client_secret: "csecret",
        url: "https://mastodon.example/oauth/authorize?client_id=cid&response_type=code",
        session_token: null,
      };
    },
  });
  const connector = new MegalodonConnector("mastodon", fakeMediaStore(Buffer.from("")), () => client, async () => "mastodon");
  const start = await connector.oauth.startAuthorization({
    callbackUrl: "https://app/cb",
    configJson: JSON.stringify({ InstanceUrl: "https://mastodon.example" }),
  });
  // Correlation is a generated state, echoed on the authorise URL for the provider to return.
  assert.ok(start.authorizeUrl.includes(`state=${encodeURIComponent(start.requestToken)}`));
  const pending = JSON.parse(start.requestTokenSecret);
  assert.equal(pending.sessionToken, null);
  assert.equal(pending.sns, "mastodon");
});

test("megalodon oauth complete (OAuth2) exchanges the callback code for an access token", async () => {
  let exchanged: string | undefined;
  const client = fakeClient({
    async fetchAccessToken(_clientId, _clientSecret, codeOrSession) {
      exchanged = codeOrSession;
      return { access_token: "at2" };
    },
  });
  const requestTokenSecret = JSON.stringify({
    instanceUrl: "https://mastodon.example",
    sns: "mastodon",
    clientId: "cid",
    clientSecret: "csecret",
    sessionToken: null,
    callbackUrl: "https://app/cb",
  });
  const done = await new MegalodonConnector(
    "mastodon",
    fakeMediaStore(Buffer.from("")),
    () => client,
    async () => "mastodon",
  ).oauth.completeAuthorization({ requestToken: "state-123", requestTokenSecret, verifier: "auth-code-xyz" });
  // No session token → the callback `code` (verifier) is exchanged.
  assert.equal(exchanged, "auth-code-xyz");
  assert.deepEqual(JSON.parse(done.secretJson), { AccessToken: "at2", Sns: "mastodon" });
});

test("megalodon oauth complete exchanges the session token for an access token", async () => {
  let exchanged: { code?: string } | undefined;
  const client = fakeClient({
    async fetchAccessToken(_clientId, _clientSecret, codeOrSession) {
      exchanged = { code: codeOrSession };
      return { access_token: "new-access-token" };
    },
  });
  const requestTokenSecret = JSON.stringify({
    instanceUrl: "https://shrimp.example",
    sns: "firefish",
    clientId: "cid",
    clientSecret: "csecret",
    sessionToken: "sess-tok",
    callbackUrl: "https://app/cb",
  });
  const done = await build(client).oauth.completeAuthorization({
    requestToken: "sess-tok",
    requestTokenSecret,
    verifier: "",
  });
  // MiAuth ignores the (empty) verifier and exchanges the stored session token.
  assert.equal(exchanged?.code, "sess-tok");
  assert.deepEqual(JSON.parse(done.secretJson), { AccessToken: "new-access-token", Sns: "firefish" });
});

test("megalodon deliver sends the crop centre as the media focal point", async () => {
  const store = fakeMediaStore(Buffer.from("img-bytes"));
  const options: ({ description?: string; focus?: string } | undefined)[] = [];
  const connector = build(
    fakeClient({
      async uploadMedia(_file, opts) {
        options.push(opts);
        return { data: { id: `media-${options.length}` } };
      },
    }),
    store,
  );

  const result = await connector.deliver(ctx, {
    title: null,
    body: "framed",
    tags: [],
    media: [
      // Crop centred at (0.75, 0.25) of the image → right of centre and above it.
      { container: "media", key: "u1/a/one.jpg", contentType: "image/jpeg", alt: null, framing: { mode: "crop", crop: { x: 0.5, y: 0, width: 0.5, height: 0.5 } } },
      { container: "media", key: "u1/a/two.jpg", contentType: "image/jpeg", alt: null, framing: { mode: "pad", background: "#000000" } },
    ],
  });
  assert.equal(result.success, true);
  assert.equal(options[0]?.focus, "0.50,0.50");
  assert.equal(options[1]?.focus, undefined);
});

test("megalodon deliver posts a thread as replies under the same content warning", async () => {
  const calls: { status: string; options?: { in_reply_to_id?: string; spoiler_text?: string; media_ids?: string[] } }[] = [];
  const client = fakeClient({
    async postStatus(status, options) {
      calls.push({ status, options });
      const id = String(41 + calls.length);
      return { data: { id, url: `https://shrimp.example/notes/${id}` } };
    },
  });
  const result = await build(client).deliver(ctxWithContentWarning("long"), {
    ...post,
    tags: [],
    body: "one",
    replies: ["two", "three"],
  });

  assert.equal(result.success, true);
  assert.equal(result.externalId, "42,43,44");
  assert.equal(result.externalUrl, "https://shrimp.example/notes/42");
  assert.deepEqual(
    calls.map((c) => [c.status, c.options?.in_reply_to_id, c.options?.spoiler_text]),
    [
      ["one", undefined, "long"],
      ["two", "42", "long"],
      ["three", "43", "long"],
    ],
  );
});

test("megalodon deliver deletes a half-posted thread when a reply fails", async () => {
  let posted = 0;
  const deleted: string[] = [];
  const client = fakeClient({
    async postStatus() {
      posted++;
      if (posted === 3) throw new Error("rate limited");
      return { data: { id: String(41 + posted) } };
    },
    async deleteStatus(id) {
      deleted.push(id);
    },
  });
  const result = await build(client).deliver(ctx, { ...post, tags: [], replies: ["two", "three"] });

  assert.equal(result.success, false);
  assert.deepEqual(deleted, ["43", "42"]);
});

test("megalodon deliver rejects a thread part over the instance limit before posting", async () => {
  let posted = 0;
  const client = fakeClient({
    async postStatus() {
      posted++;
      return { data: { id: "42" } };
    },
  });
  const result = await build(client).deliver(ctx, { ...post, tags: [], replies: ["x".repeat(5001)] });
  assert.equal(result.success, false);
  assert.equal(posted, 0);
});

test("megalodon deleteRemote removes a whole thread, last reply first", async () => {
  const deleted: string[] = [];
  const client = fakeClient({
    async deleteStatus(id) {
      deleted.push(id);
    },
  });
  const result = await build(client).deleteRemote!(ctx, "42,43,44");
  assert.equal(result.success, true);
  assert.deepEqual(deleted, ["44", "43", "42"]);
});

test("megalodon repost boosts a thread's first post", async () => {
  let boosted: string | undefined;
  const client = fakeClient({
    async reblogStatus(id) {
      boosted = id;
      return { data: { id: "99" } };
    },
  });
  await build(client).repost!(ctx, "42,43");
  assert.equal(boosted, "42");
});

const status = (id: string, content: string, account = { acct: "bob@example.social", display_name: "Bob", url: "https://example.social/@bob" }) => ({
  id,
  uri: `https://example.social/statuses/${id}`,
  url: `https://example.social/@bob/${id}`,
  content,
  created_at: "2026-12-17T10:00:00.000Z",
  account,
});

test("megalodon comments reads a thread's replies as text, leaving out its own parts", async () => {
  const asked: string[] = [];
  const client = fakeClient({
    async getStatusContext(id) {
      asked.push(id);
      return {
        data: {
          descendants: [
            status("43", "<p>part two</p>"),
            status("50", "<p><span class=\"h-card\">@me</span> lovely</p><p>more</p>"),
            status("51", "hi", { acct: "carol", display_name: "", url: "https://example.social/@carol" }),
          ],
        },
      };
    },
  });

  const result = await build(client).comments!(ctx, [{ externalId: "42,43" }]);

  assert.deepEqual(asked, ["42"]);
  assert.deepEqual(result.posts[0].comments, [
    { id: "50", authorName: "Bob", authorUrl: "https://example.social/@bob", text: "@me lovely\nmore", url: "https://example.social/@bob/50", postedAt: "2026-12-17T10:00:00.000Z" },
    { id: "51", authorName: "carol", authorUrl: "https://example.social/@carol", text: "hi", url: "https://example.social/@bob/51", postedAt: "2026-12-17T10:00:00.000Z" },
  ]);
});

test("megalodon comments stops the batch when the instance rate-limits", async () => {
  const client = fakeClient({
    async getStatusContext() {
      throw { response: { status: 429, headers: { "retry-after": "60" } } };
    },
  });

  const result = await build(client).comments!(ctx, [{ externalId: "1" }, { externalId: "2" }]);

  assert.deepEqual(result, { posts: [], rateLimited: true, retryAfterSeconds: 60 });
});
