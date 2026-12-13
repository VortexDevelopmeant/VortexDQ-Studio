using System.Diagnostics;
using VortexDQStudio.Production.Audio;
using VortexDQStudio.Production.Composition;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Production.Sources;
using VortexDQStudio.Production.Transport;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production;

public enum EngineState
{
    Stopped,
    Starting,
    Running,
    Recovering,
    Stopping,
}

/// <summary>A notable engine event for the activity log and the status line.</summary>
public sealed record EngineEvent(DateTimeOffset At, string Severity, string Message);

/// <summary>Everything the diagnostics panel shows, measured unless the name says estimated.</summary>
public sealed record ProductionMetrics(
    EngineState State,
    string? Composer,
    ComposerMetrics? ComposerMetrics,
    LatencySummary CaptureToEncode,
    IReadOnlyList<ProgramBusStatistics> Buses,
    IReadOnlyList<SourceHealth> Sources,
    IReadOnlyList<OutputStatus> Outputs,
    long AudioBlocksMixed,
    long AudioBlocksSkipped,
    int ComposerSwaps,
    double? LastSwapMilliseconds,
    double? LastSeamMilliseconds);

/// <summary>
/// The central production system. One authoritative capture and composition feeds the Studio
/// preview, local recording and every publishing destination:
/// <list type="bullet">
/// <item>Long-lived sources: the webcam, microphone and each guest feed run in their own
/// processes for the whole session, routed through the app (raw frames, mixed PCM).</item>
/// <item>One composer process captures the desktop once and composes the program. Scene,
/// webcam and guest changes start a new composer while the old one keeps running and hand
/// over at the new encoder's first keyframe ("make before break").</item>
/// <item>Program buses carry each encode; every output (destination, recorder) is a separate
/// remux process with its own bounded queue, started and stopped independently.</item>
/// </list>
/// </summary>
public sealed class ProductionEngine : IAsyncDisposable
{
    public const string StreamBusId = "stream";
    public const string RecordBusId = "record";
    private static readonly TimeSpan SwapTimeout = TimeSpan.FromSeconds(12);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<string, ProgramBus> _buses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FfmpegFeedSource> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (EncodeProfile Profile, int Users)> _liveProfiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BroadcastOutput> _destinations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ComposerProcess> _composersByLabel = new(StringComparer.Ordinal);
    private readonly RollingLatency _captureToEncode = new();
    private readonly List<EngineEvent> _events = [];
    private readonly string _executable;
    private readonly SecretRedactor _redactor;
    private AudioMixer? _mixer;
    private ProductionSettings? _settings;
    // Set after Desktop Duplication fails to start; makes BuildPlan use GDI capture until settings change.
    private bool _forceGdiCapture;
    private ProgramComposition _program = ProgramComposition.Empty;
    private ComposerProcess? _composer;
    private RecordingOutput? _recording;
    private string? _recordingBusId;
    private EngineState _state = EngineState.Stopped;
    private int _composerCounter;
    private readonly PreviewOwnership _previewOwnership = new();
    private int _swaps;
    private double? _lastSwapMilliseconds;
    private double? _lastSeamMilliseconds;
    private CancellationTokenSource? _lifetime;

    public ProductionEngine(string executable, SecretRedactor? redactor = null)
    {
        _executable = executable;
        _redactor = redactor ?? new SecretRedactor();
        foreach (var busId in new[] { StreamBusId, RecordBusId })
        {
            var bus = new ProgramBus(busId);
            bus.VideoUnitForwarded += OnVideoUnitForwarded;
            bus.Switched += OnBusSwitched;
            _buses[busId] = bus;
        }
    }

    public SecretRedactor Redactor => _redactor;

    public EngineState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public bool IsRunning => State is EngineState.Running or EngineState.Recovering or EngineState.Starting;

    public AudioMixer? Mixer => _mixer;

    public ProductionSettings? Settings => _settings;

    public ProgramComposition Program => _program;

    public bool IsBroadcasting
    {
        get
        {
            lock (_sync)
            {
                return _destinations.Values.Any(output => output.IsRunning);
            }
        }
    }

    public bool IsRecording
    {
        get
        {
            lock (_sync)
            {
                return _recording is { IsRunning: true };
            }
        }
    }

    public IReadOnlyList<BroadcastTarget> Destinations
    {
        get
        {
            lock (_sync)
            {
                return _destinations.Values.Select(output => output.Target).ToArray();
            }
        }
    }

    /// <summary>Raised on a background thread for each preview frame the consumer accepted.</summary>
    public event Action<PreviewFrame>? PreviewFrameReady;

    /// <summary>Asked before each preview frame; return false to drop it (UI busy).</summary>
    public Func<bool>? PreviewConsumerReady { get; set; }

    public event Action<EngineState, string>? StateChanged;

    public event Action<OutputStatus>? OutputChanged;

    public event Action<SourceHealth>? SourceChanged;

    public event Action<EngineEvent>? EventLogged;

    public IReadOnlyList<EngineEvent> RecentEvents
    {
        get
        {
            lock (_sync)
            {
                return _events.ToArray();
            }
        }
    }

    public ProductionMetrics Metrics
    {
        get
        {
            ComposerProcess? composer;
            BroadcastOutput[] destinations;
            RecordingOutput? recording;
            FfmpegFeedSource[] sources;
            EngineState state;
            lock (_sync)
            {
                composer = _composer;
                destinations = _destinations.Values.ToArray();
                recording = _recording;
                sources = _sources.Values.ToArray();
                state = _state;
            }

            var outputs = destinations.Select(output => output.Status).ToList();
            if (recording is not null)
            {
                outputs.Add(recording.Status);
            }

            return new ProductionMetrics(
                state,
                composer?.Label,
                composer?.Metrics,
                _captureToEncode.Summary(),
                _buses.Values.Select(bus => bus.Statistics).ToArray(),
                sources.Select(source => source.Health).ToArray(),
                outputs,
                _mixer?.BlocksMixed ?? 0,
                _mixer?.BlocksSkipped ?? 0,
                _swaps,
                _lastSwapMilliseconds,
                _lastSeamMilliseconds);
        }
    }

    public ProgramBus GetBus(string busId) => _buses[busId];

    /// <summary>Starts sources and the preview composer. Throws if the first composer fails.</summary>
    public async Task StartAsync(ProductionSettings settings, ProgramComposition program, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(program);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != EngineState.Stopped)
            {
                throw new InvalidOperationException("The production engine is already running.");
            }

            SetState(EngineState.Starting, "Opening your sources.");
            _lifetime = new CancellationTokenSource();
            _mixer = new AudioMixer();
            _settings = settings;
            _forceGdiCapture = false;
            _program = program;
            ReconcileSources(settings);
            try
            {
                await SwapComposerAsync("start", cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await StopCoreAsync().ConfigureAwait(false);
                throw;
            }

            SetState(EngineState.Running, "Preview is live.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies new device or quality settings. Running outputs are never restarted.</summary>
    public async Task UpdateSettingsAsync(ProductionSettings settings, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == EngineState.Stopped)
            {
                _settings = settings;
                _forceGdiCapture = false;
                return;
            }

            _settings = settings;
            _forceGdiCapture = false;
            ReconcileSources(settings);
            await SwapIfNeededAsync("settings changed", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Puts a new scene/shot on the program without reconnecting any output.</summary>
    public async Task SetProgramAsync(ProgramComposition program, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(program);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _program = program;
            if (_state == EngineState.Stopped)
            {
                return;
            }

            await SwapIfNeededAsync($"program: {program.SceneName}", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Adds destinations to the live broadcast; existing destinations keep running.</summary>
    public async Task StartBroadcastAsync(IReadOnlyList<BroadcastTarget> targets, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0)
        {
            throw new ArgumentException("Add at least one destination.", nameof(targets));
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureRunning();
            foreach (var target in targets)
            {
                _redactor.Register(target.PublishUrl);
                lock (_sync)
                {
                    if (_destinations.TryGetValue(target.Id, out var existing) && existing.IsRunning)
                    {
                        throw new InvalidOperationException($"{target.Name} is already live.");
                    }
                }
            }

            AcquireProfile(StreamBusId, _settings!.StreamProfile, targets.Count);
            try
            {
                await SwapIfNeededAsync("broadcast starting", cancellationToken).ConfigureAwait(false);
                await WaitForBusAsync(StreamBusId, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                ReleaseProfile(StreamBusId, targets.Count);
                throw;
            }

            foreach (var target in targets)
            {
                var output = new BroadcastOutput(target, _settings.StreamProfile.BitrateKbps, _buses[StreamBusId], _executable, _redactor);
                output.StatusChanged += status => OnOutputStatus(output, status);
                lock (_sync)
                {
                    _destinations[target.Id] = output;
                }

                output.Start();
                Log("info", $"Started sending to {target.Name}.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops one destination (or all when <paramref name="destinationId"/> is null).</summary>
    public async Task StopBroadcastAsync(string? destinationId = null)
    {
        BroadcastOutput[] stopping;
        lock (_sync)
        {
            stopping = _destinations.Values
                .Where(output => destinationId is null || output.Id == destinationId)
                .ToArray();
        }

        await Task.WhenAll(stopping.Select(output => output.StopAsync())).ConfigureAwait(false);
    }

    public async Task<RecordingOutput> StartRecordingAsync(string baseName, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureRunning();
            lock (_sync)
            {
                if (_recording is { IsRunning: true })
                {
                    throw new InvalidOperationException("A recording is already running.");
                }
            }

            var recording = _settings!.Recording;
            string busId;
            if (recording.ShareStreamEncodeWhenCompatible && IsProfileLive(StreamBusId))
            {
                // Recording during a broadcast remuxes the stream's encode: no second encoder.
                busId = StreamBusId;
                AcquireProfile(StreamBusId, _liveProfiles[StreamBusId].Profile, 1);
            }
            else
            {
                busId = RecordBusId;
                AcquireProfile(RecordBusId, recording.Profile, 1);
                try
                {
                    await SwapIfNeededAsync("recording starting", cancellationToken).ConfigureAwait(false);
                    await WaitForBusAsync(RecordBusId, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    ReleaseProfile(RecordBusId, 1);
                    throw;
                }
            }

            var output = new RecordingOutput(
                $"recording-{DateTime.Now:yyyyMMdd-HHmmss}",
                recording.Directory,
                baseName,
                recording.Format,
                _buses[busId],
                _executable,
                _redactor);
            output.StatusChanged += status => OnOutputStatus(output, status);
            lock (_sync)
            {
                _recording = output;
                _recordingBusId = busId;
            }

            output.Start();
            Log("info", busId == StreamBusId
                ? "Recording started from the stream's encode (no extra encoder)."
                : "Recording started with its own quality settings.");
            return output;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopRecordingAsync()
    {
        RecordingOutput? recording;
        lock (_sync)
        {
            recording = _recording;
        }

        if (recording is not null)
        {
            await recording.StopAsync().ConfigureAwait(false);
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task StopCoreAsync()
    {
        if (_state == EngineState.Stopped)
        {
            return;
        }

        SetState(EngineState.Stopping, "Stopping the production.");
        _lifetime?.Cancel();
        BroadcastOutput[] destinations;
        RecordingOutput? recording;
        ComposerProcess? composer;
        FfmpegFeedSource[] sources;
        lock (_sync)
        {
            destinations = _destinations.Values.ToArray();
            recording = _recording;
            composer = _composer;
            sources = _sources.Values.ToArray();
            _composer = null;
        }

        // Outputs first so the recording is finalised with the last frames.
        await Task.WhenAll(destinations.Select(output => output.StopAsync())).ConfigureAwait(false);
        if (recording is not null)
        {
            await recording.StopAsync().ConfigureAwait(false);
        }

        if (composer is not null)
        {
            await composer.StopAsync().ConfigureAwait(false);
        }

        await Task.WhenAll(sources.Select(source => source.StopAsync())).ConfigureAwait(false);
        lock (_sync)
        {
            _sources.Clear();
            _destinations.Clear();
            _liveProfiles.Clear();
            _recording = null;
            _recordingBusId = null;
            _composersByLabel.Clear();
        }

        if (_mixer is not null)
        {
            await _mixer.DisposeAsync().ConfigureAwait(false);
            _mixer = null;
        }

        _lifetime?.Dispose();
        _lifetime = null;
        SetState(EngineState.Stopped, "Production stopped.");
    }

    private void EnsureRunning()
    {
        if (_state is EngineState.Stopped or EngineState.Stopping || _settings is null)
        {
            throw new InvalidOperationException("Start the Studio preview first.");
        }
    }

    // ------------------------------------------------------------------ sources

    private void ReconcileSources(ProductionSettings settings)
    {
        var wanted = new Dictionary<string, Func<FfmpegFeedSource>>(StringComparer.Ordinal);
        if (settings.Webcam is { } webcam)
        {
            var mode = webcam.Mode;
            var key = $"webcam|{webcam.Device}|{mode.Width}x{mode.Height}@{mode.FramesPerSecond}|{mode.VideoCodec}|{mode.PixelFormat}";
            wanted[key] = () => new FfmpegFeedSource(new FeedSourceOptions(
                "webcam", "Webcam", FeedKind.Video, mode.Width, mode.Height,
                _ => SourceArguments.Webcam(_executable, webcam.Device, mode, mode.Width, mode.Height),
                HasAudio: false, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(4), _redactor.Redact), null);
        }

        if (!string.IsNullOrWhiteSpace(settings.MicrophoneDevice))
        {
            var device = settings.MicrophoneDevice;
            var buffer = settings.MicrophoneBufferMilliseconds;
            var denoise = settings.NoiseSuppression;
            wanted[$"mic|{device}|{buffer}|{denoise}"] = () => new FfmpegFeedSource(new FeedSourceOptions(
                "mic", "Microphone", FeedKind.Audio, 0, 0,
                _ => SourceArguments.Microphone(_executable, device, buffer, denoise),
                HasAudio: true, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(4), _redactor.Redact),
                _mixer!.GetOrAddChannel("mic"));
        }

        foreach (var guest in settings.Guests)
        {
            _redactor.Register(guest.CameraUrl);
            var name = guest.Name;
            wanted[$"guest|{name}|{guest.CameraUrl}|{guest.Width}x{guest.Height}"] = () => new FfmpegFeedSource(new FeedSourceOptions(
                GuestSourceId(name), name, FeedKind.Video, guest.Width, guest.Height,
                audioPipe => SourceArguments.GuestFeed(_executable, guest.CameraUrl, guest.Width, guest.Height, audioPipe),
                HasAudio: true, TimeSpan.FromSeconds(guest.ReconnectMaxSeconds), TimeSpan.FromSeconds(5), _redactor.Redact),
                _mixer!.GetOrAddChannel(GuestAudioChannel(name)));
            if (!string.IsNullOrWhiteSpace(guest.ScreenUrl))
            {
                _redactor.Register(guest.ScreenUrl);
                var screenName = ScreenFeedName(name);
                wanted[$"screen|{name}|{guest.ScreenUrl}"] = () => new FfmpegFeedSource(new FeedSourceOptions(
                    GuestSourceId(screenName), screenName, FeedKind.Video, 1280, 720,
                    _ => SourceArguments.GuestFeed(_executable, guest.ScreenUrl!, 1280, 720, null),
                    HasAudio: false, TimeSpan.FromSeconds(guest.ReconnectMaxSeconds), TimeSpan.FromSeconds(5), _redactor.Redact), null);
            }
        }

        List<FfmpegFeedSource> removed;
        lock (_sync)
        {
            removed = _sources.Where(entry => !wanted.ContainsKey(entry.Key)).Select(entry => entry.Value).ToList();
            foreach (var key in _sources.Keys.Where(key => !wanted.ContainsKey(key)).ToArray())
            {
                _sources.Remove(key);
            }
        }

        foreach (var source in removed)
        {
            _ = StopSourceAsync(source);
        }

        foreach (var (key, create) in wanted)
        {
            lock (_sync)
            {
                if (_sources.ContainsKey(key))
                {
                    continue;
                }
            }

            var source = create();
            source.HealthChanged += health => SourceChanged?.Invoke(health);
            lock (_sync)
            {
                _sources[key] = source;
            }

            source.Start();
        }

        var guestChannels = settings.Guests.Select(guest => GuestAudioChannel(guest.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (var channel in _mixer!.ChannelIds.Where(id => id.StartsWith("guest:", StringComparison.Ordinal) && !guestChannels.Contains(id)))
        {
            _mixer.RemoveChannel(channel);
        }

        if (string.IsNullOrWhiteSpace(settings.MicrophoneDevice))
        {
            _mixer.RemoveChannel("mic");
        }
    }

    private async Task StopSourceAsync(FfmpegFeedSource source)
    {
        await source.StopAsync().ConfigureAwait(false);
        Log("info", $"{source.DisplayName} closed.");
    }

    public static string GuestSourceId(string feedName) => $"guest:{feedName}";

    public static string GuestAudioChannel(string guestName) => $"guest:{guestName}";

    public static string ScreenFeedName(string guestName) => $"{guestName} (screen)";

    private IReadOnlyDictionary<string, IRoutedVideoSource> RoutedSources()
    {
        lock (_sync)
        {
            return _sources.Values
                .Where(source => source.Kind == FeedKind.Video)
                .ToDictionary(source => source.SourceId, source => (IRoutedVideoSource)source, StringComparer.Ordinal);
        }
    }

    // ------------------------------------------------------------------ composer

    internal ComposerPlan BuildPlan()
    {
        var settings = _settings!;
        var encodes = new List<EncodeBranch>();
        lock (_sync)
        {
            if (_liveProfiles.TryGetValue(StreamBusId, out var stream) && stream.Users > 0)
            {
                encodes.Add(ToBranch(StreamBusId, stream.Profile));
            }
            else if (settings.KeepStreamEncoderReady)
            {
                encodes.Add(ToBranch(StreamBusId, settings.StreamProfile));
            }

            if (_liveProfiles.TryGetValue(RecordBusId, out var record) && record.Users > 0)
            {
                encodes.Add(ToBranch(RecordBusId, record.Profile));
            }
        }

        var preview = settings.Preview;
        var canvasWidth = Math.Max(preview.Width, encodes.Count == 0 ? 0 : encodes.Max(encode => encode.Width));
        var canvasHeight = Math.Max(preview.Height, encodes.Count == 0 ? 0 : encodes.Max(encode => encode.Height));
        var canvasFps = Math.Max(preview.Fps, encodes.Count == 0 ? 0 : encodes.Max(encode => encode.Fps));

        var routed = RoutedSources();
        RoutedVideoInput? webcam = null;
        if (_program.ShowWebcam && settings.Webcam is { } webcamSpec)
        {
            webcam = new RoutedVideoInput("webcam", webcamSpec.Mode.Width, webcamSpec.Mode.Height);
        }

        var guests = new List<(string Name, RoutedVideoInput Input)>();
        foreach (var feed in _program.GuestFeeds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (routed.TryGetValue(GuestSourceId(feed), out var source))
            {
                guests.Add((feed, new RoutedVideoInput(source.SourceId, source.Width, source.Height)));
            }
        }

        // Layers that reference a source which is not routed (guest left, webcam off) are
        // left out instead of failing the composition.
        var guestNames = guests.Select(guest => guest.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var layers = _program.Layers
            .Where(layer => layer.Type switch
            {
                "webcam" => webcam is not null,
                "guest" => guestNames.Contains(layer.SourceName),
                _ => true,
            })
            .ToArray();

        // When GPU Desktop Duplication could not start (a full-screen exclusive game or another
        // capture tool blocks it), fall back to GDI screen capture, which keeps working.
        var desktop = _forceGdiCapture && settings.Desktop.UseDesktopDuplication
            ? settings.Desktop with { UseDesktopDuplication = false, DuplicationOutput = null }
            : settings.Desktop;

        return new ComposerPlan(
            canvasWidth,
            canvasHeight,
            canvasFps,
            desktop,
            webcam,
            guests,
            layers,
            preview,
            encodes,
            encodes.Any(encode => encode.BusId == StreamBusId) ? settings.ChatOverlayTextFile : null);
    }

    private static EncodeBranch ToBranch(string busId, EncodeProfile profile) => new(
        busId, profile.Width, profile.Height, profile.Fps, profile.Encoder, profile.RateControl,
        profile.BitrateKbps, profile.Quality, profile.AudioBitrateKbps);

    private async Task SwapIfNeededAsync(string reason, CancellationToken cancellationToken)
    {
        var plan = BuildPlan();
        if (_composer is { HasExited: false } current && current.Plan.Fingerprint == plan.Fingerprint)
        {
            return;
        }

        await SwapComposerAsync(reason, cancellationToken).ConfigureAwait(false);
    }

    private async Task SwapComposerAsync(string reason, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var (next, detail) = await TryStartComposerAsync(cancellationToken).ConfigureAwait(false);

        // If GPU Desktop Duplication could not start (a full-screen exclusive game or another
        // capture tool blocks it), retry once with GDI screen capture, which keeps working.
        if (next is null && !_forceGdiCapture && (_settings?.Desktop.UseDesktopDuplication ?? false))
        {
            _forceGdiCapture = true;
            Log("info", "Screen capture could not start with GPU Desktop Duplication; retrying with GDI capture.");
            (next, detail) = await TryStartComposerAsync(cancellationToken).ConfigureAwait(false);
        }

        if (next is null)
        {
            // Prefer a human explanation (which device, why) over FFmpeg's generic last line.
            var explanation = StartupDiagnostics.Explain(detail);
            var message = explanation
                ?? (string.IsNullOrWhiteSpace(detail)
                    ? "Capture could not start. Check your camera, microphone and the screen or window you are capturing."
                    : detail.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).LastOrDefault()
                        ?? "Capture could not start.");
            Log("error", string.IsNullOrWhiteSpace(detail) ? $"start failed ({reason}): {message}" : $"start failed ({reason}): {message}{Environment.NewLine}{detail}");
            throw new InvalidOperationException(message);
        }

        ComposerProcess? previous;
        lock (_sync)
        {
            previous = _composer;
            _composer = next;
        }

        _ = WatchComposerAsync(next);
        if (previous is not null)
        {
            await previous.StopAsync().ConfigureAwait(false);
            lock (_sync)
            {
                _composersByLabel.Remove(previous.Label);
            }

            _swaps++;
            _lastSwapMilliseconds = started.Elapsed.TotalMilliseconds;
            Log("info", $"Composition changed ({reason}) in {started.ElapsedMilliseconds} ms without interrupting outputs.");
        }
    }

    /// <summary>
    /// Builds and starts one composer, waiting until its preview and every encode produce their
    /// first frame. Returns the running composer, or null plus FFmpeg's output when it could not
    /// start (a failed attempt is stopped and forgotten before returning).
    /// </summary>
    private async Task<(ComposerProcess? Composer, string? Detail)> TryStartComposerAsync(CancellationToken cancellationToken)
    {
        var plan = BuildPlan();
        var sequence = Interlocked.Increment(ref _composerCounter);
        var label = $"C{sequence}";
        var next = new ComposerProcess(label, plan, _executable, _buses, RoutedSources(), _mixer, _redactor.Redact)
        {
            PreviewConsumerReady = () => _previewOwnership.MayOffer(sequence) && (PreviewConsumerReady?.Invoke() ?? true),
        };
        next.PreviewFrameReady = OnComposerPreviewFrame;
        lock (_sync)
        {
            _composersByLabel[label] = next;
        }

        next.Start();
        var ready = new List<Task>();
        if (plan.Preview is not null)
        {
            ready.Add(next.FirstPreviewFrame);
        }

        foreach (var encode in plan.Encodes)
        {
            ready.Add(next.FirstKeyframe(encode.BusId));
        }

        var all = Task.WhenAll(ready);
        var completed = await Task.WhenAny(all, next.Exited, Task.Delay(SwapTimeout, cancellationToken)).ConfigureAwait(false);
        if (completed == all && all.Status == TaskStatus.RanToCompletion)
        {
            return (next, null);
        }

        var detail = next.Diagnostics;
        await next.StopAsync().ConfigureAwait(false);
        lock (_sync)
        {
            _composersByLabel.Remove(label);
        }

        return (null, detail);
    }

    private async Task WatchComposerAsync(ComposerProcess composer)
    {
        await composer.Exited.ConfigureAwait(false);
        if (composer.StopRequested || _lifetime is null || _lifetime.IsCancellationRequested)
        {
            return;
        }

        // The composer crashed. Outputs keep their connections; start a replacement.
        Log("error", $"The composer stopped unexpectedly (exit {composer.ExitCode}). Restarting it; outputs stay connected. {composer.Diagnostics}");
        SetState(EngineState.Recovering, "Recovering the composition.");
        var delay = TimeSpan.FromSeconds(1);
        while (_lifetime is { IsCancellationRequested: false } lifetime)
        {
            try
            {
                await _gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (!ReferenceEquals(_composer, composer))
                {
                    return;
                }

                await SwapComposerAsync("recovery", lifetime.Token).ConfigureAwait(false);
                SetState(EngineState.Running, "Composition recovered.");
                return;
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                Log("error", $"Recovery attempt failed: {exception.Message}");
            }
            finally
            {
                _gate.Release();
            }

            try
            {
                await Task.Delay(delay, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
        }
    }

    private void OnComposerPreviewFrame(ComposerProcess source, PreviewFrame frame)
    {
        // During a hand-over both composers produce frames. The preview follows the newest
        // composer as soon as it has a frame, and never goes back to an older one.
        // The consumer already reserved its slot for this frame, so it is delivered even if a newer
        // composer took over in between: dropping it here would leak the reservation and freeze
        // the preview after the hand-over.
        var sequence = int.Parse(source.Label.AsSpan(1), System.Globalization.CultureInfo.InvariantCulture);
        _previewOwnership.Delivered(sequence);
        if (PreviewFrameReady is not { } handler)
        {
            frame.Dispose();
            return;
        }

        handler(frame);
    }

    private async Task WaitForBusAsync(string busId, CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.StartNew();
        while (!_buses[busId].HasActiveGeneration)
        {
            if (deadline.Elapsed > SwapTimeout)
            {
                throw new TimeoutException("The encoder did not produce a picture in time.");
            }

            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ encode profiles

    private void AcquireProfile(string busId, EncodeProfile profile, int users)
    {
        lock (_sync)
        {
            if (_liveProfiles.TryGetValue(busId, out var existing) && existing.Users > 0)
            {
                // A live encode keeps its settings until every output using it has stopped.
                _liveProfiles[busId] = (existing.Profile, existing.Users + users);
            }
            else
            {
                _liveProfiles[busId] = (profile, users);
            }
        }
    }

    private void ReleaseProfile(string busId, int users)
    {
        lock (_sync)
        {
            if (_liveProfiles.TryGetValue(busId, out var existing))
            {
                var remaining = existing.Users - users;
                if (remaining <= 0)
                {
                    _liveProfiles.Remove(busId);
                }
                else
                {
                    _liveProfiles[busId] = (existing.Profile, remaining);
                }
            }
        }
    }

    private bool IsProfileLive(string busId)
    {
        lock (_sync)
        {
            return _liveProfiles.TryGetValue(busId, out var profile) && profile.Users > 0;
        }
    }

    private void OnOutputStatus(ProgramOutput output, OutputStatus status)
    {
        OutputChanged?.Invoke(status);
        if (status.State is not (OutputState.Stopped or OutputState.Failed))
        {
            return;
        }

        string? busId = null;
        lock (_sync)
        {
            if (output is BroadcastOutput broadcast && _destinations.TryGetValue(broadcast.Id, out var known) && ReferenceEquals(known, broadcast))
            {
                _destinations.Remove(broadcast.Id);
                busId = StreamBusId;
            }
            else if (output is RecordingOutput recording && ReferenceEquals(_recording, recording))
            {
                busId = _recordingBusId;
                _recording = null;
                _recordingBusId = null;
            }
        }

        if (busId is null)
        {
            return;
        }

        Log(status.State == OutputState.Failed ? "error" : "info", status.Detail);
        ReleaseProfile(busId, 1);
        _ = DropUnusedEncodesAsync();
    }

    private async Task DropUnusedEncodesAsync()
    {
        // Give a quick stop/start (for example restarting a recording) a moment before the
        // encoder is released; the hand-over is invisible either way.
        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        if (_lifetime is not { IsCancellationRequested: false } lifetime)
        {
            return;
        }

        try
        {
            await _gate.WaitAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_state is EngineState.Running or EngineState.Recovering)
            {
                await SwapIfNeededAsync("output stopped", lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or OperationCanceledException)
        {
            Log("warning", $"Could not release the unused encoder: {exception.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    // ------------------------------------------------------------------ telemetry

    private void OnVideoUnitForwarded(ProgramBusVideoUnit unit)
    {
        ComposerProcess? composer;
        lock (_sync)
        {
            _composersByLabel.TryGetValue(unit.Generation, out composer);
        }

        if (composer is null)
        {
            return;
        }

        var latency = Stopwatch.GetElapsedTime(composer.LaunchTimestamp, unit.ArrivalTimestamp).TotalMilliseconds - unit.OriginalPts / 90.0;
        if (latency is > -1000 and < 60_000)
        {
            _captureToEncode.Add(latency);
        }
    }

    private void OnBusSwitched(ProgramBusSwitch change)
    {
        if (!string.IsNullOrEmpty(change.FromGeneration))
        {
            _lastSeamMilliseconds = change.GapMilliseconds;
        }
    }

    private void SetState(EngineState state, string detail)
    {
        lock (_sync)
        {
            _state = state;
        }

        StateChanged?.Invoke(state, detail);
    }

    private void Log(string severity, string message)
    {
        var entry = new EngineEvent(DateTimeOffset.Now, severity, _redactor.Redact(message));
        lock (_sync)
        {
            _events.Add(entry);
            if (_events.Count > 200)
            {
                _events.RemoveAt(0);
            }
        }

        EventLogged?.Invoke(entry);
    }
}
