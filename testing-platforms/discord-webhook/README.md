# Discord Webhooks test stack

There's no self-hostable Discord server, so this isn't a copy of the real platform like the other
folders: it's a small mock (`app/server.py`, stdlib-only Python, no dependencies) that implements
exactly the HTTP contract PostyFox's `DiscordWH` connector uses against a real Discord webhook (see
`src/PostyFox.Infrastructure/Connectors/DiscordWebhookConnector.cs`):

- `POST <path>?wait=true`: JSON `{"content": "..."}`, or multipart with a `payload_json` field
  plus `files[n]` attachment parts, exactly what the connector sends.
- `DELETE <path>/messages/<id>`: what the connector's delete/repost-cleanup path calls.

Any path is accepted as its own independent "channel" (the mock doesn't validate a real
webhook id/token, since there isn't one); see [../README.md](../README.md) for the shared
conventions.

## Setup

```
docker compose up -d
```

Nothing to provision: it's ready as soon as the container is healthy.

## Test URL

The connector only takes real Discord webhook URLs, and sends to the host in its `Discord__BaseUrl`
setting. Set that to the mock before starting PostyFox:

- dockerised dev stack: `DISCORD_BASE_URL=http://host.containers.internal:8090` (Podman) or
  `http://host.docker.internal:8090` (Docker), read by `deploy/docker-compose.yml`. See
  [../README.md](../README.md#connecting-from-a-dockerised-postyfox-dev-stack).
- running the services directly: `Discord__BaseUrl=http://localhost:8090`.

Any numeric id and any token work, e.g. `https://discord.com/api/webhooks/1/postyfox-test`. Use a
different one per test session to keep them separate on the viewer page below. With the setting in
place nothing reaches Discord.

## Manual test checklist

1. In PostyFox, add a new **Discord Web Hook** connector with Webhook URL
   `https://discord.com/api/webhooks/1/postyfox-test`.
2. Compose a short test post in PostyFox (try one with an image attached too, to exercise the
   multipart path) and send it to the Discord target.
3. Open http://localhost:8090/ in a browser: it lists every message received, grouped by path,
   auto-refreshing every 5s. Confirm the content (and attachment, if any) landed correctly.
4. If you're testing delete support, trigger it from PostyFox and confirm the message disappears
   from the viewer on the next refresh.

## What's disabled and why

Nothing to disable: there's no federation or e-mail in a webhook receiver. The stack still sits on
a Docker `internal: true` network for consistency with the rest of this folder, though the mock
never talks to anything else regardless.

## Resetting

Messages are kept in memory only (see `app/server.py`), so:

```
docker compose restart   # clears everything
```
