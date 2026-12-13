using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VortexDQStudio.Updates;

/// <summary>A newer release the download site offers.</summary>
public sealed record StudioUpdate(Version Version, string Notes, Uri Installer, long Size, string Sha256);

/// <summary>
/// Checks the VortexDQ download site's <c>latest.json</c> for a newer installer, downloads it
/// (verifying the size and SHA-256 the feed advertises) and launches it. The installer upgrades in
/// place and keeps user data. This matches the simple feed the server's <c>publish.sh</c> writes
/// (<c>available</c>, <c>version</c>, <c>file</c>, <c>size_bytes</c>, <c>sha256</c>, <c>notes</c>);
/// it is unsigned, so the download is trusted only as far as HTTPS plus the advertised hash.
/// </summary>
public sealed class StudioUpdateChecker : IDisposable
{
    /// <summary>The project download page; the feed is <c>download/latest.json</c> under it.</summary>
    public const string DefaultSite = "https://vortexdq.com/projects/studio/";
    private const long MaxFeedBytes = 64 * 1024;
    private const long MaxInstallerBytes = 1024L * 1024 * 1024; // 1 GB ceiling

    private readonly Uri _feed;
    private readonly Uri _downloadBase;
    private readonly Version _current;
    private readonly HttpClient _http;

    public StudioUpdateChecker(Version current, Uri? site = null, HttpMessageHandler? handler = null)
    {
        _current = Normalize(current);
        var baseUri = site ?? new Uri(DefaultSite);
        if (!baseUri.IsAbsoluteUri || !(baseUri.Scheme == Uri.UriSchemeHttps || baseUri.IsLoopback))
        {
            throw new ArgumentException("The update site must be an HTTPS address.", nameof(site));
        }

        _downloadBase = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/download/");
        _feed = new Uri(_downloadBase, "latest.json");
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(30);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VortexDQStudio", _current.ToString()));
    }

    public Version CurrentVersion => _current;

    /// <summary>Returns the newer release the site offers, or null when this version is current.</summary>
    public async Task<StudioUpdate?> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _feed);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxFeedBytes)
        {
            throw new InvalidDataException("The update information is unexpectedly large.");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var feed = JsonSerializer.Deserialize<Feed>(json) ?? throw new InvalidDataException("The update information could not be read.");
        if (feed.Available != true || string.IsNullOrWhiteSpace(feed.Version) || string.IsNullOrWhiteSpace(feed.File))
        {
            return null;
        }

        if (!TryParseVersion(feed.Version, out var version) || version <= _current)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(feed.Sha256) || feed.Sha256.Length != 64 || !feed.Sha256.All(Uri.IsHexDigit))
        {
            throw new InvalidDataException("The update is missing a valid checksum and was ignored.");
        }

        // The installer must come from the same download folder: never follow the feed to another host.
        var installer = new Uri(_downloadBase, feed.File);
        if (installer.Host != _downloadBase.Host || !installer.AbsolutePath.StartsWith(_downloadBase.AbsolutePath, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The update points outside the VortexDQ download folder and was ignored.");
        }

        var size = feed.SizeBytes ?? 0;
        if (size is <= 0 or > MaxInstallerBytes)
        {
            throw new InvalidDataException("The update has an invalid size and was ignored.");
        }

        return new StudioUpdate(version, (feed.Notes ?? "").Trim(), installer, size, feed.Sha256.ToLowerInvariant());
    }

    /// <summary>Downloads the installer to a temp file and verifies its size and SHA-256. Returns the path.</summary>
    public async Task<string> DownloadAsync(StudioUpdate update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var directory = Path.Combine(Path.GetTempPath(), "VortexDQ-Update");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Path.GetFileName(update.Installer.AbsolutePath));

        using (var response = await _http.GetAsync(update.Installer, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > update.Size)
                {
                    throw new InvalidDataException("The update download is larger than expected and was stopped.");
                }

                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                progress?.Report((double)total / update.Size);
            }

            if (total != update.Size)
            {
                throw new InvalidDataException("The update download was incomplete.");
            }
        }

        string hash;
        await using (var file = File.OpenRead(path))
        {
            hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
        }

        if (!string.Equals(hash, update.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(path);
            throw new InvalidDataException("The downloaded update did not match its checksum and was discarded.");
        }

        return path;
    }

    /// <summary>
    /// Launches the downloaded installer and returns. The installer closes this running copy and
    /// upgrades in place, so the caller should exit the app shortly after.
    /// </summary>
    public static void LaunchInstaller(string installerPath) =>
        Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true })?.Dispose();

    public void Dispose() => _http.Dispose();

    internal static bool TryParseVersion(string value, out Version version)
    {
        if (Version.TryParse(value.Trim(), out var parsed))
        {
            version = Normalize(parsed);
            return true;
        }

        version = new Version(0, 0);
        return false;
    }

    private static Version Normalize(Version version) => new(
        Math.Max(0, version.Major),
        Math.Max(0, version.Minor),
        Math.Max(0, version.Build),
        Math.Max(0, version.Revision));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record Feed(
        [property: JsonPropertyName("available")] bool? Available,
        [property: JsonPropertyName("version")] string? Version,
        [property: JsonPropertyName("file")] string? File,
        [property: JsonPropertyName("size_bytes")] long? SizeBytes,
        [property: JsonPropertyName("sha256")] string? Sha256,
        [property: JsonPropertyName("notes")] string? Notes);
}
