using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VortexDQStudio.Benchmarks;

/// <summary>
/// Runs OBS Studio with a dedicated "VortexDQ Bench" profile and scene collection that
/// mirror the VortexDQ scene (display capture + webcam tile at the same rectangle,
/// same canvas size/FPS, NVENC CQ recording). The user's own OBS profile and scene
/// collection are never modified; user.ini/global.ini are backed up and restored.
/// </summary>
internal static class ObsBenchmark
{
    private const string Name = "VortexDQ Bench";
    private const string DirectoryName = "VortexDQ_Bench";

    public static async Task RunAsync(Dictionary<string, string> options, Dictionary<string, object> result)
    {
        var obsExe = options.GetValueOrDefault("obs", @"C:\Program Files\obs-studio\bin\64bit\obs64.exe");
        var seconds = Program.GetInt(options, "seconds", 20);
        var warmup = Program.GetInt(options, "warmup", 8);
        var width = Program.GetInt(options, "width", 1280);
        var height = Program.GetInt(options, "height", 720);
        var fps = Program.GetInt(options, "fps", 30);
        var webcam = Program.GetBool(options, "webcam", true);
        var record = Program.GetBool(options, "record", false);
        var mic = Program.GetBool(options, "mic", record);
        var workdir = options.GetValueOrDefault("workdir", Path.Combine(Path.GetTempPath(), "vortexdq-bench"));
        Directory.CreateDirectory(workdir);

        if (Process.GetProcessesByName("obs64").Length > 0)
        {
            throw new InvalidOperationException("OBS is already running; close it before benchmarking.");
        }

        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "obs-studio");
        var userIni = Path.Combine(root, "user.ini");
        var globalIni = Path.Combine(root, "global.ini");
        var backups = new Dictionary<string, string>();
        foreach (var file in new[] { userIni, globalIni })
        {
            if (File.Exists(file))
            {
                var backup = Path.Combine(workdir, Path.GetFileName(file) + ".backup");
                File.Copy(file, backup, overwrite: true);
                backups[file] = backup;
            }
        }

        try
        {
            var userScenes = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "basic", "scenes", "Uten_navn.json")))!;
            JsonNode? FindSource(string id) => userScenes["sources"]!.AsArray().FirstOrDefault(source => (string?)source!["id"] == id);
            var monitorId = (string?)FindSource("monitor_capture")?["settings"]?["monitor_id"] ?? "";
            var cameraId = (string?)FindSource("dshow_input")?["settings"]?["video_device_id"] ?? "";
            var micId = (string?)FindSource("wasapi_input_capture")?["settings"]?["device_id"] ?? "default";

            WriteProfile(root, width, height, fps, workdir);
            WriteSceneCollection(root, width, height, monitorId, webcam ? cameraId : null, mic ? micId : null);
            SetIniValue(userIni, "General", "ConfirmOnExit", "false");
            // OBS must show its window so the preview is rendered, like VortexDQ's preview.
            SetIniValue(userIni, "BasicWindow", "SysTrayWhenStarted", "false");

            var arguments = new List<string> { "--profile", Name, "--collection", Name, "--disable-shutdown-check", "--disable-updater", "--multi" };
            if (record)
            {
                arguments.Add("--startrecording");
            }

            var startInfo = new ProcessStartInfo(obsExe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(obsExe)!,
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            var launchedAt = DateTime.Now;
            using var obs = Process.Start(startInfo) ?? throw new InvalidOperationException("OBS did not start.");
            var window = IntPtr.Zero;
            var started = Stopwatch.StartNew();
            while (started.Elapsed < TimeSpan.FromSeconds(40) && !obs.HasExited)
            {
                obs.Refresh();
                window = obs.MainWindowHandle;
                if (window != IntPtr.Zero)
                {
                    break;
                }

                await Task.Delay(100);
            }

            result["obs_window_ms"] = started.Elapsed.TotalMilliseconds;
            using var probe = window == IntPtr.Zero ? null : new UiResponsivenessProbe(window);
            using var gpu = new GpuCounters();
            using var smi = new NvidiaSmiSampler();
            var sampler = new ProcessGroupSampler("obs", process =>
                process.ProcessName.Equals("obs64", StringComparison.OrdinalIgnoreCase)
                || process.ProcessName.Equals("obs-ffmpeg-mux", StringComparison.OrdinalIgnoreCase));
            await Program.SampleAsync(TimeSpan.FromSeconds(warmup), record: false, gpu, sampler);
            if (probe is not null)
            {
                probe.Record = true;
            }

            smi.Record = true;
            await Program.SampleAsync(TimeSpan.FromSeconds(seconds), record: true, gpu, sampler);
            smi.Record = false;
            if (probe is not null)
            {
                probe.Record = false;
                foreach (var (key, value) in probe.Summary())
                {
                    result[key] = value;
                }
            }

            result["obs"] = sampler.Summary();
            result["gpu_whole"] = smi.Summary();

            obs.CloseMainWindow();
            if (!obs.WaitForExit(20000))
            {
                result["obs_close_timeout"] = true;
                obs.Kill(true);
            }

            await Task.Delay(1000);
            result["obs_log"] = ReadObsLog(root, launchedAt);
            if (record)
            {
                var recording = Directory.GetFiles(workdir, "*.mkv").OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
                result["obs_recording_bytes"] = recording is null ? 0 : new FileInfo(recording).Length;
                if (recording is not null)
                {
                    File.Delete(recording);
                }
            }
        }
        finally
        {
            foreach (var (file, backup) in backups)
            {
                File.Copy(backup, file, overwrite: true);
            }
        }
    }

    private static void WriteProfile(string root, int width, int height, int fps, string recordDirectory)
    {
        var profile = Path.Combine(root, "basic", "profiles", DirectoryName);
        Directory.CreateDirectory(profile);
        var escapedDirectory = recordDirectory.Replace("\\", "\\\\", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(profile, "basic.ini"), string.Join(Environment.NewLine,
            "[General]",
            $"Name={Name}",
            "",
            "[Output]",
            "Mode=Advanced",
            "",
            "[AdvOut]",
            "Encoder=obs_nvenc_h264_tex",
            "RecType=Standard",
            $"RecFilePath={escapedDirectory}",
            "RecFormat2=mkv",
            "RecEncoder=obs_nvenc_h264_tex",
            "RecTracks=1",
            "RecUseRescale=false",
            "",
            "[Video]",
            $"BaseCX={width}",
            $"BaseCY={height}",
            $"OutputCX={width}",
            $"OutputCY={height}",
            "FPSType=1",
            $"FPSInt={fps}",
            "ScaleType=bicubic",
            "ColorFormat=NV12",
            "ColorSpace=709",
            "ColorRange=Partial",
            "",
            "[Audio]",
            "SampleRate=48000",
            "ChannelSetup=Stereo",
            ""));
        File.WriteAllText(Path.Combine(profile, "recordEncoder.json"),
            """{"rate_control":"CQP","cqp":18,"preset2":"p5","tune":"hq","multipass":"disabled","profile":"high","bf":2}""");
        File.WriteAllText(Path.Combine(profile, "streamEncoder.json"),
            """{"rate_control":"CBR","bitrate":6000,"preset2":"p5"}""");
    }

    private static void WriteSceneCollection(string root, int width, int height, string monitorId, string? cameraId, string? micId)
    {
        var sources = new JsonArray();
        var items = new JsonArray();
        var itemId = 0;

        JsonObject Source(string id, string name, JsonObject settings) => new()
        {
            ["id"] = id,
            ["versioned_id"] = id,
            ["name"] = name,
            ["uuid"] = Guid.NewGuid().ToString(),
            ["settings"] = settings,
            ["enabled"] = true,
            ["muted"] = false,
            ["volume"] = 1.0,
            ["mixers"] = 255,
            ["sync"] = 0,
            ["flags"] = 0,
            ["filters"] = new JsonArray(),
            ["private_settings"] = new JsonObject(),
        };

        JsonObject Item(JsonObject source, double x, double y, double boundsWidth, double boundsHeight) => new()
        {
            ["name"] = (string)source["name"]!,
            ["source_uuid"] = (string)source["uuid"]!,
            ["visible"] = true,
            ["locked"] = false,
            ["rot"] = 0.0,
            ["pos"] = new JsonObject { ["x"] = x, ["y"] = y },
            ["scale"] = new JsonObject { ["x"] = 1.0, ["y"] = 1.0 },
            ["align"] = 5,
            ["bounds_type"] = 2,
            ["bounds_align"] = 0,
            ["bounds"] = new JsonObject { ["x"] = boundsWidth, ["y"] = boundsHeight },
            ["crop_left"] = 0, ["crop_top"] = 0, ["crop_right"] = 0, ["crop_bottom"] = 0,
            ["id"] = ++itemId,
            ["scale_filter"] = "disable",
            ["blend_method"] = "default",
            ["blend_type"] = "normal",
            ["private_settings"] = new JsonObject(),
        };

        var display = Source("monitor_capture", "Bench Display", new JsonObject
        {
            ["method"] = 0,
            ["monitor_id"] = monitorId,
            ["capture_cursor"] = true,
        });
        sources.Add(display);
        items.Add(Item(display, 0, 0, width, height));

        if (cameraId is not null)
        {
            // Same rectangle VortexDQ's scene uses for the webcam layer (839/791/161/209 per-mille).
            var camera = Source("dshow_input", "Bench Webcam", new JsonObject
            {
                ["video_device_id"] = cameraId,
                ["last_video_device_id"] = cameraId,
                ["res_type"] = 1,
                ["resolution"] = "1280x720",
                ["frame_interval"] = 333333,
                ["video_format"] = 400,
                ["buffering"] = 0,
            });
            sources.Add(camera);
            items.Add(Item(camera, width * 839 / 1000 / 2 * 2, height * 791 / 1000 / 2 * 2, width * 161 / 1000 / 2 * 2, height * 209 / 1000 / 2 * 2));
        }

        if (micId is not null)
        {
            var microphone = Source("wasapi_input_capture", "Bench Mic", new JsonObject { ["device_id"] = micId });
            sources.Add(microphone);
            items.Add(Item(microphone, 0, 0, 0, 0));
        }

        var scene = Source("scene", "Bench", new JsonObject
        {
            ["id_counter"] = itemId,
            ["custom_size"] = false,
            ["items"] = items,
        });
        sources.Add(scene);
        var collection = new JsonObject
        {
            ["name"] = Name,
            ["current_scene"] = "Bench",
            ["current_program_scene"] = "Bench",
            ["scene_order"] = new JsonArray(new JsonObject { ["name"] = "Bench" }),
            ["sources"] = sources,
            ["groups"] = new JsonArray(),
            ["transitions"] = new JsonArray(),
            ["current_transition"] = "Cut",
            ["transition_duration"] = 0,
            ["preview_locked"] = false,
            ["scaling_enabled"] = false,
            ["modules"] = new JsonObject(),
        };
        File.WriteAllText(Path.Combine(root, "basic", "scenes", $"{DirectoryName}.json"), collection.ToJsonString());
    }

    private static void SetIniValue(string path, string section, string key, string value)
    {
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
        var sectionIndex = lines.FindIndex(line => line.Trim() == $"[{section}]");
        if (sectionIndex < 0)
        {
            lines.Insert(0, $"[{section}]");
            sectionIndex = 0;
        }

        var end = lines.FindIndex(sectionIndex + 1, line => line.StartsWith('['));
        end = end < 0 ? lines.Count : end;
        var keyIndex = lines.FindIndex(sectionIndex + 1, end - sectionIndex - 1, line => line.StartsWith(key + "=", StringComparison.Ordinal));
        if (keyIndex >= 0)
        {
            lines[keyIndex] = $"{key}={value}";
        }
        else
        {
            lines.Insert(sectionIndex + 1, $"{key}={value}");
        }

        File.WriteAllLines(path, lines);
    }

    private static string[] ReadObsLog(string root, DateTime launchedAt)
    {
        var log = Directory.GetFiles(Path.Combine(root, "logs"), "*.txt")
            .Where(file => File.GetLastWriteTime(file) >= launchedAt.AddSeconds(-5))
            .OrderByDescending(File.GetLastWriteTime)
            .FirstOrDefault();
        if (log is null)
        {
            return [];
        }

        var pattern = new Regex("lagged frames|skipped frames|Video stopped|video settings|base resolution|fps:|dshow|Error|error", RegexOptions.IgnoreCase);
        return File.ReadAllLines(log).Where(line => pattern.IsMatch(line)).Take(40).ToArray();
    }
}
