# Accounts and sign-in

VortexDQ Studio uses **one account: your vortexdq.com account.** There is no separate Studio
account to create. Whatever you sign in to the website with (Discord, Telegram, Google or email)
is what you use in the app.

| What | Purpose | Where the credential lives |
| --- | --- | --- |
| **VortexDQ account** | Your identity: relay, guest invites, media-server credentials | Session in `%APPDATA%\VortexDQ Studio\session.bin`, encrypted with Windows DPAPI |
| **YouTube / Twitch** | Read chat, create broadcasts, fetch stream keys | Each platform's refresh token in Windows Credential Manager |

Signing in to VortexDQ never grants access to YouTube or Twitch. Those are authorized
separately, each with only the permissions it needs.

## How sign-in works

1. **Settings › Accounts › Sign in** opens the browser at
   `https://vortexdq.com/agent09-api/api/v1/auth/authorize` with `client_id=vortexdq-studio`,
   a PKCE S256 challenge, a random `state` and a `http://127.0.0.1:<port>/callback` redirect
   (`VortexDQStudio/Auth/VortexDQLogin.cs`).
2. If you are not signed in on vortexdq.com, the normal website sign-in appears. After it you
   come back to the consent screen: *"VortexDQ Studio on your computer wants to sign in with
   your VortexDQ account."* Select **Allow**.
3. The website redirects to the app's loopback address with a one-time code. The app exchanges
   it with the PKCE verifier at `/agent09-api/api/v1/auth/token` and keeps the access and
   refresh tokens. It refreshes them automatically; **Sign out** revokes the session.

Only loopback `http` redirects are accepted, and PKCE is mandatory, so an intercepted code is
useless to anyone else.

## The account service (`VortexDQStudio.AccountServer`)

The website handles identity. The account service handles everything the app needs
*because* you are signed in:

- relay tokens for your studio and guest tokens for your invites ([RELAY.md](RELAY.md));
- short-lived SRT publish/read tokens for the media server, and the MediaMTX auth hook;
- the upload speed test used by **Match quality to my upload**.

It accepts the **website's access tokens**. For each one it asks the website who the token
belongs to (`GET /agent09-api/api/v1/users/me`, answer cached for 15 seconds, rejected tokens
for 30 seconds) and links that website account to a record of its own by **website account ID
only**. Email addresses are never used to link accounts, so one account can never take over
another by using the same address.

With `Accounts:LocalAccounts=false` (production) it creates no accounts of its own:
`/v1/accounts`, `/v1/sessions`, `/v1/password`, `/v1/oauth` and `/signin` answer
`410 use_vortexdq_account`. The local-account code remains for development and tests.

### Production deployment (vortexdq.com)

| Piece | Where |
| --- | --- |
| Service | `vortexdq-accounts.service`, user `vxaccounts`, listens on `127.0.0.1:5080` |
| Binaries | `/opt/vortexdq-accounts` (`dotnet publish VortexDQStudio.AccountServer -c Release -o /opt/vortexdq-accounts`) |
| Settings and secrets | `/etc/vortexdq-accounts/accounts.env` (mode 640, never in the repository) |
| Database | `/var/lib/vortexdq-accounts/accounts.sqlite3` (back it up) |
| .NET | `/usr/share/dotnet` (ASP.NET Core 10) |

nginx on `vortexdq.com` routes:

| Public path | Goes to |
| --- | --- |
| `/agent09-api/api/v1/relay/*`, `/agent09-api/api/v1/media/credentials` | the account service's `/v1/relay/*`, `/v1/media/credentials` (the paths the app calls) |
| `/v1/*`, `/relay`, `/healthz` | the account service |
| `/v1/speedtest` | the account service, without request buffering, up to 40 MB |
| `/signin` and everything else | the website (Flask), unchanged |

`wss://status.vortexdq.com/relay` picks the relay by token: tokens starting `v1.` (issued by
`/opt/vortex-relay/mint_token.py`) go to the original relay, all others to the account
service's relay. Old and new clients therefore both work on the same address.

### Settings

Configuration uses the normal ASP.NET Core sources; environment variables use `__` as the
separator (`Accounts__SigningKey`).

| Setting | Meaning |
| --- | --- |
| `Accounts:SigningKey` | **Required.** Base64, at least 32 random bytes. Signs relay and media tokens (each with its own derived key). Changing it signs every studio out of the relay and invalidates all media tokens. |
| `Accounts:DatabasePath` | SQLite file. |
| `Accounts:TrustForwardedHeaders` | `true` behind nginx, so rate limits apply per visitor. |
| `Accounts:LocalAccounts` | `false` in production (website accounts only). |
| `Accounts:Site:MeEndpoint` | The website's `/users/me` used to check website tokens, e.g. `http://127.0.0.1:5060/agent09-api/api/v1/users/me`. |
| `Accounts:Site:HostHeader` | Host header for that request (`vortexdq.com`). |
| `Accounts:Media:SrtHost`, `Accounts:Media:SrtPort` | The SRT address handed to the app: `srt.vortexdq.com`, `8890`. The hostname must be **DNS only (grey cloud)** in Cloudflare; the proxy does not carry SRT/UDP. |
| `Accounts:Smtp:Host`, `Port`, `From`, `User`, `Password`, `EnableSsl` | Mail, only for the local-account mode. `EnableSsl=false` is accepted only for a mail server on the same machine. |
| `Accounts:Google:*` | Only for the local-account mode. Google sign-in for Studio is the website's Google sign-in. |
| `Accounts:RateLimitPerMinute`, `Accounts:RelayRateLimitPerMinute` | Per-address limits (default 20 and 60). |

### MediaMTX

MediaMTX keeps its HTTP auth hook at `/opt/vortex-media/auth.py` (`127.0.0.1:5076`). The hook
checks `v1.` tokens itself, as before, and forwards every other token to the account service's
`POST /v1/media/auth`, which allows it only for exactly the stream path and action it was issued
for. Existing publish/read tokens keep working; new ones are 12-hour tokens for streams named
`u-<account>-…`.

## API

All bodies are JSON. Errors are `{ "code": "...", "message": "..." }`. "Bearer" means the
website access token (or, in local-account mode, the service's own).

| Method and path | Body | Result |
| --- | --- | --- |
| `GET /healthz` | | `{ status: "ok" }` |
| `GET /v1/capabilities` | | `{ google, relay }` |
| `GET /v1/me` (bearer) | | user; rate limited |
| `POST /v1/relay/token` (bearer) | `{ clientId }` | `{ token, expiresAt, room, clientId }`; 409 `client_id_taken` |
| `POST /v1/relay/passes` (bearer) | `{ clientId, codeDigest, expiresAt }` | 204 |
| `POST /v1/relay/passes/revoke` (bearer) | `{ codeDigest }` | 204 |
| `POST /v1/relay/guest-token` | `{ code, clientId }` | `{ token, expiresAt, room, clientId }`; 404 `invite_invalid` |
| `POST /v1/media/credentials` (bearer) | `{ streams: [{ name, action: "publish" \| "read" }] }` | `{ srtHost, srtPort, room, credentials: [{ name, action, token, expiresAt }] }` |
| `POST /v1/media/auth` | MediaMTX auth request | 200 or 401 |
| `POST /v1/speedtest` | any bytes (up to 40 MB) | `{ bytes, milliseconds }`; 6 per minute per address |
| `GET /relay` (WebSocket) | `Authorization: Bearer <relay token>` | the relay, see [RELAY.md](RELAY.md) |

Local-account mode only: `POST /v1/accounts`, `/v1/accounts/verify`, `/v1/accounts/resend`,
`/v1/sessions`, `/v1/sessions/refresh`, `/v1/sessions/revoke`, `/v1/sessions/revoke-all`,
`/v1/sessions/exchange`, `/v1/password/forgot`, `/v1/password/reset`, `GET /signin`,
`GET /v1/oauth/google/start`, `GET /v1/oauth/google/callback`.

## Publisher build settings

Public identifiers compiled into the app; never secrets.

| MSBuild property | Used for |
| --- | --- |
| `VortexDQGoogleClientId` | The app's own Google OAuth client for **YouTube** (type *Desktop app*; loopback redirect, PKCE, no client secret in the app). |
| `VortexDQTwitchClientId` | The app's own Twitch application (public client, PKCE). |

## What is tested

- `VortexDQStudio.Tests/Accounts` runs the service in-process (relay, invites, media tokens,
  MediaMTX auth, local accounts).
- On the production server (16 December 2026): a website-token flow against a second instance
  with a stand-in `/users/me` (account linked by ID, relay token, invite, guest token, both
  WebSocket connections, media credentials, media auth allow/deny); live routing of the app's
  paths with invalid tokens (401, then 429 under load); host and guest exchanging join request
  and approval through both `wss://vortexdq.com/relay` and `wss://status.vortexdq.com/relay`;
  `v1.` tokens still reaching the original relay; SRT publish through `srt.vortexdq.com` allowed
  with a valid token and refused with a wrong one.
- Not yet tested: a real sign-in from the rebuilt app with a real website account (do this
  first after installing 1.0.4.0).
