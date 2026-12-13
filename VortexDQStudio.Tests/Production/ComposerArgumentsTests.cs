using VortexDQStudio.Models;
using VortexDQStudio.Production.Composition;
using VortexDQStudio.Production.Runtime;
using VortexDQStudio.Production.Sources;
using VortexDQStudio.Services;

namespace VortexDQStudio.Tests.Production;

public sealed class ComposerArgumentsTests
{
    private static readonly FfmpegLiveClock Clock = new(1_800_000_000.250, 5_000.5);

    private static ComposerPlan Plan(
        IReadOnlyList<EncodeBranch>? encodes = null,
        PreviewSpec? preview = null,
        bool webcam = true,
        IReadOnlyList<(string, RoutedVideoInput)>? guests = null,
        string? chat = null) => new(
        1920, 1080, 60,
        new DesktopCaptureSpec("desktop", new ScreenCaptureRegion(1920, 0, 1920, 1080), true, 1),
        webcam ? new RoutedVideoInput("webcam", 1280, 720) : null,
        guests ?? [],
        [new StudioSceneLayerConfiguration { Type = "webcam", Name = "Cam", X = 700, Y = 700, Width = 250, Height = 250 }],
        preview ?? new PreviewSpec(1280, 720, 30),
        encodes ?? [],
        chat);

    private static EncodeBranch Stream => new("stream", 1920, 1080, 60, "h264_nvenc", EncodeRateControl.ConstantBitrate, 8000, 23, 160);

    [Fact]
    public void PreviewGoesToStdoutAndProgressGoesToStderrNeverStdout()
    {
        var plan = Plan([Stream]);
        var (startInfo, _) = ComposerArguments.Build(plan, ComposerPipes.Create(plan, "t"), "ffmpeg.exe", Clock);
        var arguments = startInfo.ArgumentList.ToArray();

        Assert.Equal("pipe:2", arguments[Array.IndexOf(arguments, "-progress") + 1]);
        Assert.Equal(1, arguments.Count(argument => argument == "pipe:1"));
        var previewOutput = Array.IndexOf(arguments, "pipe:1");
        Assert.Equal("rawvideo", arguments[previewOutput - 1]);
        Assert.Equal("bgra", arguments[Array.LastIndexOf(arguments, "-pix_fmt", previewOutput) + 1]);
        Assert.Contains("passthrough", arguments);
        Assert.True(startInfo.RedirectStandardOutput);
        Assert.True(startInfo.RedirectStandardError);
        Assert.False(startInfo.RedirectStandardInput);
    }

    [Fact]
    public void SharedSourcesAreOpenedOnceAndRoutedThroughNamedPipes()
    {
        var plan = Plan([Stream], guests: [("Alice", new RoutedVideoInput("guest:Alice", 960, 540)), ("Bob", new RoutedVideoInput("guest:Bob", 960, 540))]);
        var pipes = ComposerPipes.Create(plan, "t");
        var (startInfo, inputs) = ComposerArguments.Build(plan, pipes, "ffmpeg.exe", Clock);
        var arguments = startInfo.ArgumentList.ToArray();

        // The composer never opens a camera, microphone or SRT feed itself.
        Assert.DoesNotContain("dshow", arguments);
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("srt://", StringComparison.Ordinal));
        Assert.Single(arguments, argument => argument.StartsWith("ddagrab=", StringComparison.Ordinal));
        // Webcam and both guests share one routed input (the atlas), however many guests join.
        Assert.Single(arguments, argument => argument.StartsWith(@"\\.\pipe\t-v-", StringComparison.Ordinal));
        Assert.Single(arguments, argument => argument == pipes.Audio);
        Assert.Equal(0, inputs.AudioInput);
        Assert.Equal(1, inputs.RoutedInput);
        Assert.Equal(1280, inputs.Atlas!.Width);
        Assert.Equal(720 + 540 + 540, inputs.Atlas.Height);
        Assert.Equal([0, 720, 1260], inputs.Atlas.Tiles.Select(tile => tile.Y));

        // The desktop is opened last and anchored to the composer's launch clock.
        Assert.Equal(2, inputs.DesktopInput);
        var graph = arguments[Array.IndexOf(arguments, "-filter_complex") + 1];
        Assert.StartsWith("[2:v]setpts=PTS-STARTPTS+(RTCSTART-1800000000250000)/(TB*1000000),hwdownload,format=bgra,", graph);
        Assert.Contains("[1:v:0]split=3[atlas0][atlas1][atlas2]", graph);
        Assert.Contains("crop=960:540:0:720[", graph);
        Assert.Contains("crop=960:540:0:1260[", graph);
        Assert.Contains("crop=1280:720:0:0[", graph);
    }

    [Fact]
    public void RoutedAtlasIsStampedOnTheLaunchTimeline()
    {
        var plan = Plan();
        var pipes = ComposerPipes.Create(plan, "t");
        var arguments = ComposerArguments.Build(plan, pipes, "ffmpeg.exe", Clock).StartInfo.ArgumentList.ToArray();
        var routedPipe = Array.IndexOf(arguments, pipes.Routed);

        Assert.Equal("1", arguments[Array.LastIndexOf(arguments, "-use_wallclock_as_timestamps", routedPipe) + 1]);
        Assert.Equal(Clock.WallClockOffset, arguments[Array.LastIndexOf(arguments, "-itsoffset", routedPipe) + 1]);
        Assert.Equal("1280x720", arguments[Array.LastIndexOf(arguments, "-video_size", routedPipe) + 1]);
        Assert.Contains("-copyts", arguments);
        // A single use needs no split.
        Assert.Contains("[0:v:0]crop=1280:720:0:0[routed0]", arguments[Array.IndexOf(arguments, "-filter_complex") + 1]);
    }

    [Fact]
    public void AtlasBlitPlacesEachPlaneOfATileAtItsRows()
    {
        var plan = Plan(guests: [("Alice", new RoutedVideoInput("guest:Alice", 4, 2))]) with { Webcam = new RoutedVideoInput("webcam", 8, 4) };
        var atlas = RoutedAtlas.For(plan)!;
        Assert.Equal((8, 6), (atlas.Width, atlas.Height));
        var frame = new byte[atlas.FrameBytes];
        LatestFrameSlot.FillBlack(frame, atlas.Width, atlas.Height);

        // Guest frame: Y = 1..8, U = 101..102, V = 201..202.
        byte[] guest = [1, 2, 3, 4, 5, 6, 7, 8, 101, 102, 201, 202];
        atlas.Blit(atlas.Tile("guest:Alice"), guest, frame);

        Assert.Equal(new byte[] { 1, 2, 3, 4, 16, 16, 16, 16 }, frame[(4 * 8)..(5 * 8)]);
        Assert.Equal(new byte[] { 5, 6, 7, 8, 16, 16, 16, 16 }, frame[(5 * 8)..(6 * 8)]);
        var u = 8 * 6;
        var v = u + 4 * 3;
        Assert.Equal(new byte[] { 101, 102, 128, 128 }, frame[(u + 2 * 4)..(u + 3 * 4)]);
        Assert.Equal(new byte[] { 201, 202, 128, 128 }, frame[(v + 2 * 4)..(v + 3 * 4)]);
        Assert.All(frame[..(4 * 8)], value => Assert.Equal(16, value));

        atlas.Clear(atlas.Tile("guest:Alice"), frame);
        Assert.All(frame[(4 * 8)..(6 * 8)], value => Assert.Equal(16, value));
        Assert.All(frame[u..], value => Assert.Equal(128, value));
    }

    [Fact]
    public void EachEncodeWritesMpegTsToItsOwnPipeWithRepeatedHeadersAndNoBFrames()
    {
        var record = new EncodeBranch("record", 1280, 720, 30, "h264_nvenc", EncodeRateControl.ConstantQuality, 0, 20, 160);
        var plan = Plan([Stream, record]);
        var pipes = ComposerPipes.Create(plan, "t");
        var arguments = ComposerArguments.Build(plan, pipes, "ffmpeg.exe", Clock).StartInfo.ArgumentList.ToArray();

        foreach (var (busId, pipe) in pipes.Encodes)
        {
            var output = Array.IndexOf(arguments, pipe);
            Assert.True(output > 0, $"{busId} output missing");
            Assert.Equal("mpegts", arguments[Array.LastIndexOf(arguments, "-f", output) + 1]);
            Assert.Equal("0x100", arguments[Array.LastIndexOf(arguments, "-mpegts_start_pid", output) + 1]);
            Assert.Equal("0", arguments[Array.LastIndexOf(arguments, "-bf", output) + 1]);
            Assert.Equal("dump_extra=freq=keyframe", arguments[Array.LastIndexOf(arguments, "-bsf:v", output) + 1]);
        }

        Assert.Contains("cbr", arguments);
        Assert.Contains("-cq", arguments);
        var graph = arguments[Array.IndexOf(arguments, "-filter_complex") + 1];
        Assert.Contains("split=3[pvsrc][esrc0][esrc1]", graph);
        Assert.Contains("[esrc1]scale=1280:720,format=yuv420p[e1]", graph);
        var audio = arguments[Array.LastIndexOf(arguments, "-filter_complex") + 1];
        Assert.Contains("asplit=2[a0][a1]", audio);
    }

    [Fact]
    public void PreviewOnlyComposerHasNoEncoderAndNoAudioInput()
    {
        var plan = Plan();
        var pipes = ComposerPipes.Create(plan, "t");
        var (startInfo, inputs) = ComposerArguments.Build(plan, pipes, "ffmpeg.exe", Clock);
        var arguments = startInfo.ArgumentList.ToArray();

        Assert.Null(pipes.Audio);
        Assert.Null(inputs.AudioInput);
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("h264_", StringComparison.Ordinal) || argument == "libx264");
        Assert.DoesNotContain("mpegts", arguments);
        // 60 fps canvas, 30 fps preview: frames are dropped without waiting (framestep).
        Assert.Contains("framestep=2", arguments[Array.IndexOf(arguments, "-filter_complex") + 1]);
    }

    [Fact]
    public void LatencyProbeRunsOnThePreviewBranch()
    {
        var plan = Plan();
        var graph = ComposerArguments.Build(plan, ComposerPipes.Create(plan, "t"), "ffmpeg.exe", Clock).StartInfo.ArgumentList
            .SkipWhile(argument => argument != "-filter_complex").Skip(1).First();

        Assert.Contains($"showinfo@{ComposerArguments.ShowInfoLabel}=checksum=0", graph);
        Assert.Contains("scale=1280:720", graph);
    }

    [Fact]
    public void FingerprintChangesOnlyWhenThePictureChanges()
    {
        var a = Plan([Stream]);
        var same = Plan([Stream]) with { Layers = a.Layers };
        var layer = a.Layers[0];
        var moved = a with
        {
            Layers = [new StudioSceneLayerConfiguration { Id = layer.Id, Type = "webcam", Name = "Cam", X = 100, Y = 700, Width = 250, Height = 250 }],
        };

        Assert.Equal(a.Fingerprint, same.Fingerprint);
        Assert.NotEqual(a.Fingerprint, moved.Fingerprint);
        Assert.NotEqual(a.Fingerprint, (a with { Encodes = [] }).Fingerprint);
        Assert.NotEqual(a.Fingerprint, (a with { Webcam = null }).Fingerprint);
    }
    [Fact]
    public void StderrClassifierSeparatesProgressProbeAndDiagnostics()
    {
        Assert.Equal(FfmpegLogLineKind.Progress, FfmpegLogParser.Classify("out_time_us=1234").Kind);
        Assert.Equal(FfmpegLogLineKind.Progress, FfmpegLogParser.Classify("stream_0_0_q=23.0").Kind);
        Assert.Equal(FfmpegLogLineKind.Progress, FfmpegLogParser.Classify("progress=continue").Kind);
        var probe = FfmpegLogParser.Classify("[Parsed_showinfo@vdqlatency_12 @ 000001] [info] n:  41 pts:  12345 pts_time:3.5167 duration: 1");
        Assert.Equal(FfmpegLogLineKind.LatencyProbe, probe.Kind);
        Assert.Equal(3.5167, probe.PtsSeconds!.Value, 4);
        Assert.Equal(FfmpegLogLineKind.Diagnostic, FfmpegLogParser.Classify("[dshow @ 0001] [error] Could not run graph").Kind);
        Assert.Equal(FfmpegLogLineKind.Diagnostic, FfmpegLogParser.Classify("Error opening output files: I/O error").Kind);
        Assert.Equal(FfmpegLogLineKind.Information, FfmpegLogParser.Classify("[mpegts @ 01] [info] Stream #0:0 ...").Kind);
        // A key=value line that is not a progress key is not swallowed.
        Assert.NotEqual(FfmpegLogLineKind.Progress, FfmpegLogParser.Classify("token=abc").Kind);
    }
}
