using System.Diagnostics;
using System.Globalization;
using System.Text;
using VortexDQStudio.Models;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production.Composition;

/// <summary>Named pipes a composer reads from and writes to (full <c>\\.\pipe\…</c> paths).</summary>
/// <param name="Routed">The <see cref="RoutedAtlas"/> pipe carrying the webcam and every guest.</param>
public sealed record ComposerPipes(
    string? Audio,
    string? Routed,
    IReadOnlyDictionary<string, string> Encodes)
{
    public static ComposerPipes Create(ComposerPlan plan, string prefix)
    {
        var routed = plan.Webcam is not null || plan.Guests.Count > 0 ? PipePath($"{prefix}-v-routed") : null;
        var encodes = plan.Encodes.ToDictionary(
            encode => encode.BusId,
            encode => PipePath($"{prefix}-ts-{encode.BusId}"),
            StringComparer.Ordinal);
        return new ComposerPipes(plan.Encodes.Count > 0 ? PipePath($"{prefix}-a-mix") : null, routed, encodes);
    }

    public static string PipeName(string path) => path[@"\\.\pipe\".Length..];

    private static string PipePath(string name) => $@"\\.\pipe\{name}";
}

/// <summary>Input indexes chosen for a composer command line.</summary>
public sealed record ComposerInputMap(
    int? AudioInput,
    int? RoutedInput,
    RoutedAtlas? Atlas,
    int DesktopInput,
    bool DesktopIsHardwareFrames);

/// <summary>
/// Builds the FFmpeg command line of a composer: one process that captures the desktop once,
/// overlays the routed sources and scene layers, and writes the raw BGRA preview to stdout
/// and each encode as MPEG-TS to its own named pipe. Progress goes to stderr, never stdout,
/// so it cannot corrupt preview frames.
/// <para>
/// Timeline: every input is placed on the composer's launch-relative clock. The desktop is
/// opened last so that its first frame is captured just before filtering starts and can be
/// anchored to the wall clock (<c>RTCSTART</c>); the routed atlas is stamped on arrival; the mixed
/// audio is sample-counted from launch (the app writes pre-roll silence for the time FFmpeg
/// took to open it).
/// </para>
/// </summary>
public static class ComposerArguments
{
    public const string ShowInfoLabel = "vdqlatency";

    public static (ProcessStartInfo StartInfo, ComposerInputMap Inputs) Build(
        ComposerPlan plan,
        ComposerPipes pipes,
        string executable,
        FfmpegLiveClock clock)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(pipes);
        plan.Validate();
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = plan.Preview is not null,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        var info = plan.MeasureLatency ? "info" : "warning";
        Add(startInfo, "-hide_banner", "-nostdin", "-nostats", "-loglevel", $"level+{info}",
            "-progress", "pipe:2", "-stats_period", "1", "-copyts");

        var nextInput = 0;
        int? audioInput = null;
        if (pipes.Audio is { } audioPipe)
        {
            audioInput = nextInput++;
            Add(startInfo, "-f", "s16le", "-ar", "48000", "-ac", "2", "-i", audioPipe);
        }

        var atlas = RoutedAtlas.For(plan);
        int? routedInput = null;
        if (atlas is not null)
        {
            routedInput = nextInput++;
            AddRoutedVideo(startInfo, atlas, pipes.Routed ?? throw new ArgumentException("The plan routes sources but no pipe was created.", nameof(pipes)), plan.CanvasFps, clock);
        }

        var imageInputs = new List<(StudioSceneLayerConfiguration Layer, int Input)>();
        foreach (var layer in plan.Layers.Where(layer => layer.Type == "image"))
        {
            if (!File.Exists(layer.ImagePath))
            {
                throw new FileNotFoundException($"Scene image '{layer.Name}' could not be found.", layer.ImagePath);
            }

            Add(startInfo, "-loop", "1", "-framerate", plan.CanvasFps.ToString(CultureInfo.InvariantCulture), "-i", layer.ImagePath);
            imageInputs.Add((layer, nextInput++));
        }

        var videoInputs = new List<(StudioSceneLayerConfiguration Layer, int Input)>();
        foreach (var layer in plan.Layers.Where(layer => layer.Type == "video"))
        {
            if (!File.Exists(layer.MediaPath))
            {
                throw new FileNotFoundException($"Scene video '{layer.Name}' could not be found.", layer.MediaPath);
            }

            Add(startInfo, "-stream_loop", "-1", "-i", layer.MediaPath);
            videoInputs.Add((layer, nextInput++));
        }

        var desktopInput = nextInput;
        var hardwareFrames = AddDesktop(startInfo, plan, clock);

        Add(startInfo, "-filter_complex", BuildVideoGraph(plan, desktopInput, hardwareFrames, clock, atlas, routedInput, imageInputs, videoInputs));
        if (audioInput is { } audio && plan.Encodes.Count > 0)
        {
            Add(startInfo, "-filter_complex", BuildAudioGraph(plan, audio));
        }

        if (plan.Preview is not null)
        {
            // Raw BGRA straight into the preview bitmap; passthrough forwards each composed frame
            // as soon as it exists (no constant-frame-rate queue).
            Add(startInfo, "-map", "[pv]", "-an", "-fps_mode", "passthrough", "-enc_time_base", "1:90000",
                "-c:v", "rawvideo", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1");
        }

        for (var index = 0; index < plan.Encodes.Count; index++)
        {
            var encode = plan.Encodes[index];
            Add(startInfo, "-map", $"[e{index}]", "-map", $"[a{index}]",
                "-r", encode.Fps.ToString(CultureInfo.InvariantCulture), "-fps_mode", "cfr");
            AddEncoder(startInfo, encode);
            Add(startInfo,
                "-c:a", "aac", "-b:a", $"{encode.AudioBitrateKbps}k", "-ar", "48000", "-ac", "2",
                "-f", "mpegts", "-mpegts_pmt_start_pid", "0x1000", "-mpegts_start_pid", "0x100",
                "-muxdelay", "0", "-muxpreload", "0", "-flush_packets", "1", "-y", pipes.Encodes[encode.BusId]);
        }

        return (startInfo, new ComposerInputMap(audioInput, routedInput, atlas, desktopInput, hardwareFrames));
    }

    internal static string BuildVideoGraph(
        ComposerPlan plan,
        int desktopInput,
        bool hardwareFrames,
        FfmpegLiveClock clock,
        RoutedAtlas? atlas,
        int? routedInput,
        IReadOnlyList<(StudioSceneLayerConfiguration Layer, int Input)> imageInputs,
        IReadOnlyList<(StudioSceneLayerConfiguration Layer, int Input)> videoInputs)
    {
        var width = plan.CanvasWidth;
        var height = plan.CanvasHeight;
        var filter = new StringBuilder();
        filter.Append('[').Append(desktopInput).Append(":v]");
        if (hardwareFrames)
        {
            // Anchor Desktop Duplication (whose timestamps start at its own first frame) to the
            // composer's launch clock; it was opened last, just before filtering starts.
            var launchMicroseconds = (long)Math.Round(clock.WallClockSeconds * 1_000_000);
            filter.Append("setpts=PTS-STARTPTS+(RTCSTART-")
                .Append(launchMicroseconds.ToString(CultureInfo.InvariantCulture))
                .Append(")/(TB*1000000),hwdownload,format=bgra,");
        }

        filter.Append("scale=").Append(width).Append(':').Append(height)
            .Append(":force_original_aspect_ratio=decrease,pad=").Append(width).Append(':').Append(height)
            .Append(":(ow-iw)/2:(oh-ih)/2,setsar=1");
        var captureLayerInputs = FfmpegService.AppendCaptureLayerInputs(filter, plan.Layers);
        var routed = new RoutedAtlasLabels(atlas);
        var previous = FfmpegService.AppendSceneComposition(
            filter,
            "base",
            plan.Webcam is null ? null : () => routed.Take(plan.Webcam.SourceId),
            plan.Guests.Select(guest => (guest.Name, (Func<string>)(() => routed.Take(guest.Input.SourceId)))).ToArray(),
            imageInputs,
            videoInputs,
            captureLayerInputs,
            plan.Layers,
            width,
            height);
        routed.Append(filter, routedInput);

        var outputs = new List<string>();
        if (plan.Preview is not null)
        {
            outputs.Add("pvsrc");
        }

        for (var index = 0; index < plan.Encodes.Count; index++)
        {
            outputs.Add($"esrc{index}");
        }

        // The chat overlay is part of the program, so preview, stream and recording match.
        // Each output converts its own pixel format after the split (BGRA for the preview,
        // yuv420p for encoders) so the preview keeps full chroma.
        filter.Append(";[").Append(previous).Append(']');
        if (!string.IsNullOrWhiteSpace(plan.ChatOverlayTextFile))
        {
            var overlay = FfmpegService.BuildChatOverlayFilter(plan.ChatOverlayTextFile!);
            filter.Append(overlay[..^"[out]".Length]);
        }
        else
        {
            filter.Append("null");
        }

        if (outputs.Count == 1)
        {
            filter.Append('[').Append(outputs[0]).Append(']');
        }
        else
        {
            filter.Append(",split=").Append(outputs.Count);
            foreach (var output in outputs)
            {
                filter.Append('[').Append(output).Append(']');
            }
        }

        if (plan.Preview is { } preview)
        {
            filter.Append(";[pvsrc]");
            if (preview.Fps < plan.CanvasFps)
            {
                // Integer ratios drop frames without waiting for the next one (no added latency).
                filter.Append(plan.CanvasFps % preview.Fps == 0
                    ? $"framestep={plan.CanvasFps / preview.Fps},"
                    : $"fps={preview.Fps},");
            }

            if (preview.Width != width || preview.Height != height)
            {
                // The preview is a monitor, not the program: the cheapest scaler is plenty for it.
                filter.Append("scale=").Append(preview.Width).Append(':').Append(preview.Height).Append(":flags=fast_bilinear,");
            }

            if (plan.MeasureLatency)
            {
                filter.Append("showinfo@").Append(ShowInfoLabel).Append("=checksum=0,");
            }

            filter.Append("format=bgra[pv]");
        }

        for (var index = 0; index < plan.Encodes.Count; index++)
        {
            var encode = plan.Encodes[index];
            filter.Append(";[esrc").Append(index).Append(']');
            if (encode.Width != width || encode.Height != height)
            {
                filter.Append("scale=").Append(encode.Width).Append(':').Append(encode.Height).Append(',');
            }

            filter.Append("format=yuv420p[e").Append(index).Append(']');
        }

        return filter.ToString();
    }

    internal static string BuildAudioGraph(ComposerPlan plan, int audioInput)
    {
        var audio = new StringBuilder();
        audio.Append('[').Append(audioInput).Append(":a]aformat=sample_fmts=fltp:sample_rates=48000:channel_layouts=stereo");
        if (plan.Encodes.Count == 1)
        {
            audio.Append("[a0]");
        }
        else
        {
            audio.Append(",asplit=").Append(plan.Encodes.Count);
            for (var index = 0; index < plan.Encodes.Count; index++)
            {
                audio.Append("[a").Append(index).Append(']');
            }
        }

        return audio.ToString();
    }

    internal static void AddEncoder(ProcessStartInfo startInfo, EncodeBranch encode)
    {
        var gop = (encode.Fps * 2).ToString(CultureInfo.InvariantCulture);
        var quality = encode.Quality.ToString(CultureInfo.InvariantCulture);
        var bitrate = $"{encode.BitrateKbps}k";
        // Live platforms want true CBR with a one-second buffer: bursts above the bitrate (a
        // 2x buffer allows two-second spikes) back up the upload and viewers buffer.
        var buffer = $"{encode.BitrateKbps}k";
        var cbr = encode.RateControl == EncodeRateControl.ConstantBitrate;
        switch (encode.Encoder)
        {
            case "libx264":
                Add(startInfo, "-c:v", "libx264", "-preset", cbr ? "veryfast" : "fast", "-tune", "zerolatency");
                if (cbr)
                {
                    // Fixed two-second GOP (no extra scene-cut keyframes) and HRD-conformant CBR,
                    // as YouTube and Twitch ingest expect.
                    Add(startInfo, "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", buffer,
                        "-sc_threshold", "0", "-x264-params", "nal-hrd=cbr:force-cfr=1");
                }
                else
                {
                    Add(startInfo, "-crf", quality);
                }

                Add(startInfo, "-forced-idr", "1");
                break;
            case "h264_nvenc":
                // "hq" for streams too: "ll" trades picture quality for ~100 ms that live
                // platforms (which buffer seconds anyway) never show. Spatial AQ and a short
                // lookahead spend the bitrate where viewers notice; no-scenecut keeps the GOP fixed.
                Add(startInfo, "-c:v", "h264_nvenc", "-preset", "p5", "-tune", "hq");
                if (cbr)
                {
                    Add(startInfo, "-rc", "cbr", "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", buffer,
                        "-spatial-aq", "1", "-rc-lookahead", "8", "-no-scenecut", "1", "-strict_gop", "1");
                }
                else
                {
                    Add(startInfo, "-rc", "vbr", "-cq", quality, "-b:v", "0");
                }

                Add(startInfo, "-forced-idr", "1");
                break;
            case "h264_qsv":
                Add(startInfo, "-c:v", "h264_qsv", "-preset", "faster", "-look_ahead", "0");
                if (cbr)
                {
                    Add(startInfo, "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", buffer);
                }
                else
                {
                    Add(startInfo, "-global_quality", quality);
                }

                Add(startInfo, "-forced_idr", "1");
                break;
            case "h264_amf":
                Add(startInfo, "-c:v", "h264_amf", "-quality", cbr ? "balanced" : "quality");
                if (cbr)
                {
                    Add(startInfo, "-rc", "cbr", "-b:v", bitrate, "-maxrate", bitrate, "-bufsize", buffer);
                }
                else
                {
                    Add(startInfo, "-rc", "cqp", "-qp_i", quality, "-qp_p", quality);
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(encode), "Choose a supported H.264 video encoder.");
        }

        // No B-frames (DTS == PTS, lowest latency) and a keyframe every two seconds, which is
        // what live platforms expect and what lets late subscribers join quickly. Every
        // keyframe carries SPS/PPS (global header + dump_extra): hardware encoders otherwise
        // send them only once, and an output that joins later (a recording started during a
        // broadcast) could not decode anything.
        Add(startInfo, "-bf", "0", "-g", gop, "-pix_fmt", "yuv420p",
            "-flags:v", "+global_header", "-bsf:v", "dump_extra=freq=keyframe");
    }

    private static void AddRoutedVideo(ProcessStartInfo startInfo, RoutedAtlas atlas, string pipe, int fps, FfmpegLiveClock clock) =>
        Add(startInfo, "-use_wallclock_as_timestamps", "1", "-itsoffset", clock.WallClockOffset,
            "-f", "rawvideo", "-pix_fmt", "yuv420p", "-video_size", $"{atlas.Width}x{atlas.Height}",
            "-framerate", fps.ToString(CultureInfo.InvariantCulture), "-i", pipe);

    private static bool AddDesktop(ProcessStartInfo startInfo, ComposerPlan plan, FfmpegLiveClock clock)
    {
        var desktop = plan.Desktop;
        var frameRate = plan.CanvasFps.ToString(CultureInfo.InvariantCulture);
        if (desktop.UseDesktopDuplication && desktop.DuplicationOutput is { } output)
        {
            // GPU capture of the whole selected output. dup_frames keeps a constant base frame
            // rate on a static desktop so overlays stay live.
            Add(startInfo, "-f", "lavfi", "-i",
                $"ddagrab=output_idx={output.ToString(CultureInfo.InvariantCulture)}:framerate={frameRate}:dup_frames=1:draw_mouse=1");
            return true;
        }

        var target = desktop.Target.Trim();
        var isDesktop = string.Equals(target, "desktop", StringComparison.OrdinalIgnoreCase);
        Add(startInfo, "-itsoffset", clock.WallClockOffset,
            "-f", "gdigrab", "-framerate", frameRate, "-draw_mouse", "1");
        if (desktop.Region is { } region && isDesktop)
        {
            region.Validate();
            Add(startInfo,
                "-offset_x", region.X.ToString(CultureInfo.InvariantCulture),
                "-offset_y", region.Y.ToString(CultureInfo.InvariantCulture),
                "-video_size", $"{region.Width}x{region.Height}");
        }

        Add(startInfo, "-i", isDesktop ? "desktop" : $"title={target}");
        return false;
    }

    private static void Add(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
    }
}
