using VortexDQStudio.Production.Audio;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Production.Transport;

namespace VortexDQStudio.Tests.Production;

public sealed class OutputsAndAudioTests
{
    [Fact]
    public void RedactorRemovesRegisteredKeysAndUnregisteredPublishUrls()
    {
        var redactor = new SecretRedactor();
        redactor.Register("live_123456789_SECRETKEY");
        var text = "[flv @ 01] [error] rtmp://live.twitch.tv/app/live_123456789_SECRETKEY: I/O error; "
            + "key live_123456789_SECRETKEY again; srt://media.example:8890?streamid=publish:show:any:TOKEN123 failed; token=abcd1234";

        var redacted = redactor.Redact(text);

        Assert.DoesNotContain("SECRETKEY", redacted);
        Assert.DoesNotContain("TOKEN123", redacted);
        Assert.DoesNotContain("abcd1234", redacted);
        Assert.Contains("rtmp://live.twitch.tv/[redacted]", redacted);
        Assert.Contains("srt://media.example:8890/[redacted]", redacted);
    }

    [Fact]
    public void BroadcastOutputRegistersEveryPartOfThePublishUrlAsSecret()
    {
        var redactor = new SecretRedactor();
        _ = new BroadcastOutput(
            new BroadcastTarget("yt", "YouTube", "rtmps", "rtmps://a.rtmps.youtube.com:443/live2/abcd-efgh-ijkl-mnop"),
            6000,
            new ProgramBus("stream"),
            "ffmpeg.exe",
            redactor);

        Assert.Equal("stream key [redacted] rejected", redactor.Redact("stream key abcd-efgh-ijkl-mnop rejected"));
    }

    [Theory]
    [InlineData("[rtmp @ 01] [error] Server error: NetStream.Publish.BadName", 1, PublishFailureClassifier.Category.Authorization)]
    [InlineData("[tcp @ 01] [error] Failed to resolve hostname live.example: No such host is known.", 1, PublishFailureClassifier.Category.Address)]
    [InlineData("[tls @ 01] [error] TLS handshake failed", 1, PublishFailureClassifier.Category.Tls)]
    [InlineData("[rtmp @ 01] [error] Cannot read RTMP handshake response", 3, PublishFailureClassifier.Category.Authorization)]
    [InlineData("[tcp @ 01] [error] Connection to tcp://x:1935 failed: Connection refused", 1, PublishFailureClassifier.Category.Network)]
    [InlineData("[out#0/flv @ 01] [error] Error writing trailer: Broken pipe", 1, PublishFailureClassifier.Category.Network)]
    [InlineData("[out#0/flv @ 01] [error] Error writing trailer: Broken pipe", 3, PublishFailureClassifier.Category.Authorization)]
    public void PublishFailuresAreExplainedInPlainLanguage(string diagnostics, int failures, PublishFailureClassifier.Category expected)
    {
        var (category, message) = PublishFailureClassifier.Classify(diagnostics, "Twitch", TimeSpan.FromSeconds(2), failures);

        Assert.Equal(expected, category);
        Assert.StartsWith("Twitch", message.Replace("Lost the connection to ", "", StringComparison.Ordinal));
        Assert.DoesNotContain("@ 01", message);
    }

    [Fact]
    public void VoiceActivityNeedsSustainedSpeechAndToleratesPauses()
    {
        var detector = new VoiceActivityDetector();
        var at = DateTimeOffset.UnixEpoch;
        for (var index = 0; index < 20; index++)
        {
            detector.Update(-70, at = at.AddMilliseconds(50));
        }

        Assert.False(detector.Update(-25, at = at.AddMilliseconds(50)));
        Assert.False(detector.Speaking);
        detector.Update(-25, at = at.AddMilliseconds(50));
        detector.Update(-25, at = at.AddMilliseconds(50));
        detector.Update(-25, at = at.AddMilliseconds(50));
        Assert.True(detector.Speaking);

        // A 300 ms pause between words keeps the speaking state.
        for (var index = 0; index < 6; index++)
        {
            detector.Update(-70, at = at.AddMilliseconds(50));
        }

        Assert.True(detector.Speaking);
        for (var index = 0; index < 12; index++)
        {
            detector.Update(-70, at = at.AddMilliseconds(50));
        }

        Assert.False(detector.Speaking);
    }

    [Fact]
    public async Task MixerFeedsSinksContinuouslyEvenWithoutSources()
    {
        await using var mixer = new AudioMixer();
        var sink = mixer.AddSink(System.Diagnostics.Stopwatch.GetTimestamp());
        using var pipe = new MemoryStream();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
        await sink.PumpAsync(pipe, cancellation.Token);

        // ~0.6 s of 48 kHz stereo s16 is ~115 kB; allow scheduling slack.
        Assert.InRange(pipe.Length, 60_000, 160_000);
        Assert.Equal(0, pipe.Length % 4);
    }

    [Fact]
    public void AudioChannelBuffersJitterAndBoundsLatency()
    {
        var mixer = new AudioMixer();
        var channel = mixer.GetOrAddChannel("guest:Alice");
        // 500 ms burst (a guest catching up after a hiccup).
        var burst = new byte[AudioMixer.SampleRate / 2 * 4];
        channel.WritePcm16(burst);
        Assert.Equal(500, channel.BufferedMilliseconds);

        var block = new float[AudioMixer.BlockFrames * 2];
        channel.ReadBlock(block);

        // The backlog is trimmed to the jitter target instead of being played late.
        Assert.True(channel.BufferedMilliseconds <= 40, $"{channel.BufferedMilliseconds} ms buffered");
        Assert.True(channel.OverflowDrops > 0);
        _ = mixer.DisposeAsync();
    }
}
