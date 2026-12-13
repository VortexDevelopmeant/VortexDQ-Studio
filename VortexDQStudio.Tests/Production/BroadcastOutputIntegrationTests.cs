using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Production.Transport;
using VortexDQStudio.Services;

namespace VortexDQStudio.Tests.Production;

/// <summary>
/// RTMP publishing against local servers (no internet, no real stream keys): independent
/// destinations and a server that refuses the key. Skipped when FFmpeg is not installed.
/// </summary>
public sealed class BroadcastOutputIntegrationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task StoppingOneDestinationLeavesTheOtherLive()
    {
        var ffmpeg = FfmpegService.FindExecutable();
        if (ffmpeg is null)
        {
            return;
        }

        var bus = new ProgramBus("stream");
        using var feeding = new CancellationTokenSource();
        var feed = FeedBusAsync(ffmpeg, bus, feeding.Token);
        var portA = FreeTcpPort();
        var portB = FreeTcpPort();
        using var sinkA = StartSink(ffmpeg, $"rtmp://127.0.0.1:{portA}/live/keyA");
        using var sinkB = StartSink(ffmpeg, $"rtmp://127.0.0.1:{portB}/live/keyB");
        await Task.Delay(800);
        var redactor = new SecretRedactor();
        await using var a = new BroadcastOutput(new BroadcastTarget("a", "Platform A", "rtmp", $"rtmp://127.0.0.1:{portA}/live/keyA"), 2500, bus, ffmpeg, redactor);
        await using var b = new BroadcastOutput(new BroadcastTarget("b", "Platform B", "rtmp", $"rtmp://127.0.0.1:{portB}/live/keyB"), 2500, bus, ffmpeg, redactor);
        try
        {
            a.Start();
            b.Start();
            await WaitUntil(() => a.Status.State == OutputState.Live && b.Status.State == OutputState.Live, 20);

            await a.StopAsync();
            await Task.Delay(2500);

            Assert.Equal(OutputState.Stopped, a.Status.State);
            Assert.Equal(OutputState.Live, b.Status.State);
            Assert.Equal(0, b.Status.Restarts);
            Assert.False(sinkB.HasExited, "destination B must never have been disconnected");
            var before = b.Status.BytesWritten;
            await Task.Delay(1500);
            Assert.True(b.Status.BytesWritten > before, "destination B keeps receiving the program");
        }
        finally
        {
            await b.StopAsync();
            feeding.Cancel();
            await feed;
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ADestinationThatRefusesTheKeyFailsClearlyWithoutLeakingIt()
    {
        var ffmpeg = FfmpegService.FindExecutable();
        if (ffmpeg is null)
        {
            return;
        }

        // A server that accepts the TCP connection and closes it at once, like a platform
        // rejecting an invalid stream key.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var refusing = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            while (!refusing.IsCancellationRequested)
            {
                try
                {
                    using var connection = await listener.AcceptTcpClientAsync(refusing.Token);
                    connection.Client.Close();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        });

        var bus = new ProgramBus("stream");
        using var feeding = new CancellationTokenSource();
        var feed = FeedBusAsync(ffmpeg, bus, feeding.Token);
        const string key = "live_998877_SECRETSTREAMKEY";
        await using var output = new BroadcastOutput(new BroadcastTarget("twitch", "Twitch", "rtmp", $"rtmp://127.0.0.1:{port}/app/{key}"), 2500, bus, ffmpeg, new SecretRedactor());
        var details = new List<string>();
        output.StatusChanged += status => { lock (details) { details.Add(status.Detail); } };
        try
        {
            output.Start();
            await WaitUntil(() => output.Status.State == OutputState.Failed, 40);

            var detail = output.Status.Detail;
            Assert.Contains("stream key", detail, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(3, output.Status.Restarts);
            lock (details)
            {
                Assert.DoesNotContain(details, message => message.Contains("SECRETSTREAMKEY", StringComparison.Ordinal));
            }
        }
        finally
        {
            refusing.Cancel();
            listener.Stop();
            feeding.Cancel();
            await feed;
            await server;
        }
    }

    /// <summary>Feeds the bus with a real H.264/AAC transport stream in real time.</summary>
    private static Task FeedBusAsync(string ffmpeg, ProgramBus bus, CancellationToken token) => Task.Run(async () =>
    {
        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "-hide_banner", "-loglevel", "error", "-re", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30",
            "-re", "-f", "lavfi", "-i", "sine=f=440:sample_rate=48000", "-t", "60",
            "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-bf", "0", "-g", "30",
            "-flags:v", "+global_header", "-bsf:v", "dump_extra=freq=keyframe", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-f", "mpegts", "-muxdelay", "0", "-muxpreload", "0", "pipe:1",
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = FfmpegProcessJob.Start(startInfo)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var generation = bus.BeginGeneration("test");
        var buffer = new byte[188 * 256];
        try
        {
            int read;
            while (!token.IsCancellationRequested && (read = await process.StandardOutput.BaseStream.ReadAsync(buffer, token)) > 0)
            {
                generation.Push(buffer.AsSpan(0, read));
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            generation.Complete();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    });

    private static Process StartSink(string ffmpeg, string url)
    {
        var startInfo = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-listen", "1", "-i", url, "-c", "copy", "-f", "null", "-" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = FfmpegProcessJob.Start(startInfo)!;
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

    private static async Task WaitUntil(Func<bool> condition, int seconds)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                throw new TimeoutException("Condition not reached in time.");
            }

            await Task.Delay(100);
        }
    }
}
