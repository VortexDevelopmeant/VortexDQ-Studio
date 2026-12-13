using VortexDQStudio.Direction;
using VortexDQStudio.Models;

namespace VortexDQStudio.Tests.Direction;

public sealed class AutoDirectorTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (AutoDirector Director, ManualTime Time, List<Shot> Switches) Create(DirectorPreferences? preferences = null, DirectorTuning? tuning = null)
    {
        var time = new ManualTime(Start);
        var director = new AutoDirector(preferences ?? new DirectorPreferences(), tuning, time);
        var switches = new List<Shot>();
        director.ShotChanged += (shot, _) => switches.Add(shot);
        return (director, time, switches);
    }

    private static void Send(AutoDirector director, ManualTime time, ProductionEventKind kind, string? participant, double atSeconds, string? detail = null)
    {
        time.Now = Start.AddSeconds(atSeconds);
        var productionEvent = new ProductionEvent(kind, participant, time.Now, detail);
        director.Apply(new AutoDirector.Message(productionEvent, null, null, null));
        director.Evaluate(time.Now, kind.ToString());
    }

    private static void Tick(AutoDirector director, ManualTime time, double atSeconds)
    {
        time.Now = Start.AddSeconds(atSeconds);
        director.Evaluate(time.Now, "tick");
    }

    [Fact]
    public void WithNobodyConnectedTheHostIsOnAir()
    {
        var (director, time, switches) = Create();
        Tick(director, time, 0);

        Assert.Equal(ShotKind.Host, Assert.Single(switches).Kind);
    }

    [Fact]
    public void ConfirmedSpeechMovesToTheSpeakerAfterTheMinimumShot()
    {
        var (director, time, switches) = Create();
        Tick(director, time, 0);
        Send(director, time, ProductionEventKind.GuestJoined, "Alice", 0.5, "Alice");
        Send(director, time, ProductionEventKind.SpeakingStarted, "Alice", 1);

        // Speech shorter than the confirmation time (0.8 s, Balanced) does not count.
        Tick(director, time, 1.5);
        Assert.DoesNotContain(switches, shot => shot.Kind == ShotKind.Speaker);

        Tick(director, time, 5);
        var speaker = switches.Last();
        Assert.Equal(ShotKind.Speaker, speaker.Kind);
        Assert.Equal("Alice", speaker.Focus);
    }

    [Fact]
    public void CooldownAndStickinessPreventFlicker()
    {
        var (director, time, switches) = Create();
        Tick(director, time, 0);
        Send(director, time, ProductionEventKind.GuestJoined, "Alice", 0.1, "Alice");
        Send(director, time, ProductionEventKind.GuestJoined, "Bob", 0.2, "Bob");
        Send(director, time, ProductionEventKind.SpeakingStarted, "Alice", 0.5);
        Tick(director, time, 5);
        var count = switches.Count;
        Assert.Equal("Alice", switches.Last().Focus);

        // Bob interjects for a moment right after the cut: no switch inside the cooldown.
        Send(director, time, ProductionEventKind.SpeakingStopped, "Alice", 5.5);
        Send(director, time, ProductionEventKind.SpeakingStarted, "Bob", 5.6);
        Tick(director, time, 6.5);
        Assert.Equal(count, switches.Count);
    }

    [Fact]
    public void ALeavingGuestIsTakenOffAirImmediately()
    {
        var (director, time, switches) = Create();
        Tick(director, time, 0);
        Send(director, time, ProductionEventKind.GuestJoined, "Alice", 0.1, "Alice");
        Send(director, time, ProductionEventKind.SpeakingStarted, "Alice", 0.2);
        Tick(director, time, 5);
        Assert.Equal("Alice", switches.Last().Focus);

        // Inside the cooldown, but the shot is no longer possible.
        Send(director, time, ProductionEventKind.GuestLeft, "Alice", 5.2);
        Assert.Equal(ShotKind.Host, switches.Last().Kind);
    }

    [Fact]
    public void AScreenShareTakesThePictureAndEndsWithTheShare()
    {
        var (director, time, switches) = Create();
        Tick(director, time, 0);
        Send(director, time, ProductionEventKind.GuestJoined, "Alice", 0.1, "Alice");
        Send(director, time, ProductionEventKind.ScreenShareStarted, "Alice", 5);
        Assert.Equal(ShotKind.ScreenShare, switches.Last().Kind);

        Send(director, time, ProductionEventKind.ScreenShareStopped, "Alice", 6);
        Assert.NotEqual(ShotKind.ScreenShare, switches.Last().Kind);
    }

    [Fact]
    public void ManualOverrideHoldsUntilReleased()
    {
        var (director, time, switches) = Create();
        Tick(director, time, 0);
        Send(director, time, ProductionEventKind.GuestJoined, "Alice", 0.1, "Alice");
        time.Now = Start.AddSeconds(1);
        director.Apply(new AutoDirector.Message(new ProductionEvent(ProductionEventKind.ManualSceneSelected, null, time.Now), null, null, new Shot(ShotKind.Scene, null, [], "Starting soon")));
        var before = switches.Count;

        Send(director, time, ProductionEventKind.SpeakingStarted, "Alice", 2);
        Tick(director, time, 20);
        Assert.Equal(before, switches.Count);
        Assert.True(director.IsOverridden);

        Send(director, time, ProductionEventKind.ManualOverrideReleased, null, 21);
        Tick(director, time, 30);
        Assert.False(director.IsOverridden);
        Assert.Equal(ShotKind.Speaker, switches.Last().Kind);
    }

    [Fact]
    public void ManualHoldEndsAfterTheConfiguredTime()
    {
        var (director, time, switches) = Create(tuning: new DirectorTuning(ManualOverrideHold: TimeSpan.FromSeconds(10)));
        Tick(director, time, 0);
        Send(director, time, ProductionEventKind.GuestJoined, "Alice", 0.1, "Alice");
        time.Now = Start.AddSeconds(1);
        director.Apply(new AutoDirector.Message(new ProductionEvent(ProductionEventKind.ManualSceneSelected, null, time.Now), null, null, new Shot(ShotKind.Scene, null, [], "Main")));
        Send(director, time, ProductionEventKind.SpeakingStarted, "Alice", 2);
        Tick(director, time, 5);
        Assert.True(director.IsOverridden);
        Tick(director, time, 12);
        Assert.False(director.IsOverridden);
        Assert.Equal("Alice", switches.Last().Focus);
    }

    [Fact]
    public void SwitchRateIsLimitedPerMinute()
    {
        var (director, time, switches) = Create(new DirectorPreferences(Behavior: SwitchingBehavior.Active));
        Tick(director, time, 0);
        foreach (var guest in new[] { "A", "B", "C" })
        {
            Send(director, time, ProductionEventKind.GuestJoined, guest, 0.1, guest);
        }

        // Speakers change every 2.5 s for a minute.
        var speakers = new[] { "A", "B", "C" };
        for (var step = 0; step < 24; step++)
        {
            var at = 1 + step * 2.5;
            var speaker = speakers[step % 3];
            foreach (var other in speakers.Where(candidate => candidate != speaker))
            {
                Send(director, time, ProductionEventKind.SpeakingStopped, other, at);
            }

            Send(director, time, ProductionEventKind.SpeakingStarted, speaker, at + 0.01);
            Tick(director, time, at + 1);
            Tick(director, time, at + 2);
        }

        var inFirstMinute = switches.Count(shot => true);
        Assert.True(inFirstMinute <= 1 + 15 + 1, $"{inFirstMinute} switches");
        Assert.True(inFirstMinute > 3, "the director should still follow the conversation");
    }

    [Fact]
    public void ThreeGuestsTalkingTogetherGetTheGrid()
    {
        var (director, time, switches) = Create();
        Tick(director, time, 0);
        foreach (var guest in new[] { "A", "B", "C" })
        {
            Send(director, time, ProductionEventKind.GuestJoined, guest, 0.1, guest);
        }

        Send(director, time, ProductionEventKind.SpeakingStarted, "A", 1);
        Send(director, time, ProductionEventKind.SpeakingStarted, "B", 1.2);
        Send(director, time, ProductionEventKind.SpeakingStarted, "C", 1.4);
        Send(director, time, ProductionEventKind.SpeakingStarted, "host", 1.6);
        Tick(director, time, 6);

        Assert.Contains(switches, shot => shot.Kind is ShotKind.Grid or ShotKind.Conversation);
    }

    [Fact]
    public void DisabledDirectorMakesNoDecisions()
    {
        var (director, time, switches) = Create(new DirectorPreferences(Enabled: false));
        Send(director, time, ProductionEventKind.GuestJoined, "Alice", 0.1, "Alice");
        Send(director, time, ProductionEventKind.SpeakingStarted, "Alice", 1);
        Tick(director, time, 10);

        Assert.Empty(switches);
    }

    [Fact]
    public void FallbackSceneIsUsedWhenNobodyIsOnAir()
    {
        var (director, time, switches) = Create(tuning: new DirectorTuning(FallbackScene: "Starting soon"));
        Tick(director, time, 0);

        Assert.Equal(new Shot(ShotKind.Scene, null, [], "Starting soon").SceneName, switches.Single().SceneName);
    }

    [Fact]
    public async Task EventsArePostedWithoutBlockingAndProcessedOnTheDirectorTask()
    {
        await using var director = new AutoDirector(new DirectorPreferences());
        var changed = new TaskCompletionSource<Shot>(TaskCreationOptions.RunContinuationsAsynchronously);
        director.ShotChanged += (shot, _) => changed.TrySetResult(shot);
        director.Start();

        var started = System.Diagnostics.Stopwatch.StartNew();
        for (var index = 0; index < 10_000; index++)
        {
            director.Post(new ProductionEvent(ProductionEventKind.SpeakingStopped, "nobody", DateTimeOffset.UtcNow));
        }

        Assert.True(started.ElapsedMilliseconds < 500, "posting must never block a media thread");
        var shot = await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ShotKind.Host, shot.Kind);
        Assert.True(director.IsHealthy);
    }

    [Fact]
    public void SpeakerShotLayoutKeepsDecorAndValidLayers()
    {
        var scene = new StudioSceneConfiguration
        {
            Name = "Main",
            Layers =
            [
                new StudioSceneLayerConfiguration { Type = "webcam", Name = "Cam", X = 700, Y = 700, Width = 250, Height = 250 },
                new StudioSceneLayerConfiguration { Type = "text", Name = "Title", Text = "Show", X = 20, Y = 20, Width = 300, Height = 80 },
            ],
        };
        var shot = new Shot(ShotKind.Speaker, "Alice", ["Alice", "host", "Bob", "Carol"]);
        var program = ShotLayoutBuilder.Build(shot, scene, [scene], ["Alice", "Bob", "Carol"], [], hostWebcamAvailable: true);

        Assert.All(program.Layers, layer => Assert.True(layer.Validate(), $"{layer.Name} is invalid"));
        Assert.Contains(program.Layers, layer => layer.Type == "text" && layer.Text == "Show");
        var focus = program.Layers.First(layer => layer.SourceName == "Alice");
        Assert.True(focus.Width > 600);
        Assert.Equal(["Alice", "Bob", "Carol"], program.GuestFeeds.Order());
        Assert.True(program.ShowWebcam);
        Assert.Equal(program.Layers.Select(layer => layer.Id), ShotLayoutBuilder.Build(shot, scene, [scene], ["Alice", "Bob", "Carol"], [], true).Layers.Select(layer => layer.Id));
    }

    [Fact]
    public void GridAndScreenShareLayoutsStayInsideTheCanvas()
    {
        var scene = new StudioSceneConfiguration { Name = "Main" };
        var grid = ShotLayoutBuilder.Build(new Shot(ShotKind.Grid, null, ["host", "A", "B", "C", "D"]), scene, [scene], ["A", "B", "C", "D"], [], true);
        Assert.Equal(5, grid.Layers.Count);
        Assert.All(grid.Layers, layer => Assert.True(layer.Validate()));

        var share = ShotLayoutBuilder.Build(new Shot(ShotKind.ScreenShare, "A", ["A", "host"]), scene, [scene], ["A"], ["A"], true);
        Assert.Contains("A (screen)", share.GuestFeeds);
        Assert.All(share.Layers, layer => Assert.True(layer.Validate()));
    }

    [Fact]
    public void HostShotIsTheHostsOwnScene()
    {
        var scene = new StudioSceneConfiguration
        {
            Name = "Gaming",
            Layers = [new StudioSceneLayerConfiguration { Type = "webcam", Name = "Cam", X = 10, Y = 10, Width = 200, Height = 200 }],
        };
        var program = ShotLayoutBuilder.Build(new Shot(ShotKind.Host, "host", ["host"]), scene, [scene], ["A"], [], true);

        Assert.Equal("Gaming", program.SceneName);
        Assert.Equal(scene.Layers[0].Id, Assert.Single(program.Layers).Id);
    }
}
