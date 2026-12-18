# FFXIV-TV Relay / Watch-Together Server

Self-hosted WebSocket server. It has no accounts and no external services.
It serves two protocols from one port:

| Path | Protocol |
|------|----------|
| `/host`, `/join/:code` | Legacy relay (verbatim message forwarding) |
| anything else, e.g. `ws://host:8080/` | **Watch Together** JSON room protocol (`rooms.js`) |

## Run

```
npm install
node server.js          # PORT env var, default 8080
node test.js            # protocol smoke test
```

Docker:

```
docker build -t ffxiv-tv-relay .
docker run -p 8080:8080 -e PORT=8080 ffxiv-tv-relay
```

Put it behind a TLS reverse proxy (Caddy, nginx, Cloudflare) to get `wss://`.
`GET /` returns a JSON health check.

## Watch Together protocol

Client to server: `create_room`, `join_room {code}`, `leave_room`,
`set_state {url?, isPlaying?, currentTime?}` (host), `heartbeat {currentTime, isPlaying}` (host),
`queue_add {url}` (host, or guests if allowed), `queue_remove {index}` (host), `queue_skip` (host),
`set_options {allowGuestQueue}` (host), `ping`.

Server to client: `room_created`, `room_joined`, `left_room`, `pong`, `error {message}`, and
`sync_state` (`reason` = created, join, load, state, heartbeat, queue, options, member_joined, member_left, host_changed):
`{url, isPlaying, currentTime, updatedAt, serverNow, queue, allowGuestQueue, hostId, members, role}`.

Expected position while playing is `currentTime + (serverNow - updatedAt) / 1000`.
Use `serverNow` rather than the local clock so client clock skew doesn't matter.

Room codes are 5 characters (no 0/O/1/I). If the host disconnects, the longest-connected member is promoted.
The room closes when it is empty. Limits: 50 members, 100 queue items, http(s) URLs only, 64 KB messages, about 10 messages per second per client.

Guests can add to the queue by default (the host can turn this off with `set_options`).
If nothing is playing, the first video added by anyone starts immediately.
URLs containing quotes, whitespace or control characters are rejected. Clients pass URLs to yt-dlp, and this keeps a hostile URL from injecting yt-dlp flags.
