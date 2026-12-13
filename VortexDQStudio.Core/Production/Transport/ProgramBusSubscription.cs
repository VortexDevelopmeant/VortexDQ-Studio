using System.Buffers;

namespace VortexDQStudio.Production.Transport;

/// <summary>Live counters for one output's view of the program.</summary>
public sealed record ProgramBusSubscriptionStatistics(
    string Name,
    long BytesWritten,
    long UnitsWritten,
    long UnitsDropped,
    long Resyncs,
    long QueuedBytes,
    double QueuedMilliseconds);

/// <summary>
/// A bounded, independent queue between the shared program and one output process.
/// A slow output only ever drops its own data (back to the next keyframe); it can never
/// block the encoder, the preview or other outputs. Continuity counters are rewritten per
/// subscriber so a resynchronised stream is still a valid transport stream.
/// </summary>
public sealed class ProgramBusSubscription : IAsyncDisposable
{
    private const int WriteBatchBytes = 256 * 1024;

    private readonly ProgramBus _bus;
    private readonly object _sync = new();
    private readonly Queue<TsAccessUnit> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly int[] _continuity = new int[8192];
    private long _queuedBytes;
    private long _bytesWritten;
    private long _unitsWritten;
    private long _unitsDropped;
    private long _resyncs;
    private bool _waitingForKeyframe = true;
    private bool _closed;

    internal ProgramBusSubscription(ProgramBus bus, ProgramBusSubscriberOptions options)
    {
        _bus = bus;
        Options = options;
        Array.Fill(_continuity, -1);
    }

    public ProgramBusSubscriberOptions Options { get; }

    public ProgramBusSubscriptionStatistics Statistics
    {
        get
        {
            lock (_sync)
            {
                double queuedMilliseconds = 0;
                if (_queue.Count > 1)
                {
                    long first = -1;
                    long last = -1;
                    foreach (var unit in _queue)
                    {
                        if (unit.Kind != TsUnitKind.Video || unit.Pts < 0)
                        {
                            continue;
                        }

                        if (first < 0)
                        {
                            first = unit.Pts;
                        }

                        last = unit.Pts;
                    }

                    if (first >= 0 && last >= 0)
                    {
                        queuedMilliseconds = Math.Max(0, MpegTs.Difference(last, first) / 90.0);
                    }
                }

                return new ProgramBusSubscriptionStatistics(
                    Options.Name,
                    Interlocked.Read(ref _bytesWritten),
                    Interlocked.Read(ref _unitsWritten),
                    _unitsDropped,
                    _resyncs,
                    _queuedBytes,
                    queuedMilliseconds);
            }
        }
    }

    /// <summary>Called with the bus lock held when the subscription begins at a cached keyframe.</summary>
    internal void StartAtCurrentPosition()
    {
        lock (_sync)
        {
            _waitingForKeyframe = false;
        }
    }

    internal void Enqueue(TsAccessUnit unit)
    {
        var release = false;
        lock (_sync)
        {
            if (_closed)
            {
                return;
            }

            if (_waitingForKeyframe && unit.IsMedia)
            {
                if (unit.Kind == TsUnitKind.Video && unit.IsKeyframe)
                {
                    _waitingForKeyframe = false;
                }
                else
                {
                    _unitsDropped++;
                    return;
                }
            }

            if (_queuedBytes + unit.Packets.Length > Options.MaxQueuedBytes)
            {
                // The output is not keeping up (slow network, stalled disk). Drop its backlog
                // and resume at the next keyframe instead of growing without bound.
                // Tables (PAT/PMT) are kept so the stream stays decodable after the gap.
                var tables = _queue.Where(queued => queued.Kind == TsUnitKind.Table).ToArray();
                _unitsDropped += _queue.Count - tables.Length;
                _queue.Clear();
                _queuedBytes = 0;
                foreach (var table in tables)
                {
                    _queue.Enqueue(table);
                    _queuedBytes += table.Packets.Length;
                }

                _resyncs++;
                _waitingForKeyframe = !(unit.Kind == TsUnitKind.Video && unit.IsKeyframe);
                if (_waitingForKeyframe)
                {
                    _unitsDropped++;
                    return;
                }
            }

            var wasEmpty = _queue.Count == 0;
            _queue.Enqueue(unit);
            _queuedBytes += unit.Packets.Length;
            release = wasEmpty;
        }

        if (release)
        {
            _signal.Release();
        }
    }

    /// <summary>
    /// Writes the program into <paramref name="destination"/> until cancelled or the
    /// destination fails. Returns normally on cancellation; I/O errors propagate.
    /// </summary>
    public async Task PumpAsync(Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var buffer = ArrayPool<byte>.Shared.Rent(WriteBatchBytes + MpegTs.PacketSize * 64);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var length = 0;
                var units = 0;
                lock (_sync)
                {
                    if (_closed)
                    {
                        return;
                    }

                    while (_queue.TryPeek(out var unit))
                    {
                        if (length > 0 && length + unit.Packets.Length > buffer.Length)
                        {
                            break;
                        }

                        _queue.Dequeue();
                        _queuedBytes -= unit.Packets.Length;
                        if (unit.Packets.Length > buffer.Length)
                        {
                            var larger = ArrayPool<byte>.Shared.Rent(unit.Packets.Length);
                            ArrayPool<byte>.Shared.Return(buffer);
                            buffer = larger;
                        }

                        CopyWithContinuity(unit, buffer.AsSpan(length));
                        length += unit.Packets.Length;
                        units++;
                        if (length >= WriteBatchBytes)
                        {
                            break;
                        }
                    }

                    // The signal is raised only when the queue becomes non-empty: re-arm it
                    // when this batch left units behind.
                    if (_queue.Count > 0)
                    {
                        _signal.Release();
                    }
                }

                if (length == 0)
                {
                    continue;
                }

                await destination.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                Interlocked.Add(ref _bytesWritten, length);
                Interlocked.Add(ref _unitsWritten, units);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Takes everything queued right now (for tests and diagnostics).</summary>
    internal byte[] DrainForTest()
    {
        using var output = new MemoryStream();
        lock (_sync)
        {
            while (_queue.TryDequeue(out var unit))
            {
                var copy = new byte[unit.Packets.Length];
                CopyWithContinuity(unit, copy);
                output.Write(copy);
            }

            _queuedBytes = 0;
        }

        return output.ToArray();
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _closed = true;
            _queue.Clear();
            _queuedBytes = 0;
        }

        _bus.Unsubscribe(this);
        _signal.Release();
        return ValueTask.CompletedTask;
    }

    private void CopyWithContinuity(TsAccessUnit unit, Span<byte> destination)
    {
        unit.Packets.CopyTo(destination);
        for (var offset = 0; offset < unit.Packets.Length; offset += MpegTs.PacketSize)
        {
            var packet = destination.Slice(offset, MpegTs.PacketSize);
            var pid = MpegTs.Pid(packet);
            var previous = _continuity[pid];
            if (MpegTs.HasPayload(packet))
            {
                var next = previous < 0 ? MpegTs.ContinuityCounter(packet) : (previous + 1) & 0x0F;
                MpegTs.SetContinuityCounter(packet, next);
                _continuity[pid] = next;
            }
            else if (previous >= 0)
            {
                // Packets without payload repeat the last counter.
                MpegTs.SetContinuityCounter(packet, previous);
            }
        }
    }
}
