using System.Diagnostics;
using System.Globalization;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production.Sources;

/// <summary>FFmpeg command lines for the long-lived source processes.</summary>
public static class SourceArguments
{
    /// <summary>
    /// The webcam, opened once for the whole session and decoded to raw yuv420p. Composer
    /// hand-overs, scene changes and output changes never reopen it (a C930e needs ~1.5 s).
    /// </summary>
    public static ProcessStartInfo Webcam(string executable, string device, DirectShowVideoMode mode, int width, int height)
    {
        var startInfo = Create(executable);
        Add(startInfo, "-rtbufsize", FfmpegLiveInputs.WebcamRealTimeBuffer,
            "-f", "dshow", "-video_size", $"{mode.Width}x{mode.Height}",
            "-framerate", mode.FramesPerSecond.ToString("0.###", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(mode.VideoCodec))
        {
            Add(startInfo, "-vcodec", mode.VideoCodec);
        }
        else if (!string.IsNullOrWhiteSpace(mode.PixelFormat))
        {
            Add(startInfo, "-pixel_format", mode.PixelFormat);
        }

        Add(startInfo, "-i", $"video={device.Trim()}", "-map", "0:v:0");
        if (mode.Width != width || mode.Height != height)
        {
            Add(startInfo, "-vf", $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1");
        }

        Add(startInfo, "-fps_mode", "passthrough", "-pix_fmt", "yuv420p", "-f", "rawvideo", "pipe:1");
        return startInfo;
    }

    /// <summary>
    /// The microphone as 48 kHz stereo PCM. A 20 ms DirectShow buffer replaces the default
    /// ~500 ms one, which used to add half a second of audio latency.
    /// </summary>
    public static ProcessStartInfo Microphone(string executable, string device, int bufferMilliseconds = 20, bool noiseSuppression = false)
    {
        var startInfo = Create(executable);
        Add(startInfo, "-f", "dshow", "-audio_buffer_size", bufferMilliseconds.ToString(CultureInfo.InvariantCulture),
            "-i", $"audio={device}", "-map", "0:a:0");
        if (noiseSuppression)
        {
            // FFT denoiser with a fixed -25 dB noise floor: removes fan and room hiss, keeps voice.
            Add(startInfo, "-af", "afftdn=nf=-25");
        }

        // -flush_packets: write each ~20 ms of audio as it is captured. FFmpeg otherwise fills a
        // 32 KB buffer first (~170 ms), which the mixer's 150 ms jitter bound cut to pieces.
        Add(startInfo, "-ac", "2", "-ar", "48000", "-flush_packets", "1", "-f", "s16le", "pipe:1");
        return startInfo;
    }

    /// <summary>
    /// One guest feed over SRT, decoded and scaled to its tile size. Audio (if the guest sends
    /// any) goes to its own named pipe so the app can mix and meter it.
    /// </summary>
    public static ProcessStartInfo GuestFeed(string executable, string url, int width, int height, string? audioPipe)
    {
        var startInfo = Create(executable);
        // discardcorrupt: a packet SRT could not recover is dropped rather than decoded into a
        // grey/smeared flash ("pop"); the next keyframe (1 s) repairs the picture.
        Add(startInfo, "-fflags", "nobuffer+discardcorrupt", "-flags", "low_delay", "-i", url,
            "-map", "0:v:0",
            "-vf", $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1",
            "-fps_mode", "passthrough", "-pix_fmt", "yuv420p", "-f", "rawvideo", "pipe:1");
        if (audioPipe is not null)
        {
            Add(startInfo, "-map", "0:a:0?", "-af", "aresample=async=1", "-ac", "2", "-ar", "48000", "-flush_packets", "1", "-f", "s16le", "-y", audioPipe);
        }

        return startInfo;
    }

    private static ProcessStartInfo Create(string executable)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        Add(startInfo, "-hide_banner", "-nostdin", "-nostats", "-loglevel", "level+warning");
        return startInfo;
    }

    private static void Add(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
    }
}
