using VortexDQStudio.Production.Transport;

namespace VortexDQStudio.Tests.Production;

public sealed class ProgramBusTests
{
    private const long Frame = 3000; // 30 fps in 90 kHz units

    [Fact]
    public void AssemblerSplitsFramesTablesAndAudioIndependentOfChunking()
    {
        var stream = new TsTestStream().Tables()
            .Video(90_000, idr: true).Audio(90_000)
            .Video(90_000 + Frame, idr: false).Audio(90_000 + 1920)
            .Video(90_000 + 2 * Frame, idr: false)
            .ToArray();

        foreach (var chunk in new[] { stream.Length, 1, 191 })
        {
            var units = Assemble(stream, chunk);

            // Bounded audio PES packets complete immediately; an unbounded video PES completes
            // when the next one starts, so the last frame is still pending.
            Assert.Equal(["Table", "Table", "Audio", "Video", "Audio", "Video"], units.Select(unit => unit.Kind.ToString()));
            var video = units.Where(unit => unit.Kind == TsUnitKind.Video).ToArray();
            Assert.True(video[0].IsKeyframe);
            Assert.False(video[1].IsKeyframe);
            Assert.Equal([90_000, 90_000 + Frame], video.Select(unit => unit.Pts));
            Assert.Equal([90_000, 90_000 + 1920], units.Where(unit => unit.Kind == TsUnitKind.Audio).Select(unit => unit.Pts));
        }
    }

    [Fact]
    public void FirstGenerationIsForwardedFromItsFirstIdrPicture()
    {
        var bus = new ProgramBus("program");
        var subscriber = bus.Subscribe(new ProgramBusSubscriberOptions("out", 8 << 20));
        var generation = bus.BeginGeneration("A");
        generation.Push(new TsTestStream().Tables()
            .Video(1000, idr: false).Video(1000 + Frame, idr: false)
            .Video(1000 + 2 * Frame, idr: true).Audio(1000 + 2 * Frame)
            .Video(1000 + 3 * Frame, idr: false).Video(1000 + 4 * Frame, idr: false)
            .ToArray());

        var video = Parse(subscriber.DrainForTest()).Where(unit => unit.Kind == TsUnitKind.Video).ToArray();
        Assert.True(video[0].IsKeyframe);
        Assert.Equal(1000 + 2 * Frame, video[0].Pts);
        Assert.Equal("A", bus.Statistics.ActiveGeneration);
    }

    [Fact]
    public void HandOverCutsAtTheNewEncodersFirstIdrAndRetimesItOntoTheProgram()
    {
        var bus = new ProgramBus("program");
        var subscriber = bus.Subscribe(new ProgramBusSubscriberOptions("out", 16 << 20));
        ProgramBusSwitch? change = null;
        bus.Switched += value =>
        {
            if (value.ToGeneration == "B")
            {
                change = value;
            }
        };

        var a = bus.BeginGeneration("A");
        var b = bus.BeginGeneration("B");
        var aStream = new TsTestStream();
        var bStream = new TsTestStream();
        a.Push(aStream.Tables().Video(0, idr: true).Audio(0).TakeNew());
        for (var frame = 1; frame <= 10; frame++)
        {
            a.Push(aStream.Video(frame * Frame, idr: false).Audio(frame * Frame).TakeNew());
        }

        // B runs on its own launch-relative timeline (500 frames "later") and starts with an IDR.
        b.Push(bStream.Tables().Video(500 * Frame, idr: true).Audio(500 * Frame).TakeNew());
        Assert.Null(change);
        b.Push(bStream.Video(501 * Frame, idr: false).Audio(501 * Frame).TakeNew());
        Assert.NotNull(change);

        // The old encoder is retired at the cut even though it keeps running.
        a.Push(aStream.Video(11 * Frame, idr: false).Audio(11 * Frame).TakeNew());
        b.Push(bStream.Video(502 * Frame, idr: false).Audio(502 * Frame).TakeNew());
        b.Push(bStream.Video(503 * Frame, idr: false).TakeNew());

        Assert.Equal("A", change!.FromGeneration);
        Assert.Equal(Frame / 90.0, change.GapMilliseconds, 3);
        Assert.Equal((10 - 500) * Frame / 90.0, change.ShiftMilliseconds, 3);

        var bytes = subscriber.DrainForTest();
        var units = Parse(bytes);
        var video = units.Where(unit => unit.Kind == TsUnitKind.Video).ToArray();
        Assert.Equal(Enumerable.Range(0, 13).Select(frame => frame * Frame), video.Select(unit => unit.Pts));
        Assert.True(video[10].IsKeyframe);
        var audioPts = units.Where(unit => unit.Kind == TsUnitKind.Audio).Select(unit => unit.Pts).ToArray();
        // A's audio 1..10 (audio before the first keyframe is not sent), then B's from 11:
        // B's first audio block lands on 10 again and is dropped to keep audio monotonic.
        Assert.Equal(Enumerable.Range(1, 12).Select(frame => frame * Frame), audioPts);

        // The PCR in the new encoder's keyframe packet was moved with its PTS.
        var keyframePacket = video[10].Packets.AsSpan(0, MpegTs.PacketSize);
        Assert.Equal(10 * Frame, TsTestStream.ReadPcr(keyframePacket));
        AssertContinuityCountersAreContinuous(bytes);
    }

    [Fact]
    public void StoppedEncoderHandsOverAtTheNextEncodersFirstKeyframe()
    {
        var bus = new ProgramBus("program");
        var subscriber = bus.Subscribe(new ProgramBusSubscriberOptions("out", 16 << 20));
        var a = bus.BeginGeneration("A");
        a.Push(new TsTestStream().Tables().Video(0, idr: true).Video(Frame, idr: false).Video(2 * Frame, idr: false).Video(3 * Frame, idr: false).ToArray());
        a.Complete();

        var b = bus.BeginGeneration("B");
        b.Push(new TsTestStream().Tables().Video(Frame, idr: true).Video(2 * Frame, idr: false)
            .Video(30 * Frame, idr: true).Video(31 * Frame, idr: false).Video(32 * Frame, idr: false).ToArray());

        var video = Parse(subscriber.DrainForTest()).Where(unit => unit.Kind == TsUnitKind.Video).Select(unit => unit.Pts).ToArray();
        Assert.Equal([0, Frame, 2 * Frame, 3 * Frame, 4 * Frame, 5 * Frame, 33 * Frame, 34 * Frame], video);
    }
    [Fact]
    public void LateSubscriberStartsAtTheCachedKeyframeWithTables()
    {
        var bus = new ProgramBus("program");
        var generation = bus.BeginGeneration("A");
        generation.Push(new TsTestStream().Tables().Video(0, idr: true).Video(Frame, idr: false)
            .Video(2 * Frame, idr: true).Audio(2 * Frame).Video(3 * Frame, idr: false).Video(4 * Frame, idr: false).ToArray());

        var late = bus.Subscribe(new ProgramBusSubscriberOptions("recording", 16 << 20));
        var units = Parse(late.DrainForTest());

        Assert.Equal(TsUnitKind.Table, units[0].Kind);
        Assert.Equal(TsUnitKind.Table, units[1].Kind);
        var firstMedia = units.First(unit => unit.IsMedia);
        Assert.True(firstMedia.IsKeyframe);
        Assert.Equal(2 * Frame, firstMedia.Pts);
    }

    [Fact]
    public void SlowSubscriberDropsOnlyItsOwnBacklogAndResumesAtAKeyframe()
    {
        var bus = new ProgramBus("program");
        var slow = bus.Subscribe(new ProgramBusSubscriberOptions("slow network", 1 << 20));
        var healthy = bus.Subscribe(new ProgramBusSubscriberOptions("recording", 64 << 20));
        var generation = bus.BeginGeneration("A");
        var stream = new TsTestStream().Tables();
        // ~25 frames fit the slow queue; the run ends just after a keyframe so it holds recent video.
        for (var frame = 0; frame < 100; frame++)
        {
            stream.Video(frame * Frame, idr: frame % 30 == 0, payloadBytes: 40_000);
        }

        stream.Video(100 * Frame, idr: false);
        generation.Push(stream.ToArray());

        Assert.True(slow.Statistics.Resyncs > 0);
        Assert.Equal(0, healthy.Statistics.Resyncs);
        var slowBytes = slow.DrainForTest();
        var slowVideo = Parse(slowBytes).Where(unit => unit.Kind == TsUnitKind.Video).ToArray();
        Assert.True(slowVideo[0].IsKeyframe);
        AssertContinuityCountersAreContinuous(slowBytes);
        var healthyVideo = Parse(healthy.DrainForTest()).Where(unit => unit.Kind == TsUnitKind.Video).ToArray();
        Assert.Equal(100, healthyVideo.Length);
    }

    [Fact]
    public async Task PumpWritesTheProgramUntilCancelledAndDisposalDetachesTheOutput()
    {
        var bus = new ProgramBus("program");
        var subscriber = bus.Subscribe(new ProgramBusSubscriberOptions("out", 8 << 20));
        using var destination = new MemoryStream();
        using var cancellation = new CancellationTokenSource();
        var pump = subscriber.PumpAsync(destination, cancellation.Token);
        bus.BeginGeneration("A").Push(new TsTestStream().Tables().Video(0, idr: true).Video(Frame, idr: false).Video(2 * Frame, idr: false).ToArray());

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (subscriber.Statistics.UnitsWritten < 4 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        cancellation.Cancel();
        await pump;
        await subscriber.DisposeAsync();
        Assert.Equal(0, bus.Statistics.Subscribers);
        Assert.Equal(2, Parse(destination.ToArray()).Count(unit => unit.Kind == TsUnitKind.Video));
    }

    private static List<TsAccessUnit> Assemble(byte[] stream, int chunk)
    {
        var assembler = new TsAccessUnitAssembler();
        var units = new List<TsAccessUnit>();
        for (var offset = 0; offset < stream.Length; offset += chunk)
        {
            assembler.Push(stream.AsSpan(offset, Math.Min(chunk, stream.Length - offset)), 0, units);
        }

        return units;
    }

    private static List<TsAccessUnit> Parse(byte[] stream)
    {
        var assembler = new TsAccessUnitAssembler();
        var units = new List<TsAccessUnit>();
        assembler.Push(stream, 0, units);
        assembler.Complete(0, units);
        return units;
    }

    private static void AssertContinuityCountersAreContinuous(byte[] stream)
    {
        var last = new Dictionary<int, int>();
        for (var offset = 0; offset < stream.Length; offset += MpegTs.PacketSize)
        {
            var packet = stream.AsSpan(offset, MpegTs.PacketSize);
            if (!MpegTs.HasPayload(packet))
            {
                continue;
            }

            var pid = MpegTs.Pid(packet);
            var counter = MpegTs.ContinuityCounter(packet);
            if (last.TryGetValue(pid, out var previous))
            {
                Assert.Equal((previous + 1) & 0x0F, counter);
            }

            last[pid] = counter;
        }
    }
}
