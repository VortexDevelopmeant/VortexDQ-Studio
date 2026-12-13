using VortexDQStudio.Production.Transport;

namespace VortexDQStudio.Tests.Production;

/// <summary>Builds small, valid MPEG-TS streams (H.264 video PID 0x100, AAC PID 0x101).</summary>
internal sealed class TsTestStream
{
    public const int VideoPid = 0x100;
    public const int AudioPid = 0x101;
    public const int PmtPid = 0x1000;
    private readonly Dictionary<int, int> _continuity = new();
    private readonly MemoryStream _output = new();
    private int _taken;

    public byte[] ToArray() => _output.ToArray();

    /// <summary>Returns only the bytes written since the previous call.</summary>
    public byte[] TakeNew()
    {
        var all = _output.ToArray();
        var added = all[_taken..];
        _taken = all.Length;
        return added;
    }

    public TsTestStream Tables()
    {
        WriteSection(MpegTs.PatPid, [0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00, 0x00, 0x01, 0xF0, 0x00, 0, 0, 0, 0]);
        // PMT: program 1, PCR PID 0x100, video type 0x1B on 0x100, audio type 0x0F on 0x101.
        WriteSection(PmtPid,
        [
            0x02, 0xB0, 0x17, 0x00, 0x01, 0xC1, 0x00, 0x00, 0xE1, 0x00, 0xF0, 0x00,
            0x1B, 0xE1, 0x00, 0xF0, 0x00,
            0x0F, 0xE1, 0x01, 0xF0, 0x00,
            0, 0, 0, 0,
        ]);
        return this;
    }

    /// <summary>Reads the PCR base of a packet, or -1.</summary>
    public static long ReadPcr(ReadOnlySpan<byte> packet) =>
        MpegTs.HasAdaptationField(packet) && packet[4] >= 7 && (packet[5] & 0x10) != 0
            ? ((long)packet[6] << 25) | ((long)packet[7] << 17) | ((long)packet[8] << 9) | ((long)packet[9] << 1) | ((long)packet[10] >> 7)
            : -1;

    public TsTestStream Video(long pts, bool idr, int payloadBytes = 600)
    {
        var es = new byte[payloadBytes];
        es[0] = 0; es[1] = 0; es[2] = 0; es[3] = 1; es[4] = 0x09; es[5] = 0xF0; // access unit delimiter
        es[6] = 0; es[7] = 0; es[8] = 1; es[9] = (byte)(idr ? 0x65 : 0x41);
        for (var index = 10; index < es.Length; index++)
        {
            es[index] = (byte)(0x80 | (index & 0x3F)); // never forms a start code
        }

        WritePes(VideoPid, 0xE0, pts, es, unbounded: true, randomAccess: idr);
        return this;
    }

    public TsTestStream Audio(long pts, int payloadBytes = 300)
    {
        var es = new byte[payloadBytes];
        es[0] = 0xFF; es[1] = 0xF1;
        for (var index = 2; index < es.Length; index++)
        {
            es[index] = (byte)(index & 0x7F);
        }

        WritePes(AudioPid, 0xC0, pts, es, unbounded: false, randomAccess: false);
        return this;
    }

    private void WriteSection(int pid, byte[] section)
    {
        var payload = new byte[1 + section.Length];
        section.CopyTo(payload, 1);
        WritePacket(pid, payloadUnitStart: true, payload, randomAccess: false, padWith: 0xFF);
    }

    private void WritePes(int pid, int streamId, long pts, byte[] es, bool unbounded, bool randomAccess)
    {
        var header = new byte[14];
        header[0] = 0; header[1] = 0; header[2] = 1; header[3] = (byte)streamId;
        var pesLength = unbounded ? 0 : 8 + es.Length;
        header[4] = (byte)(pesLength >> 8);
        header[5] = (byte)pesLength;
        header[6] = 0x80;
        header[7] = 0x80; // PTS only
        header[8] = 5;
        header[9] = (byte)(0x21 | ((pts >> 29) & 0x0E));
        header[10] = (byte)(pts >> 22);
        header[11] = (byte)(0x01 | ((pts >> 14) & 0xFE));
        header[12] = (byte)(pts >> 7);
        header[13] = (byte)(0x01 | ((pts << 1) & 0xFE));
        var pes = header.Concat(es).ToArray();
        var offset = 0;
        var first = true;
        while (offset < pes.Length)
        {
            // A keyframe's first packet carries the RAI flag and a PCR (8 adaptation bytes).
            var capacity = first && randomAccess ? 184 - 8 : 184;
            var take = Math.Min(capacity, pes.Length - offset);
            WritePacket(pid, first, pes.AsSpan(offset, take).ToArray(), first && randomAccess, padWith: null, pcr: first && randomAccess ? pts : -1);
            offset += take;
            first = false;
        }
    }

    private void WritePacket(int pid, bool payloadUnitStart, byte[] payload, bool randomAccess, byte? padWith, long pcr = -1)
    {
        var packet = new byte[MpegTs.PacketSize];
        packet[0] = MpegTs.SyncByte;
        packet[1] = (byte)((payloadUnitStart ? 0x40 : 0) | ((pid >> 8) & 0x1F));
        packet[2] = (byte)pid;
        var counter = _continuity.TryGetValue(pid, out var previous) ? (previous + 1) & 0x0F : 0;
        _continuity[pid] = counter;
        var available = 184;
        var adaptationLength = -1;
        if (randomAccess || (padWith is null && payload.Length < available))
        {
            // Adaptation field: flags byte plus stuffing so the payload ends the packet.
            adaptationLength = available - 1 - payload.Length;
        }

        if (adaptationLength >= 0)
        {
            packet[3] = (byte)(0x30 | counter);
            packet[4] = (byte)adaptationLength;
            var stuffingStart = 6;
            if (adaptationLength > 0)
            {
                packet[5] = (byte)((randomAccess ? 0x40 : 0x00) | (pcr >= 0 ? 0x10 : 0x00));
            }

            if (pcr >= 0)
            {
                packet[6] = (byte)(pcr >> 25);
                packet[7] = (byte)(pcr >> 17);
                packet[8] = (byte)(pcr >> 9);
                packet[9] = (byte)(pcr >> 1);
                packet[10] = (byte)(((pcr & 1) << 7) | 0x7E);
                packet[11] = 0;
                stuffingStart = 12;
            }

            for (var index = stuffingStart; index < 5 + adaptationLength; index++)
            {
                packet[index] = 0xFF;
            }

            payload.CopyTo(packet, 5 + adaptationLength);
        }
        else
        {
            packet[3] = (byte)(0x10 | counter);
            payload.CopyTo(packet, 4);
            for (var index = 4 + payload.Length; index < MpegTs.PacketSize; index++)
            {
                packet[index] = padWith ?? 0xFF;
            }
        }

        _output.Write(packet);
    }
}
