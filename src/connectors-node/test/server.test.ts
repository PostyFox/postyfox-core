import { test } from "node:test";
import assert from "node:assert/strict";
import { Writable } from "node:stream";
import { buildServer } from "../src/server.js";
import type { ConnectorRegistry } from "../src/connectors/index.js";
import type { Connector } from "../src/types.js";

const stubConnector: Connector = {
  async isAuthenticated() {
    return { isAuthenticated: true };
  },
  async listTargets() {
    return { targets: [{ id: "a", name: "A" }] };
  },
  async deliver() {
    return { success: true, externalId: "1", externalUrl: "http://x" };
  },
};

const automatableConnector: Connector = {
  ...stubConnector,
  async repost() {
    return { success: true, externalId: "2", externalUrl: "http://x/2" };
  },
  async deleteRemote() {
    return { success: true };
  },
};

const refreshableConnector: Connector = {
  ...stubConnector,
  async refresh() {
    return { secretJson: '{"AccessToken":"new"}' };
  },
};

function registryWith(platform: string): ConnectorRegistry {
  const r: ConnectorRegistry = new Map();
  r.set(platform, stubConnector);
  return r;
}

function registryWithAutomatable(platform: string): ConnectorRegistry {
  const r: ConnectorRegistry = new Map();
  r.set(platform, automatableConnector);
  return r;
}

test("GET /health is open and returns ok", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({ method: "GET", url: "/health" });
  assert.equal(res.statusCode, 200);
  assert.deepEqual(res.json(), { status: "ok" });
  await app.close();
});

test("401 when token missing", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/is-authenticated",
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
  });
  assert.equal(res.statusCode, 401);
  await app.close();
});

test("401 when token wrong", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/is-authenticated",
    headers: { "x-internal-token": "nope" },
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
  });
  assert.equal(res.statusCode, 401);
  await app.close();
});

test("401 when token has a different length than expected", async () => {
  // Exercises the length-mismatch branch of the constant-time comparison, which crypto's own
  // timingSafeEqual would throw on if called directly on unequal-length buffers.
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/is-authenticated",
    headers: { "x-internal-token": "s" },
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
  });
  assert.equal(res.statusCode, 401);
  await app.close();
});

test("passes when token correct", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/is-authenticated",
    headers: { "x-internal-token": "secret" },
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
  });
  assert.equal(res.statusCode, 200);
  assert.deepEqual(res.json(), { isAuthenticated: true });
  await app.close();
});

test("auth disabled when no token configured (dev)", async () => {
  const app = buildServer({ registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/list-targets",
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
  });
  assert.equal(res.statusCode, 200);
  await app.close();
});

test("POST /repost forwards to the connector and returns its result", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWithAutomatable("mastodon") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/mastodon/repost",
    headers: { "x-internal-token": "secret" },
    payload: { context: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null }, externalId: "1" },
  });
  assert.equal(res.statusCode, 200);
  assert.deepEqual(res.json(), { success: true, externalId: "2", externalUrl: "http://x/2" });
  await app.close();
});

test("POST /repost passes sourceUrl through for a repost from another account", async () => {
  const seen: unknown[] = [];
  const r: ConnectorRegistry = new Map();
  r.set("mastodon", {
    ...stubConnector,
    async repost(_ctx, externalId, sourceUrl) {
      seen.push(externalId, sourceUrl);
      return { success: true };
    },
  });
  const app = buildServer({ internalToken: "secret", registry: r });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/mastodon/repost",
    headers: { "x-internal-token": "secret" },
    payload: {
      context: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
      externalId: "1",
      sourceUrl: "https://other.example/@bob/1",
    },
  });
  assert.equal(res.statusCode, 200);
  assert.deepEqual(seen, ["1", "https://other.example/@bob/1"]);
  await app.close();
});

test("POST /repost returns 400 when the connector doesn't support it", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/repost",
    headers: { "x-internal-token": "secret" },
    payload: { context: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null }, externalId: "1" },
  });
  assert.equal(res.statusCode, 400);
  assert.deepEqual(res.json(), { error: "repost not supported" });
  await app.close();
});

test("POST /delete forwards to the connector and returns its result", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWithAutomatable("mastodon") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/mastodon/delete",
    headers: { "x-internal-token": "secret" },
    payload: { context: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null }, externalId: "1" },
  });
  assert.equal(res.statusCode, 200);
  assert.deepEqual(res.json(), { success: true });
  await app.close();
});

test("POST /delete returns 400 when the connector doesn't support it", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/delete",
    headers: { "x-internal-token": "secret" },
    payload: { context: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null }, externalId: "1" },
  });
  assert.equal(res.statusCode, 400);
  assert.deepEqual(res.json(), { error: "delete not supported" });
  await app.close();
});

test("POST /repost returns 502 when the connector throws", async () => {
  const throwing: Connector = { ...stubConnector, async repost() { throw new Error("boom"); } };
  const r: ConnectorRegistry = new Map([["mastodon", throwing]]);
  const app = buildServer({ internalToken: "secret", registry: r });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/mastodon/repost",
    headers: { "x-internal-token": "secret" },
    payload: { context: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null }, externalId: "1" },
  });
  assert.equal(res.statusCode, 502);
  await app.close();
});

test("POST /refresh-token forwards to the connector and returns its result", async () => {
  const r: ConnectorRegistry = new Map([["instagram", refreshableConnector]]);
  const app = buildServer({ internalToken: "secret", registry: r });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/instagram/refresh-token",
    headers: { "x-internal-token": "secret" },
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: '{"AccessToken":"old"}', targetId: null },
  });
  assert.equal(res.statusCode, 200);
  assert.deepEqual(res.json(), { secretJson: '{"AccessToken":"new"}' });
  await app.close();
});

test("POST /refresh-token returns 400 when the connector doesn't support it", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/refresh-token",
    headers: { "x-internal-token": "secret" },
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
  });
  assert.equal(res.statusCode, 400);
  assert.deepEqual(res.json(), { error: "refresh not supported" });
  await app.close();
});

test("POST /refresh-token returns null secretJson when the connector declines", async () => {
  const declining: Connector = { ...stubConnector, async refresh() { return null; } };
  const r: ConnectorRegistry = new Map([["instagram", declining]]);
  const app = buildServer({ internalToken: "secret", registry: r });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/instagram/refresh-token",
    headers: { "x-internal-token": "secret" },
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: '{"AccessToken":"old"}', targetId: null },
  });
  assert.equal(res.statusCode, 200);
  assert.deepEqual(res.json(), { secretJson: null });
  await app.close();
});

test("POST /refresh-token returns 502 when the connector throws", async () => {
  const throwing: Connector = { ...stubConnector, async refresh() { throw new Error("boom"); } };
  const r: ConnectorRegistry = new Map([["instagram", throwing]]);
  const app = buildServer({ internalToken: "secret", registry: r });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/instagram/refresh-token",
    headers: { "x-internal-token": "secret" },
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: '{"AccessToken":"old"}', targetId: null },
  });
  assert.equal(res.statusCode, 502);
  await app.close();
});

test("unknown platform returns 404", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/myspace/is-authenticated",
    headers: { "x-internal-token": "secret" },
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
  });
  assert.equal(res.statusCode, 404);
  assert.deepEqual(res.json(), { error: "unknown platform" });
  await app.close();
});

test("429 once the per-client rate limit is exceeded", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky"), rateLimitMax: 2 });
  const send = () =>
    app.inject({
      method: "POST",
      url: "/connectors/bluesky/is-authenticated",
      headers: { "x-internal-token": "secret" },
      payload: { configJson: "{}", secretJson: "{}" },
    });
  assert.equal((await send()).statusCode, 200);
  assert.equal((await send()).statusCode, 200);
  assert.equal((await send()).statusCode, 429);
  const health = await app.inject({ method: "GET", url: "/health" });
  assert.equal(health.statusCode, 200);
  await app.close();
});

test("POST /comments hands the batch to the connector and returns its result", async () => {
  let seen: unknown;
  const commenting: Connector = {
    ...stubConnector,
    async comments(_ctx, posts) {
      seen = posts;
      return { posts: [{ externalId: "1", comments: [] }], rateLimited: true, retryAfterSeconds: 30 };
    },
  };
  const app = buildServer({ internalToken: "secret", registry: new Map([["mastodon", commenting]]) });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/mastodon/comments",
    headers: { "x-internal-token": "secret" },
    payload: {
      context: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
      posts: [{ externalId: "1", externalUrl: null }, { externalId: "2" }],
    },
  });
  assert.equal(res.statusCode, 200);
  assert.deepEqual(seen, [{ externalId: "1", externalUrl: null }, { externalId: "2" }]);
  assert.deepEqual(res.json(), { posts: [{ externalId: "1", comments: [] }], rateLimited: true, retryAfterSeconds: 30 });
  await app.close();
});

test("POST /comments returns 400 when the connector can't read comments", async () => {
  const app = buildServer({ internalToken: "secret", registry: registryWith("bluesky") });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/bluesky/comments",
    headers: { "x-internal-token": "secret" },
    payload: { context: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null }, posts: [] },
  });
  assert.equal(res.statusCode, 400);
  assert.deepEqual(res.json(), { error: "comments not supported" });
  await app.close();
});

/** A stream that keeps what the server logs. */
function captureLog(): { stream: Writable; text: () => string } {
  let logged = "";
  const stream = new Writable({
    write(chunk, _encoding, done) {
      logged += String(chunk);
      done();
    },
  });
  return { stream, text: () => logged };
}

test("the auth check logs its outcome without the updated secret, which the caller still gets", async () => {
  const secretJson = '{"Sid":"session-value"}';
  const rotating: Connector = {
    ...stubConnector,
    async isAuthenticated() {
      return { isAuthenticated: true, detail: "alice", secretJson };
    },
  };
  const log = captureLog();
  const app = buildServer({ registry: new Map([["inkbunny", rotating]]), logger: { stream: log.stream } });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/inkbunny/is-authenticated",
    payload: { connectorId: "c", userId: "u", configJson: "{}", secretJson: null, targetId: null },
  });
  await app.close();

  assert.equal(res.json().secretJson, secretJson);
  assert.match(log.text(), /"detail":"alice".*is-authenticated: result/);
  assert.doesNotMatch(log.text(), /session-value/);
});

test("a thrown client error is logged without the request it carries", async () => {
  const failing: Connector = {
    ...stubConnector,
    async deliver() {
      throw Object.assign(new Error("connect ECONNREFUSED"), {
        code: "ECONNREFUSED",
        status: 503,
        config: { headers: { Authorization: "Bearer token-value" }, data: '{"client_secret":"secret-value"}' },
      });
    },
  };
  const log = captureLog();
  const app = buildServer({ registry: new Map([["mastodon", failing]]), logger: { stream: log.stream } });
  const res = await app.inject({
    method: "POST",
    url: "/connectors/mastodon/deliver",
    payload: { context: { configJson: "{}", secretJson: null }, post: { body: "hi", media: [] } },
  });
  await app.close();

  assert.equal(res.statusCode, 502);
  assert.match(log.text(), /"message":"connect ECONNREFUSED".*"code":"ECONNREFUSED","status":503/);
  assert.doesNotMatch(log.text(), /token-value|secret-value/);
});
