using VortexDQStudio.Direction;
using VortexDQStudio.Models;
using VortexDQStudio.Production;
using VortexDQStudio.Production.Composition;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Services;
using VortexDQStudio.Studio;

namespace VortexDQStudio.Benchmarks;

/// <summary>
/// Starts the preview exactly as the app does: the real <see cref="ProductionController"/> with the
/// user's real configuration, including the chat overlay when it is enabled. Prints every engine
/// event (which now carries the full FFmpeg output on a failure), to find why a start fails on a
/// machine where the plain engine benchmark succeeds.
///   app-start [--chatoverlay true|false] [--seconds 6]
/// </summary>
internal static class AppStartCheck
{
    public static async Task RunAsync(Dictionary<string, string> options, Dictionary<string, object> result)
    {
        var config = Program.LoadConfiguration(options);
        var ffmpeg = FfmpegService.FindExecutable() ?? throw new InvalidOperationException("FFmpeg was not found.");

        if (Program.GetBool(options, "badduplication", false))
        {
            await VerifyGdiFallbackAsync(config, ffmpeg, options, result);
            return;
        }

        if (Program.GetBool(options, "dump", false))
        {
            DumpComposerCommand(config, ffmpeg, options, result);
            return;
        }
        var overlayOn = Program.GetBool(options, "chatoverlay", config.Broadcast.ChatOverlayEnabled);
        var overlayPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VortexDQ", "broadcast-chat-overlay.txt");
        if (overlayOn && !File.Exists(overlayPath))
        {
            File.WriteAllText(overlayPath, "");
        }

        result["chat_overlay"] = overlayOn;
        result["chat_overlay_path"] = overlayPath;

        var events = new List<string>();
        await using var controller = new ProductionController(
            ffmpeg,
            () => config,
            (_, _) => null,
            () => overlayOn ? overlayPath : null);
        controller.Engine.EventLogged += entry =>
        {
            lock (events)
            {
                events.Add($"{entry.Severity}: {entry.Message}");
            }
        };
        controller.Notice += (message, _) =>
        {
            lock (events)
            {
                events.Add($"notice: {message}");
            }
        };

        string? error = null;
        try
        {
            await controller.StartPreviewAsync();
            await Task.Delay(TimeSpan.FromSeconds(Program.GetInt(options, "seconds", 6)));
            result["preview_running"] = controller.Engine.IsRunning;
        }
        catch (Exception exception)
        {
            error = exception.ToString();
            result["preview_running"] = false;
        }
        finally
        {
            await controller.StopPreviewAsync();
        }

        if (error is not null)
        {
            result["error"] = error;
        }

        lock (events)
        {
            result["events"] = events.ToArray();
        }
    }

    /// <summary>Builds the exact composer command the app runs for the active scene and prints it.</summary>
    private static void DumpComposerCommand(StudioConfiguration config, string ffmpeg, Dictionary<string, string> options, Dictionary<string, object> result)
    {
        var scene = config.Scenes.First(s => string.Equals(s.Name, config.ActiveSceneName, StringComparison.OrdinalIgnoreCase));
        var layers = scene.Layers.ToArray();
        int w = config.Capture.PreviewWidth, h = config.Capture.PreviewHeight, fps = config.Capture.PreviewFps;
        var webcamLayer = layers.FirstOrDefault(l => l.Type == "webcam");
        RoutedVideoInput? webcam = webcamLayer is null ? null
            : new RoutedVideoInput("webcam", Math.Max(2, w * webcamLayer.Width / 1000 / 2 * 2), Math.Max(2, h * webcamLayer.Height / 1000 / 2 * 2));
        var display = Program.ResolveDisplay(options, config);
        var region = new ScreenCaptureRegion(display.Bounds.X, display.Bounds.Y, display.Bounds.Width, display.Bounds.Height);
        var duplication = CaptureDisplayService.FindDesktopDuplicationOutput(region);
        var desktop = new DesktopCaptureSpec("desktop", region, duplication is not null, duplication);
        var overlay = config.Broadcast.ChatOverlayEnabled
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VortexDQ", "broadcast-chat-overlay.txt")
            : null;

        foreach (var keepEncoder in new[] { false, true })
        {
            var encodes = keepEncoder
                ? new List<EncodeBranch> { new("stream", 2560, 1440, 60, "h264_nvenc", EncodeRateControl.ConstantBitrate, 40000, 23, 160) }
                : [];
            var plan = new ComposerPlan(Math.Max(w, encodes.Count == 0 ? 0 : 2560), Math.Max(h, encodes.Count == 0 ? 0 : 1440),
                Math.Max(fps, encodes.Count == 0 ? 0 : 60), desktop, webcam, [], layers,
                new PreviewSpec(w, h, fps), encodes, overlay);
            var pipes = ComposerPipes.Create(plan, "dump");
            var (startInfo, _) = ComposerArguments.Build(plan, pipes, ffmpeg, FfmpegLiveClock.Now());
            result[$"command_keepEncoder_{keepEncoder}"] = string.Join(" ", startInfo.ArgumentList.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        }
    }

    /// <summary>
    /// Forces GPU Desktop Duplication to fail (an impossible output index, as a blocked
    /// full-screen game would) and confirms the engine falls back to GDI capture and still starts.
    /// </summary>
    private static async Task VerifyGdiFallbackAsync(StudioConfiguration config, string ffmpeg, Dictionary<string, string> options, Dictionary<string, object> result)
    {
        var display = Program.ResolveDisplay(options, config);
        var region = new ScreenCaptureRegion(display.Bounds.X, display.Bounds.Y, display.Bounds.Width, display.Bounds.Height);
        var fps = Program.GetInt(options, "fps", config.Capture.PreviewFps);
        // UseDesktopDuplication = true with output index 99: ddagrab cannot open it, so the first
        // attempt fails and the engine must retry with GDI.
        var settings = new ProductionSettings(
            new DesktopCaptureSpec("desktop", region, true, 99),
            new PreviewSpec(config.Capture.PreviewWidth, config.Capture.PreviewHeight, fps),
            null,
            null,
            [],
            new EncodeProfile(1280, 720, 30, "libx264", EncodeRateControl.ConstantBitrate, 4000, 23),
            new RecordingSpec(Path.GetTempPath(), RecordingFormat.Mp4, new EncodeProfile(1280, 720, 30, "libx264", EncodeRateControl.ConstantQuality, 0, 20)));
        var scene = config.Scenes.First(s => string.Equals(s.Name, config.ActiveSceneName, StringComparison.OrdinalIgnoreCase));
        var program = ShotLayoutBuilder.FromScene(scene, [], false);

        var events = new List<string>();
        await using var engine = new ProductionEngine(ffmpeg);
        engine.EventLogged += entry => { lock (events) { events.Add($"{entry.Severity}: {entry.Message}"); } };
        await engine.StartAsync(settings, program);
        await Task.Delay(TimeSpan.FromSeconds(4));
        result["preview_running"] = engine.IsRunning;
        await engine.StopAsync();
        lock (events)
        {
            result["events"] = events.ToArray();
            result["fell_back_to_gdi"] = events.Any(e => e.Contains("GDI", StringComparison.OrdinalIgnoreCase));
        }
    }
}
