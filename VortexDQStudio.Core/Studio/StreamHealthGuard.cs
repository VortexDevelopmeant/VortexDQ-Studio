namespace VortexDQStudio.Studio;

/// <summary>One look at the live stream's health (taken every couple of seconds while live).</summary>
public sealed record StreamHealthSample(
    DateTimeOffset At,
    double? EncoderSpeed,
    long DroppedFrames,
    long DuplicatedFrames,
    int TargetFps,
    double MaxQueuedMilliseconds,
    long Resyncs);

/// <summary>What the guard decided, with a reason a creator can understand.</summary>
public sealed record StreamHealthAction(QualityPreset Preset, string Reason);

/// <summary>
/// "Keep my stream smooth": watches a live stream and, when it stays unhealthy (the PC cannot
/// encode in real time, frames are being dropped, or the upload is backing up), picks the next
/// lower streaming preset. It reacts only to problems that last, waits after each step so the
/// change can take effect, and never goes above the quality the creator chose.
/// </summary>
public sealed class StreamHealthGuard
{
    public static readonly TimeSpan SustainedFor = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan CooldownAfterStep = TimeSpan.FromSeconds(30);
    private const double SlowEncoder = 0.95;          // below this the encoder falls behind real time
    private const double DroppedShare = 0.05;          // more than 5% of frames dropped
    private const double QueueLimitMilliseconds = 2500; // the upload is seconds behind

    private StreamHealthSample? _previous;
    private DateTimeOffset? _unhealthySince;
    private DateTimeOffset _quietUntil = DateTimeOffset.MinValue;
    private bool _reportedFloor;

    /// <summary>The preset the stream uses now (the creator's choice or an earlier step down).</summary>
    public QualityPreset Current { get; private set; }

    public StreamHealthGuard(QualityPreset start) => Current = start;

    /// <summary>The problem seen in the last sample, or null when it was healthy.</summary>
    public string? LastProblem { get; private set; }

    /// <summary>Feeds one sample; returns a lower preset when the stream has been unhealthy long enough.</summary>
    public StreamHealthAction? Observe(StreamHealthSample sample)
    {
        var previous = _previous;
        _previous = sample;
        if (previous is null || sample.At <= previous.At)
        {
            return null;
        }

        LastProblem = Diagnose(previous, sample);
        if (LastProblem is null)
        {
            _unhealthySince = null;
            return null;
        }

        _unhealthySince ??= sample.At;
        if (sample.At < _quietUntil || sample.At - _unhealthySince < SustainedFor)
        {
            return null;
        }

        var lower = QualityPresets.Streaming
            .Where(preset => preset.BitrateKbps < Current.BitrateKbps)
            .OrderByDescending(preset => preset.BitrateKbps)
            .FirstOrDefault();
        if (lower is null)
        {
            // Already at the lowest preset: say so once instead of stepping forever.
            if (_reportedFloor)
            {
                return null;
            }

            _reportedFloor = true;
            return new StreamHealthAction(Current, $"{LastProblem} The stream is already at the lowest quality; close other heavy programs or stream to fewer platforms.");
        }

        Current = lower;
        _unhealthySince = null;
        _quietUntil = sample.At + CooldownAfterStep;
        return new StreamHealthAction(lower, LastProblem);
    }

    internal static string? Diagnose(StreamHealthSample previous, StreamHealthSample now)
    {
        var seconds = (now.At - previous.At).TotalSeconds;
        var expectedFrames = Math.Max(1, now.TargetFps * seconds);
        var dropped = Math.Max(0, now.DroppedFrames - previous.DroppedFrames);

        if (now.EncoderSpeed is { } speed && speed < SlowEncoder)
        {
            return $"Your PC is encoding at {speed:0.00}x real time, so viewers would see stutter.";
        }

        if (dropped / expectedFrames > DroppedShare)
        {
            return $"Your PC dropped {dropped} frames in {seconds:0} s.";
        }

        if (now.MaxQueuedMilliseconds > QueueLimitMilliseconds || now.Resyncs > previous.Resyncs)
        {
            return "Your upload can't keep up: the stream was falling seconds behind.";
        }

        return null;
    }
}
