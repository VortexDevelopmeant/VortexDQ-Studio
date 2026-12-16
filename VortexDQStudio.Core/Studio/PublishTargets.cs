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

    /// <summary>
    /// Publish URL for a platform's server and stream key. Unlike <see cref="BuildRtmpUrl"/>, a
    /// key that carries its own query (Facebook: <c>FB-123?s_bl=1&amp;s_psm=1</c>, Twitch's
    /// <c>?bandwidthtest=true</c>) is kept as the platform gave it instead of being escaped.
    /// </summary>
    public static string BuildPlatformUrl(string serverUrl, string streamKey)
    {
        var server = (serverUrl ?? "").Trim();
        if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || uri.Scheme is not ("rtmp" or "rtmps"))
        {
            throw new ArgumentException("Enter the platform's RTMP or RTMPS server address.", nameof(serverUrl));
        }

        FfmpegService.ValidateDirectDestination(uri.Scheme, server, "placeholder");
        var key = (streamKey ?? "").Trim();
        if (key.Length is 0 or > 1024 || key.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)))
        {
            throw new ArgumentException("Paste the stream key from the platform's dashboard.", nameof(streamKey));
        }

        var queryStart = key.IndexOf('?', StringComparison.Ordinal);
        var path = queryStart < 0 ? key : key[..queryStart];
        var query = queryStart < 0 ? "" : key[queryStart..];
        if (path.Length == 0 || (query.Length > 0 && !KeyQuery().IsMatch(query)))
        {
            throw new ArgumentException("This stream key does not look right. Copy it again from the platform.", nameof(streamKey));
        }

        // Only characters that cannot appear in a URL path are encoded. A key that is already
        // URL-safe (including %XX sequences and "=") stays exactly as the platform gave it, so
        // saving the settings again never changes a key that worked.
        var escapedPath = string.Concat(path.Select(character => IsPathSafe(character) ? character.ToString() : Uri.EscapeDataString(character.ToString())));
        return ValidatePublishUrl($"{server.TrimEnd('/')}/{escapedPath}{query}");
    }

    /// <summary>
    /// Checks a complete RTMP(S) publish URL (server, app and key; the key may carry a query).
    /// Returns it trimmed. Never put the URL in an exception message: it contains the key.
    /// </summary>
    public static string ValidatePublishUrl(string publishUrl)
    {
        var url = (publishUrl ?? "").Trim();
        if (url.Length is 0 or > 3072
            || url.Any(character => char.IsControl(character) || char.IsWhiteSpace(character))
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("rtmp" or "rtmps")
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment)
            || uri.AbsolutePath.Trim('/').Length == 0)
        {
            throw new ArgumentException("Enter the complete RTMP(S) publish URL: server, app and stream key, e.g. rtmps://server/app/your-key.", nameof(publishUrl));
        }

        return url;
    }

    private static bool IsPathSafe(char character) =>
        char.IsAsciiLetterOrDigit(character) || "-._~%!$&'()*+,;=:@/".Contains(character);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex StreamName();

    [GeneratedRegex(@"^\?[A-Za-z0-9_.~%=&+-]{1,512}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyQuery();
}

/// <summary>A streaming platform the multistream list knows how to reach.</summary>
public sealed record StreamingPlatform(string Id, string Name, string ServerUrl, string KeyHelp)
{
    /// <summary>True when the platform hands each streamer their own server address (it must be pasted).</summary>
    public bool NeedsServerUrl => ServerUrl.Length == 0;
}

/// <summary>
/// Platforms for multistream: pick one and paste only the stream key. Server addresses are the
/// platforms' published global ingest endpoints (RTMPS where offered).
/// </summary>
public static class StreamingPlatforms
{
    public const string Custom = "custom";

    public static IReadOnlyList<StreamingPlatform> All { get; } =
    [
        new("youtube", "YouTube", "rtmps://a.rtmps.youtube.com/live2", "YouTube Studio › Go live › Stream › Stream key"),
        new("twitch", "Twitch", "rtmps://ingest.global-contribute.live-video.net/app", "Twitch › Creator Dashboard › Settings › Stream › Primary Stream key"),
        new("kick", "Kick", "rtmps://fa723fc1b171.global-contribute.live-video.net/app", "Kick › Creator Dashboard › Settings › Stream key"),
        new("facebook", "Facebook", "rtmps://live-api-s.facebook.com:443/rtmp", "Facebook › Live Producer › Streaming software › Stream key (paste all of it)"),
        new("trovo", "Trovo", "rtmp://livepush.trovo.live/live", "Trovo › Creator Studio › Stream settings › Stream key"),
        new("tiktok", "TikTok", "", "TikTok LIVE Studio or Live Center › Server URL and Stream key"),
        new("x", "X (Twitter)", "", "X Media Studio › Producer › Sources › RTMP URL and Stream key"),
        new(Custom, "Other (RTMP/RTMPS)", "", "Your platform's RTMP(S) server address and stream key"),
    ];

    public static StreamingPlatform Find(string? id) =>
        All.FirstOrDefault(platform => string.Equals(platform.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? All.First(platform => platform.Id == Custom);

    /// <summary>Publish URL for a platform. <paramref name="serverUrl"/> is used only when the platform has no fixed server (or overrides it when given).</summary>
    public static string BuildPublishUrl(string platformId, string? serverUrl, string streamKey)
    {
        var platform = Find(platformId);
        var server = string.IsNullOrWhiteSpace(serverUrl) ? platform.ServerUrl : serverUrl.Trim();
        if (server.Length == 0)
        {
            throw new ArgumentException($"{platform.Name} gives you a server URL together with the stream key. Paste both.", nameof(serverUrl));
        }

        return PublishTargets.BuildPlatformUrl(server, streamKey);
    }

    /// <summary>
    /// Splits a saved publish URL back into the server address and the stream key, so the
    /// settings can show "platform + key" again. The key is everything after the app path
    /// (for a known platform: after its server address).
    /// </summary>
    public static (string Server, string Key) Split(string? publishUrl, string platformId)
    {
        var url = (publishUrl ?? "").Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("rtmp" or "rtmps"))
        {
            return ("", "");
        }

        var platform = Find(platformId);
        if (!platform.NeedsServerUrl && url.StartsWith(platform.ServerUrl.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
        {
            return ("", url[(platform.ServerUrl.TrimEnd('/').Length + 1)..]);
        }

        // Server = scheme://host[:port]/<app>; the key is the rest of the path plus any query.
        var authority = uri.GetLeftPart(UriPartial.Authority);
        var rest = url[authority.Length..].TrimStart('/');
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        if (rest.Length == 0)
        {
            return (url, "");
        }

        // "rtmp://host/key" (no app path): the whole path is the key.
        return slash <= 0
            ? (authority, rest)
            : ($"{authority}/{rest[..slash]}", rest[(slash + 1)..]);
    }

    /// <summary>Best guess of the platform behind a saved publish URL (for destinations saved before platforms existed).</summary>
    public static string Detect(string? publishUrl)
    {
        if (!Uri.TryCreate(publishUrl, UriKind.Absolute, out var uri))
        {
            return Custom;
        }

        foreach (var platform in All.Where(platform => !platform.NeedsServerUrl))
        {
            if (Uri.TryCreate(platform.ServerUrl, UriKind.Absolute, out var known)
                && string.Equals(known.Host, uri.Host, StringComparison.OrdinalIgnoreCase))
            {
                return platform.Id;
            }
        }

        var host = uri.Host.ToLowerInvariant();
        return host.Contains("youtube", StringComparison.Ordinal) ? "youtube"
            : host.Contains("twitch", StringComparison.Ordinal) || host.EndsWith("contribute.live-video.net", StringComparison.Ordinal) ? "twitch"
            : host.Contains("facebook", StringComparison.Ordinal) ? "facebook"
            : host.Contains("tiktok", StringComparison.Ordinal) ? "tiktok"
            : Custom;
    }
}
