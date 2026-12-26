import { test } from "node:test";
import assert from "node:assert/strict";
import { solverDeliveryFailure } from "../../src/connectors/errors.js";
import {
  ChallengeLoopError,
  FlareSolverrChallengeSolver,
  challengeSolverFromEnv,
  type ChallengeSolver,
  type Clearance,
} from "../../src/scraping/challenge-solver.js";
import { throwIfCloudflareChallenge } from "../../src/scraping/cloudflare.js";
import { CookieScraperSession, type FetchLike } from "../../src/scraping/http.js";

const ORIGIN = "https://www.furaffinity.net";
const CHALLENGE = () =>
  new Response("<html><title>Just a moment...</title></html>", {
    status: 403,
    headers: { "cf-mitigated": "challenge" },
  });

function solverReply(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
}

const OK_SOLVE = {
  status: "ok",
  message: "Challenge solved!",
  solution: {
    userAgent: "SolverChrome/152",
    cookies: [
      { name: "b", value: "anonymous-session" },
      { name: "cf_clearance", value: "solved" },
      { name: "_ga", value: "tracking" },
    ],
  },
};

test("solver takes only cf_clearance and the browser UA from FlareSolverr", async () => {
  let sent: { url: string; body: unknown } | undefined;
  const solver = new FlareSolverrChallengeSolver("http://localhost:8191", {
    fetch: async (input, init) => {
      sent ??= { url: String(input), body: JSON.parse(String(init?.body)) };
      return solverReply(OK_SOLVE);
    },
  });

  const clearance = await solver.solve(ORIGIN);

  assert.deepEqual(clearance, { value: "solved", userAgent: "SolverChrome/152" });
  assert.equal(sent?.url, "http://localhost:8191/v1");
  assert.deepEqual(sent?.body, {
    cmd: "request.get",
    session: "www.furaffinity.net",
    url: `${ORIGIN}/`,
    maxTimeout: 180_000,
  });
  assert.equal(solver.cached(ORIGIN), clearance);
});

test("concurrent solves for one origin share a single FlareSolverr call", async () => {
  let calls = 0;
  const solver = new FlareSolverrChallengeSolver("http://localhost:8191", {
    fetch: async (_input, init) => {
      if (!JSON.parse(String(init?.body)).url.endsWith("/cdn-cgi/trace")) calls++;
      await new Promise((resolve) => setTimeout(resolve, 10));
      return solverReply(OK_SOLVE);
    },
  });

  const [first, second] = await Promise.all([solver.solve(ORIGIN), solver.solve(ORIGIN)]);

  assert.equal(calls, 1);
  assert.equal(first, second);
});

test("solver surfaces FlareSolverr errors and parks the session instead of destroying it", async () => {
  const urls: string[] = [];
  const failing = new FlareSolverrChallengeSolver("http://localhost:8191", {
    fetch: async (_input, init) => {
      const body = JSON.parse(String(init?.body));
      urls.push(`${body.cmd}:${body.session}:${body.url}`);
      return body.url.endsWith("/cdn-cgi/trace")
        ? solverReply({ status: "ok", message: "Challenge not detected!" })
        : solverReply({ status: "error", message: "Timeout after 180.0 seconds." }, 500);
    },
  });
  await assert.rejects(failing.solve(ORIGIN), /solver failed: Timeout after 180.0 seconds/);
  assert.deepEqual(urls, [
    `request.get:www.furaffinity.net:${ORIGIN}/`,
    `request.get:www.furaffinity.net:${ORIGIN}/cdn-cgi/trace`,
  ]);

  const noClearance = new FlareSolverrChallengeSolver("http://localhost:8191", {
    fetch: async () => solverReply({ status: "ok", solution: { userAgent: "UA", cookies: [] } }),
  });
  await assert.rejects(noClearance.solve(ORIGIN), /no clearance/);
  assert.equal(noClearance.cached(ORIGIN), undefined);
});

test("a challenge loop fails the delivery without a retry; other solver errors stay retryable", async () => {
  const failWith = async (message: string) => {
    const solver = new FlareSolverrChallengeSolver("http://localhost:8191", {
      fetch: async () => solverReply({ status: "error", message }, 500),
    });
    return solver.solve(ORIGIN).then(() => assert.fail("solved"), (error: unknown) => error);
  };

  const loop = await failWith(
    "Error: Error solving the challenge. Cloudflare keeps re-challenging after 3 checkbox clicks.",
  );
  assert.ok(loop instanceof ChallengeLoopError);
  assert.equal(solverDeliveryFailure(loop).retryable, false);
  assert.match(solverDeliveryFailure(loop).error ?? "", /keeps re-challenging/);

  const timeout = await failWith("Error: Error solving the challenge. Timeout after 180.0 seconds.");
  assert.ok(!(timeout instanceof ChallengeLoopError));
  assert.equal(solverDeliveryFailure(timeout).retryable, undefined);
});

test("invalidate leaves a clearance that has already been replaced", async () => {
  let n = 0;
  const solver = new FlareSolverrChallengeSolver("http://localhost:8191", {
    fetch: async () =>
      solverReply({ status: "ok", solution: { userAgent: "UA", cookies: [{ name: "cf_clearance", value: `v${++n}` }] } }),
  });
  const stale = await solver.solve(ORIGIN);
  const fresh = await solver.solve(ORIGIN);

  solver.invalidate(ORIGIN, stale);
  assert.equal(solver.cached(ORIGIN), fresh);
  solver.invalidate(ORIGIN, fresh);
  assert.equal(solver.cached(ORIGIN), undefined);
});

test("challengeSolverFromEnv is off without CF_SOLVER_URL and shared when set", () => {
  assert.equal(challengeSolverFromEnv({}), undefined);
  const env = { CF_SOLVER_URL: "http://cf-solver:8191" };
  const solver = challengeSolverFromEnv(env);
  assert.ok(solver);
  assert.equal(challengeSolverFromEnv(env), solver);
});

/** A solver stub whose solves hand out numbered clearances. */
function stubSolver(): ChallengeSolver & { solves: number } {
  let held: Clearance | undefined;
  return {
    solves: 0,
    cached: () => held,
    async solve() {
      this.solves++;
      held = { value: `solved-${this.solves}`, userAgent: "SolverChrome/152" };
      return held;
    },
    invalidate: (_origin, rejected) => {
      if (held === rejected) held = undefined;
    },
    async reset() {
      held = undefined;
    },
  };
}

function recordingFetch(respond: (cookie: string, ua: string) => Response) {
  const seen: { cookie: string; ua: string; method: string }[] = [];
  const fetchImpl: FetchLike = async (_input, init) => {
    const headers = new Headers(init?.headers);
    const entry = { cookie: headers.get("cookie") ?? "", ua: headers.get("user-agent") ?? "", method: init?.method ?? "GET" };
    seen.push(entry);
    return respond(entry.cookie, entry.ua);
  };
  return { seen, fetchImpl };
}

test("session solves a challenge, then replays the request with the solver clearance and UA", async () => {
  const solver = stubSolver();
  const { seen, fetchImpl } = recordingFetch((cookie) =>
    cookie.includes("cf_clearance=solved-1") ? new Response("logout-link") : CHALLENGE(),
  );
  const session = await CookieScraperSession.create(ORIGIN, "a=login; b=login; cf_clearance=from-browser", {
    fetch: fetchImpl,
    userAgent: "PairedChrome/158",
    challengeSolver: solver,
  });

  const response = await session.request("/submit/upload", { method: "POST", body: new URLSearchParams({ k: "v" }) });

  assert.equal(response.status, 200);
  assert.equal(solver.solves, 1);
  assert.equal(seen.length, 2);
  assert.doesNotMatch(seen[0].cookie, /cf_clearance/, "paired browser clearance is dropped");
  assert.equal(seen[0].ua, "PairedChrome/158");
  assert.match(seen[1].cookie, /a=login/);
  assert.match(seen[1].cookie, /b=login/);
  assert.match(seen[1].cookie, /cf_clearance=solved-1/);
  assert.equal(seen[1].ua, "SolverChrome/152");
  assert.equal(seen[1].method, "POST");
});

test("session reuses a held clearance without being challenged first", async () => {
  const solver = stubSolver();
  await solver.solve(ORIGIN);
  const { seen, fetchImpl } = recordingFetch(() => new Response("ok"));
  const session = await CookieScraperSession.create(ORIGIN, "a=login", { fetch: fetchImpl, challengeSolver: solver });

  await session.request("/");

  assert.equal(solver.solves, 1);
  assert.equal(seen.length, 1);
  assert.match(seen[0].cookie, /cf_clearance=solved-1/);
  assert.equal(seen[0].ua, "SolverChrome/152");
});

test("an expired clearance is replaced by one fresh solve", async () => {
  const solver = stubSolver();
  await solver.solve(ORIGIN);
  const { seen, fetchImpl } = recordingFetch((cookie) =>
    cookie.includes("cf_clearance=solved-2") ? new Response("ok") : CHALLENGE(),
  );
  const session = await CookieScraperSession.create(ORIGIN, "a=login", { fetch: fetchImpl, challengeSolver: solver });

  const response = await session.request("/");

  assert.equal(response.status, 200);
  assert.equal(solver.solves, 2);
  assert.equal(seen.length, 2);
});

test("a clearance rejected after solving is reported as such and not kept", async () => {
  const solver = stubSolver();
  const session = await CookieScraperSession.create(ORIGIN, "a=login", {
    fetch: async () => CHALLENGE(),
    challengeSolver: solver,
  });

  const response = await session.request("/");

  assert.equal(response.challengeSolveFailed, true);
  assert.equal(solver.cached(ORIGIN), undefined);
  assert.throws(() => throwIfCloudflareChallenge(response, "FurAffinity"), /rejected the solved Cloudflare clearance/);
});

test("without a solver the challenge and paired clearance pass through unchanged", async () => {
  const { seen, fetchImpl } = recordingFetch(() => CHALLENGE());
  const session = await CookieScraperSession.create(ORIGIN, "a=login; cf_clearance=from-browser", {
    fetch: fetchImpl,
  });

  const response = await session.request("/");

  assert.equal(seen.length, 1);
  assert.match(seen[0].cookie, /cf_clearance=from-browser/);
  assert.throws(() => throwIfCloudflareChallenge(response, "FurAffinity"), /refresh the imported session cookies/);
});
