using System.Diagnostics;
using VortexDQStudio.Production.Runtime;
using VortexDQStudio.Production.Transport;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production.Outputs;

public enum OutputKind
{
    Broadcast,
    Recording,
}

public enum OutputState
{
    Starting,
    Connecting,
    Live,
    Reconnecting,
    Stopping,
    Stopped,
    Failed,
}

/// <summary>What one output (a destination or the recorder) is doing right now.</summary>
public sealed record OutputStatus(
    string OutputId,
    string Name,
    OutputKind Kind,
    OutputState State,
    string Detail,
    DateTimeOffset? LiveSince,
    long BytesWritten,
    double BitrateKbps,
    double QueuedMilliseconds,
    long Resyncs,
    int Restarts,
    string? FilePath);

/// <summary>
/// One consumer of the shared program: an FFmpeg remux process (no re-encoding) fed from its
/// own bounded bus subscription. Starting, stopping or failing one output never touches the
/// composer, the preview or any other output.
/// </summary>
public abstract class ProgramOutput : IAsyncDisposable
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<(long Timestamp, long Bytes)> _byteSamples = new();
    private Task? _run;
    private OutputState _state = OutputState.Starting;
    private string _detail = "Starting.";
    private DateTimeOffset? _liveSince;
    private long _bytesWritten;
    private long _bytesCompleted;
    private long _resyncsCompleted;
    private long _resyncs;
    private int _restarts;
    private double _queuedMilliseconds;
    private ProgramBusSubscription? _subscription;
    private Process? _process;

    protected ProgramOutput(string id, string name, OutputKind kind, ProgramBus bus, string executable, SecretRedactor redactor)
    {
        Id = id;
        Name = name;
        Kind = kind;
        Bus = bus;
        Executable = executable;
        Redactor = redactor;
        Diagnostics = new DiagnosticTail(redactor.Redact);
    }

    public string Id { get; }

    public string Name { get; }

    public OutputKind Kind { get; }

    public ProgramBus Bus { get; }

    protected string Executable { get; }

    protected SecretRedactor Redactor { get; }

    protected DiagnosticTail Diagnostics { get; }

    public event Action<OutputStatus>? StatusChanged;

    public bool IsRunning => _run is { IsCompleted: false };

    public virtual string? FilePath => null;

    public OutputStatus Status
    {
        get
        {
            lock (_sync)
            {
                if (_subscription is { } subscription)
                {
                    var statistics = subscription.Statistics;
                    _bytesWritten = _bytesCompleted + statistics.BytesWritten;
                    _resyncs = _resyncsCompleted + statistics.Resyncs;
                    _queuedMilliseconds = statistics.QueuedMilliseconds;
                }
                else
                {
                    _bytesWritten = _bytesCompleted;
                    _resyncs = _resyncsCompleted;
                    _queuedMilliseconds = 0;
                }

                var now = Stopwatch.GetTimestamp();
                _byteSamples.Enqueue((now, _bytesWritten));
                while (_byteSamples.Count > 2 && Stopwatch.GetElapsedTime(_byteSamples.Peek().Timestamp, now) > TimeSpan.FromSeconds(3))
                {
                    _byteSamples.Dequeue();
                }

                var first = _byteSamples.Peek();
                var seconds = Stopwatch.GetElapsedTime(first.Timestamp, now).TotalSeconds;
                var bitrate = seconds > 0.5 ? (_bytesWritten - first.Bytes) * 8 / 1000.0 / seconds : 0;
                return new OutputStatus(Id, Name, Kind, _state, _detail, _liveSince, _bytesWritten, bitrate,
                    _queuedMilliseconds, _resyncs, _restarts, FilePath);
            }
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_run is not null)
            {
                throw new InvalidOperationException($"{Name} is already running.");
            }

            _run = Task.Run(RunAsync);
        }
    }


    public async Task StopAsync()
    {
        _stop.Cancel();
        SetState(OutputState.Stopping, StoppingDetail);
        var run = _run;
        if (run is not null)
        {
            await run.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stop.Dispose();
    }

    protected virtual string StoppingDetail => "Stopping.";

    protected abstract ProgramBusSubscriberOptions SubscriberOptions { get; }

    protected abstract ProcessStartInfo BuildStartInfo(int attempt);

    /// <summary>Time to wait before trying again after an unexpected exit, or null to give up.</summary>
    protected abstract TimeSpan? RetryDelay(int consecutiveFailures, TimeSpan runTime, string diagnostics, out string detail);

    protected abstract string LiveDetail { get; }

    protected abstract string StoppedDetail { get; }

    protected void SetState(OutputState state, string detail)
    {
        OutputStatus status;
        lock (_sync)
        {
            if (_state == OutputState.Stopped || _state == OutputState.Failed)
            {
                if (state is not (OutputState.Stopped or OutputState.Failed))
                {
                    return;
                }
            }

            _state = state;
            _detail = Redactor.Redact(detail);
            if (state == OutputState.Live)
            {
                _liveSince ??= DateTimeOffset.UtcNow;
            }
        }

        status = Status;
        StatusChanged?.Invoke(status);
    }

    private async Task RunAsync()
    {
        var consecutiveFailures = 0;
        var attempt = 0;
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            SetState(attempt == 0 ? OutputState.Connecting : OutputState.Reconnecting,
                attempt == 0 ? $"Opening {Name}." : $"Reconnecting {Name}.");
            var started = Stopwatch.GetTimestamp();
            var subscription = Bus.Subscribe(SubscriberOptions);
            lock (_sync)
            {
                _subscription = subscription;
            }

            int exitCode;
            try
            {
                exitCode = await RunProcessAsync(subscription, attempt, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                Diagnostics.Add($"[error] {exception.Message}");
                exitCode = -1;
            }
            finally
            {
                lock (_sync)
                {
                    var statistics = subscription.Statistics;
                    _bytesCompleted += statistics.BytesWritten;
                    _resyncsCompleted += statistics.Resyncs;
                    _subscription = null;
                }

                await subscription.DisposeAsync().ConfigureAwait(false);
            }

            if (token.IsCancellationRequested)
            {
                break;
            }

            var runTime = Stopwatch.GetElapsedTime(started);
            consecutiveFailures = runTime > TimeSpan.FromSeconds(60) ? 1 : consecutiveFailures + 1;
            attempt++;
            lock (_sync)
            {
                _restarts++;
            }

            var delay = RetryDelay(consecutiveFailures, runTime, Diagnostics.Text, out var detail);
            if (delay is null)
            {
                SetState(OutputState.Failed, detail);
                return;
            }

            SetState(OutputState.Reconnecting, $"{detail} Retrying in {delay.Value.TotalSeconds:0} s.");
            try
            {
                await Task.Delay(delay.Value, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        SetState(OutputState.Stopped, StoppedDetail);
    }

    private async Task<int> RunProcessAsync(ProgramBusSubscription subscription, int attempt, CancellationToken token)
    {
        var startInfo = BuildStartInfo(attempt);
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardOutput = false;
        startInfo.CreateNoWindow = true;
        using var process = FfmpegProcessJob.Start(startInfo)
            ?? throw new InvalidOperationException($"FFmpeg did not start for {Name}.");
        lock (_sync)
        {
            _process = process;
        }

        using var pumpStop = new CancellationTokenSource();
        var stderr = ReadStderrAsync(process.StandardError);
        var input = process.StandardInput.BaseStream;
        var pump = PumpAsync(subscription, input, pumpStop.Token);
        var live = MarkLiveWhenFlowingAsync(subscription, process, pumpStop.Token);
        var exited = process.WaitForExitAsync(CancellationToken.None);
        var stopped = Task.Delay(Timeout.Infinite, token);
        await Task.WhenAny(exited, stopped, pump).ConfigureAwait(false);
        if (!process.HasExited)
        {
            // Requested stop (or the destination refused data): close stdin so FFmpeg flushes
            // and finalises, then give it time before killing.
            pumpStop.Cancel();
            await Swallow(pump).ConfigureAwait(false);
            try
            {
                input.Close();
            }
            catch (IOException)
            {
            }

            using var grace = new CancellationTokenSource(GracefulStopTimeout);
            try
            {
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Diagnostics.Add($"[warning] {Name} did not finish in time and was stopped.");
                TryKill(process);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        pumpStop.Cancel();
        await Swallow(pump).ConfigureAwait(false);
        await Swallow(live).ConfigureAwait(false);
        await Swallow(stderr).ConfigureAwait(false);
        lock (_sync)
        {
            _process = null;
        }

        return process.ExitCode;
    }

    protected virtual TimeSpan GracefulStopTimeout => TimeSpan.FromSeconds(10);

    private static async Task PumpAsync(ProgramBusSubscription subscription, Stream input, CancellationToken token)
    {
        try
        {
            await subscription.PumpAsync(input, token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // FFmpeg exited (for example the destination closed the connection).
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task MarkLiveWhenFlowingAsync(ProgramBusSubscription subscription, Process process, CancellationToken token)
    {
        // A destination counts as live once FFmpeg has accepted data for a few seconds without
        // failing: RTMP servers that reject a key close the connection within that window.
        var deadline = Stopwatch.StartNew();
        while (!token.IsCancellationRequested && !process.HasExited)
        {
            await Task.Delay(250, token).ConfigureAwait(false);
            if (subscription.Statistics.BytesWritten > 0 && deadline.Elapsed > ConfirmLiveAfter)
            {
                SetState(OutputState.Live, LiveDetail);
                return;
            }
        }
    }

    protected virtual TimeSpan ConfirmLiveAfter => TimeSpan.FromSeconds(3);

    private async Task ReadStderrAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (FfmpegLogParser.Classify(line).Kind == FfmpegLogLineKind.Diagnostic)
            {
                Diagnostics.Add(line);
            }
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

    protected static void Add(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
    }

    protected static ProcessStartInfo CreateRemuxStartInfo(string executable)
    {
        var startInfo = new ProcessStartInfo(executable);
        Add(startInfo, "-hide_banner", "-nostats", "-loglevel", "level+warning",
            "-f", "mpegts", "-probesize", "2000000", "-analyzeduration", "1000000",
            "-i", "pipe:0", "-map", "0", "-c", "copy");
        return startInfo;
    }
}
