# Accounts and sign-in

VortexDQ Studio has two separate kinds of sign-in:

| What | Purpose | Where the credential lives |
| --- | --- | --- |
| **VortexDQ account** (optional) | Your identity in VortexDQ: email + password, or Google | Refresh token in Windows Credential Manager (`VortexDQ Studio account`) |
| **YouTube / Twitch** | Read chat, create broadcasts, fetch stream keys | Each platform's refresh token in Windows Credential Manager |

Signing in to VortexDQ (even with Google) never grants access to YouTube; the
YouTube and Twitch authorizations ask only for the scopes they need, and you
can revoke them independently.

## VortexDQ account service

`VortexDQStudio.AccountServer` is a small ASP.NET Core service (SQLite storage)
that the app talks to over HTTPS. The desktop app contains no secret for it:
only the service's public URL.

What it does:

- **Create account** → a six-digit code is emailed (valid 30 minutes, burned
  after 5 wrong attempts). Verifying requires the code *and* the password, so a
  person who pre-registers someone else's email cannot take over the account.
  Registering an unverified email again replaces the password and sends a new code.
- **Sign in** with email + password (unverified accounts are refused with
  `email_not_verified`). Unknown emails take the same time as wrong passwords.
- **Sessions**: 15-minute HS256 access tokens and rotating refresh tokens. Reusing
  an old refresh token revokes every session of that account (stolen-token
  detection). **Sign out** revokes this device's refresh token; **Sign out on all
  devices** revokes all of them.
- **Forgot password** always answers the same way whether or not the email
  exists; **reset** with the emailed code (valid 15 minutes) revokes every session.
- **Continue with Google** (optional): OpenID Connect with PKCE. The Google
  client secret stays on the server; the app gets back a one-time exchange code
  on a `127.0.0.1` loopback redirect, which it swaps for a session. A verified
  Google email links to an existing verified account; an *unverified*
  pre-registration of the same email has its password removed when Google proves
  ownership.
- Passwords: at least 10 characters with letters and at least one non-letter,
  hashed with PBKDF2-SHA256 (600,000 iterations). Auth endpoints are rate
  limited per IP (default 20/minute).

### Running it

Configuration uses the normal ASP.NET Core sources; environment variables use
`__` as the separator (`Accounts__SigningKey`).

| Setting | Required | Meaning |
| --- | --- | --- |
| `Accounts:SigningKey` | yes | Base64 key, at least 32 random bytes, for access tokens. Keep it secret. |
| `Accounts:DatabasePath` | no | SQLite file (default `accounts.sqlite3` next to the service). |
| `Accounts:Issuer` | no | Token issuer (default `vortexdq-accounts`). |
| `Accounts:Smtp:Host`, `Port` (587), `From`, `User`, `Password` | yes in production | Mail server for codes. |
| `Accounts:Email:Mode` | no | `smtp` (default) or `outbox`. The outbox writes emails to files and is refused outside the Development environment unless `Accounts:Email:AllowOutbox=true`. |
| `Accounts:Email:OutboxPath` | no | Outbox folder. |
| `Accounts:Google:ClientId`, `ClientSecret`, `PublicBaseUrl` | no | All three enable Google sign-in. `PublicBaseUrl` is the service's public HTTPS origin. |
| `Accounts:RateLimitPerMinute` | no | Per-IP limit for auth endpoints (default 20). |

Generate a signing key:

```powershell
[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
```

Local development (emails land in `.\outbox`, nothing is sent):

```powershell
$env:ASPNETCORE_ENVIRONMENT = "Development"
$env:Accounts__SigningKey = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$env:Accounts__Email__Mode = "outbox"
dotnet run --project .\VortexDQStudio.AccountServer\VortexDQStudio.AccountServer.csproj --urls http://127.0.0.1:5080
```

Then, in the app, open **Settings › Accounts** with Advanced Settings shown and
set **Account service URL (Advanced)** to `http://127.0.0.1:5080` (plain HTTP is accepted only for
loopback addresses). Read the verification code from the outbox file.

Production: run it behind HTTPS (a reverse proxy that terminates TLS is fine),
keep the SQLite file on persistent, backed-up storage, and give the service its
signing key, SMTP and Google settings through environment variables or a secret
store, never through the repository. The per-IP rate limit uses the connection's
remote address; behind a proxy, configure ASP.NET Core forwarded headers so the
limit applies to clients, not to the proxy.

### Google sign-in setup (server)

1. In Google Cloud Console create an OAuth client of type **Web application**.
2. Add the authorized redirect URI `{PublicBaseUrl}/v1/oauth/google/callback`.
3. Give the client ID and secret to the service (`Accounts:Google:*`). The app
   shows **Continue with Google** only when the service reports Google as
   available (`GET /v1/capabilities`).

## Publisher build settings

These are public identifiers compiled into the app; they are never secrets.

| MSBuild property | Used for |
| --- | --- |
| `VortexDQAccountServiceUrl` | The default VortexDQ account service (HTTPS). |
| `VortexDQGoogleClientId` | The app's own Google OAuth client for **YouTube** (type *Desktop app*; loopback redirect, PKCE, no client secret in the app). |
| `VortexDQTwitchClientId` | The app's own Twitch application (public client, PKCE). |

```powershell
dotnet build .\VortexDQStudio\VortexDQStudio.csproj -c Release -p:VortexDQAccountServiceUrl=https://accounts.example.com -p:VortexDQGoogleClientId=<id> -p:VortexDQTwitchClientId=<id>
```

Without them the corresponding buttons explain that the feature is not set up
in this build; nothing pretends to work. Advanced Settings lets a developer
override each value for testing.

## API

All bodies are JSON. Errors are `{ "code": "...", "message": "..." }`.

| Method and path | Body | Result |
| --- | --- | --- |
| `GET /healthz` | | 200 |
| `GET /v1/capabilities` | | `{ google, relay }` |
| `POST /v1/accounts` | `{ email, password, displayName }` (name 1–64 characters) | 202, code emailed; 409 `account_exists` if already verified |
| `POST /v1/accounts/verify` | `{ email, code, password }` | session |
| `POST /v1/accounts/resend` | `{ email }` | 202 (same answer for any email) |
| `POST /v1/sessions` | `{ email, password }` | session, or 401 `invalid_credentials` / 403 `email_not_verified` |
| `POST /v1/sessions/refresh` | `{ refreshToken }` | new session (old token revoked) |
| `POST /v1/sessions/revoke` | `{ refreshToken }` | 204 |
| `POST /v1/sessions/revoke-all` | Bearer access token | 204 |
| `POST /v1/password/forgot` | `{ email }` | 202 |
| `POST /v1/password/reset` | `{ email, code, newPassword }` | 200, all sessions revoked |
| `GET /v1/me` | Bearer access token | user |
| `GET /v1/oauth/google/start?redirect_uri=&code_challenge=&code_challenge_method=S256` | | redirect to Google (loopback `http` redirect only) |
| `GET /v1/oauth/google/callback` | | redirect to the app's loopback with `?code=` or `?error=` |
| `POST /v1/sessions/exchange` | `{ code, codeVerifier }` | session |
| `POST /v1/relay/token` (bearer) | `{ clientId }` | `{ token, expiresAt, room, clientId }`; 409 `client_id_taken` |
| `POST /v1/relay/passes` (bearer) | `{ clientId, codeDigest, expiresAt }` | 204 |
| `POST /v1/relay/passes/revoke` (bearer) | `{ codeDigest }` | 204 |
| `POST /v1/relay/guest-token` | `{ code, clientId }` | `{ token, expiresAt, room, clientId }`; 404 `invite_invalid` |
| `GET /relay` (WebSocket) | `Authorization: Bearer <relay token>` | the relay, see [RELAY.md](RELAY.md) |

A session is `{ accessToken, accessTokenExpiresAt, refreshToken, user }`.

## What is tested and what is not

`VortexDQStudio.Tests/Accounts/AccountServiceTests.cs` runs the real service
in-process with a temporary database and the email outbox, and drives it with
the app's `AccountClient`: registration and verification, pre-registration
takeover attempts, refresh rotation and reuse revocation, password reset, code
burn-out, validation, tampered tokens, and the full Google flow against a local
fake Google (signed ID tokens, wrong audience, expiry and signature).

Not verified here:

- No account service is deployed; the publisher must host one (with SMTP) and
  build the app with its URL.
- Google sign-in has not been run against Google itself, only the local fake.
- YouTube and Twitch authorization depend on the publisher's client IDs and have
  not been run against Google or Twitch in this work. Google's token endpoint may
  require a Desktop client's (non-confidential) client secret; the app sends none.
  If Google rejects the exchange, the error is shown as returned.
