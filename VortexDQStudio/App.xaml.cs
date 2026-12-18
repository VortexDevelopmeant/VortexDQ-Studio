using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using VortexDQStudio.Models;
using VortexDQStudio.Services;
using VortexDQStudio.Updates;
using YamlDotNet.Core;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace VortexDQStudio;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// The main application window. Use <c>App.Window</c> from any class that needs
    /// the window reference (for dialogs, pickers, interop, etc.).
    /// </summary>
    public static Window Window { get; private set; } = null!;

    /// <summary>
    /// The UI thread dispatcher. Use <c>App.DispatcherQueue</c> to marshal calls
    /// to the UI thread. Fully qualified to avoid CS0104 ambiguity with
    /// <see cref="Windows.System.DispatcherQueue"/>.
    /// </summary>
    public static Microsoft.UI.Dispatching.DispatcherQueue DispatcherQueue { get; private set; } = null!;

    public static StudioConfiguration? Configuration { get; private set; }

    public static ConfigurationStore? ConfigurationStore { get; private set; }

    public static EventStore? EventStore { get; private set; }

    public static WindowsCredentialStore Credentials { get; } = new();

    /// <summary>
    /// The one production system: capture and composition shared by the Studio preview,
    /// recording and every publishing destination. Null until FFmpeg and the configuration load.
    /// </summary>
    public static VortexDQStudio.Studio.ProductionController? Production { get; private set; }

    public static RelayInvitationCoordinator RelayInvitations { get; } = new();

    public static BroadcastChatOverlayService ChatOverlay { get; } = new();

    public static YouTubeLiveChatService YouTubeChat { get; } = new(Credentials);

    public static YouTubeLiveBroadcastService YouTubeLiveBroadcast { get; } = new(Credentials);

    public static TwitchStreamingService TwitchStreaming { get; } = new(Credentials);

    /// <summary>The one-click VortexDQ account login (OAuth "Allow" on vortexdq.com; stays signed in).</summary>
    public static VortexDQ.Studio.Auth.VortexDQLogin Login { get; } = new();

    /// <summary>Guest side: sends this computer's camera to a host that approved us.</summary>
    public static GuestCameraPublisher GuestCamera { get; } = new();

    /// <summary>
    /// Connects relay approvals to media. Host: on approval, get SRT credentials from the
    /// VortexDQ account service, send the guest its publish credential over the relay, and put
    /// the guest's camera on the show. Guest: on a grant from our host, start sending our camera.
    /// </summary>
    private static void ConfigureGuestMedia()
    {
        RelayInvitations.GuestMediaProvider = async (request, cancellationToken) =>
        {
            var account = Login.IsSignedIn
                ? Login
                : throw new InvalidOperationException("Sign in to your VortexDQ account so guests' cameras can be connected.");
            var stream = "g-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(request.ClientId)))[..16].ToLowerInvariant();
            var media = await account.GetMediaCredentialsAsync([(stream, "publish"), (stream, "read")], cancellationToken);
            var publish = media.Credentials.First(credential => credential.Action == "publish");
            var read = media.Credentials.First(credential => credential.Action == "read");
            var readUrl = $"srt://{media.SrtHost}:{media.SrtPort}?mode=caller&latency=500000&streamid={Uri.EscapeDataString($"read:{read.Name}:any:{read.Token}")}";
            return new GuestMediaGrant(request.ClientId, request.DisplayName, media.SrtHost, media.SrtPort, publish.Name, publish.Token, readUrl);
        };

        RelayInvitations.GuestMediaReady += grant =>
        {
            if (Production is { } production)
            {
                _ = production.AddLiveGuestAsync(grant).ContinueWith(
                    task => WriteDebugLog($"guest {grant.DisplayName} could not be added: {task.Exception?.GetBaseException().Message}"),
                    TaskContinuationOptions.OnlyOnFaulted);
            }
        };

        RelayInvitations.MediaGrantReceived += async grant =>
        {
            LastGuestGrant = grant;
            WriteDebugLog("guest: approved by the host; starting to send");
            _ = RelayInvitations.ReportToHostAsync("starting", $"Approved. Starting to send (app {CurrentVersion}).");
            await StartGuestSendingAsync(GuestShareChoice);
        };

        // Host side: what an approved guest reports about its own sending.
        RelayInvitations.GuestStatusReported += (clientId, state, detail) =>
        {
            WriteDebugLog($"guest {clientId} reports {state}: {detail}");
            GuestReports[clientId] = (state, detail, DateTimeOffset.UtcNow);
            DispatcherQueue?.TryEnqueue(() => GuestReportsChanged?.Invoke());
        };
        GuestCamera.StateChanged += (state, detail) =>
        {
            WriteDebugLog($"guest camera {state}: {detail}");
            if (DebugMode && GuestCamera.LastDiagnostics.Length > 0 && state is "reconnecting" or "error")
            {
                WriteDebugLog($"guest camera ffmpeg: {GuestCamera.LastDiagnostics}");
            }

            GuestCameraState = (state, detail);
            DispatcherQueue?.TryEnqueue(() => GuestCameraStateChanged?.Invoke(state, detail));
            // Tell the host too, so a failure here shows on the host's Guests card.
            var report = state is "reconnecting" or "error" && GuestCamera.LastDiagnostics.Length > 0
                ? $"{detail} | {GuestCameraPublisher.Redact(GuestCamera.LastDiagnostics)}"
                : GuestCameraPublisher.Redact(detail);
            _ = RelayInvitations.ReportToHostAsync(state, report);
        };

        // Guest side: the host removed us. Host side: a guest left or was removed.
        RelayInvitations.RemovedByHost += async _ =>
        {
            LastGuestGrant = null;
            await GuestCamera.EndAsync();
        };
        RelayInvitations.GuestDeparted += (clientId, why) => DispatcherQueue?.TryEnqueue(async () =>
        {
            GuestReports.TryRemove(clientId, out _);
            if (Production is { } production)
            {
                var name = production.LiveGuests.FirstOrDefault(live => live.GuestClientId == clientId)?.DisplayName ?? "A guest";
                await production.RemoveLiveGuestAsync(clientId);
                WriteDebugLog($"guest {why}: {name}");
            }
        });
    }

    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _relayKeepAlive;
    private static int _relayAutoConnecting;
    private static DateTimeOffset _relayDownSince = DateTimeOffset.MaxValue;

    /// <summary>
    /// Keeps a signed-in studio connected to the VortexDQ account relay all the time, so invites
    /// and guests work without pressing Connect. Never touches a guest session or a custom relay.
    /// </summary>
    private static void StartRelayKeepAlive()
    {
        _ = EnsureRelayConnectedAsync();
        _relayKeepAlive = DispatcherQueue.CreateTimer();
        _relayKeepAlive.Interval = TimeSpan.FromSeconds(20);
        _relayKeepAlive.Tick += (_, _) =>
        {
            if (RelayInvitations.IsConnected || RelayInvitations.IsGuestSession)
            {
                _relayDownSince = DateTimeOffset.MaxValue;
                return;
            }

            // The relay client retries by itself after a drop; step in only when it stays down.
            var now = DateTimeOffset.UtcNow;
            if (_relayDownSince == DateTimeOffset.MaxValue)
            {
                _relayDownSince = now;
            }

            if (now - _relayDownSince >= TimeSpan.FromSeconds(40))
            {
                _relayDownSince = now;
                _ = EnsureRelayConnectedAsync();
            }
        };
        _relayKeepAlive.Start();
    }

    /// <summary>Connects to the account relay as this studio when signed in and not already connected.</summary>
    internal static async Task EnsureRelayConnectedAsync()
    {
        var remote = Configuration?.RemoteSessions;
        if (remote is null || !Login.IsSignedIn || RelayInvitations.IsConnected || RelayInvitations.IsGuestSession
            || remote.RelayMode == RemoteSessionConfiguration.CustomRelayMode
            || Interlocked.Exchange(ref _relayAutoConnecting, 1) == 1)
        {
            return;
        }

        try
        {
            if (string.IsNullOrWhiteSpace(remote.ClientId))
            {
                remote.ClientId = $"studio-{Guid.NewGuid():N}";
                ConfigurationStore?.Save(Configuration!);
            }

            var clientId = remote.ClientId;
            await RelayInvitations.ConnectWithCredentialsAsync(remote.RelayEndpoint, clientId,
                cancellation => Login.GetRelayTokenAsync(clientId, cancellation));
            WriteDebugLog("relay: connected automatically");
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or InvalidDataException
            or System.Net.WebSockets.WebSocketException or HttpRequestException or OperationCanceledException
            or ArgumentException or VortexDQ.Studio.Auth.VortexDQAuthException or UnauthorizedAccessException)
        {
            WriteDebugLog($"relay: automatic connection failed: {exception.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _relayAutoConnecting, 0);
        }
    }

    /// <summary>Guest side: the host's latest approval (where to send), kept so switching what is shared can start sending.</summary>
    public static GuestMediaGrant? LastGuestGrant { get; private set; }

    /// <summary>
    /// Guest side: sends to the approving host. Uses the guest's choice, else the selected or first
    /// camera, else the primary screen (a guest without a camera still appears on the show).
    /// </summary>
    internal static async Task StartGuestSendingAsync(GuestShare? choice)
    {
        if (LastGuestGrant is not { } grant || !RelayInvitations.IsGuestSession)
        {
            return;
        }

        var capture = Configuration?.Capture;
        try
        {
            // Saved names can be stale (unplugged) or garbled (saved before 1.0.5.6, when device
            // lists were decoded wrongly), so check them against what is plugged in now.
            CaptureDevices? present = null;
            try
            {
                present = await FfmpegService.ListDirectShowDevicesAsync();
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException
                or FileNotFoundException or System.ComponentModel.Win32Exception)
            {
                WriteDebugLog($"guest: could not list devices: {exception.Message}");
            }

            string? Resolve(string? wanted, IReadOnlyList<string>? available, string kind)
            {
                if (available is null)
                {
                    return string.IsNullOrWhiteSpace(wanted) ? null : wanted;
                }

                var found = FfmpegService.MatchDevice(wanted, available) ?? available.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(wanted) && !string.Equals(found, wanted, StringComparison.Ordinal))
                {
                    WriteDebugLog($"guest: {kind} \"{wanted}\" not found as saved; using \"{found ?? "none"}\"");
                }

                return found;
            }

            var share = choice;
            if (share is not null)
            {
                share = share with
                {
                    WebcamDevice = share.Kind == GuestShareKind.Camera ? Resolve(share.WebcamDevice, present?.Video, "camera") ?? share.WebcamDevice : null,
                    MicrophoneDevice = string.IsNullOrWhiteSpace(share.MicrophoneDevice) ? null : Resolve(share.MicrophoneDevice, present?.Audio, "microphone"),
                };
            }
            else
            {
                var webcam = Resolve(capture?.WebcamDevice, present?.Video, "camera");
                var microphone = Resolve(capture?.MicrophoneDevice, present?.Audio, "microphone");

                share = !string.IsNullOrWhiteSpace(webcam)
                    ? GuestShare.Camera(webcam, microphone)
                    : CaptureDisplayService.GetDisplays().OrderByDescending(display => display.IsPrimary).FirstOrDefault() is { } screen
                        ? GuestShare.ScreenOf(new ScreenCaptureRegion(screen.X, screen.Y, screen.Width, screen.Height), microphone)
                        : null;
                if (share is { Kind: GuestShareKind.Screen })
                {
                    WriteDebugLog("guest: no camera on this computer; sharing the primary screen");
                }
            }

            if (share is null)
            {
                GuestCameraState = ("error", "No camera or screen was found to share. Choose one under What to share.");
                DispatcherQueue?.TryEnqueue(() => GuestCameraStateChanged?.Invoke(GuestCameraState.State, GuestCameraState.Detail));
                _ = RelayInvitations.ReportToHostAsync("error", GuestCameraState.Detail);
                return;
            }

            // The Studio preview holds the camera and microphone; a webcam can only be opened by
            // one program, so release them before sending to the host.
            if (Production is { Engine.IsRunning: true } production)
            {
                await production.StopPreviewAsync();
            }

            if (GuestCamera.IsRunning)
            {
                await GuestCamera.EndAsync();
            }

            GuestCamera.Start(grant.PublishUrl, share, capture?.VideoEncoder ?? "h264_nvenc");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Any failure here (device lookup, screen capture, stopping the preview) must reach the
            // guest's page and the host, never vanish inside the async event handler.
            WriteDebugLog($"guest sending could not start: {exception}");
            GuestCameraState = ("error", $"Sending could not start: {exception.GetType().Name}: {exception.Message}");
            DispatcherQueue?.TryEnqueue(() => GuestCameraStateChanged?.Invoke(GuestCameraState.State, GuestCameraState.Detail));
            _ = RelayInvitations.ReportToHostAsync("error", GuestCameraPublisher.Redact(GuestCameraState.Detail));
        }
    }

    /// <summary>Guest side: what this computer shares with a host (null: the selected camera).</summary>
    public static GuestShare? GuestShareChoice { get; set; }

    /// <summary>Guest side: the last state of sending to the host, for the Invites & Guests page.</summary>
    public static (string State, string Detail) GuestCameraState { get; private set; } = ("stopped", "Not sending to a host.");

    public static event Action<string, string>? GuestCameraStateChanged;

    /// <summary>Host side: the latest report from each approved guest (by guest client ID).</summary>
    public static System.Collections.Concurrent.ConcurrentDictionary<string, (string State, string Detail, DateTimeOffset At)> GuestReports { get; } = new();

    public static event Action? GuestReportsChanged;

    /// <summary>
    /// Debug mode (Settings › Quick fixes): the saved "Debug logging" setting. Adds full FFmpeg and
    /// relay messages to the app log and shows them next to guests.
    /// </summary>
    public static bool DebugMode => Configuration?.Interface.DebugLogging == true;

    // ------------------------------------------------------------------ app updates

    /// <summary>This build's version (set at publish; 1.0.0.0 in local builds).</summary>
    public static System.Version CurrentVersion { get; } =
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v && v != new System.Version(0, 0, 0, 0)
            ? v
            : new System.Version(1, 0, 0, 0);

    /// <summary>A newer release found on the download site, or null.</summary>
    public static VortexDQStudio.Updates.StudioUpdate? PendingUpdate { get; private set; }

    /// <summary>Raised on the UI thread when a newer release is found.</summary>
    public static event Action<VortexDQStudio.Updates.StudioUpdate>? UpdateAvailable;

    /// <summary>Checks the download site for a newer installer. Offline or server errors return null.</summary>
    internal static async Task<VortexDQStudio.Updates.StudioUpdate?> CheckForUpdatesAsync(bool quiet, CancellationToken cancellationToken = default)
    {
        try
        {
            using var checker = new VortexDQStudio.Updates.StudioUpdateChecker(CurrentVersion);
            var update = await checker.CheckAsync(cancellationToken).ConfigureAwait(false);
            if (update is not null)
            {
                PendingUpdate = update;
                DispatcherQueue?.TryEnqueue(() => UpdateAvailable?.Invoke(update));
            }

            return update;
        }
        catch (Exception exception) when (
            exception is System.Net.Http.HttpRequestException or TaskCanceledException
                or InvalidDataException or System.Text.Json.JsonException or ArgumentException)
        {
            WriteDebugLog($"update check failed: {exception.Message}");
            if (!quiet)
            {
                throw;
            }

            return null;
        }
    }

    /// <summary>Downloads and verifies the installer, launches it, and closes the app so it can upgrade.</summary>
    internal static async Task DownloadAndInstallAsync(
        VortexDQStudio.Updates.StudioUpdate update,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var checker = new VortexDQStudio.Updates.StudioUpdateChecker(CurrentVersion);
        var installer = await checker.DownloadAsync(update, progress, cancellationToken).ConfigureAwait(false);
        VortexDQStudio.Updates.StudioUpdateChecker.LaunchInstaller(installer);
        // The installer closes this app and upgrades in place; exit so it can replace the files.
        DispatcherQueue?.TryEnqueue(() => Window?.Close());
    }

    internal static string? StreamingEnginePath { get; private set; }

    internal static string? StreamingEngineError { get; private set; }

    internal static bool StartupCompleted { get; set; }

    public static string? StartupError { get; private set; }

    /// <summary>
    /// The native window handle (HWND). Use for file pickers,
    /// <c>DataTransferManager</c>, and any WinRT interop that requires
    /// <c>InitializeWithWindow</c>.
    /// </summary>
    public static nint WindowHandle =>
        WinRT.Interop.WindowNative.GetWindowHandle(Window);

    /// <summary>
    /// Initializes the singleton application object.
    /// </summary>
    public App()
    {
        // A staged update relaunches this executable from its own folder with --apply-update to
        // copy itself over the installed app once this process exits. Handle it before any UI.
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length > 1 && commandLine[1] == UpdateInstaller.ApplyArgument)
        {
            Environment.Exit(UpdateInstaller.Run(commandLine[1..], LogDirectory));
            return;
        }

        InitializeComponent();
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        Window = new MainWindow();
        DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Window.Activate();
    }

    internal static async Task InitializeWorkspaceAsync(Action<string, string> reportStatus)
    {
        ArgumentNullException.ThrowIfNull(reportStatus);
        reportStatus("Initializing VortexDQ Studio", "Starting your local studio.");
        await Task.Yield();

        reportStatus(
            "Loading user configuration",
            "Loading application settings and moving any legacy credentials into Windows Credential Manager.");
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var configPath = Environment.GetEnvironmentVariable("VORTEXDQ_CONFIG_PATH");
        if (string.IsNullOrWhiteSpace(configPath))
        {
            configPath = Path.Combine(localAppData, "VortexDQ", "config.json");
        }

        try
        {
            await Task.Run(() =>
            {
                ConfigurationStore = new ConfigurationStore(configPath);
                Configuration = ConfigurationStore.Load();
                MigrateEmbeddedFeedPassphrases();
                EventStore = new EventStore(Configuration.GetDatabasePath(ConfigurationStore.Path));
            });
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or InvalidOperationException
                or System.ComponentModel.Win32Exception
                or JsonException
                or YamlException
                or SqliteException)
        {
            StartupError = exception.Message;
        }

        if (Configuration is not null)
        {
            reportStatus("Checking streaming engine", "Locating FFmpeg for preview, recording, and broadcasting.");
            try
            {
                StreamingEnginePath = FfmpegService.FindExecutable();
                if (StreamingEnginePath is null)
                {
                    // No FFmpeg yet (for example no internet during installation): fetch the pinned,
                    // checksum-verified build once so the app needs no manual setup.
                    reportStatus("Preparing the streaming engine", "Downloading FFmpeg (about 120 MB), one time only…");
                    var lastPercent = -1;
                    var progress = new Progress<double>(fraction =>
                    {
                        var percent = (int)(fraction * 100);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            reportStatus("Preparing the streaming engine", $"Downloading FFmpeg… {percent}%");
                        }
                    });
                    StreamingEnginePath = await FfmpegInstaller.EnsureAsync(progress);
                }

                if (StreamingEnginePath is not null)
                {
                    await Task.Run(() => FfmpegService.SupportsDdagrab(StreamingEnginePath));
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException or ArgumentException
                    or HttpRequestException or InvalidDataException or TaskCanceledException)
            {
                StreamingEnginePath = null;
                StreamingEngineError = exception.Message;
            }

            if (StreamingEnginePath is not null)
            {
                Production = new VortexDQStudio.Studio.ProductionController(
                    StreamingEnginePath,
                    () => Configuration!,
                    Credentials.Get,
                    () => ChatOverlay.TextFilePath);
                Production.Engine.EventLogged += entry => WriteDebugLog($"{entry.Severity}: {entry.Message}");
                Production.Director.DecisionLogged += decision =>
                {
                    if (decision.Switched)
                    {
                        WriteDebugLog($"director: {decision.Trigger} -> {decision.Chosen} ({decision.Reason})");
                    }
                };
            }

            ConfigureGuestMedia();
            StartRelayKeepAlive();

            reportStatus(
                StreamingEnginePath is null ? "Streaming engine not found" : "Streaming engine ready",
                StreamingEnginePath is null
                    ? "FFmpeg is not installed or could not be found. The workspace will still open."
                    : "Capture devices are initialized on demand when you start preview or recording.");
        }

        if (Configuration is not null)
        {
        }

        reportStatus(
            "Preparing workspace",
            "Preparing your local workspace. Relay connections remain off until you choose to connect.");
        await Task.Yield();
    }

    internal static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VortexDQ", "logs");

    private static readonly object DebugLogLock = new();

    /// <summary>Appends a line to today's debug log when Debug logging is on (Advanced Settings).</summary>
    internal static void WriteDebugLog(string message)
    {
        if (Configuration?.Interface.DebugLogging != true)
        {
            return;
        }

        try
        {
            lock (DebugLogLock)
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(
                    Path.Combine(LogDirectory, $"studio-{DateTime.Now:yyyyMMdd}.log"),
                    $"{DateTime.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"Debug log could not be written: {exception.Message}");
        }
    }

    private static void MigrateEmbeddedFeedPassphrases()
    {
        const string service = "VortexDQ Studio SRT Feeds";
        var changed = false;
        foreach (var creator in Configuration!.Creators)
        {
            var passphrase = SrtFeedUrlBuilder.ExtractLegacyPassphrase(creator);
            if (passphrase is null)
            {
                continue;
            }

            var existing = Credentials.Get(service, creator.Name);
            if (existing is not null && !string.Equals(existing, passphrase, StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"A conflicting stored SRT passphrase exists for {creator.Name}; resolve it in Stream Sources.");
            }

            Credentials.Set(service, creator.Name, passphrase);
            changed = true;
        }

        if (changed)
        {
            ConfigurationStore!.Save(Configuration!);
        }
    }
}
