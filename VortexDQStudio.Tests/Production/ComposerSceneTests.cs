using VortexDQStudio.Models;
using VortexDQStudio.Production.Composition;
using VortexDQStudio.Production.Sources;
using VortexDQStudio.Services;
using VortexDQStudio.Studio;

namespace VortexDQStudio.Tests.Production;

/// <summary>
/// Scene, capture and encoder behaviour of the shared composer. These carry over the checks that
/// used to run against the removed one-process-per-output preview, publisher and recorder.
/// </summary>
public sealed class ComposerSceneTests
{
    private static readonly FfmpegLiveClock Clock = new(1_796_151_388.304, 3676.057379);

    private static ComposerPlan Plan(
        int width = 1280,
        int height = 720,
        int fps = 30,
        bool webcam = false,
        IReadOnlyList<StudioSceneLayerConfiguration>? layers = null,
        DesktopCaptureSpec? desktop = null,
        IReadOnlyList<EncodeBranch>? encodes = null,
        string? chat = null) => new(
        width, height, fps,
        desktop ?? new DesktopCaptureSpec("desktop", null, false, null),
        webcam ? new RoutedVideoInput("webcam", 1280, 720) : null,
        [],
        layers ?? [],
        new PreviewSpec(width, height, fps),
        encodes ?? [],
        chat);

    private static (string[] Arguments, string VideoGraph) Build(ComposerPlan plan)
    {
        var arguments = ComposerArguments.Build(plan, ComposerPipes.Create(plan, "t"), "ffmpeg.exe", Clock).StartInfo.ArgumentList.ToArray();
        return (arguments, arguments[Array.IndexOf(arguments, "-filter_complex") + 1]);
    }

    [Fact]
    public void SceneLayersArePlacedOnTheCanvasInThousandths()
    {
        var (_, graph) = Build(Plan(webcam: true, layers:
        [
            new StudioSceneLayerConfiguration { Type = "webcam", Name = "Camera", X = 500, Y = 500, Width = 250, Height = 250 },
            new StudioSceneLayerConfiguration { Type = "symbol", Name = "Symbol", Text = "+", X = 20, Y = 30 },
        ]));

        Assert.Contains("scale=320:180", graph, StringComparison.Ordinal);
        Assert.Contains("overlay=640:360", graph, StringComparison.Ordinal);
        Assert.Contains("text='+'", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void TextAndCountdownLayersAreDrawnIntoTheProgram()
    {
        var layers = new[]
        {
            new StudioSceneLayerConfiguration { Type = "webcam", Name = "Camera", X = 500, Y = 500, Width = 250, Height = 250 },
            new StudioSceneLayerConfiguration { Type = "text", Name = "Title", Text = "Starting soon", X = 30, Y = 40 },
            new StudioSceneLayerConfiguration { Type = "timer", Name = "Countdown", TimerMode = "count_down", DurationSeconds = 300, X = 700, Y = 50 },
        };
        Assert.All(layers, layer => Assert.True(layer.Validate(), layer.Name));

        var (_, graph) = Build(Plan(1920, 1080, webcam: true, layers: layers));

        Assert.Contains("scale=480:270", graph, StringComparison.Ordinal);
        Assert.Contains("overlay=960:540", graph, StringComparison.Ordinal);
        Assert.Contains("text='Starting soon'", graph, StringComparison.Ordinal);
        Assert.Contains("text='%{eif\\:max(0\\,300-t)\\:d}'", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void CropAndRotationApplyToVideoLayers()
    {
        var (_, graph) = Build(Plan(webcam: true, layers:
        [
            new StudioSceneLayerConfiguration { Type = "webcam", Name = "Camera", RotationDegrees = 90, CropLeft = 100 },
        ]));

        Assert.Contains("crop=iw*900", graph, StringComparison.Ordinal);
        Assert.Contains("rotate=1.570796:ow=rotw(iw):oh=roth(ih):c=none", graph, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("screen")]
    [InlineData("game")]
    public void TheCaptureSourceCanBeMovedAndResizedAsALayer(string type)
    {
        var (_, graph) = Build(Plan(layers:
        [
            new StudioSceneLayerConfiguration { Type = type, Name = "Capture layer", X = 100, Y = 100, Width = 400, Height = 400 },
        ]));

        Assert.Contains("split=2[captureSource0][captureBackground]", graph, StringComparison.Ordinal);
        Assert.Contains("[captureBackground]drawbox=x=0:y=0:w=iw:h=ih:color=black:t=fill[base]", graph, StringComparison.Ordinal);
        Assert.Contains("[captureSource0]scale=512:288", graph, StringComparison.Ordinal);
        Assert.Contains("overlay=128:72", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void ImagesLoopAndVideoClipsLoopWithoutBeingPacedAgainstTheLiveTimeline()
    {
        var image = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png");
        var clip = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(image, []);
        File.WriteAllBytes(clip, []);
        try
        {
            var (arguments, graph) = Build(Plan(layers:
            [
                new StudioSceneLayerConfiguration { Type = "image", Name = "Logo", ImagePath = image, X = 100, Y = 100, Width = 200, Height = 200 },
                new StudioSceneLayerConfiguration { Type = "video", Name = "Intro clip", MediaPath = clip, X = 100, Y = 100, Width = 200, Height = 200 },
            ]));

            Assert.Equal("1", arguments[Array.IndexOf(arguments, "-loop") + 1]);
            Assert.Equal("-1", arguments[Array.IndexOf(arguments, "-stream_loop") + 1]);
            Assert.DoesNotContain("-re", arguments);
            Assert.Contains(image, arguments);
            Assert.Contains(clip, arguments);
            Assert.Contains("overlay=x=w*100/1000:y=h*100/1000", graph, StringComparison.Ordinal);
            Assert.Contains("overlay=128:72", graph, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(image);
            File.Delete(clip);
        }
    }

    [Fact]
    public void MissingSceneMediaFailsWithItsLayerName()
    {
        var exception = Assert.Throws<FileNotFoundException>(() => Build(Plan(layers:
        [
            new StudioSceneLayerConfiguration { Type = "image", Name = "Sponsor logo", ImagePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.png") },
        ])));

        Assert.Contains("Sponsor logo", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GdiCaptureUsesTheSelectedDisplayBoundsOnTheWallClock()
    {
        var (arguments, _) = Build(Plan(desktop: new DesktopCaptureSpec("desktop", new ScreenCaptureRegion(1920, -120, 2560, 1440), false, null)));
        var gdigrab = Array.IndexOf(arguments, "gdigrab");

        Assert.True(gdigrab > 0);
        Assert.Equal("1920", arguments[Array.IndexOf(arguments, "-offset_x") + 1]);
        Assert.Equal("-120", arguments[Array.IndexOf(arguments, "-offset_y") + 1]);
        Assert.Equal("2560x1440", arguments[Array.IndexOf(arguments, "-video_size") + 1]);
        Assert.Equal("-1796151388.304", arguments[Array.IndexOf(arguments, "-itsoffset") + 1]);
        Assert.True(Array.IndexOf(arguments, "-copyts") < gdigrab);
    }

    [Fact]
    public void DesktopDuplicationCapturesTheWholeOutputAndScalesOnTheCanvas()
    {
        var (arguments, graph) = Build(Plan(3840, 2160, 144, desktop: new DesktopCaptureSpec("desktop", null, true, 0)));

        // video_size would crop ddagrab's capture area; the full output is captured and scaled.
        Assert.Contains("ddagrab=output_idx=0:framerate=144:dup_frames=1:draw_mouse=1", arguments);
        Assert.DoesNotContain(arguments, argument => argument.StartsWith("ddagrab", StringComparison.Ordinal) && argument.Contains("video_size", StringComparison.Ordinal));
        Assert.DoesNotContain("gdigrab", arguments);
        Assert.Contains("hwdownload,format=bgra,scale=3840:2160", graph, StringComparison.Ordinal);
        Assert.Equal("passthrough", arguments[Array.IndexOf(arguments, "-fps_mode") + 1]);
    }

    [Fact]
    public void ADisabledWebcamIsNeitherOpenedNorRouted()
    {
        var (arguments, _) = Build(Plan(webcam: false));

        Assert.DoesNotContain("dshow", arguments);
        Assert.DoesNotContain(arguments, argument => argument.EndsWith("-v-routed", StringComparison.Ordinal));
    }

    [Fact]
    public void ChatOverlayReloadsItsTextFileInsideTheProgram()
    {
        var (_, graph) = Build(Plan(chat: @"C:\Users\Streamer\AppData\Local\VortexDQ\chat overlay.txt"));

        Assert.Contains("drawtext=", graph, StringComparison.Ordinal);
        Assert.Contains("textfile=", graph, StringComparison.Ordinal);
        Assert.Contains("reload=30", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void HighFrameRateNvencStreamAndQualityRecordingShareOneComposer()
    {
        var stream = new EncodeBranch("stream", 2560, 1440, 120, "h264_nvenc", EncodeRateControl.ConstantBitrate, 40000, 23, 160);
        var record = new EncodeBranch("record", 2560, 1440, 120, "h264_nvenc", EncodeRateControl.ConstantQuality, 0, 16, 192);
        var (arguments, _) = Build(Plan(2560, 1440, 120, encodes: [stream, record]));
        var text = string.Join(' ', arguments);

        Assert.Single(arguments, argument => argument.StartsWith("ddagrab", StringComparison.Ordinal) || argument == "gdigrab");
        Assert.Equal(2, arguments.Count(argument => argument == "h264_nvenc"));
        Assert.Contains("-r 120 -fps_mode cfr", text, StringComparison.Ordinal);
        Assert.Contains("-rc cbr -b:v 40000k -maxrate 40000k -bufsize 40000k", text, StringComparison.Ordinal);
        Assert.Contains("-rc vbr -cq 16 -b:v 0", text, StringComparison.Ordinal);
        Assert.Equal(2, arguments.Count(argument => argument == "-forced-idr"));
        Assert.Contains("-g 240", text, StringComparison.Ordinal);
    }

    [Fact]
    public void WebcamSourceOpensTheDetectedModeOnce()
    {
        var arguments = SourceArguments.Webcam("ffmpeg.exe", "4K Camera", new DirectShowVideoMode(3840, 2160, 59.94, VideoCodec: "mjpeg"), 1920, 1080)
            .ArgumentList.ToArray();

        Assert.Equal("3840x2160", arguments[Array.IndexOf(arguments, "-video_size") + 1]);
        Assert.Equal("59.94", arguments[Array.IndexOf(arguments, "-framerate") + 1]);
        Assert.Equal("mjpeg", arguments[Array.IndexOf(arguments, "-vcodec") + 1]);
        Assert.Contains("video=4K Camera", arguments);
        Assert.Contains("scale=1920:1080", arguments[Array.IndexOf(arguments, "-vf") + 1], StringComparison.Ordinal);
    }

    [Fact]
    public void WebcamModeSelectionPrefersFrameRateThenSizeWithinTheOutput()
    {
        var modes = FfmpegService.ParseDirectShowVideoModes("""
            [dshow] vcodec=mjpeg min s=640x480 fps=30 max s=3840x2160 fps=30
            [dshow] pixel_format=yuyv422 min s=640x480 fps=30 max s=1920x1080 fps=60
            """);

        Assert.Collection(
            modes,
            mode => Assert.Equal(new DirectShowVideoMode(3840, 2160, 30, VideoCodec: "mjpeg"), mode),
            mode => Assert.Equal(new DirectShowVideoMode(1920, 1080, 60, PixelFormat: "yuyv422"), mode));
        Assert.Equal(new DirectShowVideoMode(1920, 1080, 60, PixelFormat: "yuyv422"), FfmpegService.SelectBestWebcamMode(modes, 3840, 2160, 60));
        Assert.Equal(new DirectShowVideoMode(3840, 2160, 30, VideoCodec: "mjpeg"), FfmpegService.SelectBestWebcamMode(modes, 3840, 2160, 30));

        var lowLight = FfmpegService.ParseDirectShowVideoModes("""
            [dshow] pixel_format=yuyv422 min s=640x480 fps=5 max s=1280x720 fps=10
            [dshow] vcodec=mjpeg min s=640x480 fps=5 max s=1280x720 fps=30
            """);
        Assert.Equal(new DirectShowVideoMode(1280, 720, 30, VideoCodec: "mjpeg"), FfmpegService.SelectBestWebcamMode(lowLight, 1280, 720, 30));
    }

    [Theory]
    [InlineData("rtmp", "rtmp://live.example.test/app", "platform-key", "rtmp://live.example.test/app/platform-key")]
    [InlineData("rtmps", "rtmps://live.example.test/live/", "platform-key", "rtmps://live.example.test/live/platform-key")]
    [InlineData("rtmps", "rtmps://live.example.test/app/platform-key", "", "rtmps://live.example.test/app/platform-key")]
    public void RtmpPublishUrlsCombineServerAndKey(string protocol, string server, string key, string expected) =>
        Assert.Equal(expected, PublishTargets.BuildRtmpUrl(protocol, server, key));

    [Fact]
    public void RtmpDestinationsRejectEmbeddedCredentialsAndMismatchedProtocols()
    {
        Assert.Throws<ArgumentException>(() => PublishTargets.BuildRtmpUrl("rtmps", "rtmp://live.example.test/app", "key"));
        Assert.Throws<ArgumentException>(() => PublishTargets.BuildRtmpUrl("rtmp", "rtmp://user:password@live.example.test/app", "key"));
        Assert.Throws<ArgumentException>(() => PublishTargets.BuildRtmpUrl("rtmp", "rtmp://live.example.test/app?key=secret", "key"));
        Assert.Throws<ArgumentException>(() => PublishTargets.BuildRtmpUrl("rtmps", "rtmps://live.example.test/", ""));
    }

    [Fact]
    public void SrtPublishUrlsCarryTheTokenInAnEncodedStreamId()
    {
        var url = PublishTargets.BuildSrtUrl("media.example.test", 8890, "show42-alice", "short-lived-publish-token", 200);

        Assert.StartsWith("srt://media.example.test:8890?mode=caller&latency=200000&", url, StringComparison.Ordinal);
        Assert.Contains("streamid=publish%3Ashow42-alice%3Aany%3Ashort-lived-publish-token", url, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => PublishTargets.BuildSrtUrl("media.example.test", 8890, "bad name!", "short-lived-publish-token"));
        Assert.Throws<ArgumentException>(() => PublishTargets.BuildSrtUrl("media.example.test", 8890, "show", "short"));
    }

    [Fact]
    public async Task PreviewFramesAreDroppedWhileTheUiIsBusyAndPixelsStayIntact()
    {
        const int width = 4, height = 2, frameBytes = width * height * 4;
        var data = new byte[frameBytes * 3];
        for (var frame = 0; frame < 3; frame++)
        {
            data.AsSpan(frame * frameBytes, frameBytes).Fill((byte)(frame + 1));
        }

        var plan = Plan(width, height);
        await using var composer = new ComposerProcess("test", plan, "ffmpeg.exe", new Dictionary<string, VortexDQStudio.Production.Transport.ProgramBus>(), new Dictionary<string, IRoutedVideoSource>(), null, text => text);
        var offered = 0;
        composer.PreviewConsumerReady = () => Interlocked.Increment(ref offered) != 2; // the UI is busy for frame 2
        var received = new List<byte>();
        composer.PreviewFrameReady = (_, frame) =>
        {
            Assert.Equal(width, frame.Width);
            Assert.Equal(height, frame.Height);
            Assert.Equal(frameBytes, frame.Pixels.Length);
            received.Add(frame.Pixels.Span[0]);
            frame.Dispose();
        };

        await composer.ReadPreviewAsync(new MemoryStream(data), width, height);

        Assert.Equal([1, 3], received);
        Assert.Equal(3, composer.Metrics.PreviewFrames);
        Assert.Equal(1, composer.Metrics.PreviewFramesDropped);
    }
}

public sealed class PreviewOwnershipTests
{
    [Fact]
    public async Task AHandOverNeverLeavesThePreviewSlotReservedByARefusedFrame()
    {
        // Regression: the old composer reserved the UI's single preview slot, the engine then
        // discarded its frame, and the reservation was never released, so the preview froze
        // after the first scene change or Go Live.
        const int width = 2, height = 2, frameBytes = width * height * 4;
        var ownership = new PreviewOwnership();
        var pending = 0;
        var shown = new List<string>();
        bool Reserve() => Interlocked.CompareExchange(ref pending, 1, 0) == 0;

        ComposerProcess Composer(int sequence)
        {
            var plan = new ComposerPlan(width, height, 30, new DesktopCaptureSpec("desktop", null, false, null), null, [], [], new PreviewSpec(width, height, 30), [], null);
            var composer = new ComposerProcess($"C{sequence}", plan, "ffmpeg.exe", new Dictionary<string, VortexDQStudio.Production.Transport.ProgramBus>(), new Dictionary<string, IRoutedVideoSource>(), null, text => text)
            {
                PreviewConsumerReady = () => ownership.MayOffer(sequence) && Reserve(),
            };
            composer.PreviewFrameReady = (_, frame) =>
            {
                ownership.Delivered(sequence);
                shown.Add($"C{sequence}");
                frame.Dispose();
                Volatile.Write(ref pending, 0); // the UI finished drawing
            };
            return composer;
        }

        await using var old = Composer(1);
        await using var next = Composer(2);
        await old.ReadPreviewAsync(new MemoryStream(new byte[frameBytes * 2]), width, height);
        await next.ReadPreviewAsync(new MemoryStream(new byte[frameBytes]), width, height);   // takes over
        await old.ReadPreviewAsync(new MemoryStream(new byte[frameBytes * 3]), width, height); // refused, reserves nothing
        await next.ReadPreviewAsync(new MemoryStream(new byte[frameBytes * 2]), width, height);

        Assert.Equal(["C1", "C1", "C2", "C2", "C2"], shown);
        Assert.Equal(0, pending);
        Assert.Equal(3, old.Metrics.PreviewFramesDropped);
    }
}
