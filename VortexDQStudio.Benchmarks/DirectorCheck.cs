using System.Diagnostics;
using System.Text;
using VortexDQStudio.Direction;
using VortexDQStudio.Models;
using VortexDQStudio.Production;
using VortexDQStudio.Production.Audio;
using VortexDQStudio.Services;
using VortexDQStudio.Studio;

namespace VortexDQStudio.Benchmarks;

/// <summary>
/// Checks the AutoDirector live, through the same path the app uses: the real
/// <see cref="ProductionController"/> (engine, mixer voice detection, guest roster, AutoDirector,
/// shot builder) with three synthetic guests sending video and audio over SRT. The harness itself
/// decides when each guest "talks" (speech-like tone bursts written into the guest's audio in real
/// time), follows a script of solo turns, a back-and-forth, everyone at once and silence, and
/// records what the director put on air and when.
///   director-live [--behavior calm|balanced|active] [--phase 8] [--webcam false] [--snapshots true]
/// </summary>
internal static class DirectorCheck
{
    private const int SampleRate = 48000;

    private sealed record Phase(string Name, double Seconds, Func<int, double, bool> Talking, string[] Expected);

    public static async Task RunAsync(Dictionary<string, string> options, Dictionary<string, object> result)
    {
        var config = Program.LoadConfiguration(options);
        var ffmpeg = FfmpegService.FindExecutable() ?? throw new InvalidOperationException("FFmpeg was not found.");
        var phaseSeconds = Program.GetInt(options, "phase", 8);
        var behavior = options.GetValueOrDefault("behavior", "balanced");
        var work = Path.Combine(Path.GetTempPath(), $"vdq-director-check-{Environment.ProcessId}");
        var snapshots = options.GetValueOrDefault("snapshots_dir", Path.Combine(work, "snapshots"));
        Directory.CreateDirectory(snapshots);

        // Turns of about a second with a short overlap: a real back-and-forth.
        static bool Exchange(int guest, double t) => guest switch
        {
            0 => t % 2.4 < 1.4,
            1 => t % 2.4 >= 1.0,
            _ => false,
        };

        Phase[] script =
        [
            new("Guest 1 talks alone", phaseSeconds, (guest, _) => guest == 0, ["Speaker: Guest 1"]),
            new("Guest 2 talks alone", phaseSeconds, (guest, _) => guest == 1, ["Speaker: Guest 2"]),
            new("Guest 3 talks alone", phaseSeconds, (guest, _) => guest == 2, ["Speaker: Guest 3"]),
            new("Guests 1 and 2 go back and forth", phaseSeconds + 4, Exchange,
                ["Conversation: Guest 1 & Guest 2"]),
            new("All three talk at once", phaseSeconds, (_, _) => true, ["Everyone"]),
            new("Nobody talks", phaseSeconds + 4, (_, _) => false, []),
            new("Guest 2 talks alone again", phaseSeconds, (guest, _) => guest == 1, ["Speaker: Guest 2"]),
        ];

        // Synthetic guests: a distinct test picture each, and audio the harness writes live.
        var pictures = new[] { "testsrc2=s=640x360:r=30", "smptehdbars=s=640x360:r=30", "rgbtestsrc=s=640x360:r=30" };
        var helpers = new List<Process>();
        var creators = new List<CreatorConfiguration>();
        var talking = new bool[pictures.Length];
        using var stopAudio = new CancellationTokenSource();
        var writers = new List<Task>();
        try
        {
            for (var index = 0; index < pictures.Length; index++)
            {
                var port = FreeUdpPort();
                var helper = Process.Start(new ProcessStartInfo(ffmpeg,
                    $"-hide_banner -loglevel error -re -f lavfi -i {pictures[index]} -f s16le -ar {SampleRate} -ac 1 -i pipe:0 " +
                    "-c:v libx264 -preset ultrafast -tune zerolatency -g 30 -pix_fmt yuv420p -c:a aac -b:a 96k " +
                    $"-f mpegts \"srt://127.0.0.1:{port}?mode=listener&latency=60000\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                }) ?? throw new InvalidOperationException("A synthetic guest did not start.");
                FfmpegProcessJob.Assign(helper);
                helper.ErrorDataReceived += (_, _) => { };
                helper.BeginErrorReadLine();
                helpers.Add(helper);
                var guest = index;
                writers.Add(Task.Run(() => WriteVoice(helper.StandardInput.BaseStream, guest, () => Volatile.Read(ref talking[guest]), stopAudio.Token)));
                creators.Add(new CreatorConfiguration
                {
                    Name = $"Guest {index + 1}",
                    SrtUrl = $"srt://127.0.0.1:{port}?mode=caller&latency=60000",
                    Width = 640,
                    Height = 360,
                    Fps = 30,
                });
            }

            config.Creators = creators;
            config.Capture.WebcamEnabled = Program.GetBool(options, "webcam", false);
            config.Capture.MicrophoneDevice = Program.GetBool(options, "mic", false) ? config.Capture.MicrophoneDevice : "";
            config.Capture.PreviewWidth = 640;
            config.Capture.PreviewHeight = 360;
            config.Capture.PreviewFps = 30;
            config.Director.Enabled = true;
            config.Director.Behavior = behavior;
            config.Validate();
            result["behavior"] = behavior;
            result["phase_seconds"] = phaseSeconds;

            var clock = Stopwatch.StartNew();
            double Now() => Math.Round(clock.Elapsed.TotalSeconds, 2);
            var events = new List<string>();
            var cuts = new List<(double At, string Program, string Reason)>();
            var decisions = new List<(double At, string Chosen, string Reason, string Candidates)>();
            var speech = new List<(double At, string Channel, bool Speaking)>();
            var phaseStarts = new List<(double At, string Name)>();
            void Note(string text)
            {
                lock (events)
                {
                    events.Add($"{Now(),7:0.00}  {text}");
                }

                Console.WriteLine($"{Now(),7:0.00}  {text}");
            }

            await using var controller = new ProductionController(ffmpeg, () => config, (_, _) => null, () => null);
            byte[]? latest = null;
            int latestWidth = 0, latestHeight = 0;
            var pending = 0;
            controller.Engine.PreviewConsumerReady = () => Interlocked.CompareExchange(ref pending, 1, 0) == 0;
            controller.Engine.PreviewFrameReady += frame =>
            {
                try
                {
                    var copy = frame.Pixels.ToArray();
                    (latest, latestWidth, latestHeight) = (copy, frame.Width, frame.Height);
                }
                finally
                {
                    frame.Dispose();
                    Volatile.Write(ref pending, 0);
                }
            };

            var snapshotTasks = new List<Task>();
            controller.ProgramChanged += (program, reason) =>
            {
                lock (cuts)
                {
                    cuts.Add((Now(), program.SceneName, reason));
                }

                Note($"ON AIR  {program.SceneName}  ({reason})");
                if (Program.GetBool(options, "snapshots", true))
                {
                    var name = $"{cuts.Count:00}-{Sanitize(program.SceneName)}.bmp";
                    snapshotTasks.Add(Task.Run(async () =>
                    {
                        await Task.Delay(1500);
                        if (latest is { } pixels)
                        {
                            WriteBmp(Path.Combine(snapshots, name), pixels, latestWidth, latestHeight);
                        }
                    }));
                }
            };
            controller.Director.DecisionLogged += decision =>
            {
                if (!decision.Switched)
                {
                    return;
                }

                var top = string.Join(", ", decision.Candidates.OrderByDescending(candidate => candidate.Score).Take(4)
                    .Select(candidate => $"{candidate.Shot} {candidate.Score:0}"));
                lock (decisions)
                {
                    decisions.Add((Now(), decision.Chosen, decision.Reason, top));
                }

                Note($"decide  {decision.Chosen}  [{decision.Trigger}] {decision.Reason}  | {top}");
            };
            controller.Notice += (message, _) => Note($"notice  {message}");

            await controller.StartPreviewAsync();
            if (controller.Engine.Mixer is { } mixer)
            {
                mixer.SpeakingChanged += change =>
                {
                    lock (speech)
                    {
                        speech.Add((Now(), change.ChannelId, change.Speaking));
                    }

                    Note($"voice   {change.ChannelId} {(change.Speaking ? "starts" : "stops")} ({change.LevelDbfs:0} dBFS)");
                };
            }

            // Wait until every guest is on air before the script starts.
            var waited = Stopwatch.StartNew();
            while (controller.Roster.OnAirGuests.Count < pictures.Length && waited.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(100);
            }

            result["guests_on_air_after_s"] = Math.Round(waited.Elapsed.TotalSeconds, 2);
            result["guests_on_air"] = controller.Roster.OnAirGuests.Count;
            await Task.Delay(TimeSpan.FromSeconds(3));
            Note($"script starts; on air: {controller.ProgramDescription}");

            foreach (var phase in script)
            {
                phaseStarts.Add((Now(), phase.Name));
                Note($"PHASE   {phase.Name}");
                var started = Stopwatch.StartNew();
                while (started.Elapsed.TotalSeconds < phase.Seconds)
                {
                    var t = started.Elapsed.TotalSeconds;
                    for (var guest = 0; guest < talking.Length; guest++)
                    {
                        Volatile.Write(ref talking[guest], phase.Talking(guest, t));
                    }

                    await Task.Delay(20);
                }
            }

            Array.Clear(talking);
            var end = Now();
            await Task.WhenAll(snapshotTasks);

            // What was on air at the end of each phase, and how long the director took to get
            // there (from the start of the phase to the cut that put the expected shot on air).
            var report = new List<Dictionary<string, object>>();
            var passed = 0;
            var judged = 0;
            for (var index = 0; index < script.Length; index++)
            {
                var phase = script[index];
                var from = phaseStarts[index].At;
                var to = index + 1 < phaseStarts.Count ? phaseStarts[index + 1].At : end;
                string onAirAtEnd;
                List<(double At, string Program, string Reason)> inPhase;
                lock (cuts)
                {
                    onAirAtEnd = cuts.LastOrDefault(cut => cut.At <= to).Program ?? "(none)";
                    inPhase = cuts.Where(cut => cut.At > from && cut.At <= to).ToList();
                }

                var matches = phase.Expected.Length == 0
                    || phase.Expected.Any(expected => onAirAtEnd.StartsWith(expected, StringComparison.Ordinal));
                (double At, string Program, string Reason)? reached = phase.Expected.Length == 0
                    ? null
                    : inPhase.Where(cut => phase.Expected.Any(expected => cut.Program.StartsWith(expected, StringComparison.Ordinal)))
                        .Select(cut => ((double At, string Program, string Reason)?)cut).FirstOrDefault();
                if (phase.Expected.Length > 0)
                {
                    judged++;
                    passed += matches ? 1 : 0;
                }

                report.Add(new Dictionary<string, object>
                {
                    ["phase"] = phase.Name,
                    ["expected"] = phase.Expected.Length == 0 ? "(no change needed)" : string.Join(" or ", phase.Expected),
                    ["on_air_at_end"] = onAirAtEnd,
                    ["as_expected"] = matches,
                    ["cut_after_s"] = reached is { } cut ? Math.Round(cut.At - from, 2) : (object)"-",
                    ["cuts_in_phase"] = inPhase.Count,
                });
            }

            result["phases"] = report;
            result["phases_as_expected"] = $"{passed}/{judged}";
            result["program_changes"] = cuts.Select(cut => $"{cut.At:0.00}s {cut.Program} ({cut.Reason})").ToArray();
            result["director_switches"] = decisions.Count;
            result["voice_events"] = speech.Count;
            result["engine_composer_swaps"] = controller.Engine.Metrics.ComposerSwaps;
            result["switch_seam_ms_last"] = controller.Engine.Metrics.LastSeamMilliseconds ?? -1;
            result["snapshots"] = snapshots;
            result["log"] = events.ToArray();

            Console.WriteLine();
            foreach (var row in report)
            {
                Console.WriteLine($"{row["phase"],-36} expected {row["expected"],-34} on air {row["on_air_at_end"],-34} cut after {row["cut_after_s"]} s  {((bool)row["as_expected"] ? "OK" : "DIFFERENT")}");
            }

            await controller.StopPreviewAsync();
        }
        finally
        {
            await stopAudio.CancelAsync();
            await Task.WhenAll(writers.Select(writer => writer.ContinueWith(_ => { })));
            foreach (var helper in helpers)
            {
                try
                {
                    helper.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                helper.Dispose();
            }
        }
    }

    /// <summary>
    /// Writes 20 ms blocks of mono PCM in real time: syllable-like bursts of a voiced tone while
    /// the guest talks (about -16 dBFS), near silence otherwise.
    /// </summary>
    private static async Task WriteVoice(Stream output, int guest, Func<bool> talking, CancellationToken cancellation)
    {
        const int block = SampleRate / 50;
        var buffer = new byte[block * 2];
        var pitch = 140.0 + guest * 45;
        var random = new Random(guest + 1);
        long written = 0;
        var clock = Stopwatch.StartNew();
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var on = talking();
                for (var index = 0; index < block; index++)
                {
                    var t = (double)(written + index) / SampleRate;
                    var syllable = t % 0.32 < 0.24 ? 1.0 : 0.15;
                    var voiced = Math.Sin(2 * Math.PI * pitch * t) * 0.6 + Math.Sin(2 * Math.PI * pitch * 2 * t) * 0.3 + Math.Sin(2 * Math.PI * pitch * 3 * t) * 0.1;
                    var value = on ? voiced * syllable * 0.22 : (random.NextDouble() - 0.5) * 0.0004;
                    BitConverter.TryWriteBytes(buffer.AsSpan(index * 2), (short)Math.Clamp(value * short.MaxValue, short.MinValue, short.MaxValue));
                }

                await output.WriteAsync(buffer, cancellation);
                written += block;
                var ahead = TimeSpan.FromSeconds((double)written / SampleRate) - clock.Elapsed;
                if (ahead > TimeSpan.FromMilliseconds(40))
                {
                    await Task.Delay(ahead - TimeSpan.FromMilliseconds(20), cancellation);
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
    }

    private static void WriteBmp(string path, byte[] bgra, int width, int height)
    {
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        var size = width * height * 4;
        writer.Write(Encoding.ASCII.GetBytes("BM"));
        writer.Write(54 + size);
        writer.Write(0);
        writer.Write(54);
        writer.Write(40);
        writer.Write(width);
        writer.Write(-height);
        writer.Write((short)1);
        writer.Write((short)32);
        writer.Write(0);
        writer.Write(size);
        writer.Write(2835);
        writer.Write(2835);
        writer.Write(0);
        writer.Write(0);
        writer.Write(bgra, 0, Math.Min(size, bgra.Length));
    }

    private static string Sanitize(string value) =>
        new(value.Select(character => char.IsLetterOrDigit(character) ? character : '-').ToArray());

    private static int FreeUdpPort()
    {
        using var socket = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        return ((System.Net.IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }
}
