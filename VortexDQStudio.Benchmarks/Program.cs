using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Forms;
using VortexDQStudio.Models;
using VortexDQStudio.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace VortexDQStudio.Benchmarks;

/// <summary>
/// VortexDQ Studio performance harness.
///
///   engine   – runs the shared production engine (preview + recording + destinations).
///   app      – launches the WinUI app with a benchmark config and probes UI responsiveness.
///   obs      – runs OBS Studio with an equivalent, separate benchmark profile/scene collection.
///
/// Results are appended as JSON lines to --out (default: benchmark-results.jsonl).
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("Usage: VortexDQStudio.Benchmarks <engine|director-live|app|obs|pipe> [--key value ...]");
            return 2;
        }

        var options = ParseOptions(args.Skip(1));
        var command = args[0].ToLowerInvariant();
        var result = new Dictionary<string, object>
        {
            ["command"] = command,
            ["label"] = options.GetValueOrDefault("label", command),
            ["timestamp"] = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
            ["core_assembly"] = typeof(FfmpegService).Assembly.Location,
        };
        foreach (var (key, value) in options)
        {
            result[$"opt_{key}"] = value;
        }

        try
        {
            switch (command)
            {
                case "engine":
                    await EngineBenchmark.RunAsync(options, result);
                    break;
                case "app-start":
                    await AppStartCheck.RunAsync(options, result);
                    break;
                case "director-live":
                    await DirectorCheck.RunAsync(options, result);
                    break;
                case "app":
                    await RunAppAsync(options, result);
                    break;
                case "obs":
                    await ObsBenchmark.RunAsync(options, result);
                    break;
                case "pipe":
                    await RunPipeAsync(options, result);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown command '{command}'.");
                    return 2;
            }
        }
        catch (Exception exception)
        {
            result["error"] = exception.ToString();
            Console.Error.WriteLine(exception);
        }

        var json = JsonSerializer.Serialize(result, JsonOptions);
        var output = options.GetValueOrDefault("out", "benchmark-results.jsonl");
        await File.AppendAllTextAsync(output, json + Environment.NewLine);
        PrintSummary(result);
        return result.ContainsKey("error") ? 1 : 0;
    }

    // ------------------------------------------------------------------ preview

    private static async Task<ReadOnlyMemory<byte>> DecodeJpegAsync(ReadOnlyMemory<byte> jpeg)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(jpeg.ToArray());
            await writer.StoreAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, stream);
        var pixels = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Ignore,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);
        return pixels.DetachPixelData();
    }

    // ------------------------------------------------------------------ pipe (raw FFmpeg experiments)

    /// <summary>
    /// Runs an arbitrary FFmpeg argument list (one argument per line in --args) that writes
    /// raw BGRA frames of --width x --height to stdout, and measures it like 'preview'.
    /// </summary>
    private static async Task RunPipeAsync(Dictionary<string, string> options, Dictionary<string, object> result)
    {
        var seconds = GetInt(options, "seconds", 15);
        var warmup = GetInt(options, "warmup", 5);
        var width = GetInt(options, "width", 1280);
        var height = GetInt(options, "height", 720);
        var fps = GetInt(options, "fps", 30);
        var display = ResolveDisplay(options, null);
        using var marker = new LatencyMarker(display.Bounds);
        var startInfo = new ProcessStartInfo(FfmpegService.FindExecutable() ?? "ffmpeg")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        // {EPOCH} / {QPC}: negative launch-time offsets for wall-clock and monotonic (QPC) input clocks.
        var epochOffset = (-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
        var qpcOffset = (-(double)Stopwatch.GetTimestamp() / Stopwatch.Frequency).ToString("0.000000", CultureInfo.InvariantCulture);
        foreach (var line in await File.ReadAllLinesAsync(options["args"]))
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                startInfo.ArgumentList.Add(line.Trim().Replace("{EPOCH}", epochOffset, StringComparison.Ordinal)
                    .Replace("{QPC}", qpcOffset, StringComparison.Ordinal));
            }
        }

        var recording = false;
        var startedAt = Stopwatch.GetTimestamp();
        using var process = Process.Start(startInfo)!;
        var stderr = new List<string>();
        // showinfo trace: lag between a frame's (launch-relative) pts and the moment its log line arrives.
        var showinfo = new System.Text.RegularExpressions.Regex(@"Parsed_showinfo_(\d+).*?pts_time:([0-9.]+)");
        var traceLags = new Dictionary<string, List<double>>();
        var lastFilterLogAt = new System.Collections.Concurrent.ConcurrentDictionary<long, double>();
        var lastFilterId = options.GetValueOrDefault("lastfilter", "");
        var frameIndex = new System.Text.RegularExpressions.Regex(@"\sn:\s*(\d+)\s");
        var receiveAt = new System.Collections.Concurrent.ConcurrentDictionary<long, double>();
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not { } data)
            {
                return;
            }

            var match = showinfo.Match(data);
            if (match.Success)
            {
                var now = (Stopwatch.GetTimestamp() - startedAt) / (double)Stopwatch.Frequency;
                if (match.Groups[1].Value == lastFilterId && frameIndex.Match(data) is { Success: true } indexMatch)
                {
                    lastFilterLogAt[long.Parse(indexMatch.Groups[1].Value, CultureInfo.InvariantCulture)] = now;
                }

                var lag = (now - double.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)) * 1000;
                lock (traceLags)
                {
                    if (Volatile.Read(ref recording))
                    {
                        (traceLags.TryGetValue(match.Groups[1].Value, out var list) ? list : traceLags[match.Groups[1].Value] = new List<double>()).Add(lag);
                    }
                }

                return;
            }

            lock (stderr)
            {
                if (stderr.Count < 40)
                {
                    stderr.Add(data);
                }
            }
        };
        process.BeginErrorReadLine();
        var frameBytes = width * height * 4;
        var buffer = new byte[frameBytes];
        var intervals = new List<double>();
        var latencies = new List<double>();
        long frames = 0, firstFrameAt = 0, lastFrameAt = 0;
        var reader = Task.Run(async () =>
        {
            var stream = process.StandardOutput.BaseStream;
            while (true)
            {
                var filled = 0;
                while (filled < frameBytes)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(filled, frameBytes - filled));
                    if (read == 0)
                    {
                        return;
                    }

                    filled += read;
                }

                var now = Stopwatch.GetTimestamp();
                receiveAt[receiveAt.Count] = (now - startedAt) / (double)Stopwatch.Frequency;
                firstFrameAt = firstFrameAt == 0 ? now : firstFrameAt;
                if (Volatile.Read(ref recording))
                {
                    frames++;
                    if (lastFrameAt != 0)
                    {
                        intervals.Add((now - lastFrameAt) * 1000.0 / Stopwatch.Frequency);
                    }

                    if (marker.TryMeasure(buffer, width, height, now, out var latency))
                    {
                        latencies.Add(latency);
                    }
                }

                lastFrameAt = now;
            }
        });

        using var gpu = new GpuCounters();
        var ffmpeg = new ProcessGroupSampler("ffmpeg", candidate => candidate.ProcessName.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase));
        await SampleAsync(TimeSpan.FromSeconds(warmup), record: false, gpu, ffmpeg);
        result["time_to_first_frame_ms"] = firstFrameAt == 0 ? -1 : (firstFrameAt - startedAt) * 1000.0 / Stopwatch.Frequency;
        Volatile.Write(ref recording, true);
        var measured = Stopwatch.StartNew();
        await SampleAsync(TimeSpan.FromSeconds(seconds), record: true, gpu, ffmpeg);
        Volatile.Write(ref recording, false);
        result["fps"] = frames / measured.Elapsed.TotalSeconds;
        result["frame_interval_ms"] = Stat.Of(intervals);
        result["frame_intervals_over_2x_target"] = intervals.Count(value => value > 2000.0 / fps);
        result["glass_to_app_latency_ms"] = Stat.Of(latencies);
        result["ffmpeg"] = ffmpeg.Summary();
        try
        {
            process.Kill(true);
        }
        catch (InvalidOperationException)
        {
        }

        await reader;
        lock (stderr)
        {
            result["stderr"] = stderr.ToArray();
        }

        var postFilter = receiveAt.Where(entry => entry.Key > 30 && lastFilterLogAt.ContainsKey(entry.Key))
            .Select(entry => (entry.Value - lastFilterLogAt[entry.Key]) * 1000).ToArray();
        result["trace_filter_end_to_reader_ms"] = Stat.Of(postFilter);
        lock (traceLags)
        {
            foreach (var (filter, lags) in traceLags.OrderBy(entry => entry.Key))
            {
                result[$"trace_showinfo_{filter}_lag_ms"] = Stat.Of(lags);
            }
        }
    }

    // ------------------------------------------------------------------ record

    // ------------------------------------------------------------------ publish

    private static Process StartSink(string executable, string url, bool listen)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (listen)
        {
            startInfo.ArgumentList.Add("-listen");
            startInfo.ArgumentList.Add("1");
        }

        foreach (var argument in new[] { "-i", url, "-c", "copy", "-f", "null", "-" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Sink did not start.");
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return process;
    }

    // ------------------------------------------------------------------ app

    private static async Task RunAppAsync(Dictionary<string, string> options, Dictionary<string, object> result)
    {
        var exe = options["exe"];
        var seconds = GetInt(options, "seconds", 20);
        var warmup = GetInt(options, "warmup", 8);
        var workdir = options.GetValueOrDefault("workdir", Path.Combine(Path.GetTempPath(), "vortexdq-bench"));
        Directory.CreateDirectory(workdir);

        // A private copy of the user's configuration: the real one is never modified.
        var sourceConfig = options.GetValueOrDefault("config",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VortexDQ", "config.json"));
        var node = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(sourceConfig))!;
        var webcam = GetBool(options, "webcam", true);
        node["capture"]!["webcam_enabled"] = webcam;
        node["capture"]!["local_on_break"] = false;
        node["capture"]!["auto_start_preview"] = true;
        node["quick_tutorial_completed"] = true;
        node["database_path"] = Path.Combine(workdir, "bench-events.sqlite3"); // never the user's event history
        node["broadcast"]!["fps"] = Math.Min(GetInt(options, "broadcastfps", 60), node["broadcast"]!["fps"]!.GetValue<int>());
        if (options.TryGetValue("pw", out var previewWidth))
        {
            node["capture"]!["preview_width"] = int.Parse(previewWidth, CultureInfo.InvariantCulture);
            node["capture"]!["preview_height"] = GetInt(options, "ph", 720);
            node["capture"]!["preview_fps"] = GetInt(options, "pf", 30);
        }
        node["capture"]!["party_mode"] = GetBool(options, "party", false);
        foreach (var scene in node["scenes"]!.AsArray())
        {
            scene!["webcam_enabled"] = webcam;
            scene["party_mode"] = GetBool(options, "party", false);
        }

        var benchConfig = Path.Combine(workdir, $"app-config-{(webcam ? "webcam" : "nowebcam")}.json");
        await File.WriteAllTextAsync(benchConfig, node.ToJsonString());

        var startInfo = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        startInfo.Environment["VORTEXDQ_CONFIG_PATH"] = benchConfig;
        if (options.TryGetValue("perflog", out var perfLog))
        {
            startInfo.Environment["VORTEXDQ_PERF_LOG"] = perfLog;
        }

        using var app = Process.Start(startInfo) ?? throw new InvalidOperationException("App did not start.");
        var appStarted = Stopwatch.StartNew();
        var window = IntPtr.Zero;
        while (appStarted.Elapsed < TimeSpan.FromSeconds(40) && !app.HasExited)
        {
            app.Refresh();
            window = app.MainWindowHandle;
            if (window != IntPtr.Zero)
            {
                break;
            }

            await Task.Delay(100);
        }

        if (window == IntPtr.Zero)
        {
            throw new InvalidOperationException(app.HasExited ? $"App exited with code {app.ExitCode}." : "App window did not appear.");
        }

        result["window_ms"] = appStarted.Elapsed.TotalMilliseconds;
        var ffmpegSeen = Stopwatch.StartNew();
        while (ffmpegSeen.Elapsed < TimeSpan.FromSeconds(30) && Process.GetProcessesByName("ffmpeg").Length == 0)
        {
            await Task.Delay(100);
        }

        result["preview_process_started_ms"] = appStarted.Elapsed.TotalMilliseconds;
        using var probe = new UiResponsivenessProbe(window);
        using var gpu = new GpuCounters();
        using var smi = new NvidiaSmiSampler();
        var appPid = app.Id;
        var appSampler = new ProcessGroupSampler("app", process => process.Id == appPid);
        var ffmpeg = new ProcessGroupSampler("ffmpeg", process => process.ProcessName.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase));
        var dwm = new ProcessGroupSampler("dwm", process => process.ProcessName.Equals("dwm", StringComparison.OrdinalIgnoreCase));
        await SampleAsync(TimeSpan.FromSeconds(warmup), record: false, gpu, appSampler, ffmpeg, dwm);
        probe.Record = true;
        smi.Record = true;
        await SampleAsync(TimeSpan.FromSeconds(seconds), record: true, gpu, appSampler, ffmpeg, dwm);
        probe.Record = false;
        smi.Record = false;
        foreach (var (key, value) in probe.Summary())
        {
            result[key] = value;
        }

        result["app"] = appSampler.Summary();
        result["ffmpeg"] = ffmpeg.Summary();
        result["dwm"] = dwm.Summary();
        result["gpu_whole"] = smi.Summary();

        var closing = Stopwatch.StartNew();
        app.CloseMainWindow();
        if (!app.WaitForExit(20000))
        {
            result["app_close_timeout"] = true;
            app.Kill(true);
        }

        result["app_close_ms"] = closing.Elapsed.TotalMilliseconds;
        await AssertNoOrphansAsync(result);
    }

    // ------------------------------------------------------------------ helpers

    internal static async Task SampleAsync(TimeSpan duration, bool record, GpuCounters gpu, params ProcessGroupSampler[] samplers)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < duration)
        {
            gpu.Collect();
            foreach (var sampler in samplers)
            {
                sampler.Sample(gpu, record);
            }

            await Task.Delay(1000);
        }
    }

    private static void SummarizePipelineMetrics(Dictionary<string, object> result, List<MediaPipelineMetrics> metrics, int fps)
    {
        lock (metrics)
        {
            var steady = metrics.Skip(3).ToArray();
            result["progress_samples"] = metrics.Count;
            result["encoder_fps"] = Stat.Of(steady.Select(metric => metric.FramesPerSecond).ToArray());
            result["target_fps"] = fps;
            if (metrics.Count > 0)
            {
                var last = metrics[^1];
                result["frames_total"] = last.FrameCount;
                result["dropped_total"] = last.DroppedFrames;
                result["duplicated_total"] = last.DuplicatedFrames;
                result["bitrate_kbps_last"] = last.BitrateKbps ?? double.NaN;
            }

            result["pipeline_lag_ms"] = Stat.Of(steady.Where(metric => metric.PipelineLagMilliseconds is not null)
                .Select(metric => metric.PipelineLagMilliseconds!.Value).ToArray());
        }
    }

    internal static async Task<Dictionary<string, object>> ProbeAsync(string path)
    {
        var info = new Dictionary<string, object> { ["exists"] = File.Exists(path) };
        if (!File.Exists(path))
        {
            return info;
        }

        info["bytes"] = new FileInfo(path).Length;
        var ffprobe = Path.Combine(Path.GetDirectoryName(FfmpegService.FindExecutable() ?? "")!, "ffprobe.exe");
        if (!File.Exists(ffprobe))
        {
            return info;
        }

        var startInfo = new ProcessStartInfo(ffprobe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-v", "error", "-count_frames", "-show_entries", "stream=codec_type,codec_name,width,height,avg_frame_rate,nb_read_frames,start_time,duration", "-of", "json", path })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        info["ffprobe"] = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrWhiteSpace(output) ? "{}" : output);
        return info;
    }

    internal static async Task AssertNoOrphansAsync(Dictionary<string, object> result, string processName = "ffmpeg")
    {
        var watch = Stopwatch.StartNew();
        var remaining = 0;
        while (watch.Elapsed < TimeSpan.FromSeconds(6))
        {
            remaining = Process.GetProcessesByName(processName).Length;
            if (remaining == 0)
            {
                break;
            }

            await Task.Delay(250);
        }

        result[$"orphaned_{processName}_processes"] = remaining;
    }

    internal static StudioConfiguration LoadConfiguration(Dictionary<string, string> options)
    {
        // Load a temporary copy so a migration can never rewrite the user's real settings.
        var source = options.GetValueOrDefault("config",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VortexDQ", "config.json"));
        var copy = Path.Combine(Path.GetTempPath(), $"vortexdq-bench-config-{Environment.ProcessId}.json");
        File.Copy(source, copy, overwrite: true);
        try
        {
            return new ConfigurationStore(copy).Load();
        }
        finally
        {
            TryDelete(copy);
        }
    }

    private static IReadOnlyList<StudioSceneLayerConfiguration> ActiveLayers(StudioConfiguration config) =>
        config.Scenes.First(scene => string.Equals(scene.Name, config.ActiveSceneName, StringComparison.OrdinalIgnoreCase)).Layers.ToArray();

    internal static Screen ResolveDisplay(Dictionary<string, string> options, StudioConfiguration? config)
    {
        var name = options.GetValueOrDefault("display", config?.Capture.DisplayDevice ?? "");
        return Screen.AllScreens.FirstOrDefault(screen => string.Equals(screen.DeviceName, name, StringComparison.OrdinalIgnoreCase))
            ?? Screen.PrimaryScreen!;
    }

    private static Dictionary<string, string> ParseOptions(IEnumerable<string> args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? key = null;
        foreach (var arg in args)
        {
            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                key = arg[2..];
                options[key] = "true";
            }
            else if (key is not null)
            {
                options[key] = arg;
                key = null;
            }
        }

        return options;
    }

    internal static int GetInt(Dictionary<string, string> options, string key, int fallback) =>
        options.TryGetValue(key, out var value) && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    internal static bool GetBool(Dictionary<string, string> options, string key, bool fallback) =>
        options.TryGetValue(key, out var value)
            ? value is "1" or "true" or "on" or "yes"
            : fallback;

    private static string Trim(string value) => value.Length > 400 ? value[..400] : value;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void PrintSummary(Dictionary<string, object> result)
    {
        Console.WriteLine();
        Console.WriteLine($"=== {result["label"]} ===");
        foreach (var (key, value) in result)
        {
            if (key.StartsWith("opt_", StringComparison.Ordinal) || key is "timestamp" or "core_assembly" or "label")
            {
                continue;
            }

            if (value is Dictionary<string, object> nested)
            {
                foreach (var (nestedKey, nestedValue) in nested)
                {
                    Console.WriteLine($"  {key}.{nestedKey}: {Format(nestedValue)}");
                }
            }
            else
            {
                Console.WriteLine($"  {key}: {Format(value)}");
            }
        }
    }

    private static string Format(object value) => value switch
    {
        double number => number.ToString("0.###", CultureInfo.InvariantCulture),
        string[] lines => string.Join(" || ", lines.TakeLast(6)),
        JsonElement element => element.ToString(),
        _ => value.ToString() ?? "",
    };
}

