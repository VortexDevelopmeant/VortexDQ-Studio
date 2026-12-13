namespace VortexDQStudio.Production.Transport;

/// <summary>Moves an access unit on the 90 kHz timeline by rewriting PCR, PTS and DTS in place.</summary>
internal static class TsTimestampShifter
{
    public static TsAccessUnit Shift(TsAccessUnit unit, long shift)
    {
        if (shift == 0)
        {
            return unit;
        }

        var packets = (byte[])unit.Packets.Clone();
        for (var offset = 0; offset < packets.Length; offset += MpegTs.PacketSize)
        {
            var packet = packets.AsSpan(offset, MpegTs.PacketSize);
            ShiftPcr(packet, shift);
            if (MpegTs.PayloadUnitStart(packet) && MpegTs.HasPayload(packet))
            {
                ShiftPes(packet[MpegTs.PayloadOffset(packet)..], shift);
            }
        }

        return new TsAccessUnit(
            unit.Pid,
            unit.Kind,
            packets,
            unit.Pts < 0 ? -1 : Wrap(unit.Pts + shift),
            unit.Dts < 0 ? -1 : Wrap(unit.Dts + shift),
            unit.IsKeyframe,
            unit.ArrivalTimestamp);
    }

    private static void ShiftPcr(Span<byte> packet, long shift)
    {
        if (!MpegTs.HasAdaptationField(packet) || packet[4] < 7 || (packet[5] & 0x10) == 0)
        {
            return;
        }

        var pcr = packet.Slice(6, 6);
        var basePart = ((long)pcr[0] << 25) | ((long)pcr[1] << 17) | ((long)pcr[2] << 9) | ((long)pcr[3] << 1) | ((long)pcr[4] >> 7);
        basePart = Wrap(basePart + shift);
        pcr[0] = (byte)(basePart >> 25);
        pcr[1] = (byte)(basePart >> 17);
        pcr[2] = (byte)(basePart >> 9);
        pcr[3] = (byte)(basePart >> 1);
        pcr[4] = (byte)((int)((basePart & 1) << 7) | (pcr[4] & 0x7F));
    }

    private static void ShiftPes(Span<byte> payload, long shift)
    {
        if (payload.Length < 14 || payload[0] != 0 || payload[1] != 0 || payload[2] != 1 || (payload[6] & 0xC0) != 0x80)
        {
            return;
        }

        var flags = payload[7] >> 6;
        if ((flags & 0x2) != 0)
        {
            WriteTimestamp(payload.Slice(9, 5), Wrap(MpegTs.ReadTimestamp(payload.Slice(9, 5)) + shift));
        }

        if (flags == 0x3 && payload.Length >= 19)
        {
            WriteTimestamp(payload.Slice(14, 5), Wrap(MpegTs.ReadTimestamp(payload.Slice(14, 5)) + shift));
        }
    }

    private static void WriteTimestamp(Span<byte> field, long value)
    {
        field[0] = (byte)((field[0] & 0xF0) | (int)((value >> 29) & 0x0E) | 0x01);
        field[1] = (byte)(value >> 22);
        field[2] = (byte)(((value >> 14) & 0xFE) | 0x01);
        field[3] = (byte)(value >> 7);
        field[4] = (byte)(((value << 1) & 0xFE) | 0x01);
    }

    private static long Wrap(long value)
    {
        value %= MpegTs.PtsModulus;
        return value < 0 ? value + MpegTs.PtsModulus : value;
    }
}
