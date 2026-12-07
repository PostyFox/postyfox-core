import { test } from "node:test";
import assert from "node:assert/strict";
import { InkbunnyConnector } from "../src/connectors/inkbunny.js";
import type { MediaStore } from "../src/media-store.js";
import type { ConnectorContext, Post } from "../src/types.js";

interface Call {
  url: string;
  body: RequestInit["body"];
}

/** Answers each request with the next queued response, recording what was sent. */
function fakeFetch(responses: [number, unknown][]) {
  const calls: Call[] = [];
  const impl = (async (input: string | URL | Request, init?: RequestInit) => {
    calls.push({ url: String(input), body: init?.body });
    const next = responses.shift();
    if (!next) throw new Error(`unexpected request to ${String(input)}`);
    const [status, body] = next;
    return new Response(body === undefined ? null : JSON.stringify(body), { status });
  }) as typeof fetch;
  return { calls, impl };
}

const now = new Date("2026-12-06T12:00:00Z");
const renewed = JSON.stringify({ Sid: "sid-1", ExpiresAt: "2026-12-08T12:00:00.000Z" });

const withPassword: ConnectorContext = {
  connectorId: "connector-1",
  userId: "user-1",
  configJson: JSON.stringify({ Username: "terra" }),
  secretJson: JSON.stringify({ Password: "hunter2" }),
  targetId: null,
};

const withSession: ConnectorContext = {
  ...withPassword,
  secretJson: JSON.stringify({ Sid: "sid-1", ExpiresAt: "2026-12-07T00:00:00Z" }),
};

const post: Post = {
  title: "Sunset fox",
  body: "A fox at sunset",
  tags: ["fox", "red fox", "fox", " "],
  media: [
    { container: "media", key: "u/one.png", contentType: "image/png", alt: null },
    { container: "media", key: "u/two.jpg", contentType: "image/jpeg", alt: null },
  ],
  rating: "adult",
};

const mediaStore: MediaStore = {
  fetch: async () => Buffer.from("image-bytes"),
  async put() {},
  async delete() {},
};

function connectorWith(responses: [number, unknown][]) {
  const fetch = fakeFetch(responses);
  return { connector: new InkbunnyConnector({ mediaStore, fetch: fetch.impl, now: () => now }), calls: fetch.calls };
}

function fields(call: Call): Record<string, string> {
  return Object.fromEntries(call.body as URLSearchParams);
}

function withConfig(config: object, ctx: ConnectorContext = withSession): ConnectorContext {
  return { ...ctx, configJson: JSON.stringify({ Username: "terra", ...config }) };
}

test("inkbunny swaps the password for a session ID on the first check", async () => {
  const { connector, calls } = connectorWith([[200, { sid: "sid-1", user_id: "7" }], [200, { results_count: 0 }]]);
  const result = await connector.isAuthenticated(withPassword);
  assert.deepEqual(result, { isAuthenticated: true, detail: "terra", secretJson: renewed });
  assert.equal(calls[0].url, "https://inkbunny.net/api_login.php");
  assert.deepEqual(fields(calls[0]), { username: "terra", password: "hunter2" });
  assert.equal(calls[1].url, "https://inkbunny.net/api_watchlist.php");
  assert.deepEqual(fields(calls[1]), { sid: "sid-1", limit: "1" });
});

test("inkbunny reuses a stored session without logging in", async () => {
  const { connector, calls } = connectorWith([[200, { results_count: 0 }]]);
  assert.equal((await connector.isAuthenticated(withSession)).isAuthenticated, true);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].url, "https://inkbunny.net/api_watchlist.php");
});

test("inkbunny explains a rejected login", async () => {
  const { connector } = connectorWith([[200, { error_code: 0, error_message: "Invalid login" }]]);
  const result = await connector.isAuthenticated(withPassword);
  assert.equal(result.isAuthenticated, false);
  assert.match(result.detail ?? "", /Enable API Access/);
  assert.equal(result.secretJson, undefined);
});

test("inkbunny reports an expired session", async () => {
  const { connector } = connectorWith([[200, { error_code: 2, error_message: "Invalid Session ID" }]]);
  const result = await connector.isAuthenticated(withSession);
  assert.equal(result.isAuthenticated, false);
  assert.match(result.detail ?? "", /enter your password again/);
});

test("inkbunny lists the configured account without calling the API", async () => {
  const { connector, calls } = connectorWith([]);
  assert.deepEqual((await connector.listTargets(withSession)).targets, [{ id: "terra", name: "Inkbunny: terra" }]);
  assert.equal(calls.length, 0);
});

test("inkbunny uploads the images then publishes the submission", async () => {
  const { connector, calls } = connectorWith([[200, { sid: "sid-1", submission_id: "123" }], [200, { submission_id: "123" }]]);
  const result = await connector.deliver(withSession, post);
  assert.deepEqual(result, {
    success: true,
    externalId: "123",
    externalUrl: "https://inkbunny.net/s/123",
    secretJson: renewed,
  });

  assert.equal(calls[0].url, "https://inkbunny.net/api_upload.php");
  const upload = calls[0].body as FormData;
  assert.equal(upload.get("sid"), "sid-1");
  assert.deepEqual(
    upload.getAll("uploadedfile[]").map((file) => (file as File).name),
    ["one.png", "two.jpg"],
  );

  assert.equal(calls[1].url, "https://inkbunny.net/api_editsubmission.php");
  assert.deepEqual(fields(calls[1]), {
    sid: "sid-1",
    submission_id: "123",
    title: "Sunset fox",
    desc: "A fox at sunset",
    keywords: "fox, red_fox",
    type: "1",
    scraps: "no",
    friends_only: "no",
    guest_block: "no",
    visibility: "yes",
    "tag[2]": "no",
    "tag[3]": "no",
    "tag[4]": "yes",
    "tag[5]": "no",
  });
});

test("inkbunny maps each rating onto content tags", async () => {
  const expected = { general: [], mature: ["tag[2]"], adult: ["tag[4]"], extreme: ["tag[4]", "tag[5]"] } as const;
  for (const [rating, tags] of Object.entries(expected)) {
    const { connector, calls } = connectorWith([[200, { submission_id: "1" }], [200, { submission_id: "1" }]]);
    await connector.deliver(withSession, { ...post, rating: rating as Post["rating"] });
    const set = Object.entries(fields(calls[1]))
      .filter(([key, value]) => key.startsWith("tag[") && value === "yes")
      .map(([key]) => key);
    assert.deepEqual(set, tags, rating);
  }
});

test("inkbunny content tags chosen per post replace the rating", async () => {
  const { connector, calls } = connectorWith([[200, { submission_id: "1" }], [200, { submission_id: "1" }]]);
  const ctx = withConfig({ Violence: "true", StrongViolence: "true" });
  await connector.deliver(ctx, { ...post, rating: null });
  const sent = fields(calls[1]);
  assert.deepEqual([sent["tag[2]"], sent["tag[3]"], sent["tag[4]"], sent["tag[5]"]], ["no", "yes", "no", "yes"]);
});

test("inkbunny applies the per-post options", async () => {
  const { connector, calls } = connectorWith([[200, { submission_id: "1" }], [200, { submission_id: "1" }]]);
  const ctx = withConfig({ Type: "13", Scraps: "true", FriendsOnly: "true", BlockGuests: "true", NotifyWatchers: "false" });
  await connector.deliver(ctx, post);
  const sent = fields(calls[1]);
  assert.equal(sent.type, "13");
  assert.equal(sent.scraps, "yes");
  assert.equal(sent.friends_only, "yes");
  assert.equal(sent.guest_block, "yes");
  assert.equal(sent.visibility, "yes_nowatch");
});

test("inkbunny rejects an invalid post before uploading", async () => {
  const cases: [Post, ConnectorContext, RegExp][] = [
    [{ ...post, title: " " }, withSession, /require a title/],
    [{ ...post, media: [] }, withSession, /at least one image/],
    [{ ...post, media: [{ ...post.media[0], contentType: "image/webp" }] }, withSession, /JPEG, PNG and GIF/],
    [{ ...post, rating: null }, withSession, /content rating/],
    [post, withConfig({ Type: "9" }), /invalid Inkbunny type/],
  ];
  for (const [candidate, ctx, error] of cases) {
    const { connector, calls } = connectorWith([]);
    const result = await connector.deliver(ctx, candidate);
    assert.equal(result.success, false);
    assert.match(result.error ?? "", error);
    assert.equal(calls.length, 0);
  }
});

test("inkbunny deletes the unpublished submission when setting its details fails", async () => {
  const { connector, calls } = connectorWith([
    [200, { submission_id: "123" }],
    [200, { error_code: 9, error_message: "No permission" }],
    [200, { submission_id: "123" }],
  ]);
  const result = await connector.deliver(withSession, post);
  assert.equal(result.success, false);
  assert.match(result.error ?? "", /No permission \(error 9\)/);
  assert.equal(calls[2].url, "https://inkbunny.net/api_delsubmission.php");
  assert.deepEqual(fields(calls[2]), { sid: "sid-1", submission_id: "123" });
  // The session still works, so it is kept.
  assert.equal(result.secretJson, renewed);
});

test("inkbunny keeps the new session when a post made with a password fails", async () => {
  const { connector } = connectorWith([[200, { sid: "sid-1" }], [200, { error_code: 6, error_message: "Submission Hourly Limit Reached" }]]);
  const result = await connector.deliver(withPassword, post);
  assert.equal(result.success, false);
  assert.match(result.error ?? "", /Hourly Limit/);
  assert.equal(result.secretJson, renewed);
});

test("inkbunny deletes a delivered submission", async () => {
  const { connector, calls } = connectorWith([[200, { submission_id: "123" }]]);
  assert.deepEqual(await connector.deleteRemote(withSession, "123"), { success: true, secretJson: renewed });
  assert.equal(calls[0].url, "https://inkbunny.net/api_delsubmission.php");
  assert.deepEqual(fields(calls[0]), { sid: "sid-1", submission_id: "123" });
});

test("inkbunny refresh keeps the session alive, or gives up once it has expired", async () => {
  const live = connectorWith([[200, { results_count: 0 }]]);
  assert.deepEqual(await live.connector.refresh(withSession), { secretJson: renewed });

  const expired = connectorWith([[200, { error_code: 2, error_message: "Invalid Session ID" }]]);
  assert.equal(await expired.connector.refresh(withSession), null);

  const password = connectorWith([]);
  assert.equal(await password.connector.refresh(withPassword), null);
});
