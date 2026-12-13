using VortexDQStudio.Production;

namespace VortexDQStudio.Tests;

public sealed class StartupDiagnosticsTests
{
    [Fact]
    public void MissingWebcamNamesTheDeviceAndSuggestsSettings()
    {
        const string output = """
            [in#0] Could not find video device with name [Logitech Webcam C930e] among source devices of type video.
            [in#0] Error opening input: I/O error
            Error opening input file video=Logitech Webcam C930e.
            Error opening input files: I/O error
            """;
        var message = StartupDiagnostics.Explain(output);
        Assert.NotNull(message);
        Assert.Contains("Logitech Webcam C930e", message);
        Assert.Contains("webcam", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Settings", message);
        Assert.DoesNotContain("I/O error", message); // the cryptic line is replaced, not shown
    }

    [Fact]
    public void MissingMicrophoneIsDescribedAsAMicrophone()
    {
        const string output = "Could not find audio device with name [Nikabe M-5 Microphone] among source devices of type audio.";
        var message = StartupDiagnostics.Explain(output);
        Assert.NotNull(message);
        Assert.Contains("microphone", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Nikabe M-5 Microphone", message);
    }

    [Fact]
    public void UnsupportedCameraModeSuggestsLoweringResolution()
    {
        const string output = """
            [in#0] Could not set video options
            [in#0] Error opening input: I/O error
            Error opening input file video=Logitech Webcam C930e.
            """;
        var message = StartupDiagnostics.Explain(output);
        Assert.NotNull(message);
        Assert.Contains("resolution", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeviceInUseIsExplainedWithTheLikelyApps()
    {
        const string output = """
            [dshow] Could not run graph: 0x800700aa The requested resource is in use.
            Error opening input file video=Logitech Webcam C930e.
            Error opening input files: Invalid argument
            """;
        var message = StartupDiagnostics.Explain(output);
        Assert.NotNull(message);
        Assert.Contains("in use", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Logitech Webcam C930e", message);
    }

    [Fact]
    public void BusyDeviceWithOnlyAnIoErrorStillExplainsItIsInUse()
    {
        const string output = """
            [in#0] Error opening input: I/O error
            Error opening input file video=Logitech Webcam C930e.
            Error opening input files: I/O error
            """;
        var message = StartupDiagnostics.Explain(output);
        Assert.NotNull(message);
        Assert.Contains("Logitech Webcam C930e", message);
    }

    [Fact]
    public void ScreenCaptureFailureMentionsFullScreenGames()
    {
        const string output = """
            [lavfi] [ddagrab] AcquireNextFrame failed
            Error opening input file ddagrab=output_idx=0:framerate=60
            Error opening input files: Generic error in an external library
            """;
        var message = StartupDiagnostics.Explain(output);
        Assert.NotNull(message);
        Assert.Contains("screen", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ChangedCaptureAreaIsExplained()
    {
        const string output = "[gdigrab] Capture area (0,0),(3840,2160) extends outside window area (0,-116),(3840,1084)";
        var message = StartupDiagnostics.Explain(output);
        Assert.NotNull(message);
        Assert.Contains("display", message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("frame= 120 fps=60 some ordinary progress line")]
    public void NothingRecognizableReturnsNull(string output)
    {
        Assert.Null(StartupDiagnostics.Explain(output));
    }
}
