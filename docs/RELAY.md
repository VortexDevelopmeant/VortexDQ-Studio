# Relay

The relay is the control channel between a studio and its guests: invites, join requests,
approvals and chat. It carries no audio or video (guests send media over SRT).

## Why "Connect to Relay" failed

The WebSocket relay does not issue its own credentials. With **Another relay**, the relay
operator must issue a token for the client ID; a missing or invalid token is rejected. With
**VortexDQ account relay**, the Studio uses the signed-in VortexDQ session to request a relay
token from the VortexDQ API.

There are now two ways to connect:

| Relay choice (Remote Sessions › Step 1) | Who issues tokens | What the user does |
|---|---|---|
| **VortexDQ account relay** (default) | The VortexDQ account service, for the signed-in account | Sign in, select **Connect**. Guests join with the invite alone. |
| **Another relay** | That relay's administrator | Paste the token issued for this client ID, select **Connect**. Each guest needs their own token. |

## The VortexDQ account relay

The Studio reuses the existing VortexDQ website session for relay authorization; it does not
require a second account-service sign-in. It sends the refreshed bearer token to the API under
`VortexDQLogin.ApiBase` for studio tokens, invite registration and guest tokens. The WebSocket
destination is the configured `remote_sessions.relay_endpoint` (by default
`wss://status.vortexdq.com/relay`), separate from the account API URL.

The standalone `VortexDQStudio.AccountServer` also maps `/relay` next to its API. When using
that deployment, configure `remote_sessions.relay_endpoint` to its WebSocket URL.

1. **Host.** Signed in, **Connect** asks `POST /v1/relay/token` for a token for this studio's
   client ID (valid 1 hour) and connects. Before it expires the app gets a new one and hands it
   to the relay on the open connection, so the connection is not interrupted. A client ID
   belongs to the first account that uses it; another account cannot get a token for it.
2. **Invite.** **Generate & copy invite** creates a one-time code (1 hour) and registers its
   SHA-256 digest with `POST /v1/relay/passes`. The invite text names the relay:
   `VORTEXDQ-INVITE-V2|wss://accounts.example.com/relay|<host client ID>|<code>`.
3. **Guest.** Pastes the invite and a name, selects **Request to join**. The app picks a fresh
   guest client ID, gets a guest token with the code (`POST /v1/relay/guest-token`, no account
   needed), connects to the host's room and sends the join request. The first guest to use a
   code owns it; nobody else can use it. A guest can stay up to 12 hours.
4. **Host approves** (Step 3), then both can chat.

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

The relay is part of the account service; configure that as in [ACCOUNTS.md](ACCOUNTS.md).
On a Linux server behind nginx (the setup `status.vortexdq.com` already uses):

```bash
dotnet publish VortexDQStudio.AccountServer -c Release -o /opt/vortexdq-accounts
```

Run it as a service listening on loopback, with the environment from ACCOUNTS.md plus:

```bash
ASPNETCORE_URLS=http://127.0.0.1:5080
Accounts__TrustForwardedHeaders=true
```

nginx must pass the WebSocket upgrade through:

```nginx
map $http_upgrade $connection_upgrade { default upgrade; '' close; }

server {
    server_name accounts.example.com;   # TLS as for your other sites
    location / {
        proxy_pass http://127.0.0.1:5080;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection $connection_upgrade;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_read_timeout 120s;
    }
}
```

Behind Cloudflare, WebSockets work as they do for the current relay. To rate-limit by the real
client address, enable nginx's `real_ip` module with `real_ip_header CF-Connecting-IP;` and
Cloudflare's published address ranges in `set_real_ip_from`.

The desktop's hosted VortexDQ login API is `VortexDQLogin.ApiBase`; the VortexDQ API must expose
the relay-token, invite and media-credential routes there and accept that session's bearer
tokens. Set the WebSocket relay separately in `remote_sessions.relay_endpoint`. The standalone
`AccountServer` uses its own account-session API, so deploying it alone does not replace the
hosted API used by the desktop's existing VortexDQ login.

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
  client ID ownership, refresh on an open connection). The same flow was run against the
  service as a separate process on `127.0.0.1` over a real socket: host connected in 72 ms,
  guest connected and asked in 22 ms, approval and chat arrived.
- Not tested: a deployment behind nginx and Cloudflare (no server access from here), and the
  Remote Sessions page driven by hand in the app.
