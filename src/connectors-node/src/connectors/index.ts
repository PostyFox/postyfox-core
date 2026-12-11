import { mediaStoreFromEnv, type MediaStore } from "../media-store.js";
import type { Connector } from "../types.js";
import { ArtconomyConnector } from "./artconomy.js";
import { BlueskyConnector } from "./bluesky.js";
import { DeviantartConnector } from "./deviantart.js";
import { FurAffinityConnector } from "./furaffinity.js";
import { InkbunnyConnector } from "./inkbunny.js";
import { InstagramConnector } from "./instagram.js";
import { KofiConnector } from "./kofi.js";
import { LinkedinConnector } from "./linkedin.js";
import { MegalodonConnector } from "./megalodon.js";
import { ToyhouseConnector } from "./toyhouse.js";
import { SofurryConnector } from "./sofurry.js";
import { StudiofedConnector } from "./studiofed.js";
import { TumblrConnector } from "./tumblr.js";
import { XConnector } from "./x.js";

/** Registry of connectors keyed by lower-cased platform name. */
export type ConnectorRegistry = Map<string, Connector>;

export function createDefaultRegistry(
  mediaStore: MediaStore = mediaStoreFromEnv(),
): ConnectorRegistry {
  const registry: ConnectorRegistry = new Map();
  registry.set("bluesky", new BlueskyConnector(undefined, mediaStore));
  registry.set("tumblr", new TumblrConnector(undefined, mediaStore));
  registry.set("furaffinity", new FurAffinityConnector({ mediaStore }));
  registry.set("toyhouse", new ToyhouseConnector({ mediaStore }));
  registry.set("kofi", new KofiConnector({ mediaStore }));
  registry.set("artconomy", new ArtconomyConnector({ mediaStore }));
  registry.set("instagram", new InstagramConnector(undefined, mediaStore));
  registry.set("sofurry", new SofurryConnector({ mediaStore }));
  registry.set("deviantart", new DeviantartConnector({ mediaStore }));
  registry.set("inkbunny", new InkbunnyConnector({ mediaStore }));
  registry.set("linkedin", new LinkedinConnector({ mediaStore }));
  registry.set("studiofed", new StudiofedConnector({ mediaStore }));
  registry.set("x", new XConnector({ mediaStore }));

  // Fediverse platforms served by megalodon. The SNS is auto-detected from the instance's nodeinfo
  // at connect time; the value below is only the fallback (and the driver a few forks share, e.g.
  // Akkoma→pleroma, Hometown→mastodon, Iceshrimp→firefish).
  for (const [platform, sns] of [
    ["mastodon", "mastodon"],
    ["pleroma", "pleroma"],
    ["akkoma", "pleroma"],
    ["friendica", "friendica"],
    ["iceshrimp", "firefish"],
    ["gotosocial", "gotosocial"],
    ["hometown", "mastodon"],
    ["pixelfed", "pixelfed"],
  ] as const) {
    registry.set(platform, new MegalodonConnector(sns, mediaStore));
  }
  return registry;
}

/** Case-insensitive lookup. Returns undefined for unknown platforms. */
export function resolveConnector(
  registry: ConnectorRegistry,
  platform: string,
): Connector | undefined {
  return registry.get(platform.toLowerCase());
}
