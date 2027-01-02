import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { createServer, type Server } from "node:http";
import { Socket, type AddressInfo } from "node:net";
import { instanceAxios, instanceFetch, withHttps } from "../src/outbound.js";

let server: Server;
let port: number;
let hits = 0;

before(async () => {
  delete process.env.ALLOW_PRIVATE_INSTANCES;
  server = createServer((req, res) => {
    hits++;
    const to = new URL(req.url!, "http://x").searchParams.get("to");
    if (to) res.writeHead(302, { location: to });
    res.end("{}");
  });
  await new Promise<void>((resolve) => server.listen(0, resolve));
  port = (server.address() as AddressInfo).port;
});
after(() => server.close());

const local = ["127.0.0.1", "localhost", "[::1]", "[::ffff:127.0.0.1]", "0.0.0.0", "2130706433"];

for (const host of local) {
  test(`instance requests don't reach ${host}`, async () => {
    hits = 0;
    const url = `http://${host}:${port}/`;
    await assert.rejects(instanceFetch(url));
    await assert.rejects(instanceAxios().get(url), /unicast|public/);
    assert.equal(hits, 0);
  });
}

test("instance requests don't reach private ranges", async () => {
  for (const host of ["10.0.0.1", "172.16.0.1", "192.168.0.1", "169.254.169.254", "100.64.0.1", "[fd00::1]"]) {
    await assert.rejects(instanceFetch(`http://${host}/`));
    await assert.rejects(instanceAxios(500).get(`http://${host}/`), /non-unicast/);
  }
});

test("a public server can't redirect to a local address", async (t) => {
  // Connections to this public address are handed to the local server, which answers with the redirect.
  const publicHost = "93.184.215.14";
  const connect = Socket.prototype.connect as (...args: unknown[]) => Socket;
  t.mock.method(Socket.prototype, "connect", function (this: Socket, ...args: unknown[]) {
    const options = (Array.isArray(args[0]) ? args[0][0] : args[0]) as { host?: string };
    if (options.host === publicHost) options.host = "127.0.0.1";
    return connect.apply(this, args);
  });

  for (const host of ["127.0.0.1", "localhost"]) {
    const url = `http://${publicHost}:${port}/?to=${encodeURIComponent(`http://${host}:${port}/`)}`;
    hits = 0;
    await assert.rejects(instanceFetch(url));
    assert.equal(hits, 1);
    await assert.rejects(instanceAxios().get(url), /unicast|public/);
    assert.equal(hits, 2);
  }
});

test("ALLOW_PRIVATE_INSTANCES lets a local stack through", async () => {
  process.env.ALLOW_PRIVATE_INSTANCES = "true";
  try {
    hits = 0;
    assert.equal((await instanceFetch(`http://localhost:${port}/`)).status, 200);
    assert.equal((await instanceAxios().get(`http://localhost:${port}/`)).status, 200);
    assert.equal(hits, 2);
    assert.equal(withHttps("http://localhost:8090"), "http://localhost:8090");
  } finally {
    delete process.env.ALLOW_PRIVATE_INSTANCES;
  }
});

test("instance addresses use https", () => {
  assert.equal(withHttps("one.example"), "https://one.example");
  assert.equal(withHttps("http://one.example"), "https://one.example");
  assert.equal(withHttps("https://one.example"), "https://one.example");
});
