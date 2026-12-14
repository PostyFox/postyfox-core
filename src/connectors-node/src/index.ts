import { buildServer } from "./server.js";
import { drain } from "./shutdown.js";

const port = Number(process.env.PORT ?? 8090);
const host = "0.0.0.0";

const internalToken = process.env.INTERNAL_TOKEN;
if (!internalToken) {
  console.error("INTERNAL_TOKEN is not set — refusing to start.");
  process.exit(1);
}

const app = buildServer({
  internalToken,
  logger: true,
  rateLimitMax: process.env.RATE_LIMIT_MAX ? Number(process.env.RATE_LIMIT_MAX) : undefined,
});

app
  .listen({ port, host })
  .then((address) => {
    app.log.info(`connectors-node listening on ${address}`);
  })
  .catch((err) => {
    app.log.error(err);
    process.exit(1);
  });

// Graceful shutdown: stop taking requests, let in-flight posts finish (the pod's grace period bounds
// this), flush telemetry, then exit. A second signal exits at once.
let shuttingDown = false;
const shutdown = async (signal: NodeJS.Signals) => {
  if (shuttingDown) process.exit(1);
  shuttingDown = true;
  app.log.info(`${signal} received, draining in-flight requests`);
  let code = 0;
  try {
    await drain(app);
  } catch (err) {
    app.log.error(err);
    code = 1;
  }
  const flushTelemetry = (globalThis as { [key: symbol]: unknown })[Symbol.for("postyfox.otel.shutdown")];
  if (typeof flushTelemetry === "function") await flushTelemetry();
  process.exit(code);
};
process.on("SIGTERM", shutdown);
process.on("SIGINT", shutdown);
