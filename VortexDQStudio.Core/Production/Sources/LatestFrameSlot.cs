using System.Diagnostics;

namespace VortexDQStudio.Production.Sources;

/// <summary>A live video source routed through the app as raw yuv420p frames.</summary>
public interface IRoutedVideoSource
{
    string SourceId { get; }

    int Width { get; }

    int Height { get; }

    /// <summary>Copies the newest frame into <paramref name="destination"/>.</summary>
    /// <returns>False when no frame has arrived yet.</returns>
    bool TryCopyLatest(Span<byte> destination, out long sequence, out long arrivalTimestamp);
}

/// <summary>
/// Holds only the newest frame of a source. Writers replace it; readers (one per composer,
/// two during a hand-over) copy it. Nothing queues, so a source can never add latency and a
/// slow reader can never block the source.
/// </summary>
public sealed class LatestFrameSlot
{
    private readonly object _sync = new();
    private readonly byte[] _frame;
    private long _sequence;
    private long _arrival;

    public LatestFrameSlot(int frameBytes)
    {
        _frame = GC.AllocateUninitializedArray<byte>(frameBytes);
        FrameBytes = frameBytes;
    }

    public int FrameBytes { get; }

    public long Sequence => Interlocked.Read(ref _sequence);

    public long ArrivalTimestamp => Interlocked.Read(ref _arrival);

    public void Publish(ReadOnlySpan<byte> frame)
    {
        if (frame.Length != FrameBytes)
        {
            throw new ArgumentException("Frame size does not match the slot.", nameof(frame));
        }

        lock (_sync)
        {
            frame.CopyTo(_frame);
            _sequence++;
            _arrival = Stopwatch.GetTimestamp();
        }
    }

    public bool TryCopy(Span<byte> destination, out long sequence, out long arrival)
    {
        lock (_sync)
        {
            sequence = _sequence;
            arrival = _arrival;
            if (_sequence == 0)
            {
                return false;
            }

            _frame.CopyTo(destination);
            return true;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _sequence = 0;
            _arrival = 0;
        }
    }

    /// <summary>Fills a yuv420p frame with black (limited range).</summary>
    public static void FillBlack(Span<byte> frame, int width, int height)
    {
        var luma = width * height;
        frame[..luma].Fill(16);
        frame[luma..].Fill(128);
    }

    public static int Yuv420Bytes(int width, int height) => width * height * 3 / 2;
}
