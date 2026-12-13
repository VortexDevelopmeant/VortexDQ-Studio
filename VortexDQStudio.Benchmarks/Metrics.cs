using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace VortexDQStudio.Benchmarks;

/// <summary>Summary statistics for a series of samples.</summary>
internal sealed record Stat(double Avg, double P50, double P95, double P99, double Max, int Count)
{
    public static Stat Of(IReadOnlyCollection<double> values)
    {
        if (values.Count == 0)
        {
            return new Stat(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, 0);
        }

        var sorted = values.OrderBy(value => value).ToArray();
        double Percentile(double p) => sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1)];
        return new Stat(sorted.Average(), Percentile(0.50), Percentile(0.95), Percentile(0.99), sorted[^1], sorted.Length);
    }

    public override string ToString() => Count == 0
        ? "n/a"
        : string.Create(CultureInfo.InvariantCulture, $"avg {Avg:0.0} | p50 {P50:0.0} | p95 {P95:0.0} | p99 {P99:0.0} | max {Max:0.0} (n={Count})");
}

/// <summary>
/// Samples CPU time and memory for every process whose name matches, plus
/// per-process GPU engine utilisation and dedicated VRAM from the Windows
/// "GPU Engine" / "GPU Process Memory" performance counters (what Task Manager uses).
/// </summary>
internal sealed class ProcessGroupSampler : IDisposable
{
    private readonly string _label;
    private readonly Func<Process, bool> _include;
    private readonly Dictionary<int, TimeSpan> _lastCpu = new();
    private readonly List<double> _cpuPercent = new();
    private readonly List<double> _workingSetMb = new();
    private readonly List<double> _privateMb = new();
    private readonly List<double> _gpu3d = new();
    private readonly List<double> _gpuEncode = new();
    private readonly List<double> _gpuDecode = new();
    private readonly List<double> _gpuCopy = new();
    private readonly List<double> _vramMb = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _lastSample;
    private bool _primed;

    public ProcessGroupSampler(string label, Func<Process, bool> include)
    {
        _label = label;
        _include = include;
    }

    public string Label => _label;

    public void Sample(GpuCounters gpu, bool record)
    {
        var now = _clock.Elapsed;
        var interval = now - _lastSample;
        _lastSample = now;
        double cpuMilliseconds = 0;
        long workingSet = 0;
        long privateBytes = 0;
        var pids = new HashSet<int>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (!_include(process))
                {
                    continue;
                }

                pids.Add(process.Id);
                var cpu = process.TotalProcessorTime;
                if (_lastCpu.TryGetValue(process.Id, out var previous))
                {
                    cpuMilliseconds += (cpu - previous).TotalMilliseconds;
                }
                else if (_primed)
                {
                    // A process that appeared during the interval: count all of its CPU time.
                    cpuMilliseconds += cpu.TotalMilliseconds;
                }

                _lastCpu[process.Id] = cpu;
                workingSet += process.WorkingSet64;
                privateBytes += process.PrivateMemorySize64;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            finally
            {
                process.Dispose();
            }
        }

        foreach (var stale in _lastCpu.Keys.Where(pid => !pids.Contains(pid)).ToArray())
        {
            _lastCpu.Remove(stale);
        }

        var gpuUsage = gpu.ForProcesses(pids);
        if (_primed && record && interval > TimeSpan.Zero)
        {
            _cpuPercent.Add(cpuMilliseconds / (interval.TotalMilliseconds * Environment.ProcessorCount) * 100);
            _workingSetMb.Add(workingSet / 1048576d);
            _privateMb.Add(privateBytes / 1048576d);
            _gpu3d.Add(gpuUsage.ThreeD);
            _gpuEncode.Add(gpuUsage.Encode);
            _gpuDecode.Add(gpuUsage.Decode);
            _gpuCopy.Add(gpuUsage.Copy);
            _vramMb.Add(gpuUsage.DedicatedBytes / 1048576d);
        }

        _primed = true;
    }

    public Dictionary<string, object> Summary() => new()
    {
        ["cpu_percent_of_machine"] = Stat.Of(_cpuPercent),
        ["working_set_mb"] = Stat.Of(_workingSetMb),
        ["private_mb"] = Stat.Of(_privateMb),
        ["working_set_growth_mb"] = _workingSetMb.Count > 1 ? _workingSetMb[^1] - _workingSetMb[0] : 0,
        ["gpu_3d_percent"] = Stat.Of(_gpu3d),
        ["gpu_encode_percent"] = Stat.Of(_gpuEncode),
        ["gpu_decode_percent"] = Stat.Of(_gpuDecode),
        ["gpu_copy_percent"] = Stat.Of(_gpuCopy),
        ["vram_dedicated_mb"] = Stat.Of(_vramMb),
    };

    public void Dispose()
    {
    }
}

internal readonly record struct GpuUsage(double ThreeD, double Encode, double Decode, double Copy, long DedicatedBytes);

/// <summary>Thin wrapper over PDH wildcard counters for per-process GPU usage.</summary>
internal sealed class GpuCounters : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;
    private readonly IntPtr _query;
    private readonly IntPtr _engine;
    private readonly IntPtr _memory;
    private Dictionary<string, double> _engineValues = new();
    private Dictionary<string, double> _memoryValues = new();

    public GpuCounters()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out _query) != 0)
        {
            return;
        }

        PdhAddEnglishCounter(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _engine);
        PdhAddEnglishCounter(_query, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out _memory);
        PdhCollectQueryData(_query);
    }

    public void Collect()
    {
        if (_query == IntPtr.Zero)
        {
            return;
        }

        PdhCollectQueryData(_query);
        _engineValues = Read(_engine);
        _memoryValues = Read(_memory);
    }

    public GpuUsage ForProcesses(IReadOnlySet<int> pids)
    {
        double threeD = 0, encode = 0, decode = 0, copy = 0;
        foreach (var (name, value) in _engineValues)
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
            else if (name.Contains("VideoDecode", StringComparison.OrdinalIgnoreCase))
            {
                decode += value;
            }
            else if (name.EndsWith("engtype_Copy", StringComparison.OrdinalIgnoreCase))
            {
                copy += value;
            }
        }

        double dedicated = 0;
        foreach (var (name, value) in _memoryValues)
        {
            if (TryGetPid(name, out var pid) && pids.Contains(pid))
            {
                dedicated += value;
            }
        }

        return new GpuUsage(threeD, encode, decode, copy, (long)dedicated);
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
        var status = PdhGetFormattedCounterArray(counter, PdhFmtDouble, ref size, out _, IntPtr.Zero);
        if (status != PdhMoreData || size == 0)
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

            const int itemSize = 24; // PDH_FMT_COUNTERVALUE_ITEM_W on x64
            for (var index = 0; index < count; index++)
            {
                var item = buffer + index * itemSize;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                var cStatus = Marshal.ReadInt32(item, 8);
                var value = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
                if (cStatus is 0 or 1 && double.IsFinite(value))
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

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            PdhCloseQuery(_query);
        }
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

/// <summary>Whole-GPU sampling through nvidia-smi (utilisation, NVENC/NVDEC, VRAM).</summary>
internal sealed class NvidiaSmiSampler : IDisposable
{
    private readonly Process? _process;
    private readonly List<double> _gpu = new();
    private readonly List<double> _encoder = new();
    private readonly List<double> _decoder = new();
    private readonly List<double> _memory = new();
    private volatile bool _record;

    public NvidiaSmiSampler()
    {
        var path = Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe");
        if (!File.Exists(path))
        {
            return;
        }

        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "--query-gpu=utilization.gpu,utilization.encoder,utilization.decoder,memory.used", "--format=csv,noheader,nounits", "-lms", "500" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        _process = Process.Start(startInfo);
        if (_process is null)
        {
            return;
        }

        _process.OutputDataReceived += (_, args) =>
        {
            if (!_record || string.IsNullOrWhiteSpace(args.Data))
            {
                return;
            }

            var parts = args.Data.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length == 4
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var gpu)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var encoder)
                && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var decoder)
                && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var memory))
            {
                lock (_gpu)
                {
                    _gpu.Add(gpu);
                    _encoder.Add(encoder);
                    _decoder.Add(decoder);
                    _memory.Add(memory);
                }
            }
        };
        _process.BeginOutputReadLine();
    }

    public bool Record
    {
        set => _record = value;
    }

    public Dictionary<string, object> Summary()
    {
        lock (_gpu)
        {
            return new Dictionary<string, object>
            {
                ["nvidia_gpu_util_percent"] = Stat.Of(_gpu),
                ["nvidia_nvenc_util_percent"] = Stat.Of(_encoder),
                ["nvidia_nvdec_util_percent"] = Stat.Of(_decoder),
                ["nvidia_vram_used_mb"] = Stat.Of(_memory),
            };
        }
    }

    public void Dispose()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill();
            }
        }
        catch (InvalidOperationException)
        {
        }

        _process?.Dispose();
    }
}

/// <summary>
/// Measures UI-thread responsiveness of another process' top-level window by
/// timing WM_NULL round trips (the same probe Windows uses to detect hung apps).
/// </summary>
internal sealed class UiResponsivenessProbe : IDisposable
{
    private readonly IntPtr _window;
    private readonly List<double> _roundTrips = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private volatile bool _record;

    public UiResponsivenessProbe(IntPtr window, int intervalMilliseconds = 16)
    {
        _window = window;
        _thread = new Thread(() =>
        {
            while (!_stop.IsCancellationRequested)
            {
                var started = Stopwatch.GetTimestamp();
                SendMessageTimeout(_window, 0, IntPtr.Zero, IntPtr.Zero, 0x0002, 5000, out _);
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (_record)
                {
                    lock (_roundTrips)
                    {
                        _roundTrips.Add(elapsed);
                    }
                }

                Thread.Sleep(intervalMilliseconds);
            }
        })
        { IsBackground = true, Name = "UI probe" };
        _thread.Start();
    }

    public bool Record
    {
        set => _record = value;
    }

    public Dictionary<string, object> Summary()
    {
        lock (_roundTrips)
        {
            return new Dictionary<string, object>
            {
                ["ui_wm_null_roundtrip_ms"] = Stat.Of(_roundTrips),
                ["ui_stalls_over_50ms"] = _roundTrips.Count(value => value > 50),
                ["ui_stalls_over_100ms"] = _roundTrips.Count(value => value > 100),
            };
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _thread.Join(6000);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
