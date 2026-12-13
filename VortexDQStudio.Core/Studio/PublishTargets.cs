using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using VortexDQStudio.Services;

namespace VortexDQStudio.Studio;

/// <summary>Builds the publish URLs that outputs connect to. Results contain secrets: never log them.</summary>
public static partial class PublishTargets
{
    /// <summary>SRT caller URL for a MediaMTX publish token.</summary>
    public static string BuildSrtUrl(string host, int port, string streamName, string token, int latencyMilliseconds = 120)
    {
        var trimmed = host.Trim().Trim('[', ']');
        if (trimmed.Length == 0 || Uri.CheckHostName(trimmed) == UriHostNameType.Unknown)
        {
            throw new ArgumentException("The media server host must be a hostname or IP address.", nameof(host));
        }

        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "The media server port must be between 1 and 65535.");
        }

        if (!StreamName().IsMatch(streamName))
        {
            throw new ArgumentException("Stream names must contain 1–64 letters, numbers, underscores, or hyphens.", nameof(streamName));
        }

        if (string.IsNullOrWhiteSpace(token) || token.Length < 16)
        {
            throw new ArgumentException("The publish token is missing or too short.", nameof(token));
        }

        if (latencyMilliseconds is < 20 or > 8000)
        {
            throw new ArgumentOutOfRangeException(nameof(latencyMilliseconds), "SRT latency must be between 20 and 8000 ms.");
        }

        var formattedHost = IPAddress.TryParse(trimmed, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{trimmed}]"
            : trimmed;
        var streamId = Uri.EscapeDataString($"publish:{streamName}:any:{token}");
        var latency = (latencyMilliseconds * 1000).ToString(CultureInfo.InvariantCulture);
        return $"srt://{formattedHost}:{port}?mode=caller&latency={latency}&streamid={streamId}";
    }

    /// <summary>RTMP/RTMPS URL from a server URL and stream key (or a complete publish URL with an empty key).</summary>
    public static string BuildRtmpUrl(string protocol, string serverUrl, string streamKey)
    {
        FfmpegService.ValidateDirectDestination(protocol, serverUrl, streamKey);
        return string.IsNullOrWhiteSpace(streamKey)
            ? serverUrl.Trim()
            : $"{serverUrl.Trim().TrimEnd('/')}/{Uri.EscapeDataString(streamKey.Trim())}";
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex StreamName();
}
