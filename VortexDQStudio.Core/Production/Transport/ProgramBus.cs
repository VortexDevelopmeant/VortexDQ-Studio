namespace VortexDQStudio.Production.Transport;

/// <summary>How a subscriber that cannot keep up is handled.</summary>
public sealed record ProgramBusSubscriberOptions(
    string Name,
    long MaxQueuedBytes,
    bool StartFromCachedKeyframe = true);

/// <summary>Emitted when the bus hands over from one encoder generation to the next.</summary>
/// <param name="GapMilliseconds">Program time between the last frame of the previous encoder and the first of the next.</param>
/// <param name="ShiftMilliseconds">Offset applied to the new encoder's timestamps to keep the program timeline continuous.</param>
public sealed record ProgramBusSwitch(
    string BusId,
    string FromGeneration,
    string ToGeneration,
    double GapMilliseconds,
    double ShiftMilliseconds);

/// <summary>A point-in-time view of what the bus forwarded.</summary>
public sealed record ProgramBusStatistics(
    string BusId,
    long VideoUnits,
    long AudioUnits,
    long Keyframes,
    long Bytes,
    long Switches,
    int Subscribers,
    string? ActiveGeneration);

/// <summary>A forwarded video frame, with the timestamp its own encoder gave it.</summary>
public readonly record struct ProgramBusVideoUnit(string Generation, long OriginalPts, long ArrivalTimestamp, int Bytes, bool IsKeyframe);

/// <summary>
/// The shared encoded program. Composer processes push MPEG-TS into the bus; outputs
/// (each destination, the recorder) subscribe and receive one continuous transport stream.
/// <para>
/// When the composition changes, a new composer starts while the old one keeps running
/// ("make before break"). As soon as the new encoder delivers its first IDR picture the bus
/// cuts over: the old encoder's later data is discarded and the new encoder's timestamps
/// (PTS, DTS and PCR) are shifted so that they continue the program timeline. Subscribers
/// therefore see monotonic timestamps, complete frames and continuous continuity counters:
/// an RTMP connection or an MP4 file is never closed for a scene change.
/// </para>
/// </summary>
public sealed class ProgramBus
{
    private const int MaxPendingUnits = 4096;
    private const long MaxPendingBytes = 64L * 1024 * 1024;
    private const long MaxGopCacheBytes = 48L * 1024 * 1024;
    private const long DefaultFrameDuration = MpegTs.ClockRate / 30;

    private readonly object _sync = new();
    private readonly List<ProgramBusSubscription> _subscribers = [];
    private readonly List<TsAccessUnit> _gopCache = [];
    private readonly Dictionary<int, TsAccessUnit> _tables = new();
    private BusGeneration? _active;
    private BusGeneration? _incoming;
    private long _gopCacheBytes;
    private bool _gopCacheValid;
    private long _lastVideoPts = -1;
    private long _lastVideoArrival;
    private long _lastAudioPts = -1;
    private long _frameDuration = DefaultFrameDuration;
    private long _videoUnits;
    private long _audioUnits;
    private long _keyframes;
    private long _bytes;
    private long _switches;

    public ProgramBus(string id)
    {
        Id = id;
    }

    public string Id { get; }

    /// <summary>Raised (on the ingest thread) after every hand-over, including the first activation.</summary>
    public event Action<ProgramBusSwitch>? Switched;

    /// <summary>Raised (on the ingest thread) for every forwarded video frame.</summary>
    public event Action<ProgramBusVideoUnit>? VideoUnitForwarded;

    public ProgramBusStatistics Statistics
    {
        get
        {
            lock (_sync)
            {
                return new ProgramBusStatistics(
                    Id,
                    _videoUnits,
                    _audioUnits,
                    _keyframes,
                    _bytes,
                    _switches,
                    _subscribers.Count,
                    _active?.Label);
            }
        }
    }

    public bool HasActiveGeneration
    {
        get
        {
            lock (_sync)
            {
                return _active is not null;
            }
        }
    }

    /// <summary>Starts accepting transport stream data from a new encoder instance.</summary>
    public BusGeneration BeginGeneration(string label) => new(this, label);

    public ProgramBusSubscription Subscribe(ProgramBusSubscriberOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxQueuedBytes < 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "A subscriber needs at least 1 MB of queue.");
        }

        var subscription = new ProgramBusSubscription(this, options);
        lock (_sync)
        {
            foreach (var table in _tables.Values.OrderBy(unit => unit.Pid))
            {
                subscription.Enqueue(table);
            }

            if (options.StartFromCachedKeyframe && _gopCacheValid && _gopCache.Count > 0)
            {
                subscription.StartAtCurrentPosition();
                foreach (var unit in _gopCache)
                {
                    subscription.Enqueue(unit);
                }
            }

            _subscribers.Add(subscription);
        }

        return subscription;
    }

    internal void Unsubscribe(ProgramBusSubscription subscription)
    {
        lock (_sync)
        {
            _subscribers.Remove(subscription);
        }
    }

    internal void Ingest(BusGeneration generation, List<TsAccessUnit> units)
    {
        ProgramBusSwitch? change = null;
        List<ProgramBusVideoUnit>? forwardedVideo = null;
        lock (_sync)
        {
            if (generation.IsRetired)
            {
                return;
            }

            if (_incoming is null && !ReferenceEquals(_active, generation))
            {
                _incoming = generation;
            }

            foreach (var unit in units)
            {
                if (ReferenceEquals(generation, _active))
                {
                    Forward(generation, unit, ref forwardedVideo);
                    continue;
                }

                if (!ReferenceEquals(generation, _incoming))
                {
                    continue;
                }

                generation.Pending.Add(unit);
                generation.PendingBytes += unit.Packets.Length;
                if (generation.Pending.Count > MaxPendingUnits || generation.PendingBytes > MaxPendingBytes)
                {
                    var removed = generation.Pending[0];
                    generation.PendingBytes -= removed.Packets.Length;
                    generation.Pending.RemoveAt(0);
                }

                if (unit.Kind == TsUnitKind.Video && unit.IsKeyframe && unit.Pts >= 0)
                {
                    change = FinalizeSwitch(unit, ref forwardedVideo);
                }
            }
        }

        Notify(change, forwardedVideo);
    }

    internal void Retire(BusGeneration generation)
    {
        lock (_sync)
        {
            generation.MarkRetired();
            if (ReferenceEquals(generation, _active))
            {
                _active = null;
            }
            else if (ReferenceEquals(generation, _incoming))
            {
                _incoming = null;
                generation.Pending.Clear();
                generation.PendingBytes = 0;
            }
        }
    }

    private void Notify(ProgramBusSwitch? change, List<ProgramBusVideoUnit>? forwardedVideo)
    {
        if (forwardedVideo is not null && VideoUnitForwarded is { } videoHandler)
        {
            foreach (var unit in forwardedVideo)
            {
                videoHandler(unit);
            }
        }

        if (change is not null)
        {
            Switched?.Invoke(change);
        }
    }

    private ProgramBusSwitch FinalizeSwitch(TsAccessUnit cut, ref List<ProgramBusVideoUnit>? forwardedVideo)
    {
        var previous = _active;
        var next = _incoming!;
        double gapMilliseconds = 0;
        if (_lastVideoPts < 0)
        {
            next.Shift = 0;
        }
        else
        {
            // Place the new encoder's first picture after the last forwarded one, separated by
            // the real time between their arrivals (at least one frame, at most two seconds).
            var arrivalDelta = (long)((cut.ArrivalTimestamp - _lastVideoArrival)
                * (double)MpegTs.ClockRate / System.Diagnostics.Stopwatch.Frequency);
            var gap = Math.Clamp(arrivalDelta, _frameDuration, MpegTs.ClockRate * 2L);
            var target = (_lastVideoPts + gap) % MpegTs.PtsModulus;
            next.Shift = MpegTs.Difference(target, cut.Pts);
            gapMilliseconds = gap / 90.0;
        }

        if (previous is not null)
        {
            previous.MarkRetired();
            previous.Pending.Clear();
        }

        _active = next;
        _incoming = null;

        // Video resumes exactly at the cut picture. Audio PES packets are completed sooner
        // than video ones, so audio at or after the cut may sit before it in arrival order.
        var started = false;
        foreach (var unit in next.Pending)
        {
            if (ReferenceEquals(unit, cut))
            {
                started = true;
            }

            if (unit.Kind == TsUnitKind.Table)
            {
                Forward(next, unit, ref forwardedVideo);
            }
            else if (unit.Kind == TsUnitKind.Audio)
            {
                if (unit.Pts >= 0 && MpegTs.Difference(unit.Pts, cut.Pts) >= 0)
                {
                    Forward(next, unit, ref forwardedVideo);
                }
            }
            else if (started)
            {
                Forward(next, unit, ref forwardedVideo);
            }
        }

        next.Pending.Clear();
        next.PendingBytes = 0;
        _switches++;
        return new ProgramBusSwitch(Id, previous?.Label ?? "", next.Label, gapMilliseconds, next.Shift / 90.0);
    }

    private void Forward(BusGeneration generation, TsAccessUnit original, ref List<ProgramBusVideoUnit>? forwardedVideo)
    {
        var unit = generation.Shift == 0 ? original : TsTimestampShifter.Shift(original, generation.Shift);
        if (unit.Kind == TsUnitKind.Table)
        {
            _tables[unit.Pid] = unit;
        }
        else if (unit.Kind == TsUnitKind.Video)
        {
            if (unit.Pts >= 0 && _lastVideoPts >= 0)
            {
                var delta = MpegTs.Difference(unit.Pts, _lastVideoPts);
                if (delta <= 0)
                {
                    // Never let the program timeline run backwards.
                    return;
                }

                if (delta < MpegTs.ClockRate / 4)
                {
                    _frameDuration = delta;
                }
            }

            if (unit.Pts >= 0)
            {
                _lastVideoPts = unit.Pts;
                _lastVideoArrival = unit.ArrivalTimestamp;
                (forwardedVideo ??= []).Add(new ProgramBusVideoUnit(
                    generation.Label,
                    original.Pts,
                    original.ArrivalTimestamp,
                    unit.Packets.Length,
                    unit.IsKeyframe));
            }

            _videoUnits++;
            if (unit.IsKeyframe)
            {
                _keyframes++;
                _gopCache.Clear();
                _gopCacheBytes = 0;
                _gopCacheValid = true;
            }
        }
        else if (unit.Kind == TsUnitKind.Audio)
        {
            if (unit.Pts >= 0 && _lastAudioPts >= 0 && MpegTs.Difference(unit.Pts, _lastAudioPts) <= 0)
            {
                return;
            }

            if (unit.Pts >= 0)
            {
                _lastAudioPts = unit.Pts;
            }

            _audioUnits++;
        }

        if (_gopCacheValid && unit.Kind != TsUnitKind.Table)
        {
            _gopCache.Add(unit);
            _gopCacheBytes += unit.Packets.Length;
            if (_gopCacheBytes > MaxGopCacheBytes)
            {
                _gopCache.Clear();
                _gopCacheBytes = 0;
                _gopCacheValid = false;
            }
        }

        _bytes += unit.Packets.Length;
        foreach (var subscriber in _subscribers)
        {
            subscriber.Enqueue(unit);
        }
    }
}

/// <summary>One encoder instance's contribution to a <see cref="ProgramBus"/>.</summary>
public sealed class BusGeneration
{
    private readonly ProgramBus _bus;
    private readonly TsAccessUnitAssembler _assembler = new();
    private readonly List<TsAccessUnit> _batch = [];
    private readonly object _pushLock = new();
    private bool _completed;

    internal BusGeneration(ProgramBus bus, string label)
    {
        _bus = bus;
        Label = label;
    }

    public string Label { get; }

    internal List<TsAccessUnit> Pending { get; } = [];

    internal long PendingBytes { get; set; }

    internal bool IsRetired { get; private set; }

    /// <summary>Offset (90 kHz) added to this encoder's timestamps on the program.</summary>
    internal long Shift { get; set; }

    public long SyncLosses => _assembler.SyncLosses;

    /// <summary>Feeds raw transport stream bytes as they arrive from the encoder.</summary>
    public void Push(ReadOnlySpan<byte> data)
    {
        lock (_pushLock)
        {
            if (_completed)
            {
                return;
            }

            _batch.Clear();
            _assembler.Push(data, System.Diagnostics.Stopwatch.GetTimestamp(), _batch);
            if (_batch.Count > 0)
            {
                _bus.Ingest(this, _batch);
            }
        }
    }

    /// <summary>The encoder stopped: flush complete units and leave the bus.</summary>
    public void Complete()
    {
        lock (_pushLock)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _batch.Clear();
            _assembler.Complete(System.Diagnostics.Stopwatch.GetTimestamp(), _batch);
            if (_batch.Count > 0)
            {
                _bus.Ingest(this, _batch);
            }
        }

        _bus.Retire(this);
    }

    internal void MarkRetired() => IsRetired = true;
}
