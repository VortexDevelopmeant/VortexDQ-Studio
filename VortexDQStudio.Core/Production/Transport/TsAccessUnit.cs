namespace VortexDQStudio.Production.Transport;

internal enum TsUnitKind
{
    /// <summary>PAT, PMT, SDT and other table packets.</summary>
    Table,
    Video,
    Audio,
    /// <summary>Packets on PIDs that are neither tables nor a known elementary stream.</summary>
    Other,
}

/// <summary>
/// One complete PES (a coded frame) or one table packet, kept as its original 188-byte
/// transport packets so it can be forwarded without remuxing.
/// </summary>
internal sealed class TsAccessUnit
{
    public TsAccessUnit(int pid, TsUnitKind kind, byte[] packets, long pts, long dts, bool isKeyframe, long arrivalTimestamp)
    {
        Pid = pid;
        Kind = kind;
        Packets = packets;
        Pts = pts;
        Dts = dts;
        IsKeyframe = isKeyframe;
        ArrivalTimestamp = arrivalTimestamp;
    }

    public int Pid { get; }

    public TsUnitKind Kind { get; }

    /// <summary>Concatenated transport packets (length is a multiple of 188).</summary>
    public byte[] Packets { get; }

    public int PacketCount => Packets.Length / MpegTs.PacketSize;

    /// <summary>Presentation timestamp in 90 kHz units, or -1.</summary>
    public long Pts { get; }

    public long Dts { get; }

    /// <summary>True for a video access unit that starts with an IDR picture.</summary>
    public bool IsKeyframe { get; }

    /// <summary><see cref="System.Diagnostics.Stopwatch"/> timestamp when the unit was completed.</summary>
    public long ArrivalTimestamp { get; }

    public bool IsMedia => Kind is TsUnitKind.Video or TsUnitKind.Audio;

    public bool IsPat => Kind == TsUnitKind.Table && Pid == MpegTs.PatPid;
}
