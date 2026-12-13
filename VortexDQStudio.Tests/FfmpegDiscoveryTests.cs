using VortexDQStudio.Services;

namespace VortexDQStudio.Tests;

public sealed class FfmpegDiscoveryTests
{
    [Theory]
    [InlineData("ffmpeg.exe")]                                   // flat beside the app
    [InlineData(@"bin\ffmpeg.exe")]                              // a bin subfolder
    [InlineData(@"ffmpeg\ffmpeg.exe")]                           // an ffmpeg subfolder
    [InlineData(@"ffmpeg\bin\ffmpeg.exe")]                       // ffmpeg\bin
    [InlineData(@"ffmpeg\ffmpeg-9.1-essentials_build\bin\ffmpeg.exe")] // the Gyan archive layout
    public void FindsBundledFfmpegInEveryDeliveredLayout(string relativePath)
    {
        var root = Path.Combine(Path.GetTempPath(), $"vdq-ffmpeg-{Guid.NewGuid():N}");
        var exe = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "");
        try
        {
            Assert.Equal(exe, FfmpegService.FindFfmpegUnder(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ReturnsNullWhenNoFfmpegIsPresent()
    {
        var root = Path.Combine(Path.GetTempPath(), $"vdq-ffmpeg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            Assert.Null(FfmpegService.FindFfmpegUnder(root));
            Assert.Null(FfmpegService.FindFfmpegUnder(Path.Combine(root, "does-not-exist")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PinnedFfmpegDownloadIsWellFormed()
    {
        // The installer script (VortexDQStudio.iss) and the app must agree on this pinned build.
        Assert.StartsWith("https://", FfmpegInstaller.DownloadUrl);
        Assert.Contains(FfmpegInstaller.Version, FfmpegInstaller.DownloadUrl);
        Assert.Matches("^[0-9a-f]{64}$", FfmpegInstaller.Sha256);
        Assert.True(FfmpegInstaller.DownloadSize > 10_000_000);
    }
}
