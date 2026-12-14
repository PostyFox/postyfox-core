import type { FastifyInstance } from "fastify";

/**
 * Stops taking requests and resolves once in-flight ones have finished. Keep-alive connections are
 * closed as soon as they go idle: otherwise a pooled caller connection holds close() open for the
 * whole keep-alive timeout and keeps routing new requests to this draining process.
 */
export async function drain(app: FastifyInstance, idleSweepMs = 500): Promise<void> {
  const sweep = setInterval(() => app.server.closeIdleConnections(), idleSweepMs);
  sweep.unref();
  try {
    await app.close();
  } finally {
    clearInterval(sweep);
  }
}
