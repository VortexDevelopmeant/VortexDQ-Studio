using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using VortexDQStudio.Production.Audio;
using VortexDQStudio.Production.Runtime;
using VortexDQStudio.Production.Sources;
using VortexDQStudio.Production.Transport;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production.Composition;

/// <summary>Live figures from one composer.</summary>
public sealed record ComposerMetrics(
    string Label,
    double PreviewFramesPerSecond,
    long PreviewFrames,
    long PreviewFramesDropped,
    LatencySummary CaptureToPreview,
    double? Speed,
    long DuplicatedFrames,
    long DroppedFrames,
    double? CpuPercent,
    long MemoryBytes,
    long RoutedFramesWritten,
    long RoutedFramesLate);

/// <summary>Rolling statistics of a latency measurement, in milliseconds.</summary>
public sealed record LatencySummary(int Samples, double? Average, double? P95, double? Maximum)
{
    public static LatencySummary Empty { get; } = new(0, null, null, null);
}

internal sealed class RollingLatency
{
    private readonly object _sync = new();
    private readonly double[] _values;
    private int _count;
    private int _next;

    public RollingLatency(int capacity = 240) => _values = new double[capacity];

    public void Add(double value)
    {
        lock (_sync)
        {
            _values[_next] = value;
            _next = (_next + 1) % _values.Length;
            _count = Math.Min(_count + 1, _values.Length);
        }
    }

    public LatencySummary Summary()
    {
        lock (_sync)
        {
            if (_count == 0)
            {
                return LatencySummary.Empty;
            }

            var copy = _values.AsSpan(0, _count).ToArray();
            Array.Sort(copy);
            return new LatencySummary(_count, copy.Average(), copy[Math.Min(copy.Length - 1, (int)Math.Ceiling(copy.Length * 0.95) - 1)], copy[^1]);
        }
    }
}

/// <summary>
/// One running composer: a single FFmpeg process that captures the desktop once, overlays the
/// routed sources, writes the preview to stdout and each encode onto its program bus.
/// </summary>
public sealed class ComposerProcess : IAsyncDisposable
{
    private const int MaxPreviewFrameBytes = 3840 * 2160 * 4;
    private readonly ComposerPlan _plan;
    private readonly string _executable;
    private readonly IReadOnlyDictionary<string, ProgramBus> _buses;
    private readonly IReadOnlyDictionary<string, IRoutedVideoSource> _videoSources;
    private readonly AudioMixer? _mixer;
    private readonly Func<string, string> _redact;
    private readonly DiagnosticTail _diagnostics;
    private readonly RollingLatency _previewLatency = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly TaskCompletionSource _firstPreviewFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, TaskCompletionSource> _firstKeyframes = new(StringComparer.Ordinal);
    private readonly List<Task> _tasks = [];
    private readonly List<IDisposable> _resources = [];
    private RoutedVideoWriter? _writer;
    private readonly Queue<long> _recentPreviewFrames = new();
    private readonly object _metricsLock = new();
    private Process? _process;
    private Task? _exitTask;
    private long _launchTimestamp;
    private long _previewFrames;
    private long _previewDropped;
    private double? _speed;
    private long _dupFrames;
    private long _dropFrames;
    private double? _cpuPercent;
    private TimeSpan _lastCpu;
    private long _lastCpuSample;
    private volatile bool _stopRequested;

    public ComposerProcess(
        string label,
        ComposerPlan plan,
        string executable,
        IReadOnlyDictionary<string, ProgramBus> buses,
        IReadOnlyDictionary<string, IRoutedVideoSource> videoSources,
        AudioMixer? mixer,
        Func<string, string> redact)
    {
        Label = label;
        _plan = plan;
        _executable = executable;
        _buses = buses;
        _videoSources = videoSources;
        _mixer = mixer;
        _redact = redact;
        _diagnostics = new DiagnosticTail(redact);
        foreach (var encode in plan.Encodes)
        {
            _firstKeyframes[encode.BusId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public string Label { get; }

    public ComposerPlan Plan => _plan;

    /// <summary>Stopwatch timestamp of launch: zero on this composer's timeline.</summary>
    public long LaunchTimestamp => _launchTimestamp;

    public Task FirstPreviewFrame => _firstPreviewFrame.Task;

    public Task Exited => _exitTask ?? Task.CompletedTask;

    public bool HasExited => _exitTask is { IsCompleted: true };

    public bool StopRequested => _stopRequested;

    public int? ExitCode { get; private set; }

    public string Diagnostics => _diagnostics.Text;

    /// <summary>Raised on the reader thread for every preview frame the consumer accepted.</summary>
    public Action<ComposerProcess, PreviewFrame>? PreviewFrameReady { get; set; }

    /// <summary>Asked before each frame; returning false drops it (UI still busy).</summary>
    public Func<bool>? PreviewConsumerReady { get; set; }

    public Task FirstKeyframe(string busId) => _firstKeyframes[busId].Task;

    public ComposerMetrics Metrics
    {
        get
        {
            double fps;
            lock (_metricsLock)
            {
                var now = Stopwatch.GetTimestamp();
                while (_recentPreviewFrames.Count > 0 && Stopwatch.GetElapsedTime(_recentPreviewFrames.Peek(), now) > TimeSpan.FromSeconds(2))
                {
                    _recentPreviewFrames.Dequeue();
                }

                fps = _recentPreviewFrames.Count / 2.0;
            }

            long memory = 0;
            try
            {
                if (_process is { HasExited: false } process)
                {
                    process.Refresh();
                    memory = process.WorkingSet64;
                }
            }
            catch (InvalidOperationException)
            {
            }

            return new ComposerMetrics(
                Label,
                fps,
                Interlocked.Read(ref _previewFrames),
                Interlocked.Read(ref _previewDropped),
                _previewLatency.Summary(),
                _speed,
                Interlocked.Read(ref _dupFrames),
                Interlocked.Read(ref _dropFrames),
                _cpuPercent,
                memory,
                _writer?.FramesWritten ?? 0,
                _writer?.FramesLate ?? 0);
        }
    }

    public void Start()
    {
        var prefix = $"vdq-{Environment.ProcessId}-{Guid.NewGuid():N}";
        var pipes = ComposerPipes.Create(_plan, prefix);
        var token = _cancellation.Token;

        NamedPipeServerStream? audioPipe = null;
        if (pipes.Audio is { } audioPath)
        {
            audioPipe = CreatePipe(audioPath, PipeDirection.Out, 64 * 1024);
        }

        if (RoutedAtlas.For(_plan) is { } atlas && pipes.Routed is { } routedPath)
        {
            _writer = new RoutedVideoWriter(atlas, _videoSources, CreatePipe(routedPath, PipeDirection.Out, atlas.FrameBytes), _plan.CanvasFps);
        }

        var encodePipes = pipes.Encodes.ToDictionary(
            entry => entry.Key,
            entry => CreatePipe(entry.Value, PipeDirection.In, 1024 * 1024),
            StringComparer.Ordinal);

        var clock = FfmpegLiveClock.Now();
        _launchTimestamp = (long)(clock.MonotonicSeconds * Stopwatch.Frequency);
        var (startInfo, _) = ComposerArguments.Build(_plan, pipes, _executable, clock);
        var process = FfmpegProcessJob.Start(startInfo)
            ?? throw new InvalidOperationException("The FFmpeg composer did not start.");
        _process = process;
        _lastCpuSample = Stopwatch.GetTimestamp();

        if (audioPipe is not null && _mixer is not null)
        {
            var sink = _mixer.AddSink(_launchTimestamp);
            _tasks.Add(Task.Run(async () =>
            {
                await audioPipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                await sink.PumpAsync(audioPipe, token).ConfigureAwait(false);
            }, token));
        }

        _writer?.Start(token);

        foreach (var (busId, pipe) in encodePipes)
        {
            var generation = _buses[busId].BeginGeneration(Label);
            _tasks.Add(Task.Run(() => PumpEncodeAsync(pipe, generation, busId, token), token));
        }

        if (_plan.Preview is { } preview)
        {
            _tasks.Add(Task.Run(() => ReadPreviewAsync(process.StandardOutput.BaseStream, preview.Width, preview.Height), token));
        }

        _tasks.Add(Task.Run(() => ReadStderrAsync(process.StandardError), token));
        _exitTask = MonitorExitAsync(process);
    }

    public async Task StopAsync()
    {
        _stopRequested = true;
        if (_process is { } process)
        {
            TryKill(process);
        }

        _cancellation.Cancel();
        if (_exitTask is not null)
        {
            await _exitTask.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cancellation.Dispose();
    }

    private async Task MonitorExitAsync(Process process)
    {
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        ExitCode = process.ExitCode;
        _cancellation.Cancel();
        _writer?.Stop();

        foreach (var task in _tasks)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        foreach (var resource in _resources)
        {
            resource.Dispose();
        }

        _firstPreviewFrame.TrySetCanceled();
        foreach (var keyframe in _firstKeyframes.Values)
        {
            keyframe.TrySetCanceled();
        }

        process.Dispose();
    }

    private async Task PumpEncodeAsync(NamedPipeServerStream pipe, BusGeneration generation, string busId, CancellationToken token)
    {
        try
        {
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            var buffer = new byte[188 * 512];
            var bus = _buses[busId];
            void OnFirst(ProgramBusVideoUnit unit)
            {
                if (unit.Generation == Label)
                {
                    _firstKeyframes[busId].TrySetResult();
                }
            }

            bus.VideoUnitForwarded += OnFirst;
            try
            {
                int read;
                while ((read = await pipe.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    generation.Push(buffer.AsSpan(0, read));
                }
            }
            finally
            {
                bus.VideoUnitForwarded -= OnFirst;
            }
        }
        finally
        {
            generation.Complete();
        }
    }

    internal async Task ReadPreviewAsync(Stream output, int width, int height)
    {
        var frameBytes = checked(width * height * 4);
        if (frameBytes > MaxPreviewFrameBytes)
        {
            throw new InvalidOperationException("The preview frame size exceeds the supported maximum.");
        }

        var pool = new PreviewFrameBufferPool(frameBytes);
        var buffer = pool.Rent();
        try
        {
            while (true)
            {
                // Always drain the pipe; when the UI is busy the frame is dropped here, so
                // FFmpeg never blocks on a full pipe and stale frames never queue up.
                var filled = 0;
                while (filled < frameBytes)
                {
                    var read = await output.ReadAsync(buffer.AsMemory(filled, frameBytes - filled)).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }

                    filled += read;
                }

                _firstPreviewFrame.TrySetResult();
                var now = Stopwatch.GetTimestamp();
                lock (_metricsLock)
                {
                    _recentPreviewFrames.Enqueue(now);
                    if (_recentPreviewFrames.Count > 1024)
                    {
                        _recentPreviewFrames.Dequeue();
                    }
                }

                Interlocked.Increment(ref _previewFrames);
                var handler = PreviewFrameReady;
                if (handler is null || PreviewConsumerReady is { } ready && !ready())
                {
                    Interlocked.Increment(ref _previewDropped);
                    continue;
                }

                var frame = new PreviewFrame(buffer, frameBytes, width, height, pool);
                try
                {
                    handler(this, frame);
                    buffer = pool.Rent();
                }
                catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or COMException)
                {
                    Interlocked.Increment(ref _previewDropped);
                    Trace.TraceError($"A preview frame could not be delivered: {exception.Message}");
                    frame.Dispose();
                    buffer = pool.Rent();
                }
            }
        }
        finally
        {
            pool.Return(buffer);
        }
    }

    private async Task ReadStderrAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            var classified = FfmpegLogParser.Classify(line);
            switch (classified.Kind)
            {
                case FfmpegLogLineKind.LatencyProbe when classified.PtsSeconds is { } pts:
                    var latency = Stopwatch.GetElapsedTime(_launchTimestamp).TotalMilliseconds - pts * 1000;
                    if (latency is > -1000 and < 60_000)
                    {
                        _previewLatency.Add(latency);
                    }

                    break;
                case FfmpegLogLineKind.Progress:
                    OnProgress(classified.Key!, classified.Value!);
                    break;
                case FfmpegLogLineKind.Diagnostic:
                    _diagnostics.Add(line);
                    break;
            }
        }
    }

    private void OnProgress(string key, string value)
    {
        switch (key)
        {
            case "speed" when value.EndsWith('x')
                && double.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var speed):
                _speed = speed;
                break;
            case "dup_frames" when long.TryParse(value, CultureInfo.InvariantCulture, out var duplicated):
                Interlocked.Exchange(ref _dupFrames, duplicated);
                break;
            case "drop_frames" when long.TryParse(value, CultureInfo.InvariantCulture, out var dropped):
                Interlocked.Exchange(ref _dropFrames, dropped);
                break;
            case "progress":
                SampleCpu();
                break;
        }
    }

    private void SampleCpu()
    {
        try
        {
            if (_process is not { HasExited: false } process)
            {
                return;
            }

            var now = Stopwatch.GetTimestamp();
            var cpu = process.TotalProcessorTime;
            var elapsed = Stopwatch.GetElapsedTime(_lastCpuSample, now);
            if (elapsed > TimeSpan.Zero && _lastCpu != TimeSpan.Zero)
            {
                _cpuPercent = Math.Clamp((cpu - _lastCpu).TotalMilliseconds / (elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100, 0, 100);
            }

            _lastCpu = cpu;
            _lastCpuSample = now;
        }
        catch (InvalidOperationException)
        {
        }
    }

    private NamedPipeServerStream CreatePipe(string path, PipeDirection direction, int bufferBytes)
    {
        var pipe = new NamedPipeServerStream(
            ComposerPipes.PipeName(path),
            direction,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            direction == PipeDirection.In ? bufferBytes : 0,
            direction == PipeDirection.Out ? bufferBytes : 0);
        _resources.Add(pipe);
        return pipe;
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
}

/// <summary>
/// Writes the newest frame of a routed source into the composer at the canvas frame rate,
/// on its own thread. The overlay filter waits for a frame newer than each desktop frame,
/// so pacing at the canvas rate bounds that wait to one frame; a blocked pipe only delays
/// this source's own writes.
/// </summary>
/// <summary>
/// Writes the <see cref="RoutedAtlas"/> into the composer at the canvas frame rate: every tick
/// it copies the newest frame of each source into its tile (black once a source has been
/// silent for two seconds) and writes the whole atlas as one frame.
/// </summary>
internal sealed class RoutedVideoWriter
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(2);
    private readonly RoutedAtlas _atlas;
    private readonly IReadOnlyDictionary<string, IRoutedVideoSource> _sources;
    private readonly NamedPipeServerStream _pipe;
    private readonly int _fps;
    private Thread? _thread;
    private CancellationToken _token;
    private long _framesWritten;
    private long _framesLate;

    public RoutedVideoWriter(RoutedAtlas atlas, IReadOnlyDictionary<string, IRoutedVideoSource> sources, NamedPipeServerStream pipe, int fps)
    {
        _atlas = atlas;
        _sources = sources;
        _pipe = pipe;
        _fps = fps;
    }

    public long FramesWritten => Interlocked.Read(ref _framesWritten);

    public long FramesLate => Interlocked.Read(ref _framesLate);

    public void Start(CancellationToken token)
    {
        _token = token;
        _thread = new Thread(Run) { IsBackground = true, Name = "VortexDQ routed sources", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop() => _thread?.Join(TimeSpan.FromSeconds(2));

    private void Run()
    {
        try
        {
            _pipe.WaitForConnectionAsync(_token).GetAwaiter().GetResult();
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
            return;
        }

        using var timer = new PrecisionTimer();
        var atlas = GC.AllocateUninitializedArray<byte>(_atlas.FrameBytes);
        LatestFrameSlot.FillBlack(atlas, _atlas.Width, _atlas.Height);
        var tiles = _atlas.Tiles
            .Select(tile => (
                Tile: tile,
                Source: _sources.TryGetValue(tile.Input.SourceId, out var source) ? source : null,
                Scratch: GC.AllocateUninitializedArray<byte>(LatestFrameSlot.Yuv420Bytes(tile.Input.Width, tile.Input.Height)),
                LastSequence: new long[] { -1 }))
            .ToArray();
        var period = Stopwatch.Frequency / _fps;
        var next = Stopwatch.GetTimestamp();
        while (!_token.IsCancellationRequested)
        {
            foreach (var (tile, source, scratch, lastSequence) in tiles)
            {
                if (source is not null
                    && source.TryCopyLatest(scratch, out var sequence, out var arrival)
                    && Stopwatch.GetElapsedTime(arrival) <= StaleAfter)
                {
                    if (sequence != lastSequence[0])
                    {
                        _atlas.Blit(tile, scratch, atlas);
                        lastSequence[0] = sequence;
                    }
                }
                else if (lastSequence[0] != 0)
                {
                    _atlas.Clear(tile, atlas);
                    lastSequence[0] = 0;
                }
            }

            try
            {
                _pipe.Write(atlas);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            Interlocked.Increment(ref _framesWritten);
            next += period;
            var now = Stopwatch.GetTimestamp();
            if (now - next > period * 2)
            {
                // The composer could not take frames in time; resynchronise instead of bursting.
                Interlocked.Increment(ref _framesLate);
                next = now;
            }

            timer.WaitUntil(next, _token);
        }
    }
}
