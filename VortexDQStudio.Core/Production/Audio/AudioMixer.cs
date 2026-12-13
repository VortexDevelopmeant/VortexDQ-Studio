using System.Diagnostics;
using System.Threading.Channels;
using VortexDQStudio.Production.Runtime;

namespace VortexDQStudio.Production.Audio;

/// <summary>Level of one mixer channel, for meters and voice activity.</summary>
public sealed record AudioChannelLevel(string ChannelId, double RmsDbfs, double PeakDbfs, bool Speaking, bool Muted);

/// <summary>Raised when a channel starts or stops carrying speech.</summary>
public sealed record SpeakingChange(string ChannelId, bool Speaking, double LevelDbfs, DateTimeOffset At);

/// <summary>
/// The production's audio mixer. Microphone and guest sources push 48 kHz stereo PCM;
/// a real-time thread mixes 10 ms blocks with live gains (no FFmpeg restart for a fader
/// change), measures levels, detects who is speaking, and feeds every composer that needs
/// program audio. Each source has its own jitter buffer, so a stalled guest only goes
/// silent instead of stalling the mix.
/// </summary>
public sealed class AudioMixer : IAsyncDisposable
{
    public const int SampleRate = 48_000;
    public const int Channels = 2;
    public const int BlockFrames = SampleRate / 100;
    private const int LevelIntervalBlocks = 5;

    private readonly object _sync = new();
    private readonly Dictionary<string, AudioChannel> _channels = new(StringComparer.Ordinal);
    private readonly List<AudioSink> _sinks = [];
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Thread _thread;
    private double _masterGain = 1.0;
    private bool _masterMuted;
    private long _blocksMixed;
    private long _blocksSkipped;

    public AudioMixer()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "VortexDQ audio mixer", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public event Action<IReadOnlyList<AudioChannelLevel>>? LevelsUpdated;

    public event Action<SpeakingChange>? SpeakingChanged;

    public long BlocksMixed => Interlocked.Read(ref _blocksMixed);

    public long BlocksSkipped => Interlocked.Read(ref _blocksSkipped);

    public AudioChannel GetOrAddChannel(string channelId)
    {
        lock (_sync)
        {
            if (!_channels.TryGetValue(channelId, out var channel))
            {
                channel = new AudioChannel(channelId);
                _channels.Add(channelId, channel);
            }

            return channel;
        }
    }

    public void RemoveChannel(string channelId)
    {
        lock (_sync)
        {
            _channels.Remove(channelId);
        }
    }

    public IReadOnlyList<string> ChannelIds
    {
        get
        {
            lock (_sync)
            {
                return _channels.Keys.ToArray();
            }
        }
    }

    public void SetMaster(double gainDb, bool muted)
    {
        Volatile.Write(ref _masterGain, DbToLinear(gainDb));
        Volatile.Write(ref _masterMuted, muted);
    }

    /// <summary>
    /// Adds an output for a composer launched at <paramref name="launchTimestamp"/>. The sink
    /// first writes silence for the time between launch and connection so that sample zero
    /// corresponds to the launch instant on the composer's timeline.
    /// </summary>
    public AudioSink AddSink(long launchTimestamp)
    {
        var sink = new AudioSink(this, launchTimestamp);
        lock (_sync)
        {
            _sinks.Add(sink);
        }

        return sink;
    }

    internal void RemoveSink(AudioSink sink)
    {
        lock (_sync)
        {
            _sinks.Remove(sink);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cancellation.Cancel();
        await Task.Run(() => _thread.Join(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        AudioSink[] sinks;
        lock (_sync)
        {
            sinks = _sinks.ToArray();
            _sinks.Clear();
        }

        foreach (var sink in sinks)
        {
            sink.Close();
        }

        _cancellation.Dispose();
    }

    internal static double DbToLinear(double db) => db <= -96 ? 0 : Math.Pow(10, db / 20);

    internal static double LinearToDb(double value) => value <= 1e-6 ? -120 : 20 * Math.Log10(value);

    private void Run()
    {
        using var timer = new PrecisionTimer();
        var mix = new float[BlockFrames * Channels];
        var scratch = new float[BlockFrames * Channels];
        var pcm = new byte[BlockFrames * Channels * 2];
        var blockTicks = Stopwatch.Frequency / 100;
        var next = Stopwatch.GetTimestamp() + blockTicks;
        var levelCounter = 0;
        var token = _cancellation.Token;
        while (!token.IsCancellationRequested)
        {
            timer.WaitUntil(next, token);
            if (token.IsCancellationRequested)
            {
                break;
            }

            // Produce every block that is due; if the thread was starved for more than
            // 200 ms, skip ahead rather than bursting a backlog into the program.
            var behind = (Stopwatch.GetTimestamp() - next) / blockTicks;
            if (behind > 20)
            {
                Interlocked.Add(ref _blocksSkipped, behind);
                next += behind * blockTicks;
            }

            AudioChannel[] channels;
            AudioSink[] sinks;
            lock (_sync)
            {
                channels = _channels.Values.ToArray();
                sinks = _sinks.ToArray();
            }

            Array.Clear(mix);
            foreach (var channel in channels)
            {
                channel.ReadBlock(scratch);
                var gain = channel.EffectiveGain;
                if (gain > 0)
                {
                    for (var index = 0; index < mix.Length; index++)
                    {
                        mix[index] += scratch[index] * (float)gain;
                    }
                }
            }

            var master = Volatile.Read(ref _masterMuted) ? 0 : Volatile.Read(ref _masterGain);
            for (var index = 0; index < mix.Length; index++)
            {
                var sample = Math.Clamp(mix[index] * master, -1.0, 1.0);
                var value = (short)Math.Round(sample * short.MaxValue);
                pcm[index * 2] = (byte)value;
                pcm[index * 2 + 1] = (byte)(value >> 8);
            }

            foreach (var sink in sinks)
            {
                sink.Enqueue(pcm);
            }

            Interlocked.Increment(ref _blocksMixed);
            next += blockTicks;
            if (++levelCounter >= LevelIntervalBlocks)
            {
                levelCounter = 0;
                PublishLevels(channels);
            }
        }
    }

    private void PublishLevels(AudioChannel[] channels)
    {
        var levels = new List<AudioChannelLevel>(channels.Length);
        var now = DateTimeOffset.UtcNow;
        foreach (var channel in channels)
        {
            var (rms, peak, speakingChanged, speaking) = channel.TakeLevels(now);
            levels.Add(new AudioChannelLevel(channel.Id, rms, peak, speaking, channel.Muted));
            if (speakingChanged)
            {
                SpeakingChanged?.Invoke(new SpeakingChange(channel.Id, speaking, rms, now));
            }
        }

        LevelsUpdated?.Invoke(levels);
    }
}

/// <summary>One mixer input (microphone or a guest) with its own jitter buffer.</summary>
public sealed class AudioChannel
{
    private const int CapacityFrames = AudioMixer.SampleRate; // one second
    private const int StartFrames = AudioMixer.SampleRate * 40 / 1000;
    // Network audio (SRT guests) arrives with jitter; 250 ms of headroom before dropping keeps
    // bursts intact while still bounding latency (excess is trimmed back to StartFrames).
    private const int MaxFrames = AudioMixer.SampleRate * 250 / 1000;
    private readonly object _sync = new();
    private readonly float[] _ring = new float[CapacityFrames * AudioMixer.Channels];
    private readonly VoiceActivityDetector _voice = new();
    private int _readFrame;
    private int _frames;
    private bool _primed;
    private double _gain = 1.0;
    private bool _muted;
    private double _sumSquares;
    private double _peak;
    private long _levelSamples;
    private long _underruns;
    private long _overflowDrops;
    private byte _pendingByte;
    private bool _hasPendingByte;

    internal AudioChannel(string id)
    {
        Id = id;
    }

    public string Id { get; }

    public bool Muted => Volatile.Read(ref _muted);

    internal double EffectiveGain => Volatile.Read(ref _muted) ? 0 : Volatile.Read(ref _gain);

    public long Underruns => Interlocked.Read(ref _underruns);

    public long OverflowDrops => Interlocked.Read(ref _overflowDrops);

    public int BufferedMilliseconds
    {
        get
        {
            lock (_sync)
            {
                return _frames * 1000 / AudioMixer.SampleRate;
            }
        }
    }

    public void SetGain(double gainDb, bool muted)
    {
        Volatile.Write(ref _gain, AudioMixer.DbToLinear(gainDb));
        Volatile.Write(ref _muted, muted);
    }

    /// <summary>Appends interleaved signed 16-bit little-endian stereo samples.</summary>
    public void WritePcm16(ReadOnlySpan<byte> data)
    {
        lock (_sync)
        {
            if (_hasPendingByte && data.Length > 0)
            {
                Span<byte> pair = [_pendingByte, data[0]];
                WriteSamples(pair);
                data = data[1..];
                _hasPendingByte = false;
            }

            var whole = data.Length & ~1;
            WriteSamples(data[..whole]);
            if (whole < data.Length)
            {
                _pendingByte = data[whole];
                _hasPendingByte = true;
            }
        }
    }

    /// <summary>Forgets buffered audio (for example when the source reconnects).</summary>
    public void Reset()
    {
        lock (_sync)
        {
            _frames = 0;
            _readFrame = 0;
            _primed = false;
            _hasPendingByte = false;
        }
    }

    internal void ReadBlock(float[] destination)
    {
        lock (_sync)
        {
            Array.Clear(destination);
            if (!_primed)
            {
                if (_frames < StartFrames)
                {
                    return;
                }

                _primed = true;
            }

            if (_frames > MaxFrames)
            {
                // The source runs faster than the mix clock (or burst after a stall):
                // drop the excess so latency stays bounded.
                var excess = _frames - StartFrames;
                _readFrame = (_readFrame + excess) % CapacityFrames;
                _frames -= excess;
                Interlocked.Add(ref _overflowDrops, excess);
            }

            var available = Math.Min(_frames, AudioMixer.BlockFrames);
            for (var frame = 0; frame < available; frame++)
            {
                var source = ((_readFrame + frame) % CapacityFrames) * AudioMixer.Channels;
                destination[frame * 2] = _ring[source];
                destination[frame * 2 + 1] = _ring[source + 1];
            }

            _readFrame = (_readFrame + available) % CapacityFrames;
            _frames -= available;
            if (available < AudioMixer.BlockFrames)
            {
                Interlocked.Increment(ref _underruns);
                _primed = false;
            }

            for (var index = 0; index < available * 2; index++)
            {
                var sample = destination[index];
                _sumSquares += sample * sample;
                var magnitude = Math.Abs(sample);
                if (magnitude > _peak)
                {
                    _peak = magnitude;
                }
            }

            _levelSamples += AudioMixer.BlockFrames * 2;
        }
    }

    internal (double Rms, double Peak, bool SpeakingChanged, bool Speaking) TakeLevels(DateTimeOffset now)
    {
        double rms;
        double peak;
        lock (_sync)
        {
            rms = _levelSamples == 0 ? 0 : Math.Sqrt(_sumSquares / _levelSamples);
            peak = _peak;
            _sumSquares = 0;
            _peak = 0;
            _levelSamples = 0;
        }

        var rmsDb = AudioMixer.LinearToDb(rms);
        var changed = _voice.Update(rmsDb, now);
        return (rmsDb, AudioMixer.LinearToDb(peak), changed, _voice.Speaking);
    }

    private void WriteSamples(ReadOnlySpan<byte> data)
    {
        var samples = data.Length / 2;
        var frames = samples / AudioMixer.Channels;
        for (var frame = 0; frame < frames; frame++)
        {
            if (_frames >= CapacityFrames)
            {
                _readFrame = (_readFrame + 1) % CapacityFrames;
                _frames--;
                Interlocked.Increment(ref _overflowDrops);
            }

            var write = ((_readFrame + _frames) % CapacityFrames) * AudioMixer.Channels;
            var offset = frame * 4;
            _ring[write] = (short)(data[offset] | (data[offset + 1] << 8)) / 32768f;
            _ring[write + 1] = (short)(data[offset + 2] | (data[offset + 3] << 8)) / 32768f;
            _frames++;
        }
    }
}

/// <summary>
/// Speech detection on 50 ms RMS levels: an adaptive noise floor, a short attack and a long
/// release so that pauses between words do not toggle the state.
/// </summary>
public sealed class VoiceActivityDetector
{
    private readonly double _minimumSpeechDb;
    private readonly double _marginDb;
    private readonly TimeSpan _attack;
    private readonly TimeSpan _release;
    private double _noiseFloorDb = -70;
    private DateTimeOffset? _aboveSince;
    private DateTimeOffset _lastAbove;

    public VoiceActivityDetector(double minimumSpeechDb = -48, double marginDb = 12, TimeSpan? attack = null, TimeSpan? release = null)
    {
        _minimumSpeechDb = minimumSpeechDb;
        _marginDb = marginDb;
        _attack = attack ?? TimeSpan.FromMilliseconds(150);
        _release = release ?? TimeSpan.FromMilliseconds(700);
    }

    public bool Speaking { get; private set; }

    public double NoiseFloorDb => _noiseFloorDb;

    /// <summary>Returns true when the speaking state changed.</summary>
    public bool Update(double levelDb, DateTimeOffset now)
    {
        // The noise floor follows quiet periods quickly downwards and loud ones only slowly.
        _noiseFloorDb = levelDb < _noiseFloorDb
            ? _noiseFloorDb + (levelDb - _noiseFloorDb) * 0.3
            : _noiseFloorDb + (levelDb - _noiseFloorDb) * 0.005;
        var threshold = Math.Max(_minimumSpeechDb, _noiseFloorDb + _marginDb);
        var above = levelDb >= threshold;
        if (above)
        {
            _aboveSince ??= now;
            _lastAbove = now;
        }
        else
        {
            _aboveSince = null;
        }

        var previous = Speaking;
        if (!Speaking && _aboveSince is { } since && now - since >= _attack)
        {
            Speaking = true;
        }
        else if (Speaking && !above && now - _lastAbove >= _release)
        {
            Speaking = false;
        }

        return previous != Speaking;
    }
}

/// <summary>A bounded queue of mixed PCM toward one composer.</summary>
public sealed class AudioSink
{
    private readonly AudioMixer _mixer;
    private readonly long _launchTimestamp;
    private readonly Channel<byte[]> _blocks = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(50)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = true,
    });

    internal AudioSink(AudioMixer mixer, long launchTimestamp)
    {
        _mixer = mixer;
        _launchTimestamp = launchTimestamp;
    }

    internal void Enqueue(byte[] block) => _blocks.Writer.TryWrite((byte[])block.Clone());

    internal void Close() => _blocks.Writer.TryComplete();

    /// <summary>Writes pre-roll silence then the live mix into the composer's audio pipe.</summary>
    public async Task PumpAsync(Stream pipe, CancellationToken cancellationToken)
    {
        try
        {
            var elapsed = Stopwatch.GetElapsedTime(_launchTimestamp);
            var prerollFrames = (long)(elapsed.TotalSeconds * AudioMixer.SampleRate);
            var silence = new byte[AudioMixer.BlockFrames * AudioMixer.Channels * 2];
            var remainingBytes = prerollFrames * AudioMixer.Channels * 2;

            // Discard blocks mixed before the pipe connected: the pre-roll stands in for them.
            while (_blocks.Reader.TryRead(out _))
            {
            }

            while (remainingBytes > 0)
            {
                var count = (int)Math.Min(silence.Length, remainingBytes);
                await pipe.WriteAsync(silence.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                remainingBytes -= count;
            }

            await foreach (var block in _blocks.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await pipe.WriteAsync(block, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
            // The composer exited.
        }
        finally
        {
            _mixer.RemoveSink(this);
            Close();
        }
    }
}
