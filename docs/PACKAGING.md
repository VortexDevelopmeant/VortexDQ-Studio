# Packaging and distribution

VortexDQ Studio ships as a per-user Windows installer that needs no administrator rights and no
manual configuration. This document covers building it, FFmpeg, code signing, and updates.

## What the installer does

- Installs to `%LOCALAPPDATA%\Programs\VortexDQ Studio` (per-user; no UAC prompt).
- Creates a Start Menu shortcut, and a desktop shortcut (checked by default).
- Downloads FFmpeg during installation and unpacks it into the app folder (see below).
- Replaces a running copy cleanly when installing a newer version over an older one.
- User data (settings, event history) lives in `%LOCALAPPDATA%\VortexDQ` and is never touched by
  install or uninstall.

The app is published **fully self-contained**: it carries its own .NET runtime and the Windows App
Runtime (`WindowsAppSDKSelfContained`), so the installed app runs on a clean Windows 10/11 machine
with nothing else installed. This is set in the publish profiles
(`VortexDQStudio/Properties/PublishProfiles/win-*.pubxml`); normal `dotnet build` / `winapp run`
development is unaffected.

## FFmpeg (no manual setup)

FFmpeg does all capture, encoding and streaming. It is delivered automatically, never installed by
hand:

1. **During installation** the installer downloads a pinned build and verifies its SHA-256, then
   unpacks it into `{app}\ffmpeg`.
2. **On first launch**, if FFmpeg is still missing (for example there was no internet during
   installation), the app downloads the same verified build into `%LOCALAPPDATA%\VortexDQ\ffmpeg`,
   showing progress on the startup screen.
3. The app also still finds an FFmpeg already on `PATH` or installed via WinGet.

The pinned version lives in **two places that must stay in step**:

- `VortexDQStudio.Core/Services/FfmpegInstaller.cs` (`DownloadUrl`, `Sha256`, `DownloadSize`)
- `VortexDQStudio/Installer/VortexDQStudio.iss` (`FfmpegUrl`, `FfmpegSha256`)

Current pin: **FFmpeg 9.1** (Gyan "essentials" build), from the immutable GitHub release
`GyanD/codexffmpeg`. To update it: change the URL + SHA-256 in both files. Compute the hash with
`Get-FileHash <file> -Algorithm SHA256`.

FFmpeg is GPL-licensed. Redistributing it (as this installer does) carries the GPL's obligations;
keep the FFmpeg `LICENSE`/`README` that ship inside the unpacked `ffmpeg` folder, and make the
corresponding source offer that the Gyan build documents.

## Building the installer

Prerequisites: the .NET 10 SDK and Inno Setup 6.1+.

```powershell
winget install JRSoftware.InnoSetup
.\VortexDQStudio\Installer\build-installer.ps1 -Version 1.0.0.0
```

The result is `VortexDQStudio\bin\Release\StoreInstaller\VortexDQStudioSetup-<version>-x64.exe`.
The script publishes self-contained, lays out the payload (dropping `.pdb` and packaging
leftovers), and compiles the installer.

## Code signing (recommended before distribution)

Without a code-signing certificate, Windows SmartScreen warns users and some antivirus is wary. The
installer and app are built sign-ready; signing is one flag away:

```powershell
# From a .pfx file:
.\VortexDQStudio\Installer\build-installer.ps1 -Version 1.0.0.0 `
  -CertificatePath C:\keys\vortexdq.pfx -CertificatePassword (Read-Host -AsSecureString)

# From a certificate already in your store or on a hardware token (by thumbprint):
.\VortexDQStudio\Installer\build-installer.ps1 -Version 1.0.0.0 -Thumbprint <sha1-thumbprint>
```

The script signs both the app executable and the installer, with a timestamp (so signatures stay
valid after the certificate expires). Use an OV or EV certificate from a recognized CA; EV builds
SmartScreen reputation fastest. No "suspicious" packing/obfuscation is used, which keeps antivirus
false positives low.

## Updates

- **In place:** running a newer installer upgrades the existing install (same `AppId`), closing a
  running copy first and keeping user data. This is the supported update path today.
- **In-app auto-update** is implemented (`VortexDQStudio.Core/Updates`): it checks a signed feed,
  verifies size + SHA-256, stages the new version and applies it on the next launch (the app handles
  `--apply-update` at startup). It is **inactive until you host a feed and build the app with the
  feed URL and your update-signing public key**, because every update must be signed with your
  private key. Wire those in when you have signing infrastructure.

## Clean-machine test checklist

Run on a fresh Windows 10/11 VM with nothing installed (not the dev machine):

- [ ] Installer runs without administrator rights; no runtime prompts (.NET / Windows App Runtime).
- [ ] Start Menu and desktop shortcuts are created and launch the app.
- [ ] First launch: FFmpeg downloads (or was installed by setup); preview starts.
- [ ] Create an account, verify by email, and sign in on vortexdq.com; close and reopen — still
      signed in (no second sign-in).
- [ ] Install a newer-versioned installer over the top: it upgrades, keeps settings, relaunches.
- [ ] Uninstall removes the app and `{app}\ffmpeg`, and leaves `%LOCALAPPDATA%\VortexDQ` (user data).
