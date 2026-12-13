namespace VortexDQStudio.Production.Transport;

/// <summary>Minimal MPEG transport stream helpers (ISO/IEC 13818-1) used by the program bus.</summary>
internal static class MpegTs
{
    public const int PacketSize = 188;
    public const byte SyncByte = 0x47;
    public const int PatPid = 0x0000;
    public const int NullPid = 0x1FFF;
    public const long PtsModulus = 1L << 33;
    public const int ClockRate = 90_000;

    public static int Pid(ReadOnlySpan<byte> packet) => ((packet[1] & 0x1F) << 8) | packet[2];

    public static bool PayloadUnitStart(ReadOnlySpan<byte> packet) => (packet[1] & 0x40) != 0;

    public static bool HasAdaptationField(ReadOnlySpan<byte> packet) => (packet[3] & 0x20) != 0;

    public static bool HasPayload(ReadOnlySpan<byte> packet) => (packet[3] & 0x10) != 0;

    public static int ContinuityCounter(ReadOnlySpan<byte> packet) => packet[3] & 0x0F;

    public static void SetContinuityCounter(Span<byte> packet, int counter) =>
        packet[3] = (byte)((packet[3] & 0xF0) | (counter & 0x0F));

    /// <summary>The random_access_indicator: the muxer marks the start of a keyframe with it.</summary>
    public static bool RandomAccess(ReadOnlySpan<byte> packet) =>
        HasAdaptationField(packet) && packet[4] > 0 && (packet[5] & 0x40) != 0;

    public static int PayloadOffset(ReadOnlySpan<byte> packet)
    {
        var offset = 4;
        if (HasAdaptationField(packet))
        {
            offset += 1 + packet[4];
        }

        return Math.Min(offset, PacketSize);
    }

    public static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> packet) =>
        HasPayload(packet) ? packet[PayloadOffset(packet)..PacketSize] : ReadOnlySpan<byte>.Empty;

    /// <summary>Reads PTS/DTS from the start of a PES packet (the payload of a PUSI packet).</summary>
    public static bool TryReadPesHeader(
        ReadOnlySpan<byte> payload,
        out int streamId,
        out int pesPacketLength,
        out long pts,
        out long dts,
        out int headerLength)
    {
        streamId = 0;
        pesPacketLength = 0;
        pts = -1;
        dts = -1;
        headerLength = 0;
        if (payload.Length < 9 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1)
        {
            return false;
        }

        streamId = payload[3];
        pesPacketLength = (payload[4] << 8) | payload[5];
        if ((payload[6] & 0xC0) != 0x80)
        {
            // Not an MPEG-2 PES header with optional fields (e.g. padding stream).
            headerLength = 6;
            return true;
        }

        var flags = payload[7] >> 6;
        headerLength = 9 + payload[8];
        if ((flags & 0x2) != 0 && payload.Length >= 14)
        {
            pts = ReadTimestamp(payload.Slice(9, 5));
            dts = pts;
        }

        if (flags == 0x3 && payload.Length >= 19)
        {
            dts = ReadTimestamp(payload.Slice(14, 5));
        }

        return true;
    }

    public static long ReadTimestamp(ReadOnlySpan<byte> value) =>
        ((long)(value[0] >> 1) & 0x07) << 30
        | (long)value[1] << 22
        | (long)(value[2] >> 1) << 15
        | (long)value[3] << 7
        | (long)(value[4] >> 1);

    /// <summary>Signed difference a - b of two 33-bit timestamps, robust to wrap-around.</summary>
    public static long Difference(long a, long b)
    {
        var difference = (a - b) % PtsModulus;
        if (difference > PtsModulus / 2)
        {
            difference -= PtsModulus;
        }
        else if (difference < -PtsModulus / 2)
        {
            difference += PtsModulus;
        }

        return difference;
    }

    /// <summary>Parses a single-packet PAT and returns the PMT PID of the first program.</summary>
    public static bool TryParsePat(ReadOnlySpan<byte> packet, out int pmtPid)
    {
        pmtPid = -1;
        if (!TryGetSection(packet, 0x00, out var section))
        {
            return false;
        }

        // section: table_id(1) flags+length(2) tsid(2) version(1) section(1) last(1) then 4-byte entries, CRC(4)
        var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
        var end = Math.Min(section.Length, 3 + sectionLength) - 4;
        for (var offset = 8; offset + 4 <= end; offset += 4)
        {
            var programNumber = (section[offset] << 8) | section[offset + 1];
            var pid = ((section[offset + 2] & 0x1F) << 8) | section[offset + 3];
            if (programNumber != 0)
            {
                pmtPid = pid;
                return true;
            }
        }

        return false;
    }

    /// <summary>Parses a single-packet PMT into (elementary PID, stream type) pairs.</summary>
    public static bool TryParsePmt(ReadOnlySpan<byte> packet, List<(int Pid, int StreamType)> streams)
    {
        streams.Clear();
        if (!TryGetSection(packet, 0x02, out var section))
        {
            return false;
        }

        var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
        var end = Math.Min(section.Length, 3 + sectionLength) - 4;
        if (end < 12)
        {
            return false;
        }

        var programInfoLength = ((section[10] & 0x0F) << 8) | section[11];
        var offset = 12 + programInfoLength;
        while (offset + 5 <= end)
        {
            var streamType = section[offset];
            var pid = ((section[offset + 1] & 0x1F) << 8) | section[offset + 2];
            var infoLength = ((section[offset + 3] & 0x0F) << 8) | section[offset + 4];
            streams.Add((pid, streamType));
            offset += 5 + infoLength;
        }

        return streams.Count > 0;
    }

    public static bool IsVideoStreamType(int streamType) =>
        streamType is 0x01 or 0x02 or 0x10 or 0x1B or 0x24 or 0x33;

    public static bool IsAudioStreamType(int streamType) =>
        streamType is 0x03 or 0x04 or 0x0F or 0x11 or 0x81 or 0x87 or 0x06;

    /// <summary>
    /// True when the Annex B payload contains an IDR slice (H.264 type 5) or, for HEVC, an IRAP
    /// picture. Used to confirm that a random-access unit can start a new decoder.
    /// </summary>
    public static bool ContainsH264Idr(ReadOnlySpan<byte> data)
    {
        for (var index = 0; index + 3 < data.Length; index++)
        {
            if (data[index] == 0 && data[index + 1] == 0 && data[index + 2] == 1)
            {
                var nalType = data[index + 3] & 0x1F;
                if (nalType == 5)
                {
                    return true;
                }

                index += 2;
            }
        }

        return false;
    }

    private static bool TryGetSection(ReadOnlySpan<byte> packet, int tableId, out ReadOnlySpan<byte> section)
    {
        section = default;
        if (packet.Length < PacketSize || packet[0] != SyncByte || !PayloadUnitStart(packet) || !HasPayload(packet))
        {
            return false;
        }

        var payload = Payload(packet);
        if (payload.Length < 1)
        {
            return false;
        }

        var pointer = payload[0];
        if (1 + pointer + 3 > payload.Length)
        {
            return false;
        }

        section = payload[(1 + pointer)..];
        return section[0] == tableId;
    }
}
