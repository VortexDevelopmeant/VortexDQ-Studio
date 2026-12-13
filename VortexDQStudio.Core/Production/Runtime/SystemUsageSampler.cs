using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production.Runtime;

/// <summary>Measured resource use of the app and its media processes (percent of the whole machine).</summary>
public sealed record SystemUsage(
    double AppCpuPercent,
    double MediaCpuPercent,
    long AppMemoryBytes,
    long MediaMemoryBytes,
    double? Gpu3dPercent,
    double? GpuEncodePercent,
    long? GpuMemoryBytes,
    int MediaProcesses);

/// <summary>
/// Samples CPU time and working set of the app and every FFmpeg process it owns, plus their
/// GPU engine utilisation and dedicated video memory from the Windows "GPU Engine" counters
/// (the same data Task Manager shows). Call <see cref="Sample"/> about once per second.
/// </summary>
public sealed class SystemUsageSampler : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private readonly Dictionary<int, TimeSpan> _lastCpu = new();
    private readonly IntPtr _query;
    private readonly IntPtr _engine;
    private readonly IntPtr _memory;
    private long _lastSample = Stopwatch.GetTimestamp();

    public SystemUsageSampler()
    {
        if (!OperatingSystem.IsWindows() || PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
        {
            _query = IntPtr.Zero;
            return;
        }

        PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _engine);
        PdhAddEnglishCounter(_query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out _memory);
        PdhCollectQueryData(_query);
    }

    public SystemUsage Sample()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_lastSample, now).TotalMilliseconds * Environment.ProcessorCount;
        _lastSample = now;
        using var self = Process.GetCurrentProcess();
        var appCpu = CpuPercent(self, elapsed);
        var appMemory = self.WorkingSet64;
        double mediaCpu = 0;
        long mediaMemory = 0;
        var pids = new HashSet<int> { self.Id };
        var media = FfmpegProcessJob.ActiveProcesses;
        foreach (var process in media)
        {
            try
            {
                process.Refresh();
                mediaCpu += CpuPercent(process, elapsed);
                mediaMemory += process.WorkingSet64;
                pids.Add(process.Id);
            }
            catch (InvalidOperationException)
            {
            }
        }

        foreach (var pid in _lastCpu.Keys.Where(pid => !pids.Contains(pid)).ToArray())
        {
            _lastCpu.Remove(pid);
        }

        double? threeD = null;
        double? encode = null;
        long? gpuMemory = null;
        if (_query != IntPtr.Zero && PdhCollectQueryData(_query) == 0)
        {
            threeD = 0;
            encode = 0;
            foreach (var (name, value) in Read(_engine))
            {
                if (!TryGetPid(name, out var pid) || !pids.Contains(pid))
                {
                    continue;
                }

                if (name.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase))
                {
                    threeD += value;
                }
                else if (name.Contains("VideoEncode", StringComparison.OrdinalIgnoreCase))
                {
                    encode += value;
                }
            }

            gpuMemory = (long)Read(_memory).Where(entry => TryGetPid(entry.Key, out var pid) && pids.Contains(pid)).Sum(entry => entry.Value);
        }

        return new SystemUsage(appCpu, mediaCpu, appMemory, mediaMemory, threeD, encode, gpuMemory, media.Count);
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            PdhCloseQuery(_query);
        }
    }

    private double CpuPercent(Process process, double elapsedCpuMilliseconds)
    {
        var total = process.TotalProcessorTime;
        var previous = _lastCpu.TryGetValue(process.Id, out var last) ? last : total;
        _lastCpu[process.Id] = total;
        return elapsedCpuMilliseconds <= 0 ? 0 : Math.Clamp((total - previous).TotalMilliseconds / elapsedCpuMilliseconds * 100, 0, 100);
    }

    private static bool TryGetPid(string instance, out int pid)
    {
        pid = 0;
        if (!instance.StartsWith("pid_", StringComparison.Ordinal))
        {
            return false;
        }

        var end = instance.IndexOf('_', 4);
        return end > 4 && int.TryParse(instance.AsSpan(4, end - 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
    }

    private static Dictionary<string, double> Read(IntPtr counter)
    {
        var result = new Dictionary<string, double>(StringComparer.Ordinal);
        if (counter == IntPtr.Zero)
        {
            return result;
        }

        uint size = 0;
        if (PdhGetFormattedCounterArray(counter, PdhFmtDouble, ref size, out _, IntPtr.Zero) != PdhMoreData || size == 0)
        {
            return result;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (PdhGetFormattedCounterArray(counter, PdhFmtDouble, ref size, out var count, buffer) != 0)
            {
                return result;
            }

            var itemSize = IntPtr.Size == 8 ? 24 : 16; // PDH_FMT_COUNTERVALUE_ITEM_W
            for (var index = 0; index < count; index++)
            {
                var item = buffer + index * itemSize;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                var status = Marshal.ReadInt32(item, IntPtr.Size);
                var value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, IntPtr.Size == 8 ? 16 : 8));
                if (status is 0 or 1 && double.IsFinite(value))
                {
                    result[name] = result.TryGetValue(name, out var existing) ? existing + value : value;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
