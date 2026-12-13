using System.Buffers;

namespace VortexDQStudio.Production.Transport;

/// <summary>
/// Splits a transport stream byte sequence (arbitrary chunking) into complete access units:
/// one per PES packet (a coded video frame or a block of audio frames) plus one per table
/// packet. A video PES of unbounded length is complete when the next PES on its PID starts.
/// </summary>
internal sealed class TsAccessUnitAssembler
{
    private const int MaxKeyframeScanPackets = 8;
    private const int MaxUnitBytes = 64 * 1024 * 1024;

    private readonly byte[] _carry = new byte[MpegTs.PacketSize];
    private readonly Dictionary<int, TsUnitKind> _streamKinds = new();
    private readonly Dictionary<int, PendingUnit> _pending = new();
    private readonly List<(int Pid, int StreamType)> _pmtStreams = [];
    private int _carryLength;
    private int _pmtPid = -1;

    public long SyncLosses { get; private set; }

    public long DroppedPackets { get; private set; }

    public int VideoPid { get; private set; } = -1;

    public int AudioPid { get; private set; } = -1;

    public void Push(ReadOnlySpan<byte> data, long arrivalTimestamp, List<TsAccessUnit> output)
    {
        if (_carryLength > 0)
        {
            var needed = MpegTs.PacketSize - _carryLength;
            if (data.Length < needed)
            {
                data.CopyTo(_carry.AsSpan(_carryLength));
                _carryLength += data.Length;
                return;
            }

            data[..needed].CopyTo(_carry.AsSpan(_carryLength));
            data = data[needed..];
            _carryLength = 0;
            if (_carry[0] == MpegTs.SyncByte)
            {
                ProcessPacket(_carry, arrivalTimestamp, output);
            }
            else
            {
                SyncLosses++;
            }
        }

        var index = 0;
        while (index + MpegTs.PacketSize <= data.Length)
        {
            if (data[index] != MpegTs.SyncByte)
            {
                SyncLosses++;
                index = FindSync(data, index + 1);
                continue;
            }

            ProcessPacket(data.Slice(index, MpegTs.PacketSize), arrivalTimestamp, output);
            index += MpegTs.PacketSize;
        }

        if (index < data.Length)
        {
            var remainder = data[index..];
            var sync = remainder.IndexOf(MpegTs.SyncByte);
            if (sync < 0)
            {
                SyncLosses++;
                return;
            }

            remainder[sync..].CopyTo(_carry);
            _carryLength = remainder.Length - sync;
        }
    }

    /// <summary>Emits every unit that is known to be complete and discards partial data.</summary>
    public void Complete(long arrivalTimestamp, List<TsAccessUnit> output)
    {
        foreach (var pid in _pending.Keys.ToArray())
        {
            var unit = _pending[pid];
            _pending.Remove(pid);
            if (unit.IsComplete)
            {
                output.Add(unit.Build(arrivalTimestamp));
            }
            else
            {
                DroppedPackets += unit.PacketCount;
            }

            unit.Dispose();
        }

        _carryLength = 0;
    }

    private static int FindSync(ReadOnlySpan<byte> data, int start)
    {
        for (var index = start; index < data.Length; index++)
        {
            if (data[index] == MpegTs.SyncByte
                && (index + MpegTs.PacketSize >= data.Length || data[index + MpegTs.PacketSize] == MpegTs.SyncByte))
            {
                return index;
            }
        }

        return data.Length;
    }

    private void ProcessPacket(ReadOnlySpan<byte> packet, long arrivalTimestamp, List<TsAccessUnit> output)
    {
        var pid = MpegTs.Pid(packet);
        if (pid == MpegTs.NullPid)
        {
            return;
        }

        if (pid == MpegTs.PatPid)
        {
            if (MpegTs.TryParsePat(packet, out var pmtPid))
            {
                _pmtPid = pmtPid;
            }

            output.Add(new TsAccessUnit(pid, TsUnitKind.Table, packet.ToArray(), -1, -1, false, arrivalTimestamp));
            return;
        }

        if (pid == _pmtPid)
        {
            if (MpegTs.TryParsePmt(packet, _pmtStreams))
            {
                foreach (var (streamPid, streamType) in _pmtStreams)
                {
                    var kind = MpegTs.IsVideoStreamType(streamType)
                        ? TsUnitKind.Video
                        : MpegTs.IsAudioStreamType(streamType)
                            ? TsUnitKind.Audio
                            : TsUnitKind.Other;
                    _streamKinds[streamPid] = kind;
                    if (kind == TsUnitKind.Video && VideoPid < 0)
                    {
                        VideoPid = streamPid;
                    }
                    else if (kind == TsUnitKind.Audio && AudioPid < 0)
                    {
                        AudioPid = streamPid;
                    }
                }
            }

            output.Add(new TsAccessUnit(pid, TsUnitKind.Table, packet.ToArray(), -1, -1, false, arrivalTimestamp));
            return;
        }

        if (!_streamKinds.TryGetValue(pid, out var streamKind))
        {
            // Before the PMT arrives, or a PID outside the program (SDT, NIT): forward as-is.
            output.Add(new TsAccessUnit(pid, TsUnitKind.Table, packet.ToArray(), -1, -1, false, arrivalTimestamp));
            return;
        }

        if (MpegTs.PayloadUnitStart(packet) && MpegTs.HasPayload(packet))
        {
            if (_pending.Remove(pid, out var previous))
            {
                output.Add(previous.Build(arrivalTimestamp));
                previous.Dispose();
            }

            var payload = MpegTs.Payload(packet);
            if (!MpegTs.TryReadPesHeader(payload, out _, out var pesLength, out var pts, out var dts, out var headerLength))
            {
                DroppedPackets++;
                return;
            }

            var unit = new PendingUnit(pid, streamKind, pts, dts, MpegTs.RandomAccess(packet), pesLength);
            unit.Append(packet, payloadAfterHeader: payload[Math.Min(headerLength, payload.Length)..], payloadLength: payload.Length);
            if (unit.IsComplete && unit.HasExplicitLength)
            {
                _pending.Remove(pid);
                output.Add(unit.Build(arrivalTimestamp));
                unit.Dispose();
            }
            else
            {
                _pending[pid] = unit;
            }

            return;
        }

        if (_pending.TryGetValue(pid, out var pending))
        {
            var payload = MpegTs.Payload(packet);
            pending.Append(packet, payload, payload.Length);
            if (pending.HasExplicitLength && pending.IsComplete)
            {
                _pending.Remove(pid);
                output.Add(pending.Build(arrivalTimestamp));
                pending.Dispose();
            }
            else if (pending.ByteCount > MaxUnitBytes)
            {
                _pending.Remove(pid);
                DroppedPackets += pending.PacketCount;
                pending.Dispose();
            }

            return;
        }

        if (!MpegTs.HasPayload(packet))
        {
            // Adaptation-only packet (for example a PCR carrier) between frames.
            output.Add(new TsAccessUnit(pid, TsUnitKind.Other, packet.ToArray(), -1, -1, false, arrivalTimestamp));
            return;
        }

        // Continuation of a PES whose start was never seen (stream joined mid-frame).
        DroppedPackets++;
    }

    private sealed class PendingUnit : IDisposable
    {
        private readonly int _pid;
        private readonly TsUnitKind _kind;
        private readonly long _pts;
        private readonly long _dts;
        private readonly int _expectedPesBytes;
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(MpegTs.PacketSize * 16);
        private readonly byte[] _scan = new byte[MaxKeyframeScanPackets * MpegTs.PacketSize];
        private int _scanLength;
        private int _length;
        private int _pesBytes;

        public PendingUnit(int pid, TsUnitKind kind, long pts, long dts, bool randomAccess, int pesPacketLength)
        {
            _pid = pid;
            _kind = kind;
            _pts = pts;
            _dts = dts;
            _expectedPesBytes = pesPacketLength > 0 ? pesPacketLength + 6 : 0;
        }

        public bool HasExplicitLength => _expectedPesBytes > 0;

        /// <summary>Unbounded (video) units are complete whenever they are flushed by the next start.</summary>
        public bool IsComplete => !HasExplicitLength || _pesBytes >= _expectedPesBytes;

        public int PacketCount => _length / MpegTs.PacketSize;

        public int ByteCount => _length;

        public void Append(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> payloadAfterHeader, int payloadLength)
        {
            if (_length + MpegTs.PacketSize > _buffer.Length)
            {
                var larger = ArrayPool<byte>.Shared.Rent(_buffer.Length * 2);
                _buffer.AsSpan(0, _length).CopyTo(larger);
                ArrayPool<byte>.Shared.Return(_buffer);
                _buffer = larger;
            }

            packet.CopyTo(_buffer.AsSpan(_length));
            _length += MpegTs.PacketSize;
            _pesBytes += payloadLength;
            if (_kind == TsUnitKind.Video && PacketCount <= MaxKeyframeScanPackets)
            {
                payloadAfterHeader.CopyTo(_scan.AsSpan(_scanLength));
                _scanLength += payloadAfterHeader.Length;
            }
        }

        public TsAccessUnit Build(long arrivalTimestamp)
        {
            // Only an IDR picture can start a new decoder; the random-access flag alone may
            // also mark recovery points that still reference earlier frames.
            var keyframe = _kind == TsUnitKind.Video
                && MpegTs.ContainsH264Idr(_scan.AsSpan(0, _scanLength));
            return new TsAccessUnit(
                _pid,
                _kind,
                _buffer.AsSpan(0, _length).ToArray(),
                _pts,
                _dts,
                keyframe,
                arrivalTimestamp);
        }

        public void Dispose()
        {
            var buffer = Interlocked.Exchange(ref _buffer, []);
            if (buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }
}
