import { timingSafeEqual } from "node:crypto";
import type { Writable } from "node:stream";
import rateLimit from "@fastify/rate-limit";
import Fastify, { type FastifyInstance } from "fastify";
import {
  createDefaultRegistry,
  resolveConnector,
  type ConnectorRegistry,
} from "./connectors/index.js";
import { cookiePairingDiagnostics } from "./diagnostics.js";
import type { CommentsPost, ConnectorContext, Post } from "./types.js";

function safeEqual(a: string, b: string): boolean {
  const bufA = Buffer.from(a);
  const bufB = Buffer.from(b);
  return bufA.length === bufB.length && timingSafeEqual(bufA, bufB);
}

export interface BuildServerOptions {
  /** Connector registry. Defaults to the real Bluesky + Tumblr connectors. */
  registry?: ConnectorRegistry;
  /**
   * Expected internal token. If undefined, auth is disabled: a deliberate escape hatch for tests
   * that build a server directly without wiring one up. The real entrypoint (index.ts) always
   * passes one and refuses to start otherwise; nothing should rely on this default reaching a
   * running process.
   */
  internalToken?: string;
  /** Fastify logger toggle, or where to write the log (stdout by default). */
  logger?: boolean | { stream: Writable };
  /** Max requests per client IP per minute. Callers are internal services, so this is a generous ceiling. */
  rateLimitMax?: number;
}

interface DeliverBody {
  context: ConnectorContext;
  post: Post;
}

/** HTTP clients hang the whole request off their errors, so log only what describes the failure. */
function serializeError(err: Error & { code?: unknown; status?: unknown; statusCode?: unknown }) {
  return {
    type: err.name,
    message: err.message,
    stack: err.stack ?? "",
    code: err.code,
    status: err.status ?? err.statusCode,
  };
}

export function buildServer(options: BuildServerOptions = {}): FastifyInstance {
  const registry = options.registry ?? createDefaultRegistry();
  const internalToken = options.internalToken;

  const app = Fastify({
    logger: options.logger
      ? { ...(options.logger === true ? {} : options.logger), serializers: { err: serializeError } }
      : false,
  });

  app.register(rateLimit, {
    max: options.rateLimitMax ?? 600,
    timeWindow: "1 minute",
    allowList: (request) => request.url === "/health",
  });

  app.addHook("onRequest", async (request, reply) => {
    if (request.url === "/health") return;
    if (internalToken === undefined || internalToken === "") return;

    const provided = request.headers["x-internal-token"];
    if (typeof provided !== "string" || !safeEqual(provided, internalToken)) {
      reply.code(401).send({ error: "unauthorized" });
    }
  });

  // Routes go in a child plugin so they're added after rate-limit loads and pick up its hook.
  app.register(async (instance) => registerRoutes(instance, registry));

  return app;
}

function registerRoutes(app: FastifyInstance, registry: ConnectorRegistry): void {
  // logLevel: silent. The container healthcheck hits this constantly; don't emit access logs for it.
  app.get("/health", { logLevel: "silent" }, async () => ({ status: "ok" }));

  app.post<{ Params: { platform: string }; Body: ConnectorContext }>(
    "/connectors/:platform/is-authenticated",
    async (request, reply) => {
      const platform = request.params.platform;
      const connector = resolveConnector(registry, platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      const diagnostics = cookiePairingDiagnostics(request.body.secretJson);
      if (diagnostics) request.log.info({ platform, ...diagnostics }, "is-authenticated: cookie session");
      const result = await connector.isAuthenticated(request.body);
      const { isAuthenticated, detail } = result;
      request.log.info({ platform, isAuthenticated, detail }, "is-authenticated: result");
      return result;
    },
  );

  app.post<{ Params: { platform: string }; Body: ConnectorContext }>(
    "/connectors/:platform/list-targets",
    async (request, reply) => {
      const platform = request.params.platform;
      const connector = resolveConnector(registry, platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      const diagnostics = cookiePairingDiagnostics(request.body.secretJson);
      if (diagnostics) request.log.info({ platform, ...diagnostics }, "list-targets: cookie session");
      const result = await connector.listTargets(request.body);
      request.log.info({ platform, targetCount: result.targets.length }, "list-targets: result");
      return result;
    },
  );

  app.post<{ Params: { platform: string }; Body: ConnectorContext }>(
    "/connectors/:platform/limits",
    async (request, reply) => {
      const connector = resolveConnector(registry, request.params.platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      if (!connector.getLimits) return reply.code(400).send({ error: "limits not supported" });
      return connector.getLimits(request.body);
    },
  );

  app.post<{ Params: { platform: string }; Body: DeliverBody }>(
    "/connectors/:platform/deliver",
    async (request, reply) => {
      const platform = request.params.platform;
      const connector = resolveConnector(registry, platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      const { context, post } = request.body;
      const diagnostics = cookiePairingDiagnostics(context.secretJson);
      request.log.info(
        { platform, mediaCount: post.media.length, ...diagnostics },
        "deliver: start",
      );
      try {
        const result = await connector.deliver(context, post);
        if (result?.success) {
          request.log.info({ platform, externalId: result.externalId }, "deliver: ok");
        } else {
          request.log.warn({ platform, error: result?.error }, "deliver: failed");
        }
        return result;
      } catch (err) {
        request.log.error({ err, platform }, "deliver: threw");
        return reply.code(502).send({ error: err instanceof Error ? err.message : String(err) });
      }
    },
  );

  app.post<{
    Params: { platform: string };
    Body: { context: ConnectorContext; externalId: string; sourceUrl?: string | null };
  }>(
    "/connectors/:platform/repost",
    async (request, reply) => {
      const platform = request.params.platform;
      const connector = resolveConnector(registry, platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      if (!connector.repost) return reply.code(400).send({ error: "repost not supported" });
      const { context, externalId, sourceUrl } = request.body;
      try {
        const result = await connector.repost(context, externalId, sourceUrl ?? undefined);
        if (!result?.success) request.log.warn({ platform, error: result?.error }, "repost: failed");
        return result;
      } catch (err) {
        request.log.error({ err, platform }, "repost: threw");
        return reply.code(502).send({ error: err instanceof Error ? err.message : String(err) });
      }
    },
  );

  app.post<{ Params: { platform: string }; Body: { context: ConnectorContext; externalId: string } }>(
    "/connectors/:platform/delete",
    async (request, reply) => {
      const platform = request.params.platform;
      const connector = resolveConnector(registry, platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      if (!connector.deleteRemote) return reply.code(400).send({ error: "delete not supported" });
      const { context, externalId } = request.body;
      try {
        const result = await connector.deleteRemote(context, externalId);
        if (!result?.success) request.log.warn({ platform, error: result?.error }, "delete: failed");
        return result;
      } catch (err) {
        request.log.error({ err, platform }, "delete: threw");
        return reply.code(502).send({ error: err instanceof Error ? err.message : String(err) });
      }
    },
  );

  app.post<{ Params: { platform: string }; Body: { context: ConnectorContext; posts: CommentsPost[] } }>(
    "/connectors/:platform/comments",
    async (request, reply) => {
      const platform = request.params.platform;
      const connector = resolveConnector(registry, platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      if (!connector.comments) return reply.code(400).send({ error: "comments not supported" });
      const { context, posts } = request.body;
      try {
        const result = await connector.comments(context, posts ?? []);
        if (result.error) request.log.warn({ platform, error: result.error }, "comments: failed");
        if (result.rateLimited) request.log.warn({ platform, retryAfterSeconds: result.retryAfterSeconds }, "comments: rate-limited");
        return result;
      } catch (err) {
        request.log.error({ err, platform }, "comments: threw");
        return reply.code(502).send({ error: err instanceof Error ? err.message : String(err) });
      }
    },
  );

  app.post<{ Params: { platform: string }; Body: ConnectorContext }>(
    "/connectors/:platform/refresh-token",
    async (request, reply) => {
      const platform = request.params.platform;
      const connector = resolveConnector(registry, platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      if (!connector.refresh) return reply.code(400).send({ error: "refresh not supported" });
      try {
        const result = await connector.refresh(request.body);
        return result ?? { secretJson: null };
      } catch (err) {
        request.log.error({ err, platform }, "refresh-token failed");
        return reply.code(502).send({ error: err instanceof Error ? err.message : String(err) });
      }
    },
  );

  app.post<{
    Params: { platform: string };
    Body: { callbackUrl: string; configJson?: string; operationalSecretJson?: string | null };
  }>(
    "/connectors/:platform/oauth/request-token",
    async (request, reply) => {
      const connector = resolveConnector(registry, request.params.platform);
      if (!connector) return reply.code(404).send({ error: "unknown platform" });
      if (!connector.oauth) return reply.code(400).send({ error: "oauth not supported/configured" });
      try {
        return await connector.oauth.startAuthorization({
          callbackUrl: request.body.callbackUrl,
          configJson: request.body.configJson,
          operationalSecretJson: request.body.operationalSecretJson,
        });
      } catch (err) {
        request.log.error({ err, platform: request.params.platform }, "oauth request-token failed");
        return reply.code(502).send({ error: err instanceof Error ? err.message : String(err) });
      }
    },
  );

  app.post<{
    Params: { platform: string };
    Body: {
      requestToken: string;
      requestTokenSecret: string;
      verifier: string;
      operationalSecretJson?: string | null;
      issuer?: string | null;
    };
  }>("/connectors/:platform/oauth/access-token", async (request, reply) => {
    const connector = resolveConnector(registry, request.params.platform);
    if (!connector) return reply.code(404).send({ error: "unknown platform" });
    if (!connector.oauth) return reply.code(400).send({ error: "oauth not supported/configured" });
    try {
      return await connector.oauth.completeAuthorization(request.body);
    } catch (err) {
      request.log.error({ err, platform: request.params.platform }, "oauth access-token failed");
      return reply.code(502).send({ error: err instanceof Error ? err.message : String(err) });
    }
  });

  // Public OAuth client documents (atproto client metadata, JWKS). Core serves them anonymously.
  app.post<{
    Params: { platform: string; document: string };
    Body: { operationalSecretJson?: string | null };
  }>("/connectors/:platform/oauth/client-document/:document", async (request, reply) => {
    const connector = resolveConnector(registry, request.params.platform);
    if (!connector) return reply.code(404).send({ error: "unknown platform" });
    if (!connector.oauth?.clientDocument) return reply.code(404).send({ error: "no OAuth client documents" });
    try {
      return await connector.oauth.clientDocument(request.params.document, request.body?.operationalSecretJson);
    } catch (err) {
      request.log.error({ err, platform: request.params.platform }, "oauth client-document failed");
      return reply.code(502).send({ error: err instanceof Error ? err.message : String(err) });
    }
  });
}
