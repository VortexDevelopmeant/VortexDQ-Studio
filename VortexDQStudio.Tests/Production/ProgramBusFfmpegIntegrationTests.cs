using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using VortexDQStudio.Production.Transport;
using VortexDQStudio.Services;

namespace VortexDQStudio.Tests.Production;

/// <summary>
/// Runs real FFmpeg encoders: a second encoder starts while the first is running (as a
/// composer hand-over does), the bus switches, and one uninterrupted remux process writes
/// an MP4 that must have monotonic timestamps, no long gap and aligned audio.
/// Skipped when FFmpeg/ffprobe are not installed.
/// </summary>
public sealed class ProgramBusFfmpegIntegrationTests
{
    [Fact]
    public async Task HandOverBetweenLiveEncodersProducesOneContinuousRecording()
    {
        var ffmpeg = FfmpegService.FindExecutable();
        var ffprobe = ffmpeg is null ? null : Path.Combine(Path.GetDirectoryName(ffmpeg)!, "ffprobe.exe");
        if (ffmpeg is null || !File.Exists(ffprobe))
        {
            return;
        }

        var output = Path.Combine(Path.GetTempPath(), $"vortexdq-bus-{Guid.NewGuid():N}.mp4");
        var bus = new ProgramBus("program");
        var switches = new List<ProgramBusSwitch>();
        bus.Switched += change => { lock (switches) { switches.Add(change); } };
        await using var subscription = bus.Subscribe(new ProgramBusSubscriberOptions("recording", 64 << 20));
        using var remux = StartProcess(ffmpeg, ["-hide_banner", "-loglevel", "error", "-f", "mpegts", "-i", "pipe:0",
            "-map", "0", "-c", "copy", "-f", "mp4", "-y", output], redirectInput: true);
        using var pumpCancellation = new CancellationTokenSource();
        var pump = subscription.PumpAsync(remux.StandardInput.BaseStream, pumpCancellation.Token);

        var sessionStart = Stopwatch.StartNew();
        var a = StartEncoder(ffmpeg, bus.BeginGeneration("A"), launchOffset: 0, seconds: 4);
        await Task.Delay(2000);
        var b = StartEncoder(ffmpeg, bus.BeginGeneration("B"), launchOffset: sessionStart.Elapsed.TotalSeconds, seconds: 3.5);
        await Task.Delay(1500);
        a.Stop();
        await Task.WhenAll(a.Completion, b.Completion);

        var deadline = Stopwatch.StartNew();
        while (subscription.Statistics.QueuedBytes > 0 && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(20);
        }

        pumpCancellation.Cancel();
        await pump;
        remux.StandardInput.Close();
        await remux.WaitForExitAsync();
        try
        {
            Assert.Equal(0, remux.ExitCode);
            Assert.Contains(switches, change => change.ToGeneration == "B" && change.GapMilliseconds < 400);

            var video = await ProbePacketTimesAsync(ffprobe!, output, "v");
            var audio = await ProbePacketTimesAsync(ffprobe!, output, "a");
            Assert.True(video.Count > 140, $"expected about 5.5 s of video, got {video.Count} frames");
            Assert.True(video.Zip(video.Skip(1)).All(pair => pair.Second > pair.First), "video timestamps must increase");
            var largestGap = video.Zip(video.Skip(1)).Max(pair => pair.Second - pair.First);
            Assert.True(largestGap < 0.4, $"largest video gap {largestGap:0.000} s");
            Assert.True(Math.Abs(video[^1] - audio[^1]) < 0.3, $"audio ends at {audio[^1]:0.000}, video at {video[^1]:0.000}");
            Assert.True(Math.Abs(video[0] - audio[0]) < 0.3, $"audio starts at {audio[0]:0.000}, video at {video[0]:0.000}");
        }
        finally
        {
            File.Delete(output);
        }
    }

    private static EncoderRun StartEncoder(string ffmpeg, BusGeneration generation, double launchOffset, double seconds)
    {
        // Like a composer, each encoder has its own launch-relative timeline starting near 0;
        // the bus re-times the second one onto the program.
        _ = launchOffset;
        var duration = seconds.ToString("0.0", CultureInfo.InvariantCulture);
        var process = StartProcess(ffmpeg,
        [
            "-hide_banner", "-loglevel", "error", "-copyts",
            "-re", "-t", duration, "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30",
            "-re", "-t", duration, "-f", "lavfi", "-i", "sine=f=440:sample_rate=48000",
            "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-bf", "0", "-g", "60",
            "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k",
            "-f", "mpegts", "-muxdelay", "0", "-muxpreload", "0", "pipe:1",
        ], redirectInput: false);
        var completion = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            var stream = process.StandardOutput.BaseStream;
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                generation.Push(buffer.AsSpan(0, read));
            }

            await process.WaitForExitAsync();
            generation.Complete();
        });
        return new EncoderRun(process, completion);
    }

    private static Process StartProcess(string executable, IEnumerable<string> arguments, bool redirectInput)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = !redirectInput,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = FfmpegProcessJob.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg did not start.");
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task<List<double>> ProbePacketTimesAsync(string ffprobe, string path, string stream)
    {
        using var process = StartProcessForOutput(ffprobe, ["-v", "error", "-select_streams", stream,
            "-show_entries", "packet=pts_time", "-of", "json", path]);
        var json = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("packets").EnumerateArray()
            .Select(packet => double.Parse(packet.GetProperty("pts_time").GetString()!, CultureInfo.InvariantCulture))
            .ToList();
    }

    private static Process StartProcessForOutput(string executable, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return Process.Start(startInfo)!;
    }

    private sealed record EncoderRun(Process Process, Task Completion)
    {
        public void Stop()
        {
            try
            {
                Process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        }
    }
}
