using System.Diagnostics;
using VortexDQStudio.Direction;
using VortexDQStudio.Models;
using VortexDQStudio.Production;
using VortexDQStudio.Production.Composition;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Services;

namespace VortexDQStudio.Studio;

/// <summary>Which mode decides the program.</summary>
public enum DirectingMode
{
    /// <summary>The AutoDirector chooses shots from production events.</summary>
    Automatic,

    /// <summary>The host's scene is on air (director off, or the host took manual control).</summary>
    Manual,
}

/// <summary>
/// Connects the Studio to the production: builds engine settings from the configuration,
/// runs the AutoDirector and the guest roster, and applies scene and shot changes to the
/// engine one at a time (latest request wins) so neither the UI nor the director ever waits
/// for media work.
/// </summary>
public sealed class ProductionController : IAsyncDisposable
{
    private readonly Func<StudioConfiguration> _configuration;
    private readonly Func<string, string, string?> _getCredential;
    private readonly Func<string?> _chatOverlayPath;
    private readonly object _programLock = new();
    private readonly SemaphoreSlim _applySignal = new(0);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _applyLoop;
    private ProgramComposition? _pendingProgram;
    private ProgramComposition? _appliedProgram;
    private Shot? _lastDirectorShot;
    private int _directorFailures;

    public ProductionController(
        string ffmpegExecutable,
        Func<StudioConfiguration> configuration,
        Func<string, string, string?> getCredential,
        Func<string?> chatOverlayPath)
    {
        _configuration = configuration;
        _getCredential = getCredential;
        _chatOverlayPath = chatOverlayPath;
        Engine = new ProductionEngine(ffmpegExecutable);
        var current = configuration();
        Director = new AutoDirector(current.Director.ToPreferences(), current.Director.ToTuning());
        Roster = new GuestRoster(Director.Post);
        Director.ShotChanged += OnShotChanged;
        Engine.SourceChanged += health =>
        {
            Roster.OnSourceHealth(health);
            if (Mode == DirectingMode.Manual || !Director.Preferences.Enabled || !Director.IsHealthy)
            {
                // No director to react: keep the host's scene in step with who is on air.
                RefreshManualProgram();
            }
        };
        Roster.Changed += _ => Director.UpdateParticipants(Roster.Participants);
        ConfigureRoster(current);
        Director.Start();
        _applyLoop = Task.Run(ApplyLoopAsync);
    }

    public ProductionEngine Engine { get; }

    public AutoDirector Director { get; }

    public GuestRoster Roster { get; }

    public DirectingMode Mode => Director.Preferences.Enabled && !Director.IsOverridden ? DirectingMode.Automatic : DirectingMode.Manual;

    /// <summary>What is on air right now (scene name or shot description).</summary>
    public string ProgramDescription => Volatile.Read(ref _appliedProgram)?.SceneName ?? "—";

    public event Action<ProgramComposition, string>? ProgramChanged;

    private readonly object _liveGuestLock = new();
    private readonly Dictionary<string, VortexDQStudio.Services.GuestMediaGrant> _liveGuests = new(StringComparer.Ordinal);

    /// <summary>Guests approved over the relay whose camera streams are on the media server.</summary>
    public IReadOnlyList<VortexDQStudio.Services.GuestMediaGrant> LiveGuests
    {
        get
        {
            lock (_liveGuestLock)
            {
                return _liveGuests.Values.ToArray();
            }
        }
    }

    /// <summary>Adds an approved relay guest to the show (preview, stream, recording, director).</summary>
    public Task AddLiveGuestAsync(VortexDQStudio.Services.GuestMediaGrant grant, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(grant.ReadUrl))
        {
            throw new ArgumentException("The guest grant has no read URL.", nameof(grant));
        }

        lock (_liveGuestLock)
        {
            _liveGuests[grant.GuestClientId] = grant;
        }

        Notice?.Invoke($"{grant.DisplayName} joined. Their camera appears as soon as it connects.", false);
        return ApplyConfigurationAsync(cancellationToken);
    }

    public Task RemoveLiveGuestAsync(string guestClientId, CancellationToken cancellationToken = default)
    {
        lock (_liveGuestLock)
        {
            if (!_liveGuests.Remove(guestClientId))
            {
                return Task.CompletedTask;
            }
        }

        return ApplyConfigurationAsync(cancellationToken);
    }

    /// <summary>Renames a connected guest on the show (their tile label and the guest list).</summary>
    public Task RenameLiveGuestAsync(string guestClientId, string newName, CancellationToken cancellationToken = default)
    {
        var name = (newName ?? "").Trim();
        if (name.Length is 0 or > 64 || name.Any(char.IsControl))
        {
            throw new ArgumentException("Choose a name of 1 to 64 characters.", nameof(newName));
        }

        lock (_liveGuestLock)
        {
            if (!_liveGuests.TryGetValue(guestClientId, out var grant))
            {
                throw new InvalidOperationException("That guest is no longer connected.");
            }

            if (_liveGuests.Values.Any(other => other.GuestClientId != guestClientId && string.Equals(other.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                || _configuration().Creators.Any(creator => string.Equals(creator.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("Another guest already uses that name.", nameof(newName));
            }

            _liveGuests[guestClientId] = grant with { DisplayName = name };
        }

        return ApplyConfigurationAsync(cancellationToken);
    }

    /// <summary>
    /// Puts one guest on air large (the host's manual pick). Takes over from the AutoDirector
    /// until it is resumed, like selecting a scene by hand.
    /// </summary>
    public void ShowGuest(string guestName)
    {
        if (!Roster.OnAirGuests.Contains(guestName))
        {
            throw new InvalidOperationException($"{guestName} is not on air yet: their camera has not connected.");
        }

        var shot = new Shot(ShotKind.Speaker, guestName, [guestName]);
        if (Director.Preferences.Enabled)
        {
            Director.SelectManually(shot);
        }

        RequestProgram(BuildShot(shot, _configuration()), $"host picked {guestName}");
    }

    public event Action<string, bool>? Notice;

    /// <summary>Starts sources and the preview with the active scene on air.</summary>
    public async Task StartPreviewAsync(CancellationToken cancellationToken = default)
    {
        var configuration = _configuration();
        var settings = await BuildSettingsAsync(configuration, cancellationToken).ConfigureAwait(false);
        var program = ManualProgram(configuration, settings.Webcam is not null);
        await Engine.StartAsync(settings, program, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _appliedProgram, program);
        ApplyMixer(configuration);
        if (Engine.Mixer is { } mixer)
        {
            mixer.SpeakingChanged += Roster.OnSpeaking;
            mixer.LevelsUpdated += Roster.OnLevels;
        }

        ProgramChanged?.Invoke(program, "preview started");
    }

    public Task StopPreviewAsync() => Engine.StopAsync();

    /// <summary>True while the preview cannot be seen; see <see cref="BuildSettingsAsync"/>.</summary>
    public bool PreviewInBackground { get; set; }

    /// <summary>
    /// A stream quality used instead of the saved one for the current broadcast (set when the
    /// upload cannot carry the saved quality). Never written to the configuration file.
    /// </summary>
    public QualityPreset? StreamQualityOverride { get; set; }

    /// <summary>Re-reads the configuration: devices, guests, quality, mixer, director preferences.</summary>
    public async Task ApplyConfigurationAsync(CancellationToken cancellationToken = default)
    {
        var configuration = _configuration();
        ConfigureRoster(configuration);
        Director.UpdatePreferences(configuration.Director.ToPreferences(), configuration.Director.ToTuning());
        if (!Engine.IsRunning)
        {
            return;
        }

        var settings = await BuildSettingsAsync(configuration, cancellationToken).ConfigureAwait(false);
        await Engine.UpdateSettingsAsync(settings, cancellationToken).ConfigureAwait(false);
        ApplyMixer(configuration);
        if (Mode == DirectingMode.Manual)
        {
            RequestProgram(ManualProgram(configuration, settings.Webcam is not null), "settings changed");
        }
        else if (_lastDirectorShot is { } shot)
        {
            RequestProgram(BuildShot(shot, configuration), "settings changed");
        }
    }

    /// <summary>Puts a host-designed scene on air by hand.</summary>
    public void SelectScene(string sceneName)
    {
        var configuration = _configuration();
        var scene = configuration.Scenes.FirstOrDefault(candidate => string.Equals(candidate.Name, sceneName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Scene '{sceneName}' does not exist.", nameof(sceneName));
        configuration.ActiveSceneName = scene.Name;
        var program = ShotLayoutBuilder.FromScene(scene, Roster.OnAirGuests, WebcamAvailable(configuration));
        if (Director.Preferences.Enabled)
        {
            Director.SelectManually(new Shot(ShotKind.Scene, null, [], scene.Name));
        }

        RequestProgram(program, $"host selected {scene.Name}");
    }

    /// <summary>Gives control back to the AutoDirector after a manual choice.</summary>
    public void ResumeAutomaticDirecting() => Director.ReleaseOverride();

    /// <summary>Applies the effective audio mixer settings live (no composition change).</summary>
    public void ApplyMixer(StudioConfiguration configuration)
    {
        if (Engine.Mixer is not { } mixer)
        {
            return;
        }

        var audio = configuration.AudioMixer;
        mixer.SetMaster(audio.MasterGainDb, audio.MasterMuted);
        mixer.GetOrAddChannel("mic").SetGain(audio.Microphone.GainDb, audio.Microphone.Muted);
        // Only guests with a feed get a mixer channel (empty guest slots would show as silent meters).
        foreach (var creator in configuration.Creators.Where(creator => !string.IsNullOrWhiteSpace(creator.SrtUrl)))
        {
            var channel = audio.GetCreatorChannel(creator.Name);
            mixer.GetOrAddChannel(ProductionEngine.GuestAudioChannel(creator.Name)).SetGain(channel.GainDb, channel.Muted);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _applySignal.Release();
        try
        {
            await _applyLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await Director.DisposeAsync().ConfigureAwait(false);
        await Engine.DisposeAsync().ConfigureAwait(false);
        _lifetime.Dispose();
    }

    // ------------------------------------------------------------------ settings

    public async Task<ProductionSettings> BuildSettingsAsync(StudioConfiguration configuration, CancellationToken cancellationToken)
    {
        var capture = configuration.Capture;
        var ffmpeg = FfmpegService.FindExecutable()
            ?? throw new FileNotFoundException("FFmpeg was not found on PATH or in the WinGet install directories.");

        ScreenCaptureRegion? region = null;
        if (!string.IsNullOrWhiteSpace(capture.DisplayDevice))
        {
            var display = CaptureDisplayService.GetDisplays()
                .FirstOrDefault(candidate => string.Equals(candidate.DeviceName, capture.DisplayDevice, StringComparison.OrdinalIgnoreCase));
            if (display is not null)
            {
                region = new ScreenCaptureRegion(display.X, display.Y, display.Width, display.Height);
            }
        }

        var isDesktop = string.Equals(capture.Target, "desktop", StringComparison.OrdinalIgnoreCase);
        int? duplicationOutput = null;
        if (isDesktop && FfmpegService.SupportsDdagrab(ffmpeg))
        {
            duplicationOutput = region is null
                ? CaptureDisplayService.GetDisplays().Count == 1 ? 0 : null
                : CaptureDisplayService.FindDesktopDuplicationOutput(region);
        }

        var desktop = new DesktopCaptureSpec(capture.Target, region, duplicationOutput is not null, duplicationOutput);

        var previewFps = capture.PreviewFps;
        if (capture.LimitPreviewToDisplay && CaptureDisplayService.GetMaximumRefreshRate() is { } refresh && refresh >= 24)
        {
            // Frames beyond what any monitor can show cost CPU and are never seen.
            previewFps = Math.Min(previewFps, refresh);
        }

        var previewWidth = capture.PreviewWidth;
        var previewHeight = capture.PreviewHeight;
        if (PreviewInBackground)
        {
            // Nobody can see the preview (app minimized or another page open): keep it alive at
            // 5 fps and 640 px wide so the screen is not captured and composed at full rate for
            // nothing. Streams and recordings have their own encode branch and are unaffected.
            previewFps = Math.Min(previewFps, 5);
            if (previewWidth > 640)
            {
                previewHeight = Math.Max(2, (int)Math.Round(previewHeight * 640.0 / previewWidth / 2) * 2);
                previewWidth = 640;
            }
        }

        var preview = new PreviewSpec(previewWidth, previewHeight, previewFps);
        var broadcast = configuration.Broadcast;
        if (StreamQualityOverride is { } stream)
        {
            broadcast = new BroadcastConfiguration
            {
                Platform = broadcast.Platform,
                ChatOverlayEnabled = broadcast.ChatOverlayEnabled,
                KeepEncoderReady = broadcast.KeepEncoderReady,
                Width = stream.Width,
                Height = stream.Height,
                Fps = stream.Fps,
                VideoBitrateKbps = stream.BitrateKbps,
            };
        }

        // YouTube and Twitch ingest at most 60 fps. Encoding more only overloads the encoder
        // (1440p240 ran at 0.8x real time with NVENC at 95%) and the extra frames are discarded.
        var streamFps = broadcast.Platform is "youtube" or "twitch" ? Math.Min(broadcast.Fps, 60) : broadcast.Fps;
        var streamProfile = new EncodeProfile(broadcast.Width, broadcast.Height, streamFps, capture.VideoEncoder,
            EncodeRateControl.ConstantBitrate, broadcast.VideoBitrateKbps, 23);
        var recording = configuration.Recording;
        var recordingProfile = new EncodeProfile(recording.Width, recording.Height, recording.Fps, capture.VideoEncoder,
            EncodeRateControl.ConstantQuality, 0, recording.Quality);
        var directory = string.IsNullOrWhiteSpace(recording.OutputDirectory) ? DefaultRecordingDirectory() : recording.OutputDirectory;

        // A camera or microphone that is no longer present (unplugged, renamed, or claimed by the
        // OS) would make FFmpeg fail to open with a cryptic "Invalid argument". Detect missing
        // devices up front and start without them, so the preview still comes up.
        CaptureDevices? devices = null;
        try
        {
            devices = await FfmpegService.ListDirectShowDevicesAsync(ffmpeg, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            // Enumeration failed; fall through and let the capture attempt report any problem.
        }

        static bool DevicePresent(IReadOnlyList<string> list, string name) =>
            list.Any(device => string.Equals(device, name, StringComparison.OrdinalIgnoreCase));

        WebcamSourceSpec? webcam = null;
        if (WebcamAvailable(configuration) && devices is not null && !DevicePresent(devices.Video, capture.WebcamDevice))
        {
            Notice?.Invoke($"The webcam “{capture.WebcamDevice}” was not found, so the preview is starting without it. Pick a camera in Settings.", false);
        }
        else if (WebcamAvailable(configuration))
        {
            var targetWidth = Math.Min(1920, Math.Max(preview.Width, broadcast.Width));
            var targetHeight = Math.Min(1080, Math.Max(preview.Height, broadcast.Height));
            var targetFps = Math.Min(60, Math.Max(30, broadcast.Fps));
            DirectShowVideoMode? mode = null;
            try
            {
                mode = await FfmpegService.SelectBestDirectShowVideoModeAsync(capture.WebcamDevice, targetWidth, targetHeight, targetFps, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                Notice?.Invoke($"Camera formats could not be detected; using 640×480. {exception.Message}", false);
            }

            webcam = new WebcamSourceSpec(capture.WebcamDevice, mode ?? new DirectShowVideoMode(640, 480, 30));
        }

        var guests = new List<GuestSourceSpec>();
        var breakParticipants = capture.BreakParticipants.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var live in LiveGuests.Where(live => !breakParticipants.Contains(live.DisplayName)))
        {
            guests.Add(new GuestSourceSpec(live.DisplayName, live.ReadUrl!, 1280, 720, null, 30));
        }

        foreach (var creator in configuration.Creators.Where(creator => !string.IsNullOrWhiteSpace(creator.SrtUrl) && !breakParticipants.Contains(creator.Name)))
        {
            try
            {
                var url = SrtFeedUrlBuilder.BuildCallerReadUrl(creator, _getCredential);
                string? screenUrl = null;
                if (!string.IsNullOrWhiteSpace(creator.ScreenSrtUrl))
                {
                    var screen = new CreatorConfiguration
                    {
                        Name = creator.Name,
                        SrtUrl = creator.ScreenSrtUrl,
                        Width = creator.Width,
                        Height = creator.Height,
                        Fps = creator.Fps,
                    };
                    screenUrl = SrtFeedUrlBuilder.BuildCallerReadUrl(screen, _getCredential);
                }

                guests.Add(new GuestSourceSpec(creator.Name, url, Even(creator.Width), Even(creator.Height), screenUrl, creator.ReconnectMaxSeconds));
            }
            catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
            {
                Notice?.Invoke($"{creator.Name} is skipped: {exception.Message}", false);
            }
        }

        var microphone = capture.LocalOnBreak || string.IsNullOrWhiteSpace(capture.MicrophoneDevice) ? null : capture.MicrophoneDevice;
        if (microphone is not null && devices is not null && !DevicePresent(devices.Audio, microphone))
        {
            Notice?.Invoke($"The microphone “{microphone}” was not found, so the preview is starting without it. Pick a microphone in Settings.", false);
            microphone = null;
        }

        return new ProductionSettings(
            desktop,
            preview,
            webcam,
            microphone,
            guests,
            streamProfile,
            new RecordingSpec(directory, recording.Format == "mkv" ? RecordingFormat.Mkv : RecordingFormat.Mp4, recordingProfile, recording.ShareStreamEncode),
            broadcast.ChatOverlayEnabled ? _chatOverlayPath() : null,
            broadcast.KeepEncoderReady,
            capture.MicrophoneBufferMilliseconds,
            capture.NoiseSuppression);
    }

    public static string DefaultRecordingDirectory()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        return Path.Combine(string.IsNullOrWhiteSpace(videos)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : videos, "VortexDQ");
    }

    private static int Even(int value) => Math.Max(2, value / 2 * 2);

    private static bool WebcamAvailable(StudioConfiguration configuration) =>
        configuration.Capture.WebcamEnabled
        && !configuration.Capture.LocalOnBreak
        && !string.IsNullOrWhiteSpace(configuration.Capture.WebcamDevice);

    private void ConfigureRoster(StudioConfiguration configuration) =>
        Roster.Configure(LiveGuests
            .Select(live => (live.DisplayName, false, (string?)live.GuestClientId, 0))
            .Concat(configuration.Creators
                .Where(creator => !string.IsNullOrWhiteSpace(creator.SrtUrl))
                .Select(creator => (creator.Name, !string.IsNullOrWhiteSpace(creator.ScreenSrtUrl),
                    string.IsNullOrWhiteSpace(creator.RelayClientId) ? null : creator.RelayClientId, creator.Priority))));

    // ------------------------------------------------------------------ program

    private ProgramComposition ManualProgram(StudioConfiguration configuration, bool webcam)
    {
        var scene = configuration.Scenes.First(candidate =>
            string.Equals(candidate.Name, configuration.ActiveSceneName, StringComparison.OrdinalIgnoreCase));
        return ShotLayoutBuilder.FromScene(scene, Roster.OnAirGuests, webcam);
    }

    private ProgramComposition BuildShot(Shot shot, StudioConfiguration configuration)
    {
        var scene = configuration.Scenes.First(candidate =>
            string.Equals(candidate.Name, configuration.ActiveSceneName, StringComparison.OrdinalIgnoreCase));
        return ShotLayoutBuilder.Build(shot, scene, configuration.Scenes, Roster.OnAirGuests, Roster.LiveScreens, WebcamAvailable(configuration));
    }

    private void RefreshManualProgram()
    {
        if (!Engine.IsRunning)
        {
            return;
        }

        RequestProgram(ManualProgram(_configuration(), WebcamAvailable(_configuration())), "guests changed");
    }

    private void OnShotChanged(Shot shot, DirectorDecision decision)
    {
        _lastDirectorShot = shot;
        if (!Engine.IsRunning || shot.Kind == ShotKind.Scene && Director.IsOverridden)
        {
            return;
        }

        try
        {
            RequestProgram(BuildShot(shot, _configuration()), $"AutoDirector: {decision.Reason}");
            _directorFailures = 0;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            // Fallback: keep the current program; after repeated failures use the host's scene.
            if (++_directorFailures >= 3)
            {
                RequestProgram(ManualProgram(_configuration(), WebcamAvailable(_configuration())), "AutoDirector fallback");
            }

            Notice?.Invoke($"The AutoDirector could not build a shot; keeping the current picture. {exception.Message}", false);
        }
    }

    /// <summary>Queues a program change; only the newest pending request is applied.</summary>
    public void RequestProgram(ProgramComposition program, string reason)
    {
        lock (_programLock)
        {
            _pendingProgram = program;
            _pendingReason = reason;
        }

        _applySignal.Release();
    }

    private string _pendingReason = "";

    private async Task ApplyLoopAsync()
    {
        var token = _lifetime.Token;
        while (!token.IsCancellationRequested)
        {
            await _applySignal.WaitAsync(token).ConfigureAwait(false);
            ProgramComposition? program;
            string reason;
            lock (_programLock)
            {
                program = _pendingProgram;
                reason = _pendingReason;
                _pendingProgram = null;
            }

            if (program is null || token.IsCancellationRequested)
            {
                continue;
            }

            var started = Stopwatch.StartNew();
            try
            {
                await Engine.SetProgramAsync(program, token).ConfigureAwait(false);
                Volatile.Write(ref _appliedProgram, program);
                ProgramChanged?.Invoke(program, reason);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                // The previous composition keeps running; nothing on air was interrupted.
                Notice?.Invoke($"Could not switch to {program.SceneName}: {exception.Message}", true);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }

            _ = started;
        }
    }
}
