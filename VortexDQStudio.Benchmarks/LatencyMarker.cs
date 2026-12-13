using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VortexDQStudio.Benchmarks;

/// <summary>
/// Paints a 16-bit frame counter as black/white blocks in a small top-most window on
/// the captured display, ~60 times per second, and remembers when each value was
/// painted. Reading the blocks back from a preview frame gives the glass-to-app
/// latency of the capture â†’ compose â†’ deliver pipeline.
/// </summary>
internal sealed class LatencyMarker : IDisposable
{
    private const int Bits = 16;
    private const int Block = 24;
    private readonly long[] _paintedAt = new long[1 << Bits];
    private readonly Rectangle _display;
    private readonly Thread _uiThread;
    private readonly Thread _clockThread;
    private readonly ManualResetEventSlim _ready = new();
    private volatile bool _stop;
    private Form? _form;

    public LatencyMarker(Rectangle display)
    {
        _display = display;
        Bounds = new Rectangle(display.X + 16, display.Y + 16, (Bits + 2) * Block, Block);
        _uiThread = new Thread(RunUi) { IsBackground = true, Name = "Latency marker UI" };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        _ready.Wait(TimeSpan.FromSeconds(10));
        _clockThread = new Thread(RunClock) { IsBackground = true, Name = "Latency marker clock", Priority = ThreadPriority.Highest };
        _clockThread.Start();
    }

    public Rectangle Bounds { get; }

    private void RunUi()
    {
        _form = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            TopMost = true,
            StartPosition = FormStartPosition.Manual,
            Location = Bounds.Location,
            Size = Bounds.Size,
            BackColor = Color.Black,
        };
        _form.Shown += (_, _) => _ready.Set();
        Application.Run(_form);
    }

    private void RunClock()
    {
        timeBeginPeriod(1);
        try
        {
            var interval = Stopwatch.Frequency / 60.0;
            var next = (double)Stopwatch.GetTimestamp();
            var counter = 0;
            using var white = new SolidBrush(Color.White);
            using var black = new SolidBrush(Color.Black);
            while (!_stop)
            {
                next += interval;
                while (Stopwatch.GetTimestamp() < next)
                {
                    Thread.Sleep(1);
                }

                counter = (counter + 1) & ((1 << Bits) - 1);
                var value = counter;
                try
                {
                    _form?.Invoke(() =>
                    {
                        using var graphics = _form.CreateGraphics();
                        graphics.FillRectangle(white, 0, 0, Block, Block);
                        graphics.FillRectangle(black, Block, 0, Block, Block);
                        for (var bit = 0; bit < Bits; bit++)
                        {
                            var on = ((value >> (Bits - 1 - bit)) & 1) == 1;
                            graphics.FillRectangle(on ? white : black, (bit + 2) * Block, 0, Block, Block);
                        }

                        GdiFlush();
                    });
                }
                catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                Volatile.Write(ref _paintedAt[value], Stopwatch.GetTimestamp());
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    /// <summary>Decode the marker from a BGRA frame of the composed output.</summary>
    public bool TryMeasure(ReadOnlySpan<byte> bgra, int width, int height, long receivedAt, out double latencyMilliseconds)
    {
        latencyMilliseconds = 0;
        var scale = Math.Min(width / (double)_display.Width, height / (double)_display.Height);
        var padX = (width - _display.Width * scale) / 2;
        var padY = (height - _display.Height * scale) / 2;

        var origin = (X: Bounds.X - _display.X, Y: Bounds.Y - _display.Y);
        int Luma(ReadOnlySpan<byte> frame, int block)
        {
            var sourceX = origin.X + block * Block + Block / 2;
            var sourceY = origin.Y + Block / 2;
            var x = Math.Clamp((int)(sourceX * scale + padX), 0, width - 1);
            var y = Math.Clamp((int)(sourceY * scale + padY), 0, height - 1);
            var offset = (y * width + x) * 4;
            if (offset + 3 >= frame.Length)
            {
                return -1;
            }

            return (frame[offset] + frame[offset + 1] * 2 + frame[offset + 2]) / 4;
        }

        if (Luma(bgra, 0) < 170 || Luma(bgra, 1) is < 0 or > 85)
        {
            return false;
        }

        var value = 0;
        for (var bit = 0; bit < Bits; bit++)
        {
            var luma = Luma(bgra, bit + 2);
            if (luma is > 85 and < 170)
            {
                return false; // ambiguous (mid-transition or scaled edge)
            }

            value = (value << 1) | (luma >= 128 ? 1 : 0);
        }

        var paintedAt = Volatile.Read(ref _paintedAt[value]);
        if (paintedAt == 0)
        {
            return false;
        }

        latencyMilliseconds = (receivedAt - paintedAt) * 1000.0 / Stopwatch.Frequency;
        return latencyMilliseconds is > 0 and < 60000;
    }

    public void Dispose()
    {
        _stop = true;
        _clockThread.Join(2000);
        try
        {
            _form?.Invoke(() => _form.Close());
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
        {
        }

        _uiThread.Join(2000);
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
}

