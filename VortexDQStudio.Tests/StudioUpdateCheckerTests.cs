using System.Net;
using System.Security.Cryptography;
using System.Text;
using VortexDQStudio.Updates;

namespace VortexDQStudio.Tests;

public sealed class StudioUpdateCheckerTests
{
    private static readonly Uri Site = new("https://vortexdq.com/projects/studio/");

    private sealed class FakeSite(string feedJson, byte[]? installer = null) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("latest.json", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(feedJson) });
            }

            if (installer is not null && path.EndsWith(".exe", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installer) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string Feed(string version, byte[] installer, bool available = true, string file = "VortexDQ-Studio-Setup-9.9.9.0.exe") =>
        $$"""
        { "available": {{(available ? "true" : "false")}}, "version": "{{version}}", "file": "{{file}}",
          "size_bytes": {{installer.Length}}, "sha256": "{{Sha256Hex(installer)}}", "released": "2026-12-09",
          "notes": "Bug fixes", "tagline": "kept by publish.sh" }
        """;

    [Fact]
    public async Task OffersAndDownloadsAVerifiedNewerInstaller()
    {
        var installer = Encoding.UTF8.GetBytes("pretend installer bytes");
        using var checker = new StudioUpdateChecker(new Version(1, 0, 0, 0), Site, new FakeSite(Feed("9.9.9.0", installer), installer));

        var update = await checker.CheckAsync();
        Assert.NotNull(update);
        Assert.Equal(new Version(9, 9, 9, 0), update!.Version);
        Assert.Equal("Bug fixes", update.Notes);
        Assert.Equal("https://vortexdq.com/projects/studio/download/VortexDQ-Studio-Setup-9.9.9.0.exe", update.Installer.AbsoluteUri);

        var path = await checker.DownloadAsync(update);
        try
        {
            Assert.Equal(installer, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task IgnoresOlderOrEqualOrUnavailableVersions()
    {
        var installer = Encoding.UTF8.GetBytes("x");
        using (var older = new StudioUpdateChecker(new Version(2, 0, 0, 0), Site, new FakeSite(Feed("1.0.0.0", installer))))
        {
            Assert.Null(await older.CheckAsync());
        }

        using (var same = new StudioUpdateChecker(new Version(1, 5, 0, 0), Site, new FakeSite(Feed("1.5.0.0", installer))))
        {
            Assert.Null(await same.CheckAsync());
        }

        using var unavailable = new StudioUpdateChecker(new Version(1, 0, 0, 0), Site, new FakeSite(Feed("9.0.0.0", installer, available: false)));
        Assert.Null(await unavailable.CheckAsync());
    }

    [Fact]
    public async Task RejectsAnInstallerThatPointsToAnotherHost()
    {
        var installer = Encoding.UTF8.GetBytes("x");
        var feed = Feed("9.0.0.0", installer, file: "https://evil.example/malware.exe");
        using var checker = new StudioUpdateChecker(new Version(1, 0, 0, 0), Site, new FakeSite(feed));
        await Assert.ThrowsAsync<InvalidDataException>(() => checker.CheckAsync());
    }

    [Fact]
    public async Task RejectsADownloadThatDoesNotMatchItsChecksum()
    {
        var advertised = Encoding.UTF8.GetBytes("the real build");
        var served = Encoding.UTF8.GetBytes("a tampered build of a different length");
        using var checker = new StudioUpdateChecker(new Version(1, 0, 0, 0), Site, new FakeSite(Feed("9.0.0.0", advertised), served));
        var update = await checker.CheckAsync();
        Assert.NotNull(update);
        await Assert.ThrowsAsync<InvalidDataException>(() => checker.DownloadAsync(update!));
    }
}
