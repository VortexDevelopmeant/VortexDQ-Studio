using VortexDQStudio.Models;
using VortexDQStudio.Services;
using System.Diagnostics;
using System.Text;

namespace VortexDQStudio.Tests;

public sealed class ConfigurationAndMediaTests
{
    [Fact]
    public void EncoderValidationUsesResolutionSupportedByHardwareEncoders()
    {
        var startInfo = FfmpegService.BuildVideoEncoderValidationStartInfo("h264_nvenc", "ffmpeg.exe");
        var arguments = startInfo.ArgumentList.ToArray();

        Assert.Equal("ffmpeg.exe", startInfo.FileName);
        Assert.Contains("color=c=black:s=320x240:r=1", arguments);
        Assert.Contains("h264_nvenc", arguments);
    }

    [Fact]
    public async Task FfmpegProgressReaderReportsEncodedFramesDropsBitrateAndPipelineLag()
    {
        const string progress = """
            frame=120
            fps=59.9
            drop_frames=2
            dup_frames=1
            bitrate=40000.0kbits/s
            total_size=5000000
            out_time_us=2000000
            progress=continue
            """;
        using var output = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(progress)));
        using var process = Process.GetCurrentProcess();
        var metrics = new List<MediaPipelineMetrics>();

        await FfmpegProgressReader.ReadAsync(
            output,
            process,
            Stopwatch.StartNew(),
            metrics.Add);

        var result = Assert.Single(metrics);
        Assert.Equal(120, result.FrameCount);
        Assert.Equal(59.9, result.FramesPerSecond, 1);
        Assert.Equal(2, result.DroppedFrames);
        Assert.Equal(1, result.DuplicatedFrames);
        Assert.Equal(40000, result.BitrateKbps);
        Assert.Equal(5_000_000, result.TotalBytes);
        Assert.Equal(TimeSpan.FromSeconds(2), result.OutputTime);
        Assert.NotNull(result.PipelineLagMilliseconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(17)]
    public void CaptureConfigurationRejectsInvalidParticipantSlotCounts(int count)
    {
        var configuration = CreateConfiguration();
        configuration.Capture.PreviewParticipantSlots = count;

        Assert.Throws<InvalidDataException>(() => configuration.Validate());
    }

    [Fact]
    public void SceneLayersRejectOutOfCanvasGeometryAndInvalidImagePaths()
    {
        var configuration = CreateConfiguration();
        configuration.Scenes[0].Layers =
        [
            new StudioSceneLayerConfiguration
            {
                Type = "webcam",
                Name = "Offscreen camera",
                X = 900,
                Width = 200,
            },
        ];
        Assert.Throws<InvalidDataException>(configuration.Validate);

        configuration = CreateConfiguration();
        configuration.Scenes[0].Layers =
        [
            new StudioSceneLayerConfiguration
            {
                Type = "image",
                Name = "Missing image path",
                ImagePath = "relative.png",
            },
        ];
        Assert.Throws<InvalidDataException>(configuration.Validate);
    }

    [Fact]
    public void ConfigurationStoreRoundTripsJsonWithoutEmbeddingReadTokens()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vortex-config-{Guid.NewGuid():N}", "config.json");
        var configuration = CreateConfiguration();
        configuration.Creators[0].SrtUrl =
            "srt://media.example.test:8890?mode=caller&streamid=read%3Ashow42-alice%3Aany";
        configuration.Capture.Target = "VortexDQ window";
        configuration.Capture.DisplayDevice = @"\\.\DISPLAY2";
        configuration.Capture.WebcamDevice = "Integrated Camera";
        configuration.Capture.WebcamEnabled = false;
        configuration.Capture.PreviewParticipantSlots = 6;
        configuration.Capture.MicrophoneDevice = "Microphone Array";
        configuration.Capture.PartyMode = true;
        configuration.Capture.LocalOnBreak = true;
        configuration.Capture.BreakParticipants = ["Creator 01"];
        configuration.Capture.AutoStartPreview = false;
        configuration.Capture.PreviewWidth = 1920;
        configuration.Capture.PreviewHeight = 1080;
        configuration.Capture.PreviewFps = 144;
        configuration.PerformanceProfileVersion = 1;
        configuration.Capture.VideoEncoder = "h264_nvenc";
        configuration.Recording.OutputDirectory = Path.Combine(Path.GetTempPath(), "VortexDQ Recordings");
        configuration.Recording.Width = 1920;
        configuration.Recording.Height = 1080;
        configuration.Recording.Fps = 144;
        configuration.Recording.Quality = 17;
        configuration.Broadcast.Port = 9000;
        configuration.Broadcast.Protocol = "rtmps";
        configuration.Broadcast.Platform = "youtube";
        configuration.Broadcast.AdditionalDestinations =
        [
            new BroadcastDestinationConfiguration { Name = "Twitch" },
            new BroadcastDestinationConfiguration { Name = "Kick" },
        ];
        configuration.Broadcast.TwitchOAuthClientId = "twitch-client-id";
        configuration.Broadcast.StreamName = "show42-alice";
        configuration.Broadcast.Width = 2560;
        configuration.Broadcast.Height = 1440;
        configuration.Broadcast.Fps = 144;
        configuration.Broadcast.VideoBitrateKbps = 18000;
        configuration.Scenes[0].Layers =
        [
            new StudioSceneLayerConfiguration
            {
                Type = "webcam",
                Name = "Camera",
                X = 650,
                Y = 600,
                Width = 300,
                Height = 300,
                RotationDegrees = 90,
                CropLeft = 100,
            },
            new StudioSceneLayerConfiguration
            {
                Type = "timer",
                Name = "Countdown",
                TimerMode = "count_down",
                DurationSeconds = 600,
            },
            new StudioSceneLayerConfiguration
            {
                Type = "video",
                Name = "Intro clip",
                MediaPath = Path.Combine(Path.GetTempPath(), "intro.mp4"),
            },
        ];
        configuration.AudioMixer.MasterGainDb = -2;
        configuration.AudioMixer.MasterMuted = false;
        configuration.AudioMixer.Microphone.GainDb = -4;
        configuration.AudioMixer.Microphone.Muted = true;
        configuration.AudioMixer.Creators["Creator 01"] = new AudioChannelConfiguration
        {
            GainDb = 3,
            Muted = false,
        };
        configuration.Scenes.Add(new StudioSceneConfiguration
        {
            Name = "Break",
            CaptureTarget = "Chat Window",
            WebcamEnabled = false,
            PartyMode = false,
        });
        configuration.ActiveSceneName = "Break";
        configuration.QuickTutorialCompleted = true;
        var store = new ConfigurationStore(path);

        try
        {
            store.Save(configuration);
            var loaded = store.Load();

            Assert.Equal(configuration.Workspace, loaded.Workspace);
            Assert.Equal(configuration.Creators[0].SrtUrl, loaded.Creators[0].SrtUrl);
            Assert.Equal(configuration.Capture.Target, loaded.Capture.Target);
            Assert.Equal(configuration.Capture.DisplayDevice, loaded.Capture.DisplayDevice);
            Assert.Equal(configuration.Capture.WebcamDevice, loaded.Capture.WebcamDevice);
            Assert.False(loaded.Capture.WebcamEnabled);
            Assert.Equal(6, loaded.Capture.PreviewParticipantSlots);
            Assert.Equal(configuration.Capture.MicrophoneDevice, loaded.Capture.MicrophoneDevice);
            Assert.True(loaded.Capture.PartyMode);
            Assert.True(loaded.Capture.LocalOnBreak);
            Assert.Equal(["Creator 01"], loaded.Capture.BreakParticipants);
            Assert.False(loaded.Capture.AutoStartPreview);
            Assert.Equal(1920, loaded.Capture.PreviewWidth);
            Assert.Equal(1080, loaded.Capture.PreviewHeight);
            Assert.Equal(144, loaded.Capture.PreviewFps);
            Assert.Equal("h264_nvenc", loaded.Capture.VideoEncoder);
            Assert.Equal(configuration.Recording.OutputDirectory, loaded.Recording.OutputDirectory);
            Assert.Equal(1920, loaded.Recording.Width);
            Assert.Equal(1080, loaded.Recording.Height);
            Assert.Equal(144, loaded.Recording.Fps);
            Assert.Equal(17, loaded.Recording.Quality);
            Assert.Equal(9000, loaded.Broadcast.Port);
            Assert.Equal("rtmps", loaded.Broadcast.Protocol);
            Assert.Equal("youtube", loaded.Broadcast.Platform);
            Assert.Equal(["Twitch", "Kick"], loaded.Broadcast.AdditionalDestinations.Select(destination => destination.Name));
            Assert.Equal("twitch-client-id", loaded.Broadcast.TwitchOAuthClientId);
            Assert.Equal("show42-alice", loaded.Broadcast.StreamName);
            Assert.Equal(2560, loaded.Broadcast.Width);
            Assert.Equal(1440, loaded.Broadcast.Height);
            Assert.Equal(144, loaded.Broadcast.Fps);
            Assert.Equal(18000, loaded.Broadcast.VideoBitrateKbps);
            Assert.Equal(-2, loaded.AudioMixer.MasterGainDb);
            Assert.True(loaded.AudioMixer.Microphone.Muted);
            Assert.Equal(-4, loaded.AudioMixer.Microphone.GainDb);
            Assert.Equal(3, loaded.AudioMixer.GetCreatorChannel("Creator 01").GainDb);
            Assert.Equal("Break", loaded.ActiveSceneName);
            Assert.Equal(
                configuration.Scenes[0].Layers[2].MediaPath,
                loaded.Scenes[0].Layers[2].MediaPath);
            Assert.Equal(90, loaded.Scenes[0].Layers[0].RotationDegrees);
            Assert.Equal(100, loaded.Scenes[0].Layers[0].CropLeft);
            Assert.Equal("Chat Window", loaded.Scenes[1].CaptureTarget);
            Assert.Equal("webcam", loaded.Scenes[0].Layers[0].Type);
            Assert.Equal(650, loaded.Scenes[0].Layers[0].X);
            Assert.Equal("count_down", loaded.Scenes[0].Layers[1].TimerMode);
            Assert.Equal(600, loaded.Scenes[0].Layers[1].DurationSeconds);
            Assert.True(loaded.QuickTutorialCompleted);
            Assert.DoesNotContain("read-token", File.ReadAllText(path), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path)))
            {
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
            }
        }
    }

    [Fact]
    public void ConfigurationStoreMigratesLegacyDefaultsOnceAndPreservesCustomProfiles()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vortex-config-{Guid.NewGuid():N}", "config.json");
        var configuration = CreateConfiguration();
        configuration.Capture.PreviewWidth = 1920;
        configuration.Capture.PreviewHeight = 1080;
        configuration.Capture.PreviewFps = 144;
        configuration.Broadcast.Width = 1920;
        configuration.Broadcast.Height = 1080;
        configuration.Broadcast.Fps = 144;
        configuration.Broadcast.VideoBitrateKbps = 12000;
        var store = new ConfigurationStore(path);

        try
        {
            store.Save(configuration);

            var migrated = store.Load();

            Assert.Equal(60, migrated.Capture.PreviewFps);
            // v1 moved 1080p144 to 4K60/40 Mb/s; v5 moves that (buffering on YouTube) to 1080p60/12 Mb/s.
            Assert.Equal(1920, migrated.Broadcast.Width);
            Assert.Equal(1080, migrated.Broadcast.Height);
            Assert.Equal(60, migrated.Broadcast.Fps);
            Assert.Equal(12000, migrated.Broadcast.VideoBitrateKbps);
            Assert.Equal("high", migrated.Broadcast.QualityPreset);
            Assert.Equal(60, migrated.Recording.Fps);
            Assert.Equal(5, migrated.PerformanceProfileVersion);

            migrated.Broadcast.Width = 1920;
            migrated.Broadcast.Height = 1080;
            migrated.Broadcast.Fps = 144;
            migrated.Broadcast.VideoBitrateKbps = 12000;
            store.Save(migrated);

            var reloaded = store.Load();
            Assert.Equal(144, reloaded.Broadcast.Fps);
            Assert.Equal(12000, reloaded.Broadcast.VideoBitrateKbps);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path)))
            {
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
            }
        }
    }

    [Fact]
    public void ConfigurationStoreMigratesTheUnmodifiedPreviewDefaultTo720p30()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vortex-config-{Guid.NewGuid():N}", "config.json");
        var configuration = CreateConfiguration();
        configuration.PerformanceProfileVersion = 2;
        configuration.Capture.PreviewWidth = 1280;
        configuration.Capture.PreviewHeight = 720;
        configuration.Capture.PreviewFps = 20;
        configuration.Capture.PreviewJpegQuality = 5;
        var store = new ConfigurationStore(path);

        try
        {
            store.Save(configuration);

            var migrated = store.Load();

            Assert.Equal(1280, migrated.Capture.PreviewWidth);
            Assert.Equal(720, migrated.Capture.PreviewHeight);
            Assert.Equal(30, migrated.Capture.PreviewFps);
            Assert.Equal(5, migrated.Capture.PreviewJpegQuality);
            Assert.Equal(5, migrated.PerformanceProfileVersion);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path)))
            {
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
            }
        }
    }

    [Fact]
    public void NewPreviewDefaultsAreIndependentOfTheBroadcastProfile()
    {
        var configuration = CreateConfiguration();

        Assert.Equal(1280, configuration.Capture.PreviewWidth);
        Assert.Equal(720, configuration.Capture.PreviewHeight);
        Assert.Equal(30, configuration.Capture.PreviewFps);
        Assert.Equal(1920, configuration.Broadcast.Width);
        Assert.Equal(1080, configuration.Broadcast.Height);
        Assert.Equal(60, configuration.Broadcast.Fps);
        Assert.Equal(12000, configuration.Broadcast.VideoBitrateKbps);
    }

    [Fact]
    public void Version5MovesTheOld4KDefaultButKeepsHandPickedProfiles()
    {
        var old4K = CreateConfiguration();
        old4K.PerformanceProfileVersion = 4;
        old4K.Broadcast.Width = 3840; old4K.Broadcast.Height = 2160; old4K.Broadcast.Fps = 60; old4K.Broadcast.VideoBitrateKbps = 40000;
        old4K.Broadcast.SrtLatencyMilliseconds = 120;
        Assert.True(old4K.MigratePerformanceDefaults());
        Assert.Equal((1920, 1080, 60, 12000), (old4K.Broadcast.Width, old4K.Broadcast.Height, old4K.Broadcast.Fps, old4K.Broadcast.VideoBitrateKbps));
        Assert.Equal(500, old4K.Broadcast.SrtLatencyMilliseconds);

        var chosen = CreateConfiguration();
        chosen.PerformanceProfileVersion = 4;
        chosen.Broadcast.Width = 2560; chosen.Broadcast.Height = 1440; chosen.Broadcast.Fps = 60; chosen.Broadcast.VideoBitrateKbps = 24000;
        chosen.Broadcast.SrtLatencyMilliseconds = 800;
        chosen.MigratePerformanceDefaults();
        Assert.Equal((2560, 24000, 800), (chosen.Broadcast.Width, chosen.Broadcast.VideoBitrateKbps, chosen.Broadcast.SrtLatencyMilliseconds));
    }

    [Fact]
    public void RecordingSettingsRejectRelativeOutputFoldersAndUnsupportedQuality()
    {
        var configuration = CreateConfiguration();
        configuration.Recording.OutputDirectory = "recordings";
        Assert.Throws<InvalidDataException>(configuration.Validate);

        configuration = CreateConfiguration();
        configuration.Recording.Width = 1279;
        Assert.Throws<InvalidDataException>(configuration.Validate);

        configuration = CreateConfiguration();
        configuration.Recording.Fps = 241;
        Assert.Throws<InvalidDataException>(configuration.Validate);
    }

    [Fact]
    public void SceneNamesAndMixerChannelsMustReferToValidConfiguration()
    {
        var configuration = CreateConfiguration();
        configuration.Scenes.Add(new StudioSceneConfiguration { Name = "main" });
        Assert.Throws<InvalidDataException>(configuration.Validate);

        configuration = CreateConfiguration();
        configuration.AudioMixer.Creators["Unknown"] = new AudioChannelConfiguration();
        Assert.Throws<InvalidDataException>(configuration.Validate);
    }

    [Fact]
    public void CreatorValidationRejectsReadTokensEmbeddedInTheSrtStreamId()
    {
        var configuration = CreateConfiguration();
        configuration.Creators[0].SrtUrl =
            "srt://media.example.test:8890?mode=caller&streamid=read:show42-alice:any:embedded-token";

        var error = Assert.Throws<InvalidDataException>(configuration.Validate);

        Assert.Contains("streamid", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ConfigurationRejectsBreakParticipantsThatAreNotConfiguredCreators()
    {
        var configuration = CreateConfiguration();
        configuration.Capture.BreakParticipants = ["Not configured"];

        var error = Assert.Throws<InvalidDataException>(configuration.Validate);

        Assert.Contains("configured creators", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PublisherDiagnosticsRedactSrtUrlsAndTokens()
    {
        var output = "Failed to open srt://stream.example:8890?streamid=publish%3Ashow%3Aany%3Asecret-token: I/O error";

        var sanitized = new VortexDQStudio.Production.Outputs.SecretRedactor().Redact(output);

        Assert.Contains("Failed to open srt://stream.example:8890/[redacted]", sanitized, StringComparison.Ordinal);
        Assert.Contains("I/O error", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void PublisherDiagnosticsRedactRtmpStreamKeys()
    {
        var output = "Failed to open rtmps://live.example.test/app/platform-secret-key: I/O error";

        var sanitized = new VortexDQStudio.Production.Outputs.SecretRedactor().Redact(output);

        Assert.DoesNotContain("platform-secret-key", sanitized, StringComparison.Ordinal);
        Assert.Contains("rtmps://live.example.test/[redacted]", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadFeedUrlBuilderAddsCredentialManagerTokenWithoutChangingConfiguredUrl()
    {
        var creator = new CreatorConfiguration
        {
            Name = "Alice",
            SrtUrl = "srt://stream.example:8890?mode=caller&streamid=read%3Aroom-alice%3Aany",
        };

        var url = SrtFeedUrlBuilder.BuildCallerReadUrl(
            creator,
            (service, account) => service == "VortexDQ Studio Media Read Tokens" && account == "Alice"
                ? "read-only-secret"
                : null);

        Assert.Contains("streamid=read%3Aroom-alice%3Aany%3Aread-only-secret", url, StringComparison.Ordinal);
        Assert.DoesNotContain("read-only-secret", creator.SrtUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadFeedUrlBuilderReportsMissingReadToken()
    {
        var creator = new CreatorConfiguration
        {
            Name = "Alice",
            SrtUrl = "srt://stream.example:8890?mode=caller&streamid=read%3Aroom-alice%3Aany",
        };

        var error = Assert.Throws<InvalidOperationException>(
            () => SrtFeedUrlBuilder.BuildCallerReadUrl(creator, (_, _) => null));

        Assert.Contains("read token", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadFeedUrlBuilderAddsStoredLegacyPassphraseWhenUrlIsTokenFree()
    {
        var creator = new CreatorConfiguration
        {
            Name = "Alice",
            SrtUrl = "srt://stream.example:8890?mode=caller",
        };

        var url = SrtFeedUrlBuilder.BuildCallerReadUrl(
            creator,
            (service, account) => service == "VortexDQ Studio SRT Feeds" && account == "Alice"
                ? "long-enough-legacy-passphrase"
                : null);

        Assert.Contains("passphrase=long-enough-legacy-passphrase", url, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractLegacyPassphraseRemovesItFromConfiguredUrl()
    {
        var creator = new CreatorConfiguration
        {
            Name = "Alice",
            SrtUrl = "srt://stream.example:8890?mode=caller&passphrase=long-enough-legacy-passphrase",
        };

        var passphrase = SrtFeedUrlBuilder.ExtractLegacyPassphrase(creator);

        Assert.Equal("long-enough-legacy-passphrase", passphrase);
        Assert.DoesNotContain("passphrase", creator.SrtUrl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("long-enough-legacy-passphrase", creator.SrtUrl, StringComparison.Ordinal);
    }

    private static StudioConfiguration CreateConfiguration() => new()
    {
        Creators =
        [
            new CreatorConfiguration { Name = "Creator 01" },
            new CreatorConfiguration { Name = "Creator 02" },
            new CreatorConfiguration { Name = "Creator 03" },
        ],
    };
}
