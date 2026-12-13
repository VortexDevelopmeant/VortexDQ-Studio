using System.Text.Json;
using VortexDQStudio.Services;

namespace VortexDQStudio.Tests;

public sealed class YouTubeLiveBroadcastTests
{
    [Fact]
    public void BuildBroadcastRequestIncludesMetadataPrivacyAndAutomaticStart()
    {
        using var request = JsonDocument.Parse(YouTubeLiveBroadcastService.BuildBroadcastRequest(
            "Launch stream",
            "Game night",
            "unlisted",
            "20",
            madeForKids: false));
        var root = request.RootElement;

        Assert.Equal("Launch stream", root.GetProperty("snippet").GetProperty("title").GetString());
        Assert.Equal("Game night", root.GetProperty("snippet").GetProperty("description").GetString());
        Assert.Equal("20", root.GetProperty("snippet").GetProperty("categoryId").GetString());
        Assert.Equal("unlisted", root.GetProperty("status").GetProperty("privacyStatus").GetString());
        Assert.False(root.GetProperty("status").GetProperty("selfDeclaredMadeForKids").GetBoolean());
        Assert.True(root.GetProperty("contentDetails").GetProperty("enableAutoStart").GetBoolean());
    }

    [Fact]
    public void BuildStreamRequestUsesConfiguredResolutionAndFrameRate()
    {
        using var request = JsonDocument.Parse(YouTubeLiveBroadcastService.BuildStreamRequest(
            "Launch stream",
            3840,
            2160,
            60));
        var cdn = request.RootElement.GetProperty("cdn");

        Assert.Equal("2160p", cdn.GetProperty("resolution").GetString());
        Assert.Equal("60fps", cdn.GetProperty("frameRate").GetString());
        Assert.Equal("rtmp", cdn.GetProperty("ingestionType").GetString());
    }

    [Fact]
    public void BuildStreamRequestRejectsFrameRatesAboveYouTubeLimit()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            YouTubeLiveBroadcastService.BuildStreamRequest("Launch stream", 1920, 1080, 120));
    }
}
