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

    // 2026-12-18: a guest's "Intel® Smart Sound" microphone was saved as "IntelÂ® Smart Sound"
    // (FFmpeg's UTF-8 read with the ANSI code page), and FFmpeg could not open that name.
    [Theory]
    [InlineData("Microphone Array (IntelÂ® Smart Sound Technology for Digital Microphones)")]
    [InlineData("Microphone Array (IntelÃ‚Â® Smart Sound Technology for Digital Microphones)")]
    [InlineData("microphone array (intel® smart sound technology for digital microphones)")]
    public void AGarbledOrRecasedDeviceNameFindsTheRealDevice(string saved)
    {
        string[] present = ["Headset (Arctis 7)", "Microphone Array (Intel® Smart Sound Technology for Digital Microphones)"];
        Assert.Equal(present[1], FfmpegService.MatchDevice(saved, present));
    }

    [Fact]
    public void AnUnknownDeviceMatchesNothing()
    {
        Assert.Null(FfmpegService.MatchDevice("USB Microphone", ["Headset (Arctis 7)"]));
        Assert.Null(FfmpegService.MatchDevice("®®", ["Headset (Arctis 7)"]));
        Assert.Null(FfmpegService.MatchDevice(null, ["Headset (Arctis 7)"]));
        Assert.Equal("Headset (Arctis 7)", FfmpegService.MatchDevice("Headset (Arctis 7)", ["Headset (Arctis 7)"]));
    }

    [Theory]
    [InlineData("[dshow @ 0x1] Could not find audio only device with name [Mic] among source devices of type audio.", true)]
    [InlineData("[in#1 @ 0x1] Error opening input: I/O error\nError opening input file audio=Mic.", true)]
    [InlineData("[dshow @ 0x1] Could not run graph (sometimes caused by a device already in use by other application)\nvideo=Cam: I/O error", false)]
    [InlineData("[media server]: Error opening output: I/O error", false)]
    public void MicrophoneFailuresAreToldApartFromOthers(string ffmpeg, bool microphone) =>
        Assert.Equal(microphone, GuestCameraPublisher.MicrophoneFailed(ffmpeg));

    [Fact]
    public void ACameraShareNeedsACamera() =>
        Assert.Throws<ArgumentException>(() => new GuestCameraPublisher().Start("srt://host:8890", new GuestShare(GuestShareKind.Camera, null, null)));
}
