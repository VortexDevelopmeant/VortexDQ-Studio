using VortexDQStudio.Studio;

namespace VortexDQStudio.Tests;

public sealed class MultistreamPlatformTests
{
    [Fact]
    public void KnownPlatformsNeedOnlyTheStreamKey()
    {
        Assert.Equal("rtmps://a.rtmps.youtube.com/live2/abcd-efgh-ijkl-mnop",
            StreamingPlatforms.BuildPublishUrl("youtube", null, "abcd-efgh-ijkl-mnop"));
        Assert.Equal("rtmps://ingest.global-contribute.live-video.net/app/live_123_AbC",
            StreamingPlatforms.BuildPublishUrl("twitch", "", " live_123_AbC "));
    }

    [Fact]
    public void FacebookKeysKeepTheirQuery()
    {
        var url = StreamingPlatforms.BuildPublishUrl("facebook", null, "FB-1234567890-0-AbCdEf?s_bl=1&s_psm=1&s_sw=0&s_vt=api-s&a=AbCd");
        Assert.Equal("rtmps://live-api-s.facebook.com:443/rtmp/FB-1234567890-0-AbCdEf?s_bl=1&s_psm=1&s_sw=0&s_vt=api-s&a=AbCd", url);
    }

    [Fact]
    public void PlatformsWithPersonalServersAskForTheServer()
    {
        var error = Assert.Throws<ArgumentException>(() => StreamingPlatforms.BuildPublishUrl("tiktok", null, "key"));
        Assert.Contains("server URL", error.Message, StringComparison.Ordinal);
        Assert.Equal("rtmp://push-rtmp-l11-sg01.tiktokcdn.com/stage/stream-123?expire=1&sign=abc",
            StreamingPlatforms.BuildPublishUrl("tiktok", "rtmp://push-rtmp-l11-sg01.tiktokcdn.com/stage", "stream-123?expire=1&sign=abc"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("?only-query")]
    [InlineData("key?bad\"quote")]
    public void BadKeysAreRejectedWithoutEchoingThem(string key)
    {
        var error = Assert.Throws<ArgumentException>(() => StreamingPlatforms.BuildPublishUrl("youtube", null, key));
        if (key.Length > 0)
        {
            Assert.DoesNotContain(key, error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("rtmps://a.rtmps.youtube.com/live2/key", true)]
    [InlineData("rtmps://live-api-s.facebook.com:443/rtmp/FB-1?s_bl=1", true)]
    [InlineData("rtmp://ingest.example.com/mystreamkey", true)]
    [InlineData("rtmps://a.rtmps.youtube.com/", false)]
    [InlineData("https://a.rtmps.youtube.com/live2/key", false)]
    [InlineData("rtmp://user:pw@host/app/key", false)]
    public void CompletePublishUrlsAreChecked(string url, bool valid)
    {
        if (valid)
        {
            Assert.Equal(url, PublishTargets.ValidatePublishUrl(url));
        }
        else
        {
            Assert.Throws<ArgumentException>(() => PublishTargets.ValidatePublishUrl(url));
        }
    }

    [Theory]
    [InlineData("rtmps://a.rtmps.youtube.com/live2/k", "youtube")]
    [InlineData("rtmp://a.rtmp.youtube.com/live2/k", "youtube")]
    [InlineData("rtmps://ingest.global-contribute.live-video.net/app/k", "twitch")]
    [InlineData("rtmp://live.twitch.tv/app/k", "twitch")]
    [InlineData("rtmps://live-api-s.facebook.com:443/rtmp/k", "facebook")]
    [InlineData("rtmp://example.com/live/k", "custom")]
    public void SavedUrlsAreMatchedToTheirPlatform(string url, string platform) =>
        Assert.Equal(platform, StreamingPlatforms.Detect(url));

    [Theory]
    [InlineData("rtmps://a.rtmps.youtube.com/live2/abcd-efgh", "youtube", "", "abcd-efgh")]
    [InlineData("rtmps://live-api-s.facebook.com:443/rtmp/FB-1?s_bl=1&a=b", "facebook", "", "FB-1?s_bl=1&a=b")]
    [InlineData("rtmp://push.tiktokcdn.com/stage/stream-1?sign=x", "tiktok", "rtmp://push.tiktokcdn.com/stage", "stream-1?sign=x")]
    [InlineData("rtmp://live.twitch.tv/app/live_1", "twitch", "rtmp://live.twitch.tv/app", "live_1")]
    [InlineData("rtmp://host.example/live/stream?token=a%2Bb", "custom", "rtmp://host.example/live", "stream?token=a%2Bb")]
    [InlineData("rtmp://host.example/app/abc=def", "custom", "rtmp://host.example/app", "abc=def")]
    [InlineData("rtmp://ingest.example.com/mystreamkey", "custom", "rtmp://ingest.example.com", "mystreamkey")]
    public void SavedUrlsSplitBackIntoServerAndKey(string url, string platform, string server, string key)
    {
        Assert.Equal((server, key), StreamingPlatforms.Split(url, platform));
        var rebuilt = StreamingPlatforms.BuildPublishUrl(platform, server.Length == 0 ? null : server, key);
        Assert.Equal(url, rebuilt);
    }
}
