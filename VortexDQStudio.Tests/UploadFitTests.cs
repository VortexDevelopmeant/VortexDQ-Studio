using System.Net;
using VortexDQStudio.Models;
using VortexDQStudio.Studio;

namespace VortexDQStudio.Tests;

public sealed class UploadFitTests
{
    private static BroadcastConfiguration Best() => new() { Width = 2560, Height = 1440, Fps = 60, VideoBitrateKbps = 24000 };

    [Fact]
    public void FastUploadKeepsTheChosenQuality() => Assert.Null(QualityPresets.FitToUpload(Best(), 100_000, 1));

    [Fact]
    public void SlowerUploadStepsDownToTheBestPresetThatFits()
    {
        Assert.Equal("high", QualityPresets.FitToUpload(Best(), 20_000, 1)!.Id);          // 12 Mb/s needs ~16.4
        Assert.Equal("balanced", QualityPresets.FitToUpload(Best(), 20_000, 2)!.Id);      // two platforms
        Assert.Equal("low", QualityPresets.FitToUpload(Best(), 6_000, 1)!.Id);
        Assert.Equal("low", QualityPresets.FitToUpload(Best(), 1_000, 1)!.Id);            // nothing fits: lowest
    }

    [Fact]
    public void NeverRaisesAboveWhatTheCreatorChose()
    {
        var low = new BroadcastConfiguration { Width = 1280, Height = 720, Fps = 30, VideoBitrateKbps = 4000 };
        Assert.Null(QualityPresets.FitToUpload(low, 100_000, 3));
    }

    [Fact]
    public async Task MeasuresUploadAgainstTheEndpoint()
    {
        var kbps = await UploadSpeedTest.MeasureAsync(new Uri("http://speed.test/v1/speedtest"), TimeSpan.FromSeconds(3), new SinkHandler());
        Assert.True(kbps > 1000, $"measured {kbps} kb/s");
    }

    private sealed class SinkHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
