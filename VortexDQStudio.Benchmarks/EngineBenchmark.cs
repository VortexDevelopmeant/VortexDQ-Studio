using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using VortexDQStudio.Direction;
using VortexDQStudio.Models;
using VortexDQStudio.Production;
using VortexDQStudio.Production.Composition;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Services;

namespace VortexDQStudio.Benchmarks;

/// <summary>
/// Runs the shared production engine exactly as the app does (one capture and composition for
/// preview, recording and every destination) and measures it. Destinations are local FFmpeg
/// sinks, so nothing leaves the machine.
///
///   --scenario preview | record | broadcast | all | multi | guests | director | extended
///   --seconds N (measured), --warmup N, --webcam true|false, --mic true|false, --marker true|false
///   --width/--height/--fps (preview), --stream 1920x1080@60, --bitrate 8000, --encoder h264_nvenc
/// </summary>
internal static class EngineBenchmark
{
    public static async Task RunAsync(Dictionary<string, string> options, Dictionary<string, object> result)
    {
        var scenario = options.GetValueOrDefault("scenario", "preview");
        var config = Program.LoadConfiguration(options);
        var seconds = Program.GetInt(options, "seconds", scenario == "extended" ? 300 : 20);
        var warmup = Program.GetInt(options, "warmup", 5);
        var webcamOn = Program.GetBool(options, "webcam", true);
        var micOn = Program.GetBool(options, "mic", true);
        var display = Program.ResolveDisplay(options, config);
        var width = Program.GetInt(options, "width", config.Capture.PreviewWidth);
        var height = Program.GetInt(options, "height", config.Capture.PreviewHeight);
        var fps = Program.GetInt(options, "fps", config.Capture.PreviewFps);
        var (streamWidth, streamHeight, streamFps) = ParseProfile(options.GetValueOrDefault("stream", "1920x1080@60"));
        var encoder = options.GetValueOrDefault("encoder", config.Capture.VideoEncoder);
        var bitrate = Program.GetInt(options, "bitrate", 8000);
        var guestCount = Program.GetInt(options, "guests", scenario == "guests" || scenario == "director" ? 3 : 0);
        var record = scenario is "record" or "all" or "multi" or "director" or "extended";
        var broadcast = scenario is "broadcast" or "all" or "multi" or "guests" or "director" or "extended";
        var destinations = Program.GetInt(options, "destinations", scenario == "multi" ? 3 : 1);
        var ffmpeg = FfmpegService.FindExecutable() ?? throw new InvalidOperationException("FFmpeg was not found.");
        var work = Path.Combine(Path.GetTempPath(), $"vdq-engine-bench-{Environment.ProcessId}");
        Directory.CreateDirectory(work);
        result["scenario"] = scenario;
        result["display"] = $"{display.DeviceName} {display.Bounds}";
        result["preview_profile"] = $"{width}x{height}@{fps}";
        result["stream_profile"] = $"{streamWidth}x{streamHeight}@{streamFps} {encoder} {bitrate} kbps";

        var helpers = new List<Process>();
        var states = new List<string>();
        LatencyMarker? marker = null;
        try
        {
            // Synthetic guests: SRT listeners sending a moving test picture and a tone.
            var guests = new List<GuestSourceSpec>();
            for (var index = 0; index < guestCount; index++)
            {
                var port = FreeUdpPort();
                helpers.Add(StartHelper(ffmpeg,
                    $"-hide_banner -loglevel error -re -f lavfi -i testsrc2=s=640x360:r=30 -re -f lavfi -i sine=f={300 + index * 70}:sample_rate=48000 " +
                    "-c:v libx264 -preset ultrafast -tune zerolatency -g 30 -pix_fmt yuv420p -c:a aac -b:a 96k " +
                    $"-f mpegts \"srt://127.0.0.1:{port}?mode=listener&latency=60000\""));
                guests.Add(new GuestSourceSpec($"Guest {index + 1}", $"srt://127.0.0.1:{port}?mode=caller&latency=60000", 960, 540));
            }

            var targets = new List<BroadcastTarget>();
            if (broadcast)
            {
                for (var index = 0; index < destinations; index++)
                {
                    if (index == 0)
                    {
                        var port = FreeUdpPort();
                        helpers.Add(StartHelper(ffmpeg, $"-hide_banner -loglevel error -nostdin -i \"srt://127.0.0.1:{port}?mode=listener&latency=120000\" -c copy -f null -"));
                        targets.Add(new BroadcastTarget("srt", "Local SRT", "srt", $"srt://127.0.0.1:{port}?mode=caller&latency=120000"));
                    }
                    else
                    {
                        var port = FreeTcpPort();
                        helpers.Add(StartHelper(ffmpeg, $"-hide_banner -loglevel error -nostdin -listen 1 -i rtmp://127.0.0.1:{port}/live/benchkey{index} -c copy -f null -"));
                        targets.Add(new BroadcastTarget($"rtmp{index}", $"Local RTMP {index}", "rtmp", $"rtmp://127.0.0.1:{port}/live/benchkey{index}"));
                    }
                }

                await Task.Delay(1000);
            }

            var region = new ScreenCaptureRegion(display.Bounds.X, display.Bounds.Y, display.Bounds.Width, display.Bounds.Height);
            var duplication = CaptureDisplayService.FindDesktopDuplicationOutput(region);
            DirectShowVideoMode? webcamMode = null;
            if (webcamOn && !string.IsNullOrWhiteSpace(config.Capture.WebcamDevice))
            {
                webcamMode = await FfmpegService.SelectBestDirectShowVideoModeAsync(config.Capture.WebcamDevice, Math.Min(width, 1920), Math.Min(height, 1080), Math.Min(fps, 60));
            }

            var settings = new ProductionSettings(
                new DesktopCaptureSpec("desktop", region, duplication is not null, duplication),
                new PreviewSpec(width, height, fps),
                webcamMode is null ? null : new WebcamSourceSpec(config.Capture.WebcamDevice, webcamMode),
                micOn && !string.IsNullOrWhiteSpace(config.Capture.MicrophoneDevice) ? config.Capture.MicrophoneDevice : null,
                guests,
                new EncodeProfile(streamWidth, streamHeight, streamFps, encoder, EncodeRateControl.ConstantBitrate, bitrate, 23),
                new RecordingSpec(work, RecordingFormat.Mp4, new EncodeProfile(streamWidth, streamHeight, streamFps, encoder, EncodeRateControl.ConstantQuality, 0, 18)));

            var scene = config.Scenes.First(candidate => string.Equals(candidate.Name, config.ActiveSceneName, StringComparison.OrdinalIgnoreCase));
            var guestNames = guests.Select(guest => guest.Name).ToArray();
            var programs = new List<ProgramComposition> { ShotLayoutBuilder.FromScene(scene, guestNames, webcamMode is not null) };
            if (guestCount > 0)
            {
                string[] everyone = ["host", .. guestNames];
                programs.Add(ShotLayoutBuilder.Build(new Shot(ShotKind.Grid, null, everyone), scene, config.Scenes, guestNames, [], webcamMode is not null));
                programs.Add(ShotLayoutBuilder.Build(new Shot(ShotKind.Speaker, guestNames[0], everyone), scene, config.Scenes, guestNames, [], webcamMode is not null));
                programs.Add(ShotLayoutBuilder.Build(new Shot(ShotKind.Conversation, null, ["host", guestNames[^1]]), scene, config.Scenes, guestNames, [], webcamMode is not null));
            }
            else
            {
                programs.Add(programs[0] with { SceneName = "Alternate", Layers = programs[0].Layers.Where(layer => layer.Type != "webcam").ToArray(), ShowWebcam = false });
            }

            marker = Program.GetBool(options, "marker", true) ? new LatencyMarker(display.Bounds) : null;
            await using var engine = new ProductionEngine(ffmpeg);
            engine.EventLogged += entry =>
            {
                lock (states)
                {
                    states.Add($"{entry.Severity}: {(entry.Message.Length > 200 ? entry.Message[..200] : entry.Message)}");
                }
            };

            var frames = Channel.CreateUnbounded<(PreviewFrame Frame, long ReceivedAt)>();
            var pending = 0;
            engine.PreviewConsumerReady = () => Interlocked.CompareExchange(ref pending, 1, 0) == 0;
            engine.PreviewFrameReady += frame => frames.Writer.TryWrite((frame, Stopwatch.GetTimestamp()));
            var measuring = false;
            var intervals = new List<double>();
            var latencies = new List<double>();
            long consumed = 0, misses = 0, lastReceive = 0, firstFrameAt = 0;
            var copy = new byte[width * height * 4];
            var consumer = Task.Run(async () =>
            {
                await foreach (var (frame, receivedAt) in frames.Reader.ReadAllAsync())
                {
                    try
                    {
                        if (firstFrameAt == 0)
                        {
                            firstFrameAt = receivedAt;
                        }

                        frame.Pixels.Span[..Math.Min(frame.Pixels.Length, copy.Length)].CopyTo(copy);
                        if (Volatile.Read(ref measuring))
                        {
                            consumed++;
                            if (lastReceive != 0)
                            {
                                intervals.Add((receivedAt - lastReceive) * 1000.0 / Stopwatch.Frequency);
                            }

                            if (marker is not null)
                            {
                                if (marker.TryMeasure(copy, frame.Width, frame.Height, receivedAt, out var latency))
                                {
                                    latencies.Add(latency);
                                }
                                else
                                {
                                    misses++;
                                }
                            }
                        }

                        lastReceive = receivedAt;
                    }
                    finally
                    {
                        frame.Dispose();
                        Volatile.Write(ref pending, 0);
                    }
                }
            });

            using var gpu = new GpuCounters();
            using var ffmpegGroup = new ProcessGroupSampler("ffmpeg", process => process.ProcessName.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase) && !helpers.Any(helper => helper.Id == process.Id));
            using var self = new ProcessGroupSampler("harness", process => process.Id == Environment.ProcessId);
            var startedAt = Stopwatch.GetTimestamp();
            await engine.StartAsync(settings, programs[0]);
            var deadline = Stopwatch.StartNew();
            while (firstFrameAt == 0 && deadline.Elapsed < TimeSpan.FromSeconds(25))
            {
                await Task.Delay(20);
            }

            result["time_to_first_frame_ms"] = firstFrameAt == 0 ? -1 : (firstFrameAt - startedAt) * 1000.0 / Stopwatch.Frequency;
            if (broadcast)
            {
                var started = Stopwatch.StartNew();
                await engine.StartBroadcastAsync(targets);
                result["broadcast_start_ms"] = started.Elapsed.TotalMilliseconds;
            }

            if (record)
            {
                var started = Stopwatch.StartNew();
                await engine.StartRecordingAsync("bench");
                result["recording_start_ms"] = started.Elapsed.TotalMilliseconds;
            }

            await Program.SampleAsync(TimeSpan.FromSeconds(warmup), record: false, gpu, ffmpegGroup, self);
            var before = engine.Metrics;
            var restartsBefore = before.Outputs.Sum(output => output.Restarts);
            Volatile.Write(ref measuring, true);
            var measured = Stopwatch.StartNew();
            var switches = new List<(string Scene, double Milliseconds, double? Swap, double? Seam)>();
            using var stopSwitching = new CancellationTokenSource();
            var switcher = scenario is "director" or "extended" || Program.GetBool(options, "switch", false)
                ? Task.Run(async () =>
                {
                    var next = 1;
                    while (!stopSwitching.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(Program.GetInt(options, "switch_every", 4)), stopSwitching.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        var program = programs[next++ % programs.Count];
                        var clock = Stopwatch.StartNew();
                        await engine.SetProgramAsync(program);
                        var metrics = engine.Metrics;
                        lock (switches)
                        {
                            switches.Add((program.SceneName, clock.Elapsed.TotalMilliseconds, metrics.LastSwapMilliseconds, metrics.LastSeamMilliseconds));
                        }
                    }
                })
                : Task.CompletedTask;

            await Program.SampleAsync(TimeSpan.FromSeconds(seconds), record: true, gpu, ffmpegGroup, self);
            await stopSwitching.CancelAsync();
            await switcher;
            Volatile.Write(ref measuring, false);
            var measuredSeconds = measured.Elapsed.TotalSeconds;
            var after = engine.Metrics;
            var composer = after.ComposerMetrics;
            result["preview_fps"] = consumed / measuredSeconds;
            result["frame_interval_ms"] = Stat.Of(intervals);
            result["frame_intervals_over_2x_target"] = intervals.Count(value => value > 2000.0 / fps);
            result["glass_to_app_latency_ms"] = Stat.Of(latencies);
            result["latency_marker_misses"] = misses;
            result["capture_to_preview_ms"] = composer?.CaptureToPreview ?? new LatencySummary(0, null, null, null);
            result["capture_to_encode_ms"] = after.CaptureToEncode;
            result["composer_duplicated_frames"] = (composer?.DuplicatedFrames ?? 0) - (before.ComposerMetrics?.DuplicatedFrames ?? 0);
            result["composer_dropped_frames"] = (composer?.DroppedFrames ?? 0) - (before.ComposerMetrics?.DroppedFrames ?? 0);
            result["composer_speed"] = composer?.Speed ?? 0;
            result["composer_swaps"] = after.ComposerSwaps - before.ComposerSwaps;
            result["switches"] = switches.Select(entry => new Dictionary<string, object>
            {
                ["scene"] = entry.Scene,
                ["call_ms"] = Math.Round(entry.Milliseconds, 1),
                ["swap_ms"] = Math.Round(entry.Swap ?? -1, 1),
                ["seam_ms"] = Math.Round(entry.Seam ?? -1, 1),
            }).ToArray();
            result["switch_seam_ms"] = Stat.Of(switches.Where(entry => entry.Seam is not null).Select(entry => entry.Seam!.Value).ToArray());
            result["audio_blocks_skipped"] = after.AudioBlocksSkipped - before.AudioBlocksSkipped;
            result["outputs"] = after.Outputs.Select(output => new Dictionary<string, object>
            {
                ["name"] = output.Name,
                ["state"] = output.State.ToString(),
                ["kbps"] = Math.Round(output.BitrateKbps),
                ["queue_ms"] = Math.Round(output.QueuedMilliseconds),
                ["resyncs"] = output.Resyncs,
                ["restarts"] = output.Restarts,
            }).ToArray();
            result["output_restarts_during_run"] = after.Outputs.Sum(output => output.Restarts) - restartsBefore;
            result["sources"] = after.Sources.Select(source => $"{source.DisplayName}: {source.State} {source.FramesPerSecond:0.0} fps, reconnects {source.Reconnects}").ToArray();
            result["ffmpeg_processes"] = FfmpegProcessJob.ActiveProcesses.Count(process => !helpers.Any(helper => helper.Id == process.Id));
            result["ffmpeg"] = ffmpegGroup.Summary();
            result["harness"] = self.Summary();

            if (record)
            {
                await engine.StopRecordingAsync();
                var file = Directory.GetFiles(work, "*.mp4").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                if (file is not null)
                {
                    result["recording_probe"] = await Program.ProbeAsync(file);
                }
            }

            await engine.StopAsync();
            frames.Writer.TryComplete();
            await consumer;
        }
        finally
        {
            marker?.Dispose();
            foreach (var helper in helpers)
            {
                try
                {
                    if (!helper.HasExited)
                    {
                        helper.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                }

                helper.Dispose();
            }

            lock (states)
            {
                result["events"] = states.TakeLast(40).ToArray();
            }

            try
            {
                Directory.Delete(work, true);
            }
            catch (IOException)
            {
            }
        }

        await Task.Delay(1500);
        await Program.AssertNoOrphansAsync(result);
    }

    private static (int Width, int Height, int Fps) ParseProfile(string value)
    {
        var parts = value.Split('x', '@');
        return (int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
    }

    private static Process StartHelper(string ffmpeg, string arguments)
    {
        var process = Process.Start(new ProcessStartInfo(ffmpeg, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("A helper FFmpeg process did not start.");
        // Same kill-on-close job as the engine's processes, so stopping the harness never
        // leaves synthetic guests or local sinks running.
        FfmpegProcessJob.Assign(process);
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return process;
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static int FreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }
}
