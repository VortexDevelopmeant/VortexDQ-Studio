using System.Buffers;

namespace VortexDQStudio.Services;

/// <summary>One composed preview frame: tightly packed BGRA pixels (stride = Width * 4).</summary>
public sealed class PreviewFrame : IDisposable
{
    private readonly int _length;
    private readonly PreviewFrameBufferPool? _pool;
    private byte[]? _buffer;

    internal PreviewFrame(byte[] buffer, int length, int width = 0, int height = 0, PreviewFrameBufferPool? pool = null)
    {
        _buffer = buffer;
        _length = length;
        _pool = pool;
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride => Width * 4;

    public ReadOnlyMemory<byte> Pixels =>
        (Volatile.Read(ref _buffer) ?? throw new ObjectDisposedException(nameof(PreviewFrame)))
            .AsMemory(0, _length);

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is null)
        {
            return;
        }

        if (_pool is not null)
        {
            _pool.Return(buffer);
        }
        else
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>
/// A small bounded set of reusable frame buffers. At most one frame is with the UI at a
/// time, so a handful of buffers lets the reader hand frames over without copying and
/// without allocating 3–33 MB per frame.
/// </summary>
internal sealed class PreviewFrameBufferPool
{
    private const int MaxRetained = 3;
    private readonly int _frameBytes;
    private readonly System.Collections.Concurrent.ConcurrentBag<byte[]> _buffers = new();

    public PreviewFrameBufferPool(int frameBytes) => _frameBytes = frameBytes;

    public byte[] Rent() => _buffers.TryTake(out var buffer) ? buffer : GC.AllocateUninitializedArray<byte>(_frameBytes);

    public void Return(byte[] buffer)
    {
        if (buffer.Length == _frameBytes && _buffers.Count < MaxRetained)
        {
            _buffers.Add(buffer);
        }
    }
}
