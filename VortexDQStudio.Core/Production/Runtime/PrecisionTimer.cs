using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VortexDQStudio.Production.Runtime;

/// <summary>
/// Sleeps until a Stopwatch deadline with sub-millisecond accuracy using a Windows
/// high-resolution waitable timer, without raising the global timer resolution.
/// Falls back to Thread.Sleep elsewhere.
/// </summary>
internal sealed class PrecisionTimer : IDisposable
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x1F0003;
    private const uint Infinite = 0xFFFFFFFF;
    private IntPtr _handle;

    public PrecisionTimer()
    {
        if (OperatingSystem.IsWindows())
        {
            _handle = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
        }
    }

    /// <summary>Blocks until <paramref name="deadline"/> (a Stopwatch timestamp) or cancellation.</summary>
    public void WaitUntil(long deadline, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0)
            {
                return;
            }

            var remainingTicks100ns = (long)(remaining * 10_000_000.0 / Stopwatch.Frequency);
            if (_handle != IntPtr.Zero)
            {
                var dueTime = -Math.Max(1, remainingTicks100ns);
                if (SetWaitableTimerEx(_handle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0))
                {
                    // Wake at least every 50 ms to observe cancellation.
                    _ = WaitForSingleObject(_handle, (uint)Math.Min(50, remainingTicks100ns / 10_000 + 1));
                    continue;
                }
            }

            Thread.Sleep(TimeSpan.FromTicks(Math.Clamp(remainingTicks100ns, 0, 500_000)));
        }
    }

    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimerEx(IntPtr timer, ref long dueTime, int period, IntPtr completion, IntPtr argument, IntPtr wakeContext, uint tolerableDelay);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
