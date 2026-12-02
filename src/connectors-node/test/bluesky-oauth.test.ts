import { test } from "node:test";
import assert from "node:assert/strict";
import { generateKeyPairSync } from "node:crypto";
import { BLUESKY_OAUTH_SCOPE, BlueskyOAuthProvider, isBlueskyOAuthSecret } from "../src/connectors/bluesky-oauth.js";

/** A P-256 private JWK shaped as core generates it. */
function operationalSecret(): string {
  const jwk = generateKeyPairSync("ec", { namedCurve: "P-256" }).privateKey.export({ format: "jwk" });
  return JSON.stringify({ privateJwk: JSON.stringify({ ...jwk, kid: "postyfox-1", alg: "ES256" }) });
}

async function withBase<T>(base: string | undefined, fn: () => Promise<T>): Promise<T> {
  const saved = process.env.PUBLIC_BASE_URL;
  if (base === undefined) delete process.env.PUBLIC_BASE_URL;
  else process.env.PUBLIC_BASE_URL = base;
  try {
    return await fn();
  } finally {
    if (saved === undefined) delete process.env.PUBLIC_BASE_URL;
    else process.env.PUBLIC_BASE_URL = saved;
  }
}

test("bluesky oauth publishes confidential-client metadata and only the public key", async () => {
  const provider = new BlueskyOAuthProvider();
  const secret = operationalSecret();

  const { metadata, jwks } = await withBase("https://app.example.com", async () => ({
    metadata: (await provider.clientDocument("client-metadata", secret)) as Record<string, unknown>,
    jwks: (await provider.clientDocument("jwks", secret)) as { keys: Record<string, unknown>[] },
  }));

  assert.equal(metadata.client_id, "https://app.example.com/api/connectors/oauth/bluesky/client-metadata.json");
  assert.deepEqual(metadata.redirect_uris, ["https://app.example.com/api/connectors/oauth/callback"]);
  assert.equal(metadata.jwks_uri, "https://app.example.com/api/connectors/oauth/bluesky/jwks.json");
  assert.equal(metadata.token_endpoint_auth_method, "private_key_jwt");
  assert.equal(metadata.dpop_bound_access_tokens, true);
  assert.equal(metadata.scope, BLUESKY_OAUTH_SCOPE);
  assert.equal(jwks.keys.length, 1);
  assert.equal(jwks.keys[0].kid, "postyfox-1");
  // What core serves is the JSON form: the private exponent must not survive serialisation.
  const published = JSON.parse(JSON.stringify(jwks)) as { keys: Record<string, unknown>[] };
  assert.equal("d" in published.keys[0], false, "the private key must never be published");
  assert.ok(published.keys[0].x && published.keys[0].y);
});

test("bluesky oauth refuses a non-https or ported public base, and a missing key", async () => {
  const provider = new BlueskyOAuthProvider();
  const secret = operationalSecret();

  await withBase("http://localhost:4180", () =>
    assert.rejects(provider.clientDocument("jwks", secret), /https PUBLIC_BASE_URL without a port/),
  );
  await withBase("https://app.example.com:8443", () =>
    assert.rejects(provider.clientDocument("jwks", secret), /without a port/),
  );
  await withBase("https://app.example.com", () =>
    assert.rejects(provider.clientDocument("jwks", null), /client key is not configured/),
  );
});

test("bluesky oauth start rejects a callback that differs from the published one", async () => {
  const provider = new BlueskyOAuthProvider();
  await withBase("https://app.example.com", () =>
    assert.rejects(
      provider.startAuthorization({
        callbackUrl: "https://other.example.com/api/connectors/oauth/callback",
        operationalSecretJson: operationalSecret(),
        configJson: JSON.stringify({ Handle: "alice.bsky.social" }),
      }),
      /does not match PUBLIC_BASE_URL/,
    ),
  );
});

test("bluesky oauth recognises session secrets but not app passwords", () => {
  assert.equal(isBlueskyOAuthSecret({ Did: "did:plc:a", Session: { tokenSet: {} } }), true);
  assert.equal(isBlueskyOAuthSecret({ AppPassword: "x" }), false);
  assert.equal(isBlueskyOAuthSecret(null), false);
});
