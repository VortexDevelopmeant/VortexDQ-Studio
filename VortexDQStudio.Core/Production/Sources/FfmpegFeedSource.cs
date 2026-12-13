using System.Diagnostics;
using System.IO.Pipes;
using VortexDQStudio.Production.Audio;
using VortexDQStudio.Production.Runtime;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production.Sources;

public enum SourceState
{
    Stopped,
    Starting,
    Live,
    Reconnecting,
    Failed,
}

/// <summary>Health of one live source (camera, microphone, guest feed).</summary>
public sealed record SourceHealth(
    string SourceId,
    string DisplayName,
    SourceState State,
    double FramesPerSecond,
    double? LastFrameAgeMilliseconds,
    long Frames,
    int Reconnects,
    string? LastError,
    DateTimeOffset? ConnectedAt,
    int AudioBufferedMilliseconds,
    long AudioUnderruns);

public enum FeedKind
{
    /// <summary>Raw yuv420p video on stdout, optional PCM on a named pipe.</summary>
    Video,

    /// <summary>PCM audio only, on stdout.</summary>
    Audio,
}

public sealed record FeedSourceOptions(
    string SourceId,
    string DisplayName,
    FeedKind Kind,
    int Width,
    int Height,
    Func<string?, ProcessStartInfo> BuildStartInfo,
    bool HasAudio,
    TimeSpan MaxReconnectDelay,
    TimeSpan StallTimeout,
    Func<string, string> Redact,
    bool ReconnectForever = true);

/// <summary>
/// Runs one FFmpeg process per live source and keeps it alive independently of everything
/// else: a guest that disconnects, a camera that is unplugged or a feed that stalls is
/// restarted with backoff without touching the composer, other guests or any output.
/// </summary>
public sealed class FfmpegFeedSource : IRoutedVideoSource, IAsyncDisposable
{
    private readonly FeedSourceOptions _options;
    private readonly AudioChannel? _audio;
    private readonly LatestFrameSlot? _slot;
    private readonly DiagnosticTail _diagnostics;
    private readonly object _sync = new();
    private readonly Queue<long> _recentFrames = new();
    private CancellationTokenSource? _cancellation;
    private Task? _loop;
    private Process? _process;
    private SourceState _state = SourceState.Stopped;
    private long _frames;
    private int _reconnects;
    private string? _lastError;
    private DateTimeOffset? _connectedAt;
    private long _lastFrameAt;

    public FfmpegFeedSource(FeedSourceOptions options, AudioChannel? audio)
    {
        _options = options;
        _audio = audio;
        if (options.Kind == FeedKind.Video)
        {
            _slot = new LatestFrameSlot(LatestFrameSlot.Yuv420Bytes(options.Width, options.Height));
        }

        _diagnostics = new DiagnosticTail(options.Redact);
    }

    public string SourceId => _options.SourceId;

    public string DisplayName => _options.DisplayName;

    public int Width => _options.Width;

    public int Height => _options.Height;

    public FeedKind Kind => _options.Kind;

    public event Action<SourceHealth>? HealthChanged;

    public SourceHealth Health
    {
        get
        {
            lock (_sync)
            {
                var now = Stopwatch.GetTimestamp();
                while (_recentFrames.Count > 0 && Stopwatch.GetElapsedTime(_recentFrames.Peek(), now) > TimeSpan.FromSeconds(2))
                {
                    _recentFrames.Dequeue();
                }

                return new SourceHealth(
                    SourceId,
                    DisplayName,
                    _state,
                    _recentFrames.Count / 2.0,
                    _lastFrameAt == 0 ? null : Stopwatch.GetElapsedTime(_lastFrameAt, now).TotalMilliseconds,
                    _frames,
                    _reconnects,
                    _lastError,
                    _connectedAt,
                    _audio?.BufferedMilliseconds ?? 0,
                    _audio?.Underruns ?? 0);
            }
        }
    }

    public bool TryCopyLatest(Span<byte> destination, out long sequence, out long arrivalTimestamp)
    {
        if (_slot is null)
        {
            sequence = 0;
            arrivalTimestamp = 0;
            return false;
        }

        return _slot.TryCopy(destination, out sequence, out arrivalTimestamp);
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_loop is { IsCompleted: false })
            {
                return;
            }

            _cancellation = new CancellationTokenSource();
            var token = _cancellation.Token;
            _loop = Task.Run(() => RunAsync(token));
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cancellation;
        Task? loop;
        lock (_sync)
        {
            cancellation = _cancellation;
            loop = _loop;
        }

        if (cancellation is null || loop is null)
        {
            return;
        }

        cancellation.Cancel();
        KillProcess();
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        cancellation.Dispose();
        lock (_sync)
        {
            _cancellation = null;
            _loop = null;
        }

        SetState(SourceState.Stopped, null);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            SetState(attempt == 0 ? SourceState.Starting : SourceState.Reconnecting, _lastError);
            var startedAt = Stopwatch.GetTimestamp();
            string? failure;
            try
            {
                failure = await RunOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException
                or System.ComponentModel.Win32Exception or TimeoutException)
            {
                failure = exception.Message;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            attempt++;
            lock (_sync)
            {
                _reconnects++;
                _lastError = failure;
                _connectedAt = null;
            }

            _audio?.Reset();
            if (!_options.ReconnectForever && attempt >= 3)
            {
                SetState(SourceState.Failed, failure);
                return;
            }

            // A source that ran for a while starts over with a short delay.
            if (Stopwatch.GetElapsedTime(startedAt) > TimeSpan.FromSeconds(30))
            {
                delay = TimeSpan.FromSeconds(1);
            }

            SetState(SourceState.Reconnecting, failure);
            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.MaxReconnectDelay.Ticks));
        }
    }

    private async Task<string?> RunOnceAsync(CancellationToken cancellationToken)
    {
        NamedPipeServerStream? audioPipe = null;
        string? audioPipePath = null;
        if (_options.Kind == FeedKind.Video && _options.HasAudio && _audio is not null)
        {
            var name = $"vdq-src-{Environment.ProcessId}-{Guid.NewGuid():N}";
            audioPipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 256 * 1024, 0);
            audioPipePath = $@"\\.\pipe\{name}";
        }

        var startInfo = _options.BuildStartInfo(audioPipePath);
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.CreateNoWindow = true;
        using var process = FfmpegProcessJob.Start(startInfo)
            ?? throw new InvalidOperationException($"FFmpeg did not start for {DisplayName}.");
        lock (_sync)
        {
            _process = process;
        }

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stderr = ReadDiagnosticsAsync(process.StandardError);
        var stdout = _options.Kind == FeedKind.Video
            ? ReadVideoAsync(process.StandardOutput.BaseStream, stall.Token)
            : ReadAudioAsync(process.StandardOutput.BaseStream, stall.Token);
        var audio = audioPipe is null ? Task.CompletedTask : ReadAudioPipeAsync(audioPipe, stall.Token);
        var watchdog = WatchForStallAsync(process, stall.Token);
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        stall.Cancel();
        await Task.WhenAll(
            Swallow(stdout),
            Swallow(stderr),
            Swallow(audio),
            Swallow(watchdog)).ConfigureAwait(false);
        audioPipe?.Dispose();
        lock (_sync)
        {
            _process = null;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        var detail = _diagnostics.Text;
        return string.IsNullOrWhiteSpace(detail)
            ? $"{DisplayName} stopped (FFmpeg exit code {process.ExitCode})."
            : $"{DisplayName} stopped: {detail.Split(Environment.NewLine).Last()}";
    }

    private async Task ReadVideoAsync(Stream output, CancellationToken cancellationToken)
    {
        var frameBytes = _slot!.FrameBytes;
        var buffer = GC.AllocateUninitializedArray<byte>(frameBytes);
        while (!cancellationToken.IsCancellationRequested)
        {
            var filled = 0;
            while (filled < frameBytes)
            {
                var read = await output.ReadAsync(buffer.AsMemory(filled, frameBytes - filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                filled += read;
            }

            _slot.Publish(buffer);
            OnFrame();
        }
    }

    private async Task ReadAudioAsync(Stream output, CancellationToken cancellationToken)
    {
        var buffer = new byte[AudioMixer.BlockFrames * AudioMixer.Channels * 2];
        int read;
        while ((read = await output.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            _audio?.WritePcm16(buffer.AsSpan(0, read));
            OnFrame();
        }
    }

    private async Task ReadAudioPipeAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[AudioMixer.BlockFrames * AudioMixer.Channels * 2];
        int read;
        while ((read = await pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            _audio?.WritePcm16(buffer.AsSpan(0, read));
        }
    }

    private async Task ReadDiagnosticsAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            var classified = FfmpegLogParser.Classify(line);
            if (classified.Kind == FfmpegLogLineKind.Diagnostic)
            {
                _diagnostics.Add(line);
            }
        }
    }

    private async Task WatchForStallAsync(Process process, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            long last;
            lock (_sync)
            {
                last = _lastFrameAt;
            }

            var reference = last == 0 || last < started ? started : last;
            var limit = last == 0 || last < started ? _options.StallTimeout * 3 : _options.StallTimeout;
            if (Stopwatch.GetElapsedTime(reference) > limit)
            {
                _diagnostics.Add($"[warning] No data from {DisplayName} for {limit.TotalSeconds:0} s; restarting the feed.");
                TryKill(process);
                return;
            }
        }
    }

    private void OnFrame()
    {
        var now = Stopwatch.GetTimestamp();
        var becameLive = false;
        lock (_sync)
        {
            _frames++;
            _lastFrameAt = now;
            _recentFrames.Enqueue(now);
            if (_recentFrames.Count > 512)
            {
                _recentFrames.Dequeue();
            }

            if (_state != SourceState.Live)
            {
                _state = SourceState.Live;
                _connectedAt = DateTimeOffset.UtcNow;
                _lastError = null;
                becameLive = true;
            }
        }

        if (becameLive)
        {
            HealthChanged?.Invoke(Health);
        }
    }

    private void SetState(SourceState state, string? error)
    {
        lock (_sync)
        {
            if (_state == state && _lastError == error)
            {
                return;
            }

            _state = state;
            _lastError = error;
            if (state != SourceState.Live)
            {
                _slot?.Clear();
            }
        }

        HealthChanged?.Invoke(Health);
    }

    private void KillProcess()
    {
        Process? process;
        lock (_sync)
        {
            process = _process;
        }

        if (process is not null)
        {
            TryKill(process);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static async Task Swallow(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
