using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace VortexDQStudio.Services;

/// <summary>What a guest sends to the host: their camera, or one of their screens.</summary>
public enum GuestShareKind
{
    Camera,
    Screen,
}

/// <summary>The guest's choice of what to share. <see cref="Screen"/> is used when <see cref="Kind"/> is Screen.</summary>
public sealed record GuestShare(GuestShareKind Kind, string? WebcamDevice, string? MicrophoneDevice, ScreenCaptureRegion? Screen = null)
{
    public static GuestShare Camera(string webcamDevice, string? microphoneDevice) =>
        new(GuestShareKind.Camera, webcamDevice, microphoneDevice);

    public static GuestShare ScreenOf(ScreenCaptureRegion screen, string? microphoneDevice) =>
        new(GuestShareKind.Screen, null, microphoneDevice, screen);
}

/// <summary>
/// Guest side of a relay session: sends this computer's camera (or a chosen screen) and
/// microphone to the media server with the publish token the host granted. Low-latency H.264
/// (NVENC when available, x264 otherwise) at 720p30 in MPEG-TS over SRT. The same FFmpeg process
/// also produces a small preview for the guest, so the camera is only opened once. Restarts
/// with backoff if the connection drops, and explains failures in plain words.
/// </summary>
public sealed class GuestCameraPublisher : IAsyncDisposable
{
    public const int PreviewWidth = 320;
    public const int PreviewHeight = 180;
    private static readonly TimeSpan LiveAfter = TimeSpan.FromSeconds(5);
    private readonly object _sync = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private string? _publishUrl;
    private string _encoder = "h264_nvenc";

    /// <summary>(state, detail): connecting, live, reconnecting, error or stopped.</summary>
    public event Action<string, string>? StateChanged;

    /// <summary>A preview frame of what is being sent: BGRA, <see cref="PreviewWidth"/> by <see cref="PreviewHeight"/>.</summary>
    public event Action<byte[]>? PreviewFrame;

    /// <summary>The last FFmpeg messages, for debug mode (publish URLs and tokens removed).</summary>
    public string LastDiagnostics { get; private set; } = "";

    public GuestShare? CurrentShare { get; private set; }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _loop is { IsCompleted: false };
            }
        }
    }

    public void Start(string publishUrl, string webcamDevice, string? microphoneDevice, string encoder = "h264_nvenc") =>
        Start(publishUrl, GuestShare.Camera(webcamDevice, microphoneDevice), encoder);

    public void Start(string publishUrl, GuestShare share, string encoder = "h264_nvenc")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publishUrl);
        ArgumentNullException.ThrowIfNull(share);
        Validate(share);
        lock (_sync)
        {
            if (_loop is { IsCompleted: false })
            {
                throw new InvalidOperationException("You are already sending to the host.");
            }

            _publishUrl = publishUrl;
            _encoder = encoder;
            CurrentShare = share;
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(() => RunAsync(publishUrl, share, encoder, token));
        }
    }

    /// <summary>Switches what is shared (camera, another camera or a screen) without leaving the show.</summary>
    public async Task SwitchAsync(GuestShare share)
    {
        ArgumentNullException.ThrowIfNull(share);
        Validate(share);
        var url = _publishUrl ?? throw new InvalidOperationException("You are not sending to a host yet.");
        await StopAsync().ConfigureAwait(false);
        Start(url, share, _encoder);
    }

    public async Task StopAsync()
    {
        Task? loop;
        lock (_sync)
        {
            _stop?.Cancel();
            loop = _loop;
        }

        if (loop is not null)
        {
            await loop.ConfigureAwait(false);
        }
    }

    /// <summary>Stops and forgets the host's publish address (after leaving or being removed).</summary>
    public async Task EndAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _publishUrl = null;
        CurrentShare = null;
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private static void Validate(GuestShare share)
    {
        if (share.Kind == GuestShareKind.Camera && string.IsNullOrWhiteSpace(share.WebcamDevice))
        {
            throw new ArgumentException("Choose a camera to share.", nameof(share));
        }

        if (share.Kind == GuestShareKind.Screen)
        {
            (share.Screen ?? throw new ArgumentException("Choose a screen to share.", nameof(share))).Validate();
        }
    }

    internal static ProcessStartInfo BuildStartInfo(
        string executable,
        string publishUrl,
        string webcamDevice,
        DirectShowVideoMode mode,
        string? microphoneDevice,
        string encoder,
        FfmpegLiveClock clock) =>
        BuildStartInfo(executable, publishUrl, GuestShare.Camera(webcamDevice, microphoneDevice), mode, encoder, clock);

    internal static ProcessStartInfo BuildStartInfo(
        string executable,
        string publishUrl,
        GuestShare share,
        DirectShowVideoMode? mode,
        string encoder,
        FfmpegLiveClock clock)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8, // FFmpeg's messages are UTF-8
        };
        void Add(params string[] values)
        {
            foreach (var value in values)
            {
                startInfo.ArgumentList.Add(value);
            }
        }

        Add("-hide_banner", "-nostdin", "-loglevel", "warning", "-copyts");
        if (share.Kind == GuestShareKind.Screen)
        {
            var screen = share.Screen!;
            Add("-itsoffset", clock.WallClockOffset, "-f", "gdigrab", "-framerate", "30", "-draw_mouse", "1",
                "-offset_x", screen.X.ToString(CultureInfo.InvariantCulture),
                "-offset_y", screen.Y.ToString(CultureInfo.InvariantCulture),
                "-video_size", $"{screen.Width}x{screen.Height}", "-i", "desktop");
        }
        else
        {
            FfmpegLiveInputs.AppendWebcam(startInfo, share.WebcamDevice!, mode ?? new DirectShowVideoMode(640, 480, 30), clock);
        }

        var hasMicrophone = !string.IsNullOrWhiteSpace(share.MicrophoneDevice);
        if (hasMicrophone)
        {
            FfmpegLiveInputs.AppendMicrophone(startInfo, share.MicrophoneDevice!, clock);
        }
        else
        {
            Add("-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=48000");
        }

        // fps=30: webcams deliver frames unevenly (USB hiccups, auto-exposure); a steady 30 fps
        // keeps the guest's tile smooth on the show instead of stuttering with every gap.
        // split: the same frames feed a small preview for the guest (the camera opens only once).
        Add("-filter_complex",
            "[0:v]scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30,format=yuv420p,split=2[v][p];"
            + $"[p]fps=10,scale={PreviewWidth}:{PreviewHeight},format=bgra[pv]",
            "-map", "[v]", "-map", "1:a:0", "-fps_mode", "vfr", "-enc_time_base", "1:90000",
            // Fills microphone timestamp gaps with silence instead of letting them click and pop.
            "-af", "aresample=async=1");
        if (encoder == "h264_nvenc")
        {
            Add("-c:v", "h264_nvenc", "-preset", "p4", "-tune", "ll", "-rc", "cbr");
        }
        else
        {
            Add("-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency");
        }

        // A keyframe every second: after a lost packet the picture recovers within a second
        // instead of smearing for two.
        Add("-b:v", "2500k", "-maxrate", "2500k", "-bufsize", "2500k", "-g", "30", "-bf", "0",
            "-c:a", "aac", "-b:a", "128k", "-ar", "48000", "-ac", "2",
            "-f", "mpegts", "-mpegts_flags", "+resend_headers", "-muxdelay", "0", "-muxpreload", "0",
            publishUrl);
        Add("-map", "[pv]", "-an", "-c:v", "rawvideo", "-f", "rawvideo", "pipe:1");
        return startInfo;
    }

    /// <summary>A plain explanation of why sending stopped, from FFmpeg's messages.</summary>
    public static string Explain(string diagnostics, GuestShareKind kind)
    {
        var text = diagnostics ?? "";
        bool Has(params string[] values) => values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));
        if (Has("Could not run graph", "already in use", "Could not set video options", "Device or resource busy"))
        {
            return kind == GuestShareKind.Camera
                ? "Your camera is in use by another program (or this app's own preview). Close other video apps, or choose another camera."
                : "Your screen could not be captured.";
        }

        if (Has("Could not find video device", "Could not enumerate video", "video=") && Has("not find", "No such", "I/O error"))
        {
            return "The chosen camera was not found. Pick another camera under What to share.";
        }

        if (Has("Could not find audio only device", "audio="))
        {
            return "The chosen microphone was not found or is in use. Pick another microphone.";
        }

        if (Has("Error opening input") && Has("I/O error") && !Has("dshow", "video=", "audio="))
        {
            return "Can't reach the media server (UDP port 8890). Open Settings › Quick fixes and run the connection test.";
        }

        if (Has("Connection setup failure", "connection timed out", "Connection timed out", "Network is unreachable", "No route to host", "Failed to resolve", "getaddrinfo"))
        {
            return "Could not reach the media server (UDP port 8890). Open Settings › Quick fixes and run the connection test.";
        }

        if (Has("rejected", "Unauthorized", "403", "401", "BADSECRET", "SRT_REJ"))
        {
            return "The media server refused your pass. Ask the host to remove and approve you again.";
        }

        var last = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
        return string.IsNullOrEmpty(last) ? "Sending stopped unexpectedly." : $"Sending stopped: {last}";
    }

    /// <summary>True when FFmpeg's output says the microphone (audio device) could not be opened.</summary>
    internal static bool MicrophoneFailed(string diagnostics) =>
        diagnostics.Contains("Could not find audio only device", StringComparison.OrdinalIgnoreCase)
        || diagnostics.Split('\n').Any(line => line.Contains("audio=", StringComparison.Ordinal)
            && (line.Contains("Could not run graph", StringComparison.OrdinalIgnoreCase)
                || line.Contains("Error opening input", StringComparison.OrdinalIgnoreCase)));

    public static string Redact(string text) =>
        Regex.Replace(text ?? "", @"srt://\S+", "[media server]");

    private async Task RunAsync(string publishUrl, GuestShare share, string encoder, CancellationToken token)
    {
        var executable = FfmpegService.FindExecutable();
        if (executable is null)
        {
            StateChanged?.Invoke("error", "FFmpeg was not found, so nothing can be sent. Restart the app to install it.");
            return;
        }

        DirectShowVideoMode? mode = null;
        if (share.Kind == GuestShareKind.Camera)
        {
            try
            {
                mode = await FfmpegService.SelectBestDirectShowVideoModeAsync(share.WebcamDevice!, 1280, 720, 30, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                mode = null;
            }
        }

        var what = share.Kind == GuestShareKind.Camera ? "camera" : "screen";
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            var started = Stopwatch.StartNew();
            using var process = FfmpegProcessJob.Start(BuildStartInfo(executable, publishUrl, share, mode, encoder, FfmpegLiveClock.Now()));
            if (process is null)
            {
                StateChanged?.Invoke("error", $"Your {what} could not be started.");
                return;
            }

            StateChanged?.Invoke("connecting", $"Connecting your {what} to the host's media server…");
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var frames = ReadPreviewAsync(process.StandardOutput.BaseStream, token);
            using var liveTimer = new CancellationTokenSource();
            _ = Task.Delay(LiveAfter, liveTimer.Token).ContinueWith(task =>
            {
                if (!task.IsCanceled && !process.HasExited)
                {
                    StateChanged?.Invoke("live", $"Live: your {what} and microphone are on the host's show.");
                }
            }, TaskScheduler.Default);
            using (token.Register(() => TryKill(process)))
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            await liveTimer.CancelAsync().ConfigureAwait(false);
            await frames.ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                break;
            }

            var diagnostics = Redact(await errors.ConfigureAwait(false));
            LastDiagnostics = diagnostics.Length > 4000 ? diagnostics[^4000..] : diagnostics;

            // A microphone that cannot be opened must not keep the picture off the show: send
            // without sound (silence) and say so, instead of retrying the same device forever.
            if (share.MicrophoneDevice is { Length: > 0 } microphone && MicrophoneFailed(diagnostics))
            {
                share = share with { MicrophoneDevice = null };
                failures = 0;
                StateChanged?.Invoke("reconnecting", $"Your microphone \"{microphone}\" could not be opened, so your {what} is being sent without sound. Pick another microphone under What to share.");
                continue;
            }

            failures = started.Elapsed > TimeSpan.FromSeconds(30) ? 1 : failures + 1;
            if (encoder == "h264_nvenc" && failures == 2)
            {
                encoder = "libx264"; // No NVIDIA encoder on this computer: fall back to software.
            }

            var delay = TimeSpan.FromSeconds(Math.Min(30, 2 * Math.Pow(2, failures - 1)));
            StateChanged?.Invoke(failures >= 3 ? "error" : "reconnecting", string.Create(CultureInfo.InvariantCulture,
                $"{Explain(diagnostics, share.Kind)} Retrying in {delay.TotalSeconds:0} s."));
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        StateChanged?.Invoke("stopped", $"Stopped sending your {what}.");
    }

    private async Task ReadPreviewAsync(Stream output, CancellationToken token)
    {
        var size = PreviewWidth * PreviewHeight * 4;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var frame = new byte[size];
                var filled = 0;
                while (filled < size)
                {
                    var read = await output.ReadAsync(frame.AsMemory(filled, size - filled), CancellationToken.None).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }

                    filled += read;
                }

                PreviewFrame?.Invoke(frame);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }
}
