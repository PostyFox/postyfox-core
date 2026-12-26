import type { FetchLike } from "./http.js";

/** The only cookie taken from a solve. Everything else the solver's anonymous browser collected
 * (including the site's own session cookies) would clobber the user's paired login. */
export const CLEARANCE_COOKIE = "cf_clearance";

const DEFAULT_SOLVE_TIMEOUT_MS = 180_000;

export interface Clearance {
  value: string;
  userAgent: string;
}

/**
 * Obtains a Cloudflare clearance for an origin. A clearance is only honoured from the egress IP that
 * solved it, so the solver must share the connector's egress: a sidecar in the same pod (Helm) or a
 * service on the same host (compose). The cache is process-local for the same reason.
 */
export interface ChallengeSolver {
  /** A clearance obtained earlier for this origin, if one is held. */
  cached(origin: string): Clearance | undefined;
  /** Solve now, replacing any cached clearance. Concurrent calls for one origin share one solve. */
  solve(origin: string): Promise<Clearance>;
  /** Forget a clearance the site has rejected, unless it has already been replaced. */
  invalidate(origin: string, rejected: Clearance): void;
  /** Drop the origin's clearance after the site rejected one the solver had just issued. */
  reset(origin: string): Promise<void>;
}

/** Cloudflare accepted the solver's clicks but kept challenging: it distrusts this egress, so retrying
 * soon only repeats it. */
export class ChallengeLoopError extends Error {}

interface FlareSolverrResponse {
  status?: string;
  message?: string;
  solution?: {
    userAgent?: string;
    cookies?: { name?: string; value?: string }[];
  };
}

/**
 * Each origin is solved in a named FlareSolverr session: one long-lived browser that keeps its
 * clearance, so a re-solve after expiry reuses it. Session-less requests launch a fresh Chromium
 * that FlareSolverr 3.5.2 never reaps (~600MB leaked per solve). A missing session (solver restart)
 * is recreated by request.get itself.
 *
 * Sessions are never destroyed: in 3.5.2 sessions.destroy also leaks the browser, which keeps running
 * the page it was on. After every solve, successful or not, the session is parked on the origin's
 * /cdn-cgi/trace (plain text, no scripts) so an idle browser stops executing the site's JavaScript
 * while keeping its clearance cookie. Browsers stay bounded at one per solved origin.
 */
export class FlareSolverrChallengeSolver implements ChallengeSolver {
  private readonly endpoint: URL;
  private readonly clearances = new Map<string, Clearance>();
  private readonly inFlight = new Map<string, Promise<Clearance>>();

  constructor(
    baseUrl: string,
    private readonly options: { fetch?: FetchLike; timeoutMs?: number } = {},
  ) {
    this.endpoint = new URL("/v1", baseUrl);
  }

  cached(origin: string): Clearance | undefined {
    return this.clearances.get(origin);
  }

  solve(origin: string): Promise<Clearance> {
    const pending = this.inFlight.get(origin);
    if (pending) return pending;
    const solving = this.requestClearance(origin)
      .then((clearance) => {
        this.clearances.set(origin, clearance);
        return clearance;
      })
      .finally(() => this.inFlight.delete(origin));
    this.inFlight.set(origin, solving);
    return solving;
  }

  invalidate(origin: string, rejected: Clearance): void {
    if (this.clearances.get(origin) === rejected) this.clearances.delete(origin);
  }

  async reset(origin: string): Promise<void> {
    this.clearances.delete(origin);
  }

  private async requestClearance(origin: string): Promise<Clearance> {
    try {
      return await this.solveInSession(origin);
    } finally {
      await this.park(origin);
    }
  }

  private async park(origin: string): Promise<void> {
    try {
      const response = await this.call(
        { cmd: "request.get", session: sessionName(origin), url: `${origin}/cdn-cgi/trace`, maxTimeout: 20_000 },
        35_000,
      );
      await response.arrayBuffer();
    } catch {
      // Best effort: an unparked session only costs idle CPU until the next solve parks it.
    }
  }

  private call(body: Record<string, unknown>, timeoutMs: number): Promise<Response> {
    return (this.options.fetch ?? fetch)(this.endpoint, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(body),
      signal: AbortSignal.timeout(timeoutMs),
    });
  }

  private async solveInSession(origin: string): Promise<Clearance> {
    const timeoutMs = this.options.timeoutMs ?? DEFAULT_SOLVE_TIMEOUT_MS;
    const response = await this.call(
      { cmd: "request.get", session: sessionName(origin), url: `${origin}/`, maxTimeout: timeoutMs },
      // FlareSolverr enforces maxTimeout itself; this only guards against it hanging.
      timeoutMs + 15_000,
    );

    let payload: FlareSolverrResponse;
    try {
      payload = (await response.json()) as FlareSolverrResponse;
    } catch {
      throw new Error(`Cloudflare challenge solver returned HTTP ${response.status} without JSON`);
    }
    // Raised by our patched build (deploy/cf-solver/patch.py).
    if (payload.status !== "ok" && payload.message?.includes("keeps re-challenging"))
      throw new ChallengeLoopError(`Cloudflare challenge solver failed: ${payload.message}`);
    if (payload.status !== "ok")
      throw new Error(`Cloudflare challenge solver failed: ${payload.message ?? `HTTP ${response.status}`}`);

    const value = payload.solution?.cookies?.find((cookie) => cookie.name === CLEARANCE_COOKIE)?.value;
    const userAgent = payload.solution?.userAgent?.trim();
    if (!value || !userAgent)
      throw new Error("Cloudflare challenge solver returned no clearance; the site may not have challenged it");
    return { value, userAgent };
  }
}

function sessionName(origin: string): string {
  return new URL(origin).host;
}

let fromEnv: { url: string | undefined; solver: ChallengeSolver | undefined } | undefined;

/** Process-wide solver from CF_SOLVER_URL, shared so every session reuses one clearance cache.
 * Unset means no solver: challenges surface as errors, as before. */
export function challengeSolverFromEnv(env: NodeJS.ProcessEnv = process.env): ChallengeSolver | undefined {
  const url = env.CF_SOLVER_URL?.trim() || undefined;
  if (fromEnv?.url !== url || !fromEnv) {
    const timeoutMs = Number(env.CF_SOLVER_TIMEOUT_MS) || undefined;
    fromEnv = { url, solver: url ? new FlareSolverrChallengeSolver(url, { timeoutMs }) : undefined };
  }
  return fromEnv.solver;
}
