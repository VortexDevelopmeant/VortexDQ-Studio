using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VortexDQStudio.Updates;

/// <summary>A downloaded, verified and unpacked update waiting for the app to restart.</summary>
public sealed record StagedUpdate(Version Version, string Directory, string ApplicationDirectory, string Notes)
{
    public string Executable => Path.Combine(ApplicationDirectory, UpdateInstaller.ExecutableName);
}

/// <summary>
/// Checks the publisher's update feed, downloads a newer release, verifies it against the signed
/// feed (size and SHA-256) and unpacks it next to the other staged updates. Nothing here touches
/// the installed app: <see cref="UpdateInstaller"/> does that after the app has exited.
/// </summary>
public sealed class UpdateService : IDisposable
{
    private const string ReadyFile = "ready.json";
    private readonly byte[] _publicKey;
    private readonly HttpClient _http;

    public UpdateService(Uri feed, byte[] publicKey, Version current, string runtime, string stagingRoot, HttpMessageHandler? handler = null)
    {
        Feed = RequireSecure(new Uri(feed.OriginalString.Replace("{runtime}", runtime, StringComparison.OrdinalIgnoreCase)), "update feed");
        _publicKey = UpdateFeed.ParsePublicKey(Convert.ToBase64String(publicKey));
        Current = UpdateFeed.Normalize(current);
        Runtime = runtime;
        StagingRoot = Path.GetFullPath(stagingRoot);
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromMinutes(30);
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VortexDQStudio", Current.ToString()));
    }

    public Uri Feed { get; }

    public Version Current { get; }

    public string Runtime { get; }

    public string StagingRoot { get; }

    /// <summary>The runtime identifier of this process, as release packages name it (win-x64, win-arm64, win-x86).</summary>
    public static string CurrentRuntime => "win-" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    /// <summary>Returns the newer release the feed offers, or null when this version is current.</summary>
    public async Task<UpdateRelease?> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Feed);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"The update server answered {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
        }

        if (response.Content.Headers.ContentLength > UpdateFeed.MaximumFeedBytes)
        {
            throw new InvalidDataException("The update feed is too large.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        await CopyLimitedAsync(stream, buffer, UpdateFeed.MaximumFeedBytes, null, 0, cancellationToken).ConfigureAwait(false);
        var release = UpdateFeed.Read(buffer.ToArray(), _publicKey, Runtime);
        return release.ParsedVersion > Current ? release : null;
    }

    /// <summary>
    /// Downloads the release, checks its size and SHA-256 against the signed feed and unpacks it.
    /// Anything that does not match is deleted and reported; nothing is unpacked from it.
    /// </summary>
    public async Task<StagedUpdate> DownloadAsync(UpdateRelease release, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var version = release.ParsedVersion;
        if (version <= Current)
        {
            throw new InvalidOperationException($"Version {version} is not newer than the installed {Current}.");
        }

        if (FindStaged() is { } existing && existing.Version == version)
        {
            return existing;
        }

        var package = RequireSecure(new Uri(Feed, release.Package), "update package");
        var directory = Path.Combine(StagingRoot, version.ToString());
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        Directory.CreateDirectory(directory);
        var archive = Path.Combine(directory, "package.zip");
        try
        {
            using (var response = await _http.GetAsync(package, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw new HttpRequestException($"The update server answered {(int)response.StatusCode} {response.ReasonPhrase} for the package.", null, response.StatusCode);
                }

                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var file = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var written = await CopyLimitedAsync(source, file, release.Size, progress, release.Size, cancellationToken).ConfigureAwait(false);
                if (written != release.Size)
                {
                    throw new InvalidDataException($"The update package is {written} bytes, but the signed feed says {release.Size}. It was not installed.");
                }
            }

            string hash;
            await using (var file = File.OpenRead(archive))
            {
                hash = UpdateFeed.Hex(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false));
            }

            if (!string.Equals(hash, release.Sha256, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The update package does not match the signed feed (SHA-256). It was not installed.");
            }

            var application = Path.Combine(directory, "app");
            Extract(archive, application + ".partial");
            Directory.Move(application + ".partial", application);
            File.Delete(archive);
            var staged = new StagedUpdate(version, directory, application, release.Notes);
            await File.WriteAllTextAsync(Path.Combine(directory, ReadyFile),
                JsonSerializer.Serialize(new ReadyMarker(release.Version, release.Sha256, release.Notes)), cancellationToken).ConfigureAwait(false);
            return staged;
        }
        catch
        {
            TryDelete(directory);
            throw;
        }
    }

    /// <summary>The newest verified update staged earlier that is newer than this version, if any.</summary>
    public StagedUpdate? FindStaged()
    {
        if (!Directory.Exists(StagingRoot))
        {
            return null;
        }

        StagedUpdate? best = null;
        foreach (var directory in Directory.EnumerateDirectories(StagingRoot))
        {
            var marker = Path.Combine(directory, ReadyFile);
            var application = Path.Combine(directory, "app");
            if (!File.Exists(marker) || !File.Exists(Path.Combine(application, UpdateInstaller.ExecutableName)))
            {
                continue;
            }

            try
            {
                var ready = JsonSerializer.Deserialize<ReadyMarker>(File.ReadAllText(marker));
                if (ready is null)
                {
                    continue;
                }

                var version = UpdateFeed.ParseVersion(ready.Version);
                if (version > Current && (best is null || version > best.Version)
                    && string.Equals(Path.GetFileName(directory), version.ToString(), StringComparison.Ordinal))
                {
                    best = new StagedUpdate(version, directory, application, ready.Notes ?? "");
                }
            }
            catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
            }
        }

        return best;
    }

    /// <summary>The message the installer left when it could not install a staged version, if any.</summary>
    public string? LastInstallFailure()
    {
        var staged = FindStaged();
        var file = staged is null ? null : Path.Combine(staged.Directory, UpdateInstaller.FailedFile);
        try
        {
            return file is not null && File.Exists(file) ? File.ReadAllText(file).Trim() : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Deletes staged versions that are not newer than this one (installed or skipped).</summary>
    public void RemoveOldStaging()
    {
        if (!Directory.Exists(StagingRoot))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(StagingRoot))
        {
            if (!System.Version.TryParse(Path.GetFileName(directory), out var version) || UpdateFeed.Normalize(version) <= Current)
            {
                TryDelete(directory);
            }
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>HTTPS only; plain HTTP is accepted for a test server on this computer.</summary>
    public static Uri RequireSecure(Uri uri, string what)
    {
        if (!uri.IsAbsoluteUri
            || uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidDataException($"The {what} must be an HTTPS address (HTTP only for a test server on this computer).");
        }

        return uri;
    }

    private static void Extract(string archive, string destination)
    {
        if (Directory.Exists(destination))
        {
            Directory.Delete(destination, recursive: true);
        }

        Directory.CreateDirectory(destination);
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 50_000)
        {
            throw new InvalidDataException("The update package has too many files.");
        }

        long total = 0;
        foreach (var entry in zip.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The update package contains a path outside the app folder ({entry.FullName}). It was not installed.");
            }

            total += entry.Length;
            if (total > 4 * UpdateFeed.MaximumPackageBytes)
            {
                throw new InvalidDataException("The update package unpacks to more than 8 GB.");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
        }

        if (!File.Exists(Path.Combine(destination, UpdateInstaller.ExecutableName)))
        {
            throw new InvalidDataException($"The update package has no {UpdateInstaller.ExecutableName} at its top level. It was not installed.");
        }
    }

    private static async Task<long> CopyLimitedAsync(Stream source, Stream destination, long limit, IProgress<double>? progress, long expected, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > limit)
            {
                throw new InvalidDataException("The download is larger than the signed feed allows. It was stopped.");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (expected > 0)
            {
                progress?.Report((double)total / expected);
            }
        }

        return total;
    }

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record ReadyMarker(
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("sha256")] string Sha256,
        [property: JsonPropertyName("notes")] string? Notes);
}
