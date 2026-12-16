# Relay

The relay is the control channel between a studio and its guests: invites, join requests,
approvals and chat. It carries no audio or video (guests send media over SRT).

## Two ways to connect

| Relay choice (Remote Sessions › Step 1) | Who issues tokens | What the user does |
|---|---|---|
| **VortexDQ account relay** (default) | The VortexDQ account service, for the signed-in vortexdq.com account | Sign in, select **Connect**. Guests join with the invite alone, no account. |
| **Another relay** | That relay's administrator | Paste the token issued for this client ID, select **Connect**. Each guest needs their own token. |

## The VortexDQ account relay

The Studio uses its vortexdq.com session (see [ACCOUNTS.md](ACCOUNTS.md)). It calls
`https://vortexdq.com/agent09-api/api/v1/relay/*` with the website access token; nginx sends
those calls to the account service, which checks the token with the website. The WebSocket is
`remote_sessions.relay_endpoint`, by default `wss://status.vortexdq.com/relay`, where nginx sends
account-service tokens to the account service's relay and `v1.` tokens to the original relay.
`wss://vortexdq.com/relay` reaches the same account-service relay.

1. **Host.** Signed in, **Connect** asks `POST /v1/relay/token` for a token for this studio's
   client ID (valid 1 hour) and connects. Before it expires the app gets a new one and hands it
   to the relay on the open connection, so the connection is not interrupted. A client ID
   belongs to the first account that uses it; another account cannot get a token for it.
2. **Invite.** **Generate & copy invite** creates a one-time code (1 hour) and registers its
   SHA-256 digest with `POST /v1/relay/passes`. The invite text names the relay:
   `VORTEXDQ-INVITE-V2|wss://status.vortexdq.com/relay|<host client ID>|<code>`.
3. **Guest.** Pastes the invite and a name, selects **Request to join**. The app picks a fresh
   guest client ID, gets a guest token with the code (`POST /v1/relay/guest-token`, no account
   needed), connects to the host's room and sends the join request. The first guest to use a
   code owns it; nobody else can use it. A guest can stay up to 12 hours.
4. **Host approves** (Step 3). The host's app gets SRT credentials from
   `POST /v1/media/credentials` and sends the guest its publish credential over the relay; the
   guest's camera goes out over SRT to `srt.vortexdq.com:8890` (constant 30 fps, a keyframe every
   second, 500 ms SRT latency) and appears on the show. Both can chat.

Invites of the old form (`VORTEXDQ-INVITE-V1|…`) still work with another relay and a token.

### Security

- Relay tokens are HS256 JWTs signed with a key derived from `Accounts:SigningKey`, distinct
  from the access-token key, so neither kind of token is accepted as the other.
- Each connection is bound to one client ID in one room (`u-<account id>`). Messages only reach
  peers in the same room, and the relay sets the sender ID itself, so it cannot be forged.
- A studio's client ID cannot be used to join as a guest, so a guest cannot speak as a studio.
- Only the digest of an invite code reaches the server. Codes are 32 random bytes.
- Limits: 64 KB per message, 20 messages per second per connection (bursts of 60), 64
  connections per room, token endpoints 60 requests per minute per address, guest tokens 20.
- The service logs connections without tokens, client IDs or message contents.

### Running it

The relay is part of the account service; the production setup (service, environment, nginx
routes, the token-based split on `status.vortexdq.com`) is described in
[ACCOUNTS.md](ACCOUNTS.md). nginx must pass the WebSocket upgrade through
(`proxy_http_version 1.1`, `Upgrade`/`Connection` headers, `proxy_read_timeout` of at least
120 s) and send the real client address (Cloudflare `real_ip`, then
`X-Forwarded-For $remote_addr`) so the per-address limits apply to visitors, not to Cloudflare.

### Protocol

JSON text messages over the WebSocket; the token goes in `Authorization: Bearer <token>`.
Missing or invalid tokens get HTTP 401 before the upgrade.

| Direction | Message |
|---|---|
| relay → client | `{type:"welcome", cid, room, scope:["recv","send"], exp, heartbeat, server_time}` |
| client → relay | `{type:"control", to:"<client id>"\|"room", id, data:{…}}` → `{type:"ack", id}`, or `{type:"error", id, code:"peer_not_found"}` |
| relay → client | `{type:"control", from, id, data}` |
| client → relay | `{type:"peers", id}` → `{type:"peers", id, peers:[…]}` (others in the room) |
| client → relay | `{type:"refresh", id, token}` → `{type:"refreshed", id, exp, scope}` or `{type:"error", id, code:"invalid_token"}` |
| relay → client | close `4401` when the token expires without a refresh; `4409` when the same client ID connects again |

### Tested, and not tested

- Tested: `AccountRelayTests` run the real service in-process with the app's relay client,
  coordinator and account client (host connects, invite, guest joins with the invite only,
  approval, chat both ways, reuse of an invite refused, tokens the relay did not issue refused,
  client ID ownership, refresh on an open connection).
- Tested live on 16 December 2026 through Cloudflare: host and guest in one room exchanged a join
  request and an approval, with acknowledgements and the right peer list, on both
  `wss://vortexdq.com/relay` and `wss://status.vortexdq.com/relay`; a token the relay did not
  issue got 401; a `v1.` token still reached the original relay.
- Not tested: the Remote Sessions page driven by hand in the rebuilt app (1.0.4.0).
