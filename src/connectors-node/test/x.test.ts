import { test } from "node:test";
import assert from "node:assert/strict";
import sharp from "sharp";
import { XConnector, apiKeyFromCookies, type XClient } from "../src/connectors/x.js";
import type { MediaStore } from "../src/media-store.js";
import type { ConnectorContext, Post } from "../src/types.js";

const cookieHeader = "auth_token=tok; ct0=csrf; twid=u%3D12345; cf_clearance=ignored";

const context: ConnectorContext = {
  connectorId: "connector-1",
  userId: "user-1",
  configJson: "{}",
  secretJson: JSON.stringify({ CookieHeader: cookieHeader }),
  targetId: null,
};

const textPost: Post = { title: null, body: "Hello from PostyFox", tags: [], media: [] };
const imagePost: Post = {
  ...textPost,
  media: [{ container: "media", key: "u/pic.png", contentType: "image/png", alt: null }],
};

const noopStoreExtras = {
  async put() {},
  async delete() {},
};

async function imageBytes(): Promise<Buffer> {
  return sharp({ create: { width: 20, height: 20, channels: 3, background: "#cc6633" } })
    .png()
    .toBuffer();
}

class FakeClient implements XClient {
  readonly uploads: number[] = [];
  readonly posts: { text?: string; media?: { id: string }[]; replyTo?: string }[] = [];
  readonly unposted: string[] = [];
  /** Fails the nth post (1-based) when set. */
  failPost?: number;

  constructor(
    private readonly options: { user?: { userName: string } | undefined; postId?: string | undefined; error?: Error } = {
      user: { userName: "foxartist" },
      postId: "999",
    },
  ) {}

  user = {
    details: async () => {
      if (this.options.error) throw this.options.error;
      return this.options.user;
    },
  };

  tweet = {
    upload: async (media: ArrayBuffer) => {
      this.uploads.push(media.byteLength);
      return `media-${this.uploads.length}`;
    },
    post: async (options: { text?: string; media?: { id: string }[]; replyTo?: string }) => {
      if (this.options.error) throw this.options.error;
      if (this.posts.length + 1 === this.failPost) throw new Error("reply rejected");
      this.posts.push(options);
      return this.options.postId === "999" && this.posts.length > 1 ? `${this.options.postId}-${this.posts.length}` : this.options.postId;
    },
    unpost: async (id: string) => {
      this.unposted.push(id);
      return true;
    },
  };
}

function connectorWith(client: FakeClient, keys: string[] = []): XConnector {
  const mediaStore: MediaStore = { fetch: async () => imageBytes(), ...noopStoreExtras };
  return new XConnector({
    mediaStore,
    clientFactory: (apiKey) => {
      keys.push(apiKey);
      return client;
    },
  });
}

test("x hands the paired user agent to the client, or none when absent", async () => {
  const agents: (string | undefined)[] = [];
  const connector = new XConnector({
    mediaStore: { fetch: async () => imageBytes(), ...noopStoreExtras },
    clientFactory: (_key, userAgent) => {
      agents.push(userAgent);
      return new FakeClient();
    },
  });
  const withAgent = { ...context, secretJson: JSON.stringify({ CookieHeader: cookieHeader, UserAgent: " Browser/1.0 " }) };

  await connector.isAuthenticated(withAgent);
  await connector.isAuthenticated(context);

  assert.deepEqual(agents, ["Browser/1.0", undefined]);
});

test("x api key is built from only the three required cookies, with trailing semicolons", () => {
  const key = apiKeyFromCookies(cookieHeader);
  assert.equal(Buffer.from(key, "base64").toString(), "auth_token=tok;ct0=csrf;twid=u%3D12345;");
});

test("x api key rejects a cookie header missing a required cookie", () => {
  assert.throws(() => apiKeyFromCookies("auth_token=tok; ct0=csrf"), /missing X session cookie 'twid'/);
});

test("x getLimits reports the fixed image caps", async () => {
  const limits = await connectorWith(new FakeClient()).getLimits();
  assert.equal(limits.maxMediaAttachments, 4);
  assert.deepEqual(limits.supportedMimeTypes, ["image/jpeg", "image/png", "image/webp"]);
  assert.equal(limits.imageSizeLimit, 5_242_880);
});

test("x authenticates and identifies the account", async () => {
  const keys: string[] = [];
  const connector = connectorWith(new FakeClient(), keys);

  assert.deepEqual(await connector.isAuthenticated(context), { isAuthenticated: true, detail: "@foxartist" });
  assert.deepEqual(await connector.listTargets(context), {
    targets: [{ id: "foxartist", name: "X: @foxartist" }],
  });
  assert.equal(Buffer.from(keys[0], "base64").toString(), "auth_token=tok;ct0=csrf;twid=u%3D12345;");
});

test("x reports an unauthenticated session", async () => {
  const connector = connectorWith(new FakeClient({ user: undefined }));
  const result = await connector.isAuthenticated(context);
  assert.equal(result.isAuthenticated, false);
  assert.deepEqual(await connector.listTargets(context), { targets: [] });
});

test("x reports a rejected session without throwing", async () => {
  const connector = connectorWith(new FakeClient({ error: new Error("BAD_AUTHENTICATION") }));
  const result = await connector.isAuthenticated(context);
  assert.equal(result.isAuthenticated, false);
  assert.match(result.detail!, /BAD_AUTHENTICATION/);
  assert.deepEqual(await connector.listTargets(context), { targets: [] });
});

test("x reports missing or malformed secrets", async () => {
  const connector = connectorWith(new FakeClient());
  const missing = await connector.isAuthenticated({ ...context, secretJson: null });
  assert.match(missing.detail!, /missing X session cookies/);
  const broken = await connector.isAuthenticated({ ...context, secretJson: "{" });
  assert.match(broken.detail!, /invalid X session cookies/);
  const incomplete = await connector.isAuthenticated({
    ...context,
    secretJson: JSON.stringify({ CookieHeader: "auth_token=tok" }),
  });
  assert.match(incomplete.detail!, /missing X session cookie 'ct0'/);
});

test("x delivers a text-only post", async () => {
  const client = new FakeClient();
  const result = await connectorWith(client).deliver(context, textPost);

  assert.deepEqual(result, { success: true, externalId: "999", externalUrl: "https://x.com/i/status/999" });
  assert.deepEqual(client.posts, [{ text: "Hello from PostyFox" }]);
  assert.equal(client.uploads.length, 0);
});

test("x uploads images and attaches their media ids", async () => {
  const client = new FakeClient();
  const post: Post = { ...imagePost, media: [...imagePost.media, ...imagePost.media] };
  const result = await connectorWith(client).deliver(context, post);

  assert.equal(result.success, true);
  assert.equal(client.uploads.length, 2);
  assert.ok(client.uploads.every((size) => size > 0));
  assert.deepEqual(client.posts[0].media, [{ id: "media-1" }, { id: "media-2" }]);
});

test("x allows an image post with no text", async () => {
  const client = new FakeClient();
  const result = await connectorWith(client).deliver(context, { ...imagePost, body: "" });
  assert.equal(result.success, true);
  assert.equal(client.posts.length, 1);
});

test("x rejects a post over 280 characters before contacting X", async () => {
  const client = new FakeClient();
  const result = await connectorWith(client).deliver(context, { ...textPost, body: "a".repeat(281) });

  assert.equal(result.success, false);
  assert.match(result.error!, /280 characters/);
  assert.equal(client.posts.length, 0);
});

test("x rejects an empty post", async () => {
  const result = await connectorWith(new FakeClient()).deliver(context, { ...textPost, body: "  " });
  assert.equal(result.success, false);
  assert.match(result.error!, /text or an image/);
});

test("x rejects more than four images and non-image media", async () => {
  const client = new FakeClient();
  const item = imagePost.media[0];
  const tooMany = await connectorWith(client).deliver(context, { ...imagePost, media: Array(5).fill(item) });
  assert.match(tooMany.error!, /at most 4 images/);

  const video = await connectorWith(client).deliver(context, {
    ...imagePost,
    media: [{ ...item, contentType: "video/mp4" }],
  });
  assert.match(video.error!, /image attachments only/);
  assert.equal(client.uploads.length, 0);
});

test("x returns a failure when X gives no post id", async () => {
  const result = await connectorWith(new FakeClient({ user: { userName: "a" }, postId: undefined })).deliver(
    context,
    textPost,
  );
  assert.equal(result.success, false);
  assert.match(result.error!, /did not return a post id/);
});

test("x returns platform errors instead of throwing", async () => {
  const result = await connectorWith(new FakeClient({ error: new Error("rate limited") })).deliver(context, textPost);
  assert.deepEqual(result, { success: false, error: "rate limited" });
});

/** A solver stub that hands out numbered clearances. */
function xSolver(initial?: string) {
  let held = initial ? { value: initial, userAgent: "SolverChrome/152" } : undefined;
  const calls = { solves: 0, resets: 0 };
  return {
    calls,
    solver: {
      cached: () => held,
      async solve() {
        calls.solves++;
        held = { value: `solved-${calls.solves}`, userAgent: "SolverChrome/152" };
        return held;
      },
      invalidate: (_origin: string, rejected: { value: string }) => {
        if (held === rejected) held = undefined;
      },
      async reset() {
        calls.resets++;
        held = undefined;
      },
    },
  };
}

const forbidden = () => Object.assign(new Error("Request failed with status code 403"), { status: 403 });
const challengePage = async () =>
  new Response("<title>Just a moment...</title>", { status: 403, headers: { "cf-mitigated": "challenge" } });

test("x solves a Cloudflare challenge after a 403 and retries with the clearance and solver UA", async () => {
  const { solver, calls } = xSolver();
  const built: { key: string; ua?: string }[] = [];
  const connector = new XConnector({
    mediaStore: { fetch: async () => imageBytes(), ...noopStoreExtras },
    challengeSolver: solver,
    fetch: challengePage,
    clientFactory: (apiKey, userAgent) => {
      built.push({ key: Buffer.from(apiKey, "base64").toString(), ua: userAgent });
      return built.length === 1 ? new FakeClient({ error: forbidden() }) : new FakeClient();
    },
  });

  const result = await connector.isAuthenticated(context);

  assert.deepEqual(result, { isAuthenticated: true, detail: "@foxartist" });
  assert.equal(calls.solves, 1);
  assert.doesNotMatch(built[0].key, /cf_clearance/, "paired clearance is never sent");
  assert.equal(built[1].key, "auth_token=tok;ct0=csrf;twid=u%3D12345;cf_clearance=solved-1;");
  assert.equal(built[1].ua, "SolverChrome/152");
});

test("x leaves an ordinary 403 alone when x.com is not challenging", async () => {
  const { solver, calls } = xSolver();
  const connector = new XConnector({
    mediaStore: { fetch: async () => imageBytes(), ...noopStoreExtras },
    challengeSolver: solver,
    fetch: async () => new Response("<html>X</html>", { status: 200 }),
    clientFactory: () => new FakeClient({ error: forbidden() }),
  });

  const result = await connector.deliver(context, textPost);

  assert.equal(result.success, false);
  assert.equal(calls.solves, 0);
});

test("x sends a held clearance up front and resets the solver when the retry is still refused", async () => {
  const { solver, calls } = xSolver("held");
  const keys: string[] = [];
  const connector = new XConnector({
    mediaStore: { fetch: async () => imageBytes(), ...noopStoreExtras },
    challengeSolver: solver,
    fetch: challengePage,
    clientFactory: (apiKey) => {
      keys.push(Buffer.from(apiKey, "base64").toString());
      return new FakeClient({ error: forbidden() });
    },
  });

  const result = await connector.deliver(context, imagePost);

  assert.equal(result.success, false);
  assert.match(keys[0], /cf_clearance=held;$/);
  assert.match(keys[1], /cf_clearance=solved-1;$/);
  assert.equal(calls.solves, 1);
  assert.equal(calls.resets, 1);
});

test("x deliver posts a thread as a chain of replies", async () => {
  const client = new FakeClient();
  const result = await connectorWith(client).deliver(context, { ...textPost, body: "one", replies: ["two", "three"] });

  assert.equal(result.success, true);
  assert.equal(result.externalId, "999");
  assert.deepEqual(client.posts.map((p) => [p.text, p.replyTo]), [
    ["one", undefined],
    ["two", "999"],
    ["three", "999-2"],
  ]);
});

test("x deliver removes a half-posted thread when a reply fails", async () => {
  const client = new FakeClient();
  client.failPost = 3;
  const result = await connectorWith(client).deliver(context, { ...textPost, body: "one", replies: ["two", "three"] });

  assert.equal(result.success, false);
  assert.deepEqual(client.unposted, ["999-2", "999"]);
});

test("x deliver rejects a thread part over the limit", async () => {
  const client = new FakeClient();
  const result = await connectorWith(client).deliver(context, { ...textPost, body: "one", replies: ["x".repeat(281)] });
  assert.equal(result.success, false);
  assert.equal(client.posts.length, 0);
});
