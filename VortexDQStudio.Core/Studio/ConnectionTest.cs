using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using VortexDQStudio.Accounts;
using VortexDQStudio.Services;

namespace VortexDQStudio.Studio;

/// <summary>One step of the guest connection test.</summary>
public sealed record ConnectionCheck(string Name, bool Passed, string Detail, string? Fix = null);

/// <summary>
/// Settings › Quick fixes: walks the path a guest's camera takes (name lookup, account,
/// media credentials, an actual SRT test stream) and says which link is broken and what to do.
/// </summary>
public static class ConnectionTest
{
    public const string DefaultSrtHost = "srt.vortexdq.com";

    /// <summary>True for addresses in Cloudflare's proxy ranges: SRT (UDP) never gets through them.</summary>
    public static bool IsCloudflareProxy(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return (bytes[0] == 104 && bytes[1] >= 16 && bytes[1] <= 31)      // 104.16.0.0/12
                || (bytes[0] == 172 && bytes[1] >= 64 && bytes[1] <= 71)      // 172.64.0.0/13
                || (bytes[0] == 188 && bytes[1] == 114 && bytes[2] >= 96 && bytes[2] <= 111) // 188.114.96.0/20
                || (bytes[0] == 162 && bytes[1] == 158);                      // 162.158.0.0/15
        }

        return bytes.Length == 16 && bytes[0] == 0x26 && bytes[1] == 0x06 && bytes[2] == 0x47 && bytes[3] == 0x00; // 2606:4700::/32
    }

    public static async Task<ConnectionCheck> CheckNameAsync(string host, CancellationToken cancellationToken = default)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                return new(Label(host), false, "The name did not resolve to any address.", "Flush the DNS cache below, then run the test again.");
            }

            var list = string.Join(", ", addresses.Select(address => address.ToString()));
            return addresses.Any(IsCloudflareProxy)
                ? new(Label(host), false, $"Resolves to {list}: that is Cloudflare's proxy, which does not carry SRT.",
                    "Your computer remembers an old address. Select Flush DNS cache below (or restart the PC), then test again.")
                : new(Label(host), true, $"Resolves to {list}.");
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            return new(Label(host), false, $"The name could not be looked up: {exception.Message}", "Check your internet connection, then flush the DNS cache and test again.");
        }
    }

    /// <summary>
    /// Sends a 4-second test pattern to the media server with a real publish credential.
    /// Passing means camera traffic from this computer reaches the server.
    /// </summary>
    public static async Task<ConnectionCheck> CheckSrtPublishAsync(
        Func<CancellationToken, Task<MediaCredentials>> getCredentials,
        string? ffmpegExecutable = null,
        CancellationToken cancellationToken = default)
    {
        const string name = "Test stream to the media server";
        MediaCredentials media;
        try
        {
            media = await getCredentials(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new("Media credentials", false, $"The VortexDQ service did not give out a test pass: {exception.Message}",
                "Sign in again under Settings › Accounts, then test again.");
        }

        var credential = media.Credentials.FirstOrDefault(entry => entry.Action == "publish");
        if (credential is null)
        {
            return new("Media credentials", false, "The VortexDQ service returned no publish pass.", "Sign in again under Settings › Accounts.");
        }

        var executable = ffmpegExecutable ?? FfmpegService.FindExecutable();
        if (executable is null)
        {
            return new(name, false, "FFmpeg is not installed yet.", "Restart the app so it can install FFmpeg.");
        }

        var url = PublishTargets.BuildSrtUrl(media.SrtHost, media.SrtPort, credential.Name, credential.Token, 500);
        var startInfo = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in new[]
        {
            "-hide_banner", "-nostdin", "-loglevel", "warning", "-re", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=30", "-t", "4",
            "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-g", "30", "-f", "mpegts", url,
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return new(name, false, "FFmpeg could not be started.", "Restart the app.");
        }

        var errors = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new(name, false, "The test stream hung.", "Your network may block outgoing UDP. Try another network (for example a phone hotspot).");
        }

        var diagnostics = GuestCameraPublisher.Redact(await errors.ConfigureAwait(false)).Trim();
        if (process.ExitCode == 0)
        {
            return new(name, true, $"4 seconds of video reached {media.SrtHost}:{media.SrtPort}.");
        }

        var explanation = GuestCameraPublisher.Explain(diagnostics, GuestShareKind.Screen);
        return new(name, false, $"{explanation} (FFmpeg: {LastLine(diagnostics)})",
            "If the name check above passed, something on this network blocks outgoing UDP port 8890 (router, firewall or antivirus). Allow it, or try another network.");
    }

    private static string Label(string host) => $"Name lookup for {host}";

    private static string LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() is { Length: > 0 } line ? line : "no message";
}
