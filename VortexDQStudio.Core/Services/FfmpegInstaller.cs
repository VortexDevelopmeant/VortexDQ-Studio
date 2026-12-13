using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace VortexDQStudio.Services;

/// <summary>
/// Makes FFmpeg available without any manual setup. The Windows installer downloads and unpacks
/// the same pinned build during installation; this is the fallback the app runs on first launch
/// if FFmpeg is still missing (for example when there was no internet during installation). The
/// download is pinned to one version and verified against a known SHA-256, so a corrupted or
/// substituted file is rejected and never unpacked.
/// </summary>
public static class FfmpegInstaller
{
    /// <summary>The pinned FFmpeg build. Keep this in step with the installer script (Installer\VortexDQStudio.iss).</summary>
    public const string Version = "9.1";
    public const string DownloadUrl = "https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip";
    public const string Sha256 = "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd";
    public const long DownloadSize = 119467219;

    /// <summary>True when FFmpeg is already available (bundled, downloaded, on PATH or via WinGet).</summary>
    public static bool IsAvailable => FfmpegService.FindExecutable() is not null;

    /// <summary>
    /// Ensures FFmpeg is available, downloading the pinned build into the app's local-data folder
    /// if it is not. Returns the path to ffmpeg.exe. Safe to call when FFmpeg already exists: it
    /// does nothing and returns at once.
    /// </summary>
    public static async Task<string> EnsureAsync(
        IProgress<double>? progress = null,
        HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        if (FfmpegService.FindExecutable() is { } existing)
        {
            return existing;
        }

        var target = FfmpegService.LocalFfmpegDirectory;
        Directory.CreateDirectory(Path.GetDirectoryName(target.TrimEnd(Path.DirectorySeparatorChar))!);
        var download = target + ".download.zip";
        var partial = target + ".partial";

        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromMinutes(30);
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VortexDQStudio", Version));

        try
        {
            using (var response = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var file = new FileStream(download, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > DownloadSize)
                    {
                        throw new InvalidDataException("The FFmpeg download is larger than expected and was stopped.");
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress?.Report((double)total / DownloadSize);
                }

                if (total != DownloadSize)
                {
                    throw new InvalidDataException($"The FFmpeg download is {total} bytes, but {DownloadSize} were expected.");
                }
            }

            string hash;
            await using (var file = File.OpenRead(download))
            {
                hash = Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            }

            if (!string.Equals(hash, Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The FFmpeg download did not match its known checksum and was discarded.");
            }

            if (Directory.Exists(partial))
            {
                Directory.Delete(partial, recursive: true);
            }

            ZipFile.ExtractToDirectory(download, partial);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.Move(partial, target);
            return FfmpegService.FindBundledExecutable()
                ?? throw new InvalidDataException("FFmpeg was downloaded but ffmpeg.exe could not be found in it.");
        }
        finally
        {
            TryDelete(download);
            TryDeleteDirectory(partial);
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string directory)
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
}
