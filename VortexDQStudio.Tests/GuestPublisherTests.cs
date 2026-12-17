using VortexDQStudio.Services;

namespace VortexDQStudio.Tests;

public sealed class GuestPublisherTests
{
    [Theory]
    [InlineData("[dshow @ 0x1] Could not run graph (sometimes caused by a device already in use by other application)", "in use")]
    [InlineData("srt://srt.vortexdq.com:8890?streamid=x: Connection setup failure: connection timed out", "Quick fixes")]
    [InlineData("[srt @ 0x1] Connection to srt://host failed: Connection rejected", "refused your pass")]
    [InlineData("[dshow @ 0x1] Could not find audio only device with name [Mic] among source devices of type audio.", "microphone")]
    [InlineData("srt://srt.vortexdq.com:8890?streamid=read:x: Error opening input files: I/O error", "UDP port 8890")]
    public void FailuresAreExplainedInPlainWords(string ffmpeg, string expected) =>
        Assert.Contains(expected, GuestCameraPublisher.Explain(ffmpeg, GuestShareKind.Camera), StringComparison.Ordinal);

    [Fact]
    public void DiagnosticsNeverContainThePublishAddress() =>
        Assert.DoesNotContain("token-secret", GuestCameraPublisher.Redact("failed: srt://srt.vortexdq.com:8890?streamid=publish:u-1-g-2:any:token-secret"), StringComparison.Ordinal);

    [Fact]
    public void ScreenSharingCapturesTheChosenScreenAndStillMakesAPreview()
    {
        var share = GuestShare.ScreenOf(new ScreenCaptureRegion(1920, 0, 2560, 1440), "Mic (USB)");
        var arguments = GuestCameraPublisher.BuildStartInfo("ffmpeg", "srt://host:8890?streamid=x", share, null, "libx264", FfmpegLiveClock.Now()).ArgumentList.ToList();
        Assert.Contains("gdigrab", arguments);
        Assert.Equal("1920", arguments[arguments.IndexOf("-offset_x") + 1]);
        Assert.Equal("2560x1440", arguments[arguments.IndexOf("-video_size") + 1]);
        Assert.Equal("pipe:1", arguments[^1]);
        Assert.Contains(arguments, argument => argument.Contains("split=2[v][p]", StringComparison.Ordinal));
    }

    [Fact]
    public void ACameraShareNeedsACamera() =>
        Assert.Throws<ArgumentException>(() => new GuestCameraPublisher().Start("srt://host:8890", new GuestShare(GuestShareKind.Camera, null, null)));
}
