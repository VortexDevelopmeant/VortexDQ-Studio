using VortexDQStudio.Studio;

namespace VortexDQStudio.Tests;

public sealed class StreamHealthGuardTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 20, 0, 0, TimeSpan.Zero);
    private static QualityPreset Preset(string id) => QualityPresets.Streaming.Single(preset => preset.Id == id);

    private static StreamHealthSample Healthy(int second, long dropped = 0) =>
        new(T0.AddSeconds(second), 1.0, dropped, 0, 60, 300, 0);

    [Fact]
    public void AHealthyStreamIsLeftAlone()
    {
        var guard = new StreamHealthGuard(Preset("best"));
        for (var second = 0; second <= 120; second += 2)
        {
            Assert.Null(guard.Observe(Healthy(second)));
        }

        Assert.Equal("best", guard.Current.Id);
    }

    [Fact]
    public void ABriefHiccupIsIgnored()
    {
        var guard = new StreamHealthGuard(Preset("high"));
        guard.Observe(Healthy(0));
        Assert.Null(guard.Observe(new StreamHealthSample(T0.AddSeconds(2), 0.7, 0, 0, 60, 300, 0)));
        Assert.Null(guard.Observe(new StreamHealthSample(T0.AddSeconds(4), 0.8, 0, 0, 60, 300, 0)));
        Assert.Null(guard.Observe(Healthy(6)));
        Assert.Equal("high", guard.Current.Id);
    }

    [Fact]
    public void ASlowEncoderStepsDownOnePresetAtATimeWithACooldown()
    {
        var guard = new StreamHealthGuard(Preset("best"));
        StreamHealthAction? first = null;
        for (var at = 0; at <= 12 && first is null; at += 2)
        {
            first = guard.Observe(new StreamHealthSample(T0.AddSeconds(at), 0.8, 0, 0, 60, 300, 0));
        }

        Assert.NotNull(first);
        Assert.Equal("high", first.Preset.Id);
        Assert.Contains("real time", first.Reason, StringComparison.Ordinal);

        // Still slow, but inside the cooldown: no second step yet.
        Assert.Null(guard.Observe(new StreamHealthSample(T0.AddSeconds(30), 0.8, 0, 0, 60, 300, 0)));
        StreamHealthAction? next = null;
        for (var at = 32; at <= 60 && next is null; at += 2)
        {
            next = guard.Observe(new StreamHealthSample(T0.AddSeconds(at), 0.8, 0, 0, 60, 300, 0));
        }

        Assert.Equal("balanced", next!.Preset.Id);
    }

    [Fact]
    public void ABackedUpUploadStepsDown()
    {
        var guard = new StreamHealthGuard(Preset("high"));
        StreamHealthAction? action = null;
        for (var second = 0; second <= 14 && action is null; second += 2)
        {
            action = guard.Observe(new StreamHealthSample(T0.AddSeconds(second), 1.0, 0, 0, 60, 4000, 0));
        }

        Assert.Equal("balanced", action!.Preset.Id);
        Assert.Contains("upload", action.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DroppedFramesCountOnlyWhenTheyAreAMeaningfulShare()
    {
        Assert.Null(StreamHealthGuard.Diagnose(Healthy(0, dropped: 0), Healthy(2, dropped: 3)));   // 3 of 120
        Assert.NotNull(StreamHealthGuard.Diagnose(Healthy(0, dropped: 0), Healthy(2, dropped: 30))); // 30 of 120
    }

    [Fact]
    public void AtTheLowestPresetItSaysSoOnce()
    {
        var guard = new StreamHealthGuard(Preset("low"));
        var actions = new List<StreamHealthAction>();
        for (var second = 0; second <= 120; second += 2)
        {
            if (guard.Observe(new StreamHealthSample(T0.AddSeconds(second), 0.5, 0, 0, 30, 300, 0)) is { } action)
            {
                actions.Add(action);
            }
        }

        var only = Assert.Single(actions);
        Assert.Equal("low", only.Preset.Id);
        Assert.Contains("lowest quality", only.Reason, StringComparison.Ordinal);
    }
}
