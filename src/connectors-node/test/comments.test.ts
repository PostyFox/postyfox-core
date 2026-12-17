import { test } from "node:test";
import assert from "node:assert/strict";
import { collectComments, errorStatus, htmlToText, HttpStatusError } from "../src/connectors/comments.js";

const posts = [{ externalId: "a" }, { externalId: "b" }, { externalId: "c" }];
const comment = { id: "1", authorName: "x", text: "hi" };

test("collectComments reads every post in order", async () => {
  const seen: string[] = [];
  const result = await collectComments(posts, async (p) => {
    seen.push(p.externalId);
    return [{ ...comment, id: p.externalId }];
  });
  assert.deepEqual(seen, ["a", "b", "c"]);
  assert.deepEqual(result.posts.map((p) => p.comments[0].id), ["a", "b", "c"]);
  assert.equal(result.rateLimited, undefined);
});

test("collectComments stops at a 429 and passes on the platform's wait", async () => {
  const seen: string[] = [];
  const result = await collectComments(posts, async (p) => {
    seen.push(p.externalId);
    if (p.externalId === "b") throw new HttpStatusError("slow down", 429, new Headers({ "retry-after": "120" }));
    return [comment];
  });
  assert.deepEqual(seen, ["a", "b"]);
  assert.deepEqual(result.posts.map((p) => p.externalId), ["a"]);
  assert.equal(result.rateLimited, true);
  assert.equal(result.retryAfterSeconds, 120);
});

test("collectComments reads a reset time when there is no retry-after", async () => {
  const reset = Math.floor(Date.now() / 1000) + 300;
  const err = Object.assign(new Error("limited"), { status: 429, headers: { "ratelimit-reset": String(reset) } });
  const result = await collectComments([posts[0]], async () => {
    throw err;
  });
  assert.equal(result.rateLimited, true);
  assert.ok(result.retryAfterSeconds! > 290 && result.retryAfterSeconds! <= 300);
});

test("collectComments marks a 404 or a 'gone' answer as gone and reports other errors per post", async () => {
  const result = await collectComments(posts, async (p) => {
    if (p.externalId === "a") throw { response: { status: 404 } };
    if (p.externalId === "b") return "gone";
    throw new Error("boom");
  });
  assert.deepEqual(result.posts, [
    { externalId: "a", comments: [], gone: true },
    { externalId: "b", comments: [], gone: true },
    { externalId: "c", comments: [], error: "boom" },
  ]);
});

test("errorStatus reads axios, status-carrying and tumblr.js errors", () => {
  assert.equal(errorStatus({ response: { status: 429 } }), 429);
  assert.equal(errorStatus({ status: 404, message: "x" }), 404);
  assert.equal(errorStatus(new Error("API error: 429 Limit Exceeded")), 429);
  assert.equal(errorStatus(new HttpStatusError("x", 410)), 410);
  assert.equal(errorStatus(new Error("plain")), undefined);
});

test("htmlToText keeps paragraphs as lines and drops tags", () => {
  assert.equal(htmlToText("<p><span>@me</span> nice</p><p>second &amp; last</p>"), "@me nice\nsecond & last");
});
