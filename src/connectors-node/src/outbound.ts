import http from "node:http";
import https from "node:https";
import { isIP } from "node:net";
import { createUnicastFetch, isUnicastIpHostname, systemDnsLookup, unicastLookup } from "@atproto-labs/fetch-node";
import axios, { type AxiosInstance } from "axios";
import { fetchWithUserAgent } from "./user-agent.js";

/**
 * Requests to servers the user names (Fediverse and Studiofed instances, a Bluesky account's own PDS).
 * They only go to public addresses. The address is checked as each connection opens, so it covers
 * redirects and whatever a name resolves to at that moment.
 *
 * `ALLOW_PRIVATE_INSTANCES=true` lifts this for instances on a local network, and allows plain http.
 */
function allowPrivateInstances(): boolean {
  return process.env.ALLOW_PRIVATE_INSTANCES === "true";
}

let publicFetch: typeof fetch | undefined;

/** `fetch` (with the default User-Agent) for a server the user names. */
export const instanceFetch: typeof fetch = (input, init) => {
  if (allowPrivateInstances()) return fetchWithUserAgent(input, init);
  publicFetch ??= createUnicastFetch({ fetch: fetchWithUserAgent, lookup: systemDnsLookup }) as typeof fetch;
  return publicFetch(input, init);
};

/** An address in the URL itself is never looked up, so it is checked here. */
function requirePublicHost(host: string | null | undefined): void {
  const version = isIP(host ?? "");
  if (version !== 0 && !isUnicastIpHostname(version === 6 ? `[${host}]` : host!))
    throw new Error("Hostname is a non-unicast address");
}

class PublicHttpAgent extends http.Agent {
  override createConnection(...args: Parameters<http.Agent["createConnection"]>) {
    requirePublicHost(args[0].host);
    return super.createConnection(...args);
  }
}

class PublicHttpsAgent extends https.Agent {
  override createConnection(...args: Parameters<https.Agent["createConnection"]>) {
    requirePublicHost(args[0].host);
    return super.createConnection(...args);
  }
}

/** The same for megalodon, which takes an axios instance. One per client: megalodon keeps its abort signal on it. */
export function instanceAxios(timeoutMs?: number): AxiosInstance {
  return axios.create({
    timeout: timeoutMs,
    ...(allowPrivateInstances()
      ? {}
      : {
          httpAgent: new PublicHttpAgent({ lookup: unicastLookup }),
          httpsAgent: new PublicHttpsAgent({ lookup: unicastLookup }),
        }),
  });
}

/** Adds https:// when the scheme is left out, and uses it in place of http:// outside local setups. */
export function withHttps(url: string): string {
  if (!/^https?:\/\//i.test(url)) return `https://${url}`;
  return allowPrivateInstances() ? url : url.replace(/^http:/i, "https:");
}
