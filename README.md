# VortexDQ Studio

VortexDQ Studio is a WinUI 3 multi-guest production app for Windows. It captures
your screen, camera and microphone, brings in remote guests over SRT, lets an AI
AutoDirector (or you) choose the shot, and previews, records and streams the
result, all at the same time and from one shared composition. Solo streaming
works too: with no guests connected, the program is simply you and your capture.

FFmpeg does the capture, composition and encoding; the app does not need OBS. A
legacy Python/PySide6 client (`autodirector/`) remains in the repository for the
relay command-line tools described below; it is separate from the WinUI app.

## Install, build and run

Install the .NET 10 SDK and a Windows FFmpeg 8+ build with SRT, RTMP/RTMPS,
`ddagrab` (recommended), `gdigrab`, DirectShow and H.264 support, and put
`ffmpeg.exe` on `PATH`.

```powershell
dotnet run --project .\VortexDQStudio\VortexDQStudio.csproj
```

Development checks:

```powershell
dotnet test .\VortexDQStudio.Tests\VortexDQStudio.Tests.csproj
dotnet build .\VortexDQStudio\VortexDQStudio.csproj -c Release
```

To build the x64 Store installer, place the app's square profile artwork at
`VortexDQStudio\Assets\Profile.png`, install Inno Setup 6, and run:

```powershell
.\VortexDQStudio\Installer\BuildStoreInstaller.ps1
```

The installer is written to
`VortexDQStudio\bin\Release\StoreInstaller\VortexDQStudioSetup-1.0.0.0-x64.exe`.
It bundles the application executable and the .NET and Windows App SDK runtimes.
The app executable is also visible in the build output at
`VortexDQStudio\bin\Release\InstallerPayload\VortexDQStudio.exe`; after
installation it is at `%LOCALAPPDATA%\Programs\VortexDQ Studio\VortexDQStudio.exe`.
The setup does not bundle FFmpeg. Users must install FFmpeg 8 or later separately
for preview, recording, and streaming. If Partner Center asks for silent install
arguments, use `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-`.

For Microsoft Store submission, sign the installer with a valid Authenticode
code-signing certificate trusted for your publisher identity. Install the
certificate, including its private key, in the current user's Personal
certificate store, then pass its thumbprint to the build script:

```powershell
.\VortexDQStudio\Installer\BuildStoreInstaller.ps1 -CertificateThumbprint <thumbprint>
```

The script signs with SHA-256, adds a trusted timestamp, and verifies the
signature. Without a thumbprint it builds an unsigned installer for local
testing only, and reports that it is not ready for Store submission. Never
commit or share the certificate's private key.

The Git repository uses SHA-256 object IDs. `Directory.Build.props` turns off
SourceLink, which cannot read them; without it every build fails with "not a
valid commit hash".

Publisher build settings (public identifiers, never secrets) are passed at build
time; see [docs/ACCOUNTS.md](docs/ACCOUNTS.md):

```powershell
dotnet build .\VortexDQStudio\VortexDQStudio.csproj -c Release -p:VortexDQAccountServiceUrl=https://accounts.example.com -p:VortexDQGoogleClientId=<id> -p:VortexDQTwitchClientId=<id>
```

## How the media engine works

One production engine (`VortexDQStudio.Core/Production`) feeds the Studio
preview, local recording and every streaming destination:

- **Sources open once.** The webcam, microphone and each guest feed run in their
  own long-lived FFmpeg processes for the whole session, with automatic
  reconnects and health reporting. Starting or stopping an output, changing the
  scene or switching shots never reopens a device.
- **One composer.** A single composer process captures the desktop (DXGI Desktop
  Duplication on the selected monitor, GDI otherwise) and composes the program:
  scene layers, camera, guests, text, timers and chat overlay. Camera and guest
  frames reach it through named pipes; the app mixes audio (with per-channel
  gain, mute and voice-activity detection) and sends the mix through another pipe.
- **Preview, encodes and outputs are separate.** The composer writes raw BGRA
  frames for the preview and one H.264/AAC encode per profile (stream, and
  recording when it needs different settings) into program buses. Each output
  (every destination and the recorder) is its own remux process with its own
  queue, so it starts, stops, reconnects or fails without touching the preview
  or the other outputs.
- **Make before break.** A scene or shot change starts a new composer while the
  old one keeps running; outputs switch at the new encoder's first keyframe with
  continuous timestamps, so destinations and recordings are never interrupted.

Measurements, before/after comparisons and the benchmark harness are in
[docs/PERFORMANCE-REPORT.md](docs/PERFORMANCE-REPORT.md).

## Studio

**Studio** shows the live preview with the main controls: Start/Stop preview,
Go live / End stream, Record, camera and microphone, Take a break, Edit layout,
Chat and Invite guests. The sidebar holds:

- **Scenes**: select, create, duplicate, rename and delete scenes directly in
  the Studio (there is no separate scene manager). Selecting a scene by hand
  takes manual control from the AutoDirector until you resume it.
- **AutoDirector**: on/off, style, what it is showing and why.
- **Guests**: each guest's connection state, audio level, frame rate and a
  break toggle.
- **Audio** meters and **Outputs**, with a Stop button for each destination.

Recording can start and stop while you are live, and live streaming can start
while recording. When the recording and stream settings match, the recording
reuses the stream's encode instead of encoding twice. Optional: start recording
automatically when you go live.

## AI AutoDirector

The AutoDirector picks shots for every connected guest, up to 32 creator slots (host, speaker,
two-person conversation, everyone in a grid, a guest's shared screen, or a
scene) from who is speaking, who is connected, guest priorities and timing
rules (minimum shot length, cooldowns, switch limits). Standard settings are
**Automatic on/off**, **Calm / Balanced / Active**, guest priority
(**Automatic / Host priority / Equal priority**) and manual override. The
weights, timers, fallback scene and decision log are under Advanced Settings.
If guests drop, it falls back to the host or the fallback scene.

Every shot change is a cut on the next keyframe; the stream never reconnects.
Animated transitions (and a Smooth/Instant choice) are not implemented yet.

## Settings

Settings has Standard categories (**General, Video, Audio, Streaming,
Recording, Guests, AutoDirector, Accounts**) and a separate **Advanced
Settings** area that is hidden until you open it. Search covers both levels and
opens Advanced Settings when a match lives there. Quality presets (**Low,
Balanced, High, Best**) map to real resolution, frame rate, bitrate and
recording quality values; choosing values by hand shows **Custom**. Settings are
never lowered silently. Older configuration files are migrated automatically,
and the previous file is kept as `config.json.v<version>.bak`.

## Guests and feeds

Guests send camera and audio (and optionally a second screen-share feed) over
SRT. Configure them under **Settings › Guests**. Each guest has an independent
identity, state, feed, health and priority. Ask your server administrator for
the DNS-only SRT hostname and port; Cloudflare-proxied hostnames do not carry SRT.
Use a token-free URL such as:

```text
srt://media.example.net:8890?mode=caller&streamid=read:show42-alice:any
```

Enter the read token in the separate secret field. The URL and stream name are
saved in `config.json`; the token is kept in Windows Credential Manager. MediaMTX
read tokens can be reused across feeds only when the server has granted the token
access to each stream (for example, a read-only `show42-` prefix). Publish tokens
must never be used in a reader. Legacy encrypted SRT feeds are still supported;
their passphrases stay in Windows Credential Manager.

## Streaming

Open **Settings › Streaming**. Choose **SRT · MediaMTX** (host, port, stream
name and publish-only token from your server administrator) or **RTMP/RTMPS**
(server URL and stream key, or a complete publish URL from the platform's
dashboard). Add more destinations to send one shared encode to several platforms
at once. Each destination runs independently: stopping or losing one never
affects the others. Rejected stream keys, unreachable servers and TLS problems
are reported in plain language, and a destination stops retrying when the key
is clearly wrong.

Destination URLs, keys and tokens are stored in Windows Credential Manager, never
in `config.json`, and are redacted from every log and diagnostic. While a
destination is live, its publish URL is an argument of that destination's FFmpeg
process, where local process-inspection tools running as the same Windows user
could see it. Use a dedicated stream key and rotate it after testing.

Use `srt.vortexdq.com` on UDP port `8890` for the MediaMTX SRT publish endpoint.
Create one publish token per stream name, with a short expiry and the `publish`
scope (the server operator's token issuer provisions them); the host reads guests
with read-only tokens. This app does not mint SRT tokens.

## Accounts

- **VortexDQ account** (optional): create an account, verify the email with a
  six-digit code, sign in, reset the password, sign out on this device or on all
  devices, or continue with Google. It needs the VortexDQ account service
  (`VortexDQStudio.AccountServer`); see [docs/ACCOUNTS.md](docs/ACCOUNTS.md).
- **YouTube** and **Twitch** are authorized separately from the VortexDQ account,
  each with only the permissions it needs, using the app's own OAuth client IDs
  (PKCE, loopback redirect, no client secret in the app). Signing in to VortexDQ
  never grants access to YouTube.

All refresh tokens are kept in Windows Credential Manager.

## Remote relay and invitations

Remote control uses an outbound, TLS-validated WebSocket connection to
`wss://status.vortexdq.com/relay`. The token's signed claims determine the
client ID, room and scopes. The client verifies the welcome message against its
configured identity and shows an explicit state: Disconnected, Connecting,
Connected, Reconnecting or Failed. It reconnects with backoff and stops with a
clear reason when the token is rejected, expired or issued for another client ID.

**A relay token must be issued and signed by the relay operator for this
device's client ID; it cannot be generated in the app.** Open **Invites &
Guests**, copy the client ID (or **Copy relay access request**) to the relay
administrator, paste the token you receive and select **Connect to Relay**. The
token is saved in Windows Credential Manager only after the relay accepts it.
Then **Generate & copy invite** and send the code privately to your guest; each
guest needs their own relay-issued token for the same room. Approving a guest's
request links them to a guest slot.

For a creator or another client, the Python tools can store a token and connect:

```powershell
python -m autodirector relay-token --client-id studio-A
python -m autodirector relay-connect --name "Creator Alpha" --role encoder --target studio-A
```

Precedence is CLI arguments, then environment (`VORTEXDQ_RELAY_URL`,
`VORTEXDQ_CLIENT_ID`, `VORTEXDQ_TARGET_CLIENT_ID`, `VORTEXDQ_RELAY_TOKEN`), then
`config.json` (`remote_sessions`). The relay carries JSON control and signaling
only; guest audio and video use SRT. The relay service has no token-minting API.

## Verification status

The automated tests (`VortexDQStudio.Tests`) cover the program bus and timestamp
re-timing, composer arguments and scenes, multi-guest production with three
local SRT guests (drop and reconnect, director switching, broadcast plus
recording), independent destinations against local RTMP servers, failure
classification and key redaction, the AutoDirector, the relay client against a
scripted socket, and the account service end to end (including Google sign-in
against a local fake). They use local fakes and local FFmpeg sinks: they do not
connect to `status.vortexdq.com`, a real streaming platform, Google or Twitch.
Test with a short-lived key or token before relying on a live production.
