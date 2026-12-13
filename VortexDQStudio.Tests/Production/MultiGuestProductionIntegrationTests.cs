using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using VortexDQStudio.Direction;
using VortexDQStudio.Models;
using VortexDQStudio.Production;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Services;
using VortexDQStudio.Studio;

namespace VortexDQStudio.Tests.Production;

/// <summary>
/// End-to-end production on real FFmpeg with three remote guests over SRT (local senders),
/// host desktop capture, the AutoDirector, a live broadcast to a local RTMP server and a
/// recording made during it. Skipped when FFmpeg is not installed or there is no desktop.
/// </summary>
public sealed class MultiGuestProductionIntegrationTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ThreeGuestsDirectorBroadcastAndRecordingRunTogetherWithoutReconnecting()
    {
        var ffmpeg = FfmpegService.FindExecutable();
        if (ffmpeg is null || !Environment.UserInteractive || CaptureDisplayService.GetDisplays().Count == 0)
        {
            return;
        }

        var work = Path.Combine(Path.GetTempPath(), $"vdq-multiguest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        var senders = new Dictionary<string, Process>();
        var ports = new Dictionary<string, int>();
        Process? sink = null;
        ProductionController? controller = null;
        try
        {
            foreach (var (name, tone) in new[] { ("Alice", true), ("Bob", false), ("Carol", false) })
            {
                ports[name] = FreeUdpPort();
                senders[name] = StartGuestSender(ffmpeg, ports[name], tone);
            }

            var rtmpPort = FreeTcpPort();
            sink = StartProcess(ffmpeg, $"-hide_banner -loglevel error -listen 1 -i rtmp://127.0.0.1:{rtmpPort}/live/key -c copy -f flv -y \"{Path.Combine(work, "sink.flv")}\"");
            await Task.Delay(800);

            var display = CaptureDisplayService.GetDisplays()[0];
            var configuration = new StudioConfiguration
            {
                Creators = ports.Select(entry => new CreatorConfiguration
                {
                    Name = entry.Key,
                    SrtUrl = $"srt://127.0.0.1:{entry.Value}?mode=caller&latency=60000",
                    Width = 640,
                    Height = 360,
                    Fps = 30,
                    ReconnectMaxSeconds = 2,
                }).ToList(),
            };
            configuration.Capture.DisplayDevice = display.DeviceName;
            configuration.Capture.WebcamEnabled = false;
            configuration.Capture.MicrophoneDevice = "";
            configuration.Capture.PreviewWidth = 1280;
            configuration.Capture.PreviewHeight = 720;
            configuration.Capture.PreviewFps = 30;
            configuration.Capture.VideoEncoder = "libx264";
            configuration.Broadcast.Protocol = "rtmp";
            configuration.Broadcast.Width = 1280;
            configuration.Broadcast.Height = 720;
            configuration.Broadcast.Fps = 30;
            configuration.Broadcast.VideoBitrateKbps = 2500;
            configuration.Broadcast.ChatOverlayEnabled = false;
            configuration.Recording.OutputDirectory = work;
            configuration.Recording.Width = 1280;
            configuration.Recording.Height = 720;
            configuration.Recording.Fps = 30;
            configuration.Scenes[0].PartyMode = true;
            configuration.Director.Behavior = "active";
            configuration.Validate();

            controller = new ProductionController(ffmpeg, () => configuration, (_, _) => null, () => null);
            var shots = new List<Shot>();
            controller.Director.ShotChanged += (shot, _) => { lock (shots) { shots.Add(shot); } };
            await controller.StartPreviewAsync();

            await WaitUntil(() => controller.Roster.Guests.Count(guest => guest.Connection == ParticipantConnection.Connected) == 3, 30, "three guests connected");

            await controller.Engine.StartBroadcastAsync([new BroadcastTarget("local", "Local RTMP", "rtmp", $"rtmp://127.0.0.1:{rtmpPort}/live/key")]);
            await WaitUntil(() => controller.Engine.Metrics.Outputs.Any(output => output.State == OutputState.Live), 20, "broadcast live");
            var recording = await controller.Engine.StartRecordingAsync("multiguest");

            // Alice sends a tone (speech); the director should put her on air.
            await WaitUntil(() => { lock (shots) { return shots.Any(shot => shot.Focus == "Alice" || shot.Participants.Contains("Alice") && shot.Kind != ShotKind.Host); } }, 30, "director picked Alice");

            // Bob's computer drops off: only Bob changes state.
            senders["Bob"].Kill(entireProcessTree: true);
            await WaitUntil(() => controller.Roster.Guests.Single(guest => guest.Name == "Bob").Connection != ParticipantConnection.Connected, 20, "Bob marked as disconnected");
            Assert.All(controller.Roster.Guests.Where(guest => guest.Name != "Bob"), guest => Assert.Equal(ParticipantConnection.Connected, guest.Connection));

            // Bob comes back on a fresh connection.
            senders["Bob"] = StartGuestSender(ffmpeg, ports["Bob"], tone: false);
            await WaitUntil(() => controller.Roster.Guests.Single(guest => guest.Name == "Bob").Connection == ParticipantConnection.Connected, 30, "Bob reconnected");

            // The host takes a scene by hand; the director holds it.
            controller.SelectScene("Main");
            await WaitUntil(() => controller.Director.IsOverridden, 5, "manual override");
            await Task.Delay(3000);

            var metrics = controller.Engine.Metrics;
            var broadcast = metrics.Outputs.Single(output => output.Kind == OutputKind.Broadcast);
            Assert.Equal(OutputState.Live, broadcast.State);
            Assert.Equal(0, broadcast.Restarts);
            Assert.False(sink.HasExited, "the RTMP server must never have seen a disconnect");
            Assert.True(metrics.ComposerSwaps >= 1, "guest and director changes went through composer hand-overs");
            Assert.True(metrics.ComposerMetrics!.PreviewFramesPerSecond > 10, "preview stays live during the broadcast");
            Assert.Equal(3, metrics.Sources.Count(source => source.SourceId.StartsWith("guest:", StringComparison.Ordinal)));

            await controller.Engine.StopRecordingAsync();
            Assert.Equal(0, controller.Engine.Metrics.Outputs.Single(output => output.Kind == OutputKind.Broadcast).Restarts);
            await controller.Engine.StopBroadcastAsync();
            Assert.True(new FileInfo(recording.Files[0]).Length > 50_000, "the recording contains the program");
        }
        finally
        {
            if (controller is not null)
            {
                await controller.DisposeAsync();
            }

            foreach (var sender in senders.Values)
            {
                Kill(sender);
            }

            if (sink is not null)
            {
                Kill(sink);
            }

            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static Process StartGuestSender(string ffmpeg, int port, bool tone)
    {
        var audio = tone ? "sine=f=330:sample_rate=48000" : "anullsrc=channel_layout=stereo:sample_rate=48000";
        return StartProcess(ffmpeg,
            $"-hide_banner -loglevel error -re -f lavfi -i testsrc2=s=640x360:r=30 -re -f lavfi -i {audio} " +
            "-c:v libx264 -preset ultrafast -tune zerolatency -g 30 -pix_fmt yuv420p -c:a aac -b:a 96k " +
            $"-f mpegts \"srt://127.0.0.1:{port}?mode=listener&latency=60000\"");
    }

    private static Process StartProcess(string executable, string arguments)
    {
        var startInfo = new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var process = FfmpegProcessJob.Start(startInfo) ?? throw new InvalidOperationException("FFmpeg did not start.");
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task WaitUntil(Func<bool> condition, int seconds, string what)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                throw new TimeoutException($"Timed out waiting for: {what}.");
            }

            await Task.Delay(100);
        }
    }

    private static int FreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void Kill(Process process)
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

        process.Dispose();
    }
}
