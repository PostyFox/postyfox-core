# ---- Build stage ----
FROM node:26.15.1 AS build
WORKDIR /app

COPY package.json package-lock.json* ./
RUN npm ci

COPY tsconfig.json ./
COPY src ./src
RUN npm run build

# Prune dev dependencies for the runtime image.
RUN npm prune --omit=dev

# ---- Runtime stage ----
FROM node:26.15.1-slim AS runtime
WORKDIR /app
ENV NODE_ENV=production
ENV PORT=8090

# ffmpeg is required by media normalisation (fluent-ffmpeg shells out to it for video/animated GIF).
# sharp's prebuilt libvips binary ships in node_modules (copied below) and needs no system package.
RUN apt-get update \
 && apt-get install -y --no-install-recommends ffmpeg \
 && rm -rf /var/lib/apt/lists/*

# Object store (S3-compatible) configuration for media fetch. Provide the
# secrets/endpoint at runtime (`docker run -e ...`); defaults shown here.
#   OBJECT_STORE_SERVICE_URL   - S3 endpoint, e.g. http://minio:9000
#   OBJECT_STORE_ACCESS_KEY    - access key id
#   OBJECT_STORE_SECRET_KEY    - secret access key
ENV OBJECT_STORE_BUCKET=postyfox
ENV OBJECT_STORE_REGION=us-east-1
ENV OBJECT_STORE_FORCE_PATH_STYLE=true

COPY package.json ./
COPY instrumentation.mjs ./
COPY --from=build /app/node_modules ./node_modules
COPY --from=build /app/dist ./dist

EXPOSE 8090
# --import runs our OpenTelemetry bootstrap (instrumentation.mjs) before app code: auto-instrumentation
# for traces/metrics/logs, exporter/endpoint/service-name from OTEL_* env, and an ignore hook so the
# GET /health container check produces no span/metric.
# --tls-cipher-list limits every outbound TLS connection to forward-secret AEAD suites (TLS 1.3, plus
# ECDHE with AES-GCM or ChaCha20 on TLS 1.2). Static RSA, CBC, SHA-1 MAC, DHE and DSS are not offered,
# so a server that only accepts them fails the handshake instead of negotiating down.
CMD ["node", \
     "--tls-cipher-list=TLS_AES_256_GCM_SHA384:TLS_CHACHA20_POLY1305_SHA256:TLS_AES_128_GCM_SHA256:ECDHE-ECDSA-AES256-GCM-SHA384:ECDHE-RSA-AES256-GCM-SHA384:ECDHE-ECDSA-CHACHA20-POLY1305:ECDHE-RSA-CHACHA20-POLY1305:ECDHE-ECDSA-AES128-GCM-SHA256:ECDHE-RSA-AES128-GCM-SHA256", \
     "--import", "./instrumentation.mjs", "dist/index.js"]
