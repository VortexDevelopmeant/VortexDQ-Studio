using System.Diagnostics;
using System.Globalization;
using VortexDQStudio.Models;

namespace VortexDQStudio.Services;

/// <summary>
/// The launch-time reading of the two clocks Windows capture inputs stamp frames with.
/// </summary>
/// <remarks>
/// FFmpeg's <c>gdigrab</c> stamps frames with wall-clock time (Unix epoch) while
/// DirectShow (<c>dshow</c>: webcams and microphones) stamps them with the graph's
/// monotonic QueryPerformanceCounter clock. Without <c>-copyts</c> FFmpeg aligns every input
/// to its own first frame, so a webcam that needs ~1.5 s to start streaming is treated as
/// starting at the same instant as the desktop: the overlay then waits for camera frames that
/// are "due" seconds later, and the whole composition (preview, recording and stream) runs
/// seconds behind with bursty delivery. Keeping the original timestamps and shifting each
/// input by its clock's value at launch puts every input on one launch-relative timeline, so
/// frames captured at the same moment are composed together and stale backlog is dropped.
/// </remarks>
public sealed record FfmpegLiveClock(double WallClockSeconds, double MonotonicSeconds)
{
    public static FfmpegLiveClock Now() => new(
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

    /// <summary><c>-itsoffset</c> value for inputs stamped with wall-clock time.</summary>
    public string WallClockOffset => (-WallClockSeconds).ToString("0.000", CultureInfo.InvariantCulture);

    /// <summary><c>-itsoffset</c> value for DirectShow inputs (monotonic device clock).</summary>
    public string MonotonicOffset => (-MonotonicSeconds).ToString("0.000000", CultureInfo.InvariantCulture);
}

internal static class FfmpegLiveInputs
{
    /// <summary>DirectShow real-time buffer: large enough that brief pipeline stalls drop nothing.
    /// It does not add latency, because device timestamps let stale frames be discarded.</summary>
    internal const string WebcamRealTimeBuffer = "64M";
    internal const string WebcamThreadQueueSize = "8";

    /// <summary>
    /// Adds the desktop/window capture as input 0. Returns true when it yields D3D11 frames
    /// (Desktop Duplication) that must be downloaded before CPU filters.
    /// </summary>
    internal static bool AppendDesktopCapture(
        ProcessStartInfo startInfo,
        string captureTarget,
        ScreenCaptureRegion? displayRegion,
        int fps,
        string executable,
        bool? useDdagrab,
        FfmpegLiveClock clock,
        string threadQueueSize)
    {
        var target = captureTarget.Trim();
        var isDesktopCapture = string.Equals(target, "desktop", StringComparison.OrdinalIgnoreCase);
        var frameRate = fps.ToString(CultureInfo.InvariantCulture);
        int? outputIndex = null;
        if (isDesktopCapture)
        {
            outputIndex = useDdagrab switch
            {
                true => ResolveDesktopDuplicationOutput(displayRegion) ?? 0,
                false => null,
                null => FfmpegService.SupportsDdagrab(executable) ? ResolveDesktopDuplicationOutput(displayRegion) : null,
            };
        }

        if (outputIndex is { } output)
        {
            // GPU capture of the whole selected output. video_size is deliberately not set:
            // for ddagrab it crops the captured area instead of scaling it. dup_frames keeps a
            // constant base frame rate on a static desktop so overlays (webcam, guests) stay live.
            Add(startInfo, "-f", "lavfi", "-i",
                $"ddagrab=output_idx={output.ToString(CultureInfo.InvariantCulture)}:framerate={frameRate}:dup_frames=1:draw_mouse=1");
            return true;
        }

        Add(startInfo, "-itsoffset", clock.WallClockOffset,
            "-f", "gdigrab", "-framerate", frameRate, "-draw_mouse", "1");
        if (displayRegion is { } region)
        {
            region.Validate();
            Add(startInfo,
                "-offset_x", region.X.ToString(CultureInfo.InvariantCulture),
                "-offset_y", region.Y.ToString(CultureInfo.InvariantCulture),
                "-video_size", $"{region.Width}x{region.Height}");
        }

        Add(startInfo, "-i", isDesktopCapture ? "desktop" : $"title={target}");
        return false;
    }

    /// <summary>Picks the Desktop Duplication output for the capture region, or null for GDI.</summary>
    internal static int? ResolveDesktopDuplicationOutput(ScreenCaptureRegion? displayRegion)
    {
        try
        {
            if (displayRegion is { } region)
            {
                return CaptureDisplayService.FindDesktopDuplicationOutput(region);
            }

            // The whole virtual desktop can only be captured by ddagrab when it is one display.
            return CaptureDisplayService.GetDisplays().Count == 1 ? 0 : null;
        }
        catch (Exception exception) when (
            exception is PlatformNotSupportedException
                or InvalidOperationException
                or System.ComponentModel.Win32Exception
                or DllNotFoundException
                or EntryPointNotFoundException)
        {
            Trace.TraceWarning($"Could not map the display to a Desktop Duplication output; using GDI. {exception.Message}");
            return null;
        }
    }

    internal static void AppendWebcam(
        ProcessStartInfo startInfo,
        string device,
        DirectShowVideoMode mode,
        FfmpegLiveClock clock)
    {
        Add(startInfo, "-rtbufsize", WebcamRealTimeBuffer,
            "-itsoffset", clock.MonotonicOffset, "-f", "dshow",
            "-video_size", $"{mode.Width}x{mode.Height}", "-framerate",
            mode.FramesPerSecond.ToString("0.###", CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(mode.VideoCodec))
        {
            Add(startInfo, "-vcodec", mode.VideoCodec);
        }
        else if (!string.IsNullOrWhiteSpace(mode.PixelFormat))
        {
            Add(startInfo, "-pixel_format", mode.PixelFormat);
        }

        Add(startInfo, "-i", $"video={device.Trim()}");
    }

    internal static void AppendMicrophone(ProcessStartInfo startInfo, string device, FfmpegLiveClock clock) =>
        Add(startInfo, "-itsoffset", clock.MonotonicOffset,
            "-f", "dshow", "-i", $"audio={device}");

    /// <summary>
    /// Guest SRT feeds carry the sender's own MPEG-TS clock, which is unrelated to local
    /// clocks, so frames are stamped when they arrive and placed on the shared timeline.
    /// </summary>
    internal static void AppendGuestFeed(ProcessStartInfo startInfo, string url, FfmpegLiveClock clock, bool lowLatency)
    {
        if (lowLatency)
        {
            Add(startInfo, "-fflags", "nobuffer");
        }

        Add(startInfo, "-use_wallclock_as_timestamps", "1", "-itsoffset", clock.WallClockOffset, "-i", url);
    }

    /// <summary>
    /// Looping clips need no -re: the overlay consumes them on the base capture's timeline,
    /// which already runs in real time, and -re would make them lag the live inputs.
    /// </summary>
    internal static void AppendVideoClip(ProcessStartInfo startInfo, string path, string threadQueueSize) =>
        Add(startInfo, "-stream_loop", "-1", "-i", path);

    private static void Add(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
    }
}
