import { test } from "node:test";
import assert from "node:assert/strict";
import http from "node:http";
import type { AddressInfo } from "node:net";
import { buildServer } from "../src/server.js";
import { drain } from "../src/shutdown.js";

function get(port: number, path: string, agent?: http.Agent): Promise<{ status: number; body: string }> {
  return new Promise((resolve, reject) => {
    http
      .get({ host: "127.0.0.1", port, path, agent, headers: { "x-internal-token": "t" } }, (res) => {
        let body = "";
        res.on("data", (chunk) => (body += chunk));
        res.on("end", () => resolve({ status: res.statusCode ?? 0, body }));
      })
      .on("error", reject);
  });
}

test("drain lets an in-flight request finish, then closes its idle keep-alive connection", async () => {
  const app = buildServer({ internalToken: "t", logger: false });
  app.get("/slow", async () => {
    await new Promise((resolve) => setTimeout(resolve, 300));
    return { ok: true };
  });
  await app.listen({ port: 0, host: "127.0.0.1" });
  const { port } = app.server.address() as AddressInfo;
  const agent = new http.Agent({ keepAlive: true });

  const inFlight = get(port, "/slow", agent);
  await new Promise((resolve) => setTimeout(resolve, 50));
  const started = Date.now();
  const drained = drain(app, 20);

  assert.deepEqual(await inFlight, { status: 200, body: '{"ok":true}' });
  await drained;
  // Without the idle sweep this waits out Fastify's 72s keep-alive timeout.
  assert.ok(Date.now() - started < 2000, `drain took ${Date.now() - started}ms`);
  await assert.rejects(get(port, "/health"), { code: "ECONNREFUSED" });
  agent.destroy();
});
