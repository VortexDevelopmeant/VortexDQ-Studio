using System.Diagnostics;
using System.Globalization;

namespace VortexDQStudio.Services;

/// <summary>
/// Guest side of a relay session: sends this computer's webcam and microphone to the media
/// server with the publish token the host granted, so the host can put the guest on air.
/// Low-latency H.264 (NVENC when available, x264 otherwise) at 720p30 in MPEG-TS over SRT.
/// Restarts with backoff if the connection drops. Only the host composes and customises the
/// show; a guest only provides its camera and microphone.
/// </summary>
public sealed class GuestCameraPublisher : IAsyncDisposable
{
    private readonly object _sync = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public event Action<string, string>? StateChanged;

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

    public void Start(string publishUrl, string webcamDevice, string? microphoneDevice, string encoder = "h264_nvenc")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publishUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(webcamDevice);
        lock (_sync)
        {
            if (_loop is { IsCompleted: false })
            {
                throw new InvalidOperationException("Your camera is already being sent to the host.");
            }

            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(() => RunAsync(publishUrl, webcamDevice, microphoneDevice, encoder, token));
        }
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

    public ValueTask DisposeAsync() => new(StopAsync());

    internal static ProcessStartInfo BuildStartInfo(
        string executable,
        string publishUrl,
        string webcamDevice,
        DirectShowVideoMode mode,
        string? microphoneDevice,
        string encoder,
        FfmpegLiveClock clock)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        void Add(params string[] values)
        {
            foreach (var value in values)
            {
                startInfo.ArgumentList.Add(value);
            }
        }

        Add("-hide_banner", "-nostdin", "-loglevel", "warning", "-copyts");
        FfmpegLiveInputs.AppendWebcam(startInfo, webcamDevice, mode, clock);
        var hasMicrophone = !string.IsNullOrWhiteSpace(microphoneDevice);
        if (hasMicrophone)
        {
            FfmpegLiveInputs.AppendMicrophone(startInfo, microphoneDevice!, clock);
        }
        else
        {
            Add("-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=48000");
        }

        Add("-filter_complex",
            // fps=30: webcams deliver frames unevenly (USB hiccups, auto-exposure); a steady 30 fps
            // keeps the guest's tile smooth on the show instead of stuttering with every gap.
            "[0:v]scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30,format=yuv420p[v]",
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
        return startInfo;
    }

    private async Task RunAsync(string publishUrl, string webcamDevice, string? microphoneDevice, string encoder, CancellationToken token)
    {
        var executable = FfmpegService.FindExecutable();
        if (executable is null)
        {
            StateChanged?.Invoke("error", "FFmpeg was not found, so your camera cannot be sent.");
            return;
        }

        DirectShowVideoMode mode;
        try
        {
            mode = await FfmpegService.SelectBestDirectShowVideoModeAsync(webcamDevice, 1280, 720, 30, token).ConfigureAwait(false)
                ?? new DirectShowVideoMode(640, 480, 30);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
            mode = new DirectShowVideoMode(640, 480, 30);
        }

        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            var started = Stopwatch.StartNew();
            using var process = FfmpegProcessJob.Start(BuildStartInfo(executable, publishUrl, webcamDevice, mode, microphoneDevice, encoder, FfmpegLiveClock.Now()));
            if (process is null)
            {
                StateChanged?.Invoke("error", "Your camera could not be started.");
                return;
            }

            StateChanged?.Invoke("live", "Your camera and microphone are being sent to the host.");
            var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using (token.Register(() => TryKill(process)))
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (token.IsCancellationRequested)
            {
                break;
            }

            failures = started.Elapsed > TimeSpan.FromSeconds(30) ? 1 : failures + 1;
            var detail = (await errors.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
            if (encoder == "h264_nvenc" && failures == 2)
            {
                encoder = "libx264"; // No NVIDIA encoder on this computer: fall back to software.
            }

            var delay = TimeSpan.FromSeconds(Math.Min(30, 2 * Math.Pow(2, failures - 1)));
            StateChanged?.Invoke("reconnecting", string.Create(CultureInfo.InvariantCulture,
                $"The connection to the host's media server dropped; retrying in {delay.TotalSeconds:0} s. {System.Text.RegularExpressions.Regex.Replace(detail, @"srt://\S+", "[media server]")}"));
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        StateChanged?.Invoke("stopped", "Stopped sending your camera.");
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
