using VortexDQStudio.Direction;
using VortexDQStudio.Production.Audio;
using VortexDQStudio.Production.Sources;

namespace VortexDQStudio.Tests.Direction;

/// <summary>
/// The director's whole decision path on a scripted conversation, with a simulated clock: audio
/// levels → the mixer's voice activity detector → the guest roster → the AutoDirector, wired as
/// the ProductionController wires them. The live version of the same script (real FFmpeg guests
/// and engine) is the harness command <c>director-live</c>.
/// </summary>
public sealed class ConversationScriptTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Phase(string Name, double Seconds, Func<int, double, bool> Talking, string[] Expected);

    private static bool Exchange(int guest, double t) => guest switch
    {
        0 => t % 2.4 < 1.4,
        1 => t % 2.4 >= 1.0,
        _ => false,
    };

    private static readonly Phase[] Script =
    [
        new("Guest 1 talks alone", 8, (guest, _) => guest == 0, ["Speaker: Guest 1"]),
        new("Guest 2 talks alone", 8, (guest, _) => guest == 1, ["Speaker: Guest 2"]),
        new("Guest 3 talks alone", 8, (guest, _) => guest == 2, ["Speaker: Guest 3"]),
        new("Guests 1 and 2 go back and forth", 12, Exchange, ["Conversation: Guest 1 & Guest 2"]),
        new("All three talk at once", 8, (_, _) => true, ["Everyone"]),
        new("Nobody talks", 12, (_, _) => false, []),
        new("Guest 2 talks alone again", 8, (guest, _) => guest == 1, ["Speaker: Guest 2"]),
    ];

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public ConversationScriptTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData(SwitchingBehavior.Balanced)]
    [InlineData(SwitchingBehavior.Active)]
    public void TheDirectorFollowsAScriptedConversation(SwitchingBehavior behavior)
    {
        var (results, cuts) = Run(behavior);
        _output.WriteLine($"{behavior}: " + string.Join("; ", cuts.Select(cut => $"{cut.At:0.00}s {cut.Shot}")));

        foreach (var (phase, onAir) in results)
        {
            if (phase.Expected.Length > 0)
            {
                Assert.True(
                    phase.Expected.Any(expected => onAir.StartsWith(expected, StringComparison.Ordinal)),
                    $"{behavior}: at the end of \"{phase.Name}\" the program was \"{onAir}\", expected {string.Join(" or ", phase.Expected)}. Cuts: {string.Join("; ", cuts)}");
            }
        }
    }

    [Fact]
    public void CalmFollowsSoloSpeakersAndKeepsItsLimitOfFourCutsPerMinute()
    {
        var (results, cuts) = Run(SwitchingBehavior.Calm);
        _output.WriteLine("Calm: " + string.Join("; ", cuts.Select(cut => $"{cut.At:0.00}s {cut.Shot}")));
        foreach (var (phase, onAir) in results.Take(3))
        {
            Assert.StartsWith(phase.Expected[0], onAir, StringComparison.Ordinal);
        }

        // Calm never cuts sooner than 8 s after the last cut, nor more than 4 times a minute.
        var switches = cuts.Skip(1).Select(cut => cut.At).ToArray();
        Assert.All(switches.Zip(switches.Skip(1)), pair => Assert.True(pair.Second - pair.First >= 7.99, string.Join("; ", cuts)));
        Assert.All(switches, at => Assert.True(switches.Count(other => other > at - 60 && other <= at) <= 4, string.Join("; ", cuts)));
    }

    [Fact]
    public void ABackAndForthBetweenTheSameTwoPeopleIsOneShot()
    {
        var (_, cuts) = Run(SwitchingBehavior.Balanced);
        var conversations = cuts.Where(cut => cut.Shot.StartsWith("Conversation", StringComparison.Ordinal)).ToArray();
        Assert.Single(conversations);
    }

    [Fact]
    public void SilenceDoesNotMakeThePictureJumpAround()
    {
        var (_, cuts) = Run(SwitchingBehavior.Balanced);
        var silenceStart = Script.TakeWhile(phase => phase.Name != "Nobody talks").Sum(phase => phase.Seconds);
        var silenceEnd = silenceStart + Script.Single(phase => phase.Name == "Nobody talks").Seconds;

        // At most one cut once the last voice has faded (to a wider shot), none after that.
        Assert.True(cuts.Count(cut => cut.At > silenceStart + 1.5 && cut.At <= silenceEnd) <= 1, string.Join("; ", cuts));
    }

    private static (List<(Phase Phase, string OnAir)> Results, List<(double At, string Shot)> Cuts) Run(SwitchingBehavior behavior)
    {
        var time = new ManualTime();
        var director = new AutoDirector(new DirectorPreferences(Behavior: behavior), new DirectorTuning(), time);
        var cuts = new List<(double At, string Shot)>();
        string Name(string id) => id == "host" ? "Host" : id;
        director.ShotChanged += (shot, _) => cuts.Add(((time.Now - Start).TotalSeconds, shot.Describe(Name)));

        // Wired as ProductionController does: roster events → director; roster snapshots → director.
        var roster = new GuestRoster(productionEvent =>
        {
            director.Apply(new AutoDirector.Message(productionEvent, null, null, null));
            director.Evaluate(time.Now, productionEvent.Kind.ToString());
        }, time);
        roster.Changed += _ => director.Apply(new AutoDirector.Message(null, roster.Participants, null, null));
        roster.Configure(Enumerable.Range(1, 3).Select(index => ($"Guest {index}", false, (string?)null, 50)));
        director.Evaluate(time.Now, "tick");
        for (var index = 1; index <= 3; index++)
        {
            roster.OnSourceHealth(new SourceHealth($"guest:Guest {index}", $"Guest {index}", SourceState.Live, 30, 10, 1, 0, null, time.Now, 0, 0));
        }

        var detectors = Enumerable.Range(0, 3).Select(_ => new VoiceActivityDetector()).ToArray();
        var random = new Random(7);
        var clock = 2.0;
        var results = new List<(Phase, string)>();
        foreach (var phase in Script)
        {
            for (var t = 0.0; t < phase.Seconds; t += 0.05)
            {
                clock += 0.05;
                time.Now = Start.AddSeconds(clock);
                for (var guest = 0; guest < 3; guest++)
                {
                    // 50 ms RMS levels like the mixer's: syllables while talking, room noise otherwise.
                    var level = phase.Talking(guest, t)
                        ? (t % 0.32 < 0.24 ? -18 : -34) + random.NextDouble() * 4
                        : -72 + random.NextDouble() * 4;
                    if (detectors[guest].Update(level, time.Now))
                    {
                        roster.OnSpeaking(new SpeakingChange($"guest:Guest {guest + 1}", detectors[guest].Speaking, level, time.Now));
                    }
                }

                if (Math.Abs(clock * 4 - Math.Round(clock * 4)) < 1e-6)
                {
                    director.Evaluate(time.Now, "tick");
                }
            }

            results.Add((phase, cuts.Count == 0 ? "(none)" : cuts[^1].Shot));
        }

        return (results, cuts.Select(cut => (cut.At - 2.0, cut.Shot)).ToList());
    }
}
