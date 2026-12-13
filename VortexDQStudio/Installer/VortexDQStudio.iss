; VortexDQ Studio installer (Inno Setup 6.1+).
; Per-user install (no administrator rights), branded, with Start Menu and desktop shortcuts.
; FFmpeg is downloaded during installation (verified by SHA-256) and unpacked next to the app,
; so the user never configures anything. If the download is skipped or fails, the app fetches the
; same build itself on first launch.

#ifndef AppVersion
  #define AppVersion "1.0.0.0"
#endif

#ifndef PayloadDir
  #define PayloadDir "..\bin\Release\InstallerPayload"
#endif

#define AppName "VortexDQ Studio"
#define AppPublisher "VortexDQ"
#define AppUrl "https://vortexdq.com"

; Pinned FFmpeg build (keep in step with VortexDQStudio.Core\Services\FfmpegInstaller.cs).
#define FfmpegUrl "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip"
#define FfmpegSha256 "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd"

[Setup]
AppId={{7d746a19-6c38-4c52-87cd-edf2bac3439e}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}
AppUpdatesURL={#AppUrl}/projects/studio/
AppComments=Live streaming studio with capture, scenes, recording and multi-platform broadcasting.
AppContact={#AppUrl}
VersionInfoVersion={#AppVersion}
VersionInfoCompany={#AppPublisher}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup
DefaultDirName={localappdata}\Programs\VortexDQ Studio
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableWelcomePage=no
PrivilegesRequired=lowest
MinVersion=10.0.17763
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\VortexDQStudio.exe
UninstallDisplayName={#AppName}
SetupIconFile=..\Assets\AppIcon.ico
WizardImageFile=WizardBanner.bmp
WizardSmallImageFile=WizardSmall.bmp
WizardImageStretch=no
OutputDir=..\bin\Release\StoreInstaller
OutputBaseFilename=VortexDQStudioSetup-{#AppVersion}-x64
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; Only one copy of setup at a time, and replace a running app cleanly on an upgrade.
SetupMutex=VortexDQStudioSetup
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,*.appxrecipe,AppxManifest.xml"

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\VortexDQStudio.exe"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\VortexDQStudio.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\VortexDQStudio.exe"; Description: "Launch {#AppName}"; Flags: postinstall nowait skipifsilent

[Code]
var
  DownloadPage: TDownloadWizardPage;
  FfmpegDownloaded: Boolean;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage('Preparing the streaming engine',
    'VortexDQ Studio is downloading FFmpeg, which it uses for capture, recording and streaming.', nil);
  FfmpegDownloaded := False;
end;

function OnDownloadProgress(const Url, FileName: String; const Progress, ProgressMax: Int64): Boolean;
begin
  Result := True;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpReady then
  begin
    DownloadPage.Clear;
    DownloadPage.Add('{#FfmpegUrl}', 'ffmpeg.zip', '{#FfmpegSha256}');
    DownloadPage.Show;
    try
      try
        DownloadPage.Download;
        FfmpegDownloaded := True;
      except
        // No internet, or the file did not match its checksum: install anyway. The app
        // downloads FFmpeg itself on first launch.
        if DownloadPage.AbortedByUser then
          Log('FFmpeg download cancelled by user.')
        else
          Log('FFmpeg download failed: ' + GetExceptionMessage);
        FfmpegDownloaded := False;
      end;
    finally
      DownloadPage.Hide;
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  ZipPath: String;
begin
  if (CurStep = ssPostInstall) and FfmpegDownloaded then
  begin
    ZipPath := ExpandConstant('{tmp}\ffmpeg.zip');
    // Unpack with PowerShell's Expand-Archive (present on Windows 10+). The app looks for
    // ffmpeg.exe under {app}\ffmpeg, including the versioned subfolder the archive unpacks to.
    if Exec('powershell.exe',
         '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "Expand-Archive -LiteralPath ''' +
           ZipPath + ''' -DestinationPath ''' + ExpandConstant('{app}\ffmpeg') + ''' -Force"',
         '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      if ResultCode <> 0 then
        Log('Expand-Archive returned exit code ' + IntToStr(ResultCode) + '; the app will download FFmpeg on first launch.');
    end
    else
      Log('Could not start PowerShell to unpack FFmpeg; the app will download it on first launch.');
  end;
end;

[UninstallDelete]
Type: filesandordirs; Name: "{app}\ffmpeg"
