param(
    [string]$CertificateThumbprint
)

$ErrorActionPreference = 'Stop'

$projectDirectory = Split-Path -Parent $PSScriptRoot
$projectFile = Join-Path $projectDirectory 'VortexDQStudio.csproj'
$manifestFile = Join-Path $projectDirectory 'Package.appxmanifest'
$installerScript = Join-Path $PSScriptRoot 'VortexDQStudio.iss'
$brandAssetsScript = Join-Path $PSScriptRoot 'UpdateBrandAssets.ps1'
$payloadDirectory = Join-Path $projectDirectory 'bin\Release\InstallerPayload'
$outputDirectory = Join-Path $projectDirectory 'bin\Release\StoreInstaller'

$manifest = [xml](Get-Content -LiteralPath $manifestFile -Raw)
$appVersion = $manifest.Package.Identity.Version
if ($appVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "Package.appxmanifest has an invalid four-part version: $appVersion"
}

$compiler = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
if (-not $compiler) {
    $compilerCandidates = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    )
    $compiler = $compilerCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $compiler) {
    throw 'Inno Setup 6 is required. Install it with: winget install --id JRSoftware.InnoSetup'
}

& $brandAssetsScript
if (-not $?) {
    throw 'Brand asset generation failed.'
}

$publishArguments = @(
    'publish'
    $projectFile
    '-c', 'Release'
    '-r', 'win-x64'
    '--self-contained', 'true'
    '-p:WindowsPackageType=None'
    '-p:WindowsAppSDKSelfContained=true'
    '-p:WindowsAppSDKBootstrapInitialize=false'
    '-p:PublishSingleFile=false'
    # Stamp the release version into the app itself: the auto-updater compares the feed's version
    # with this, so an unstamped build (1.0.0.0) would be offered the same update forever.
    "-p:Version=$appVersion"
    "-p:AssemblyVersion=$appVersion"
    "-p:FileVersion=$appVersion"
    "-p:PublishDir=$payloadDirectory\"
)
# Publisher OAuth clients come from the environment (GitHub Actions secrets), never from the repo.
foreach ($pair in @(
        @('VORTEXDQ_GOOGLE_CLIENT_ID', 'VortexDQGoogleClientId'),
        @('VORTEXDQ_GOOGLE_CLIENT_SECRET', 'VortexDQGoogleClientSecret'),
        @('VORTEXDQ_TWITCH_CLIENT_ID', 'VortexDQTwitchClientId'))) {
    $value = [Environment]::GetEnvironmentVariable($pair[0])
    if (-not [string]::IsNullOrWhiteSpace($value)) {
        $publishArguments += "-p:$($pair[1])=$($value.Trim())"
    }
}

& dotnet @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$applicationExecutable = Join-Path $payloadDirectory 'VortexDQStudio.exe'
if (-not (Test-Path -LiteralPath $applicationExecutable)) {
    throw "Published application executable is missing: $applicationExecutable"
}

$compileArguments = @(
    "/DAppVersion=$appVersion"
    "/DPayloadDir=$payloadDirectory"
    $installerScript
)
$compileOutput = @(& $compiler @compileArguments 2>&1)
$compileExitCode = $LASTEXITCODE
if ($compileExitCode -ne 0) {
    $compileOutput | Select-Object -Last 40 | ForEach-Object { Write-Output $_ }
    throw "Inno Setup compilation failed with exit code $compileExitCode."
}
$compileOutput |
    Where-Object { $_.ToString() -match 'Warning:|Successful compile|Resulting Setup program filename' } |
    ForEach-Object { Write-Output $_ }

$installerFile = Join-Path $outputDirectory "VortexDQStudioSetup-$appVersion-x64.exe"
if (-not (Test-Path -LiteralPath $installerFile)) {
    throw "Installer output was not created: $installerFile"
}

if (-not [string]::IsNullOrWhiteSpace($CertificateThumbprint)) {
    $normalizedThumbprint = $CertificateThumbprint -replace '\s', ''
    $certificate = Get-Item -LiteralPath "Cert:\CurrentUser\My\$normalizedThumbprint" -ErrorAction SilentlyContinue
    if (-not $certificate) {
        throw "No certificate with thumbprint $normalizedThumbprint was found in the current user's Personal certificate store."
    }
    $now = Get-Date
    $hasCodeSigningUsage = @(
        $certificate.EnhancedKeyUsageList |
            Where-Object { $_.ObjectId.Value -eq '1.3.6.1.5.5.7.3.3' }
    ).Count -gt 0
    if (-not $certificate.HasPrivateKey -or $certificate.NotBefore -gt $now -or $certificate.NotAfter -le $now -or -not $hasCodeSigningUsage) {
        throw 'The selected certificate must be currently valid, include its private key, and allow Code Signing.'
    }

    $signTool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
    if (-not $signTool) {
        $windowsKitsPath = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
        $signTool = Get-ChildItem -LiteralPath $windowsKitsPath -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.Directory.Name -eq 'x64' } |
            Sort-Object { [version]$_.Directory.Parent.Name } -Descending |
            Select-Object -ExpandProperty FullName -First 1
    }
    if (-not $signTool) {
        throw 'SignTool was not found. Install the Windows 10/11 SDK signing tools.'
    }

    & $signTool sign /sha1 $normalizedThumbprint /s My /fd SHA256 /tr 'http://timestamp.digicert.com' /td SHA256 /v $installerFile
    if ($LASTEXITCODE -ne 0) {
        throw "SignTool failed with exit code $LASTEXITCODE."
    }
    & $signTool verify /pa /v $installerFile
    if ($LASTEXITCODE -ne 0) {
        throw "Authenticode verification failed with exit code $LASTEXITCODE."
    }
} else {
    Write-Warning 'Installer is unsigned and is not ready for Microsoft Store submission. Supply a trusted code-signing certificate thumbprint.'
}

Write-Output "Application executable bundled in setup: $applicationExecutable"
Write-Output "Installer created: $installerFile"
