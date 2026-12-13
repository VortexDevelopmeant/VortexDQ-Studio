<#
.SYNOPSIS
  Builds the VortexDQ Studio Windows installer end to end.

.DESCRIPTION
  Publishes the app fully self-contained (its own .NET and Windows App Runtime, so the installed
  app needs no separate runtime), lays out the installer payload, and compiles the Inno Setup
  installer. FFmpeg is NOT bundled; the installer downloads the pinned, checksum-verified build
  during installation (and the app downloads it on first launch if that was skipped).

  Code signing is optional. Without a certificate the installer still works, but Windows SmartScreen
  shows a warning until it is signed. Pass -CertificatePath (a .pfx) and -CertificatePassword, or
  -Thumbprint (a certificate already in your store, e.g. a hardware token), to sign the app and the
  installer.

.EXAMPLE
  .\build-installer.ps1 -Version 1.0.0.0
  .\build-installer.ps1 -Version 1.2.0.0 -CertificatePath C:\keys\vortexdq.pfx -CertificatePassword (Read-Host -AsSecureString)
#>
[CmdletBinding()]
param(
    [string]$Version = "1.0.0.0",
    [ValidateSet("x64", "x86", "arm64")]
    [string]$Architecture = "x64",
    [string]$Configuration = "Release",
    [string]$CertificatePath,
    [System.Security.SecureString]$CertificatePassword,
    [string]$Thumbprint,
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$installerDir = $PSScriptRoot
$appProject = Join-Path $installerDir "..\VortexDQStudio.csproj" | Resolve-Path
$appDir = Split-Path $appProject
$repoRoot = Resolve-Path (Join-Path $installerDir "..\..")
$targetFramework = "net10.0-windows10.0.26100.0"
$runtime = "win-$Architecture"
$publishDir = Join-Path $appDir "bin\$Configuration\$targetFramework\$runtime\publish"
$payloadDir = Join-Path $appDir "bin\$Configuration\InstallerPayload"

function Find-Tool([string]$name, [string[]]$candidates) {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($c in $candidates) { if (Test-Path $c) { return $c } }
    return $null
}

$iscc = Find-Tool "ISCC.exe" @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe")
if (-not $iscc) {
    throw "Inno Setup 6 (ISCC.exe) was not found. Install it:  winget install JRSoftware.InnoSetup"
}

# 1. Publish fully self-contained (uses the win-$Architecture publish profile).
# IMPORTANT: always publish CLEAN. An incremental self-contained WinUI publish can leave a stale
# resources.pri / mismatched Microsoft.UI.Xaml assets in obj, which makes the installed app crash
# at launch with 0xC000027B (a WinUI stowed exception) on some machines and not others. Deleting
# obj and the publish output before publishing forces those assets to be regenerated every time.
if (-not $SkipPublish) {
    Write-Host "Cleaning previous build output (for a deterministic publish)…" -ForegroundColor Cyan
    $objDir = Join-Path $appDir "obj"
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    if (Test-Path $objDir) { Remove-Item $objDir -Recurse -Force }

    Write-Host "Publishing $runtime (self-contained)…" -ForegroundColor Cyan
    dotnet publish $appProject -c $Configuration -p:PublishProfile=$runtime -p:Version=$Version
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }
}
if (-not (Test-Path (Join-Path $publishDir "VortexDQStudio.exe"))) {
    throw "Publish output not found at $publishDir."
}

# 1b. Smoke-test the published build: launch it and confirm it shows a window instead of crashing.
# This catches the 0xC000027B class of startup failure before it can be packaged into an installer.
if (-not $SkipPublish) {
    Write-Host "Smoke-testing the published build…" -ForegroundColor Cyan
    $smokeExe = Join-Path $publishDir "VortexDQStudio.exe"
    $proc = Start-Process $smokeExe -PassThru
    $handle = [IntPtr]::Zero
    for ($i = 0; $i -lt 40 -and $handle -eq [IntPtr]::Zero; $i++) {
        Start-Sleep -Milliseconds 500
        $proc.Refresh()
        if ($proc.HasExited) { break }
        $handle = $proc.MainWindowHandle
    }
    if ($proc.HasExited) {
        throw "Smoke test FAILED: the published app exited (0x{0:X8}) before showing a window. Do not ship this build." -f ([uint32]$proc.ExitCode)
    }
    if ($handle -eq [IntPtr]::Zero) {
        $proc | Stop-Process -Force -ErrorAction SilentlyContinue
        throw "Smoke test FAILED: the published app did not show a window within 20s. Do not ship this build."
    }
    $proc.CloseMainWindow() | Out-Null
    Start-Sleep -Seconds 1
    $proc | Stop-Process -Force -ErrorAction SilentlyContinue
    Write-Host "Smoke test passed (window shown)." -ForegroundColor Green
}

# 2. Lay out a clean payload (no debug symbols or packaging leftovers).
Write-Host "Laying out installer payload…" -ForegroundColor Cyan
if (Test-Path $payloadDir) { Remove-Item $payloadDir -Recurse -Force }
New-Item -ItemType Directory -Path $payloadDir | Out-Null
Copy-Item (Join-Path $publishDir "*") $payloadDir -Recurse -Force
Get-ChildItem $payloadDir -Recurse -Include *.pdb, *.appxrecipe, AppxManifest.xml -ErrorAction SilentlyContinue |
    Remove-Item -Force -ErrorAction SilentlyContinue

# 3. Optional code signing of the app executable before packaging.
function Invoke-Sign([string]$file) {
    $signtool = Find-Tool "signtool.exe" @(
        (Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
            Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName))
    if (-not $signtool) { throw "signtool.exe not found. Install the Windows SDK to sign." }
    $args = @("sign", "/fd", "sha256", "/tr", $TimestampUrl, "/td", "sha256")
    if ($Thumbprint) { $args += @("/sha1", $Thumbprint) }
    elseif ($CertificatePath) {
        $args += @("/f", $CertificatePath)
        if ($CertificatePassword) {
            $plain = [Runtime.InteropServices.Marshal]::PtrToStringAuto(
                [Runtime.InteropServices.Marshal]::SecureStringToBSTR($CertificatePassword))
            $args += @("/p", $plain)
        }
    }
    $args += $file
    & $signtool @args
    if ($LASTEXITCODE -ne 0) { throw "Signing failed for $file." }
}

$willSign = $Thumbprint -or $CertificatePath
if ($willSign) {
    Write-Host "Signing the application executable…" -ForegroundColor Cyan
    Invoke-Sign (Join-Path $payloadDir "VortexDQStudio.exe")
}

# 4. Compile the installer.
Write-Host "Building the installer…" -ForegroundColor Cyan
& $iscc "/DAppVersion=$Version" "/DPayloadDir=$payloadDir" (Join-Path $installerDir "VortexDQStudio.iss")
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }

$setup = Join-Path $appDir "bin\$Configuration\StoreInstaller\VortexDQStudioSetup-$Version-$Architecture.exe"
if (-not (Test-Path $setup)) { throw "Installer not found at $setup." }

# 5. Optional code signing of the installer itself (this is the file users run).
if ($willSign) {
    Write-Host "Signing the installer…" -ForegroundColor Cyan
    Invoke-Sign $setup
} else {
    Write-Warning "The installer is NOT signed. Windows SmartScreen will warn users until it is signed with a code-signing certificate."
}

Write-Host ""
Write-Host "Done:" -ForegroundColor Green
Write-Host "  $setup"
