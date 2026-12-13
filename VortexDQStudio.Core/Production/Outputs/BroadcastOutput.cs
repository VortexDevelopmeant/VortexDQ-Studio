using System.Diagnostics;
using VortexDQStudio.Production.Transport;

namespace VortexDQStudio.Production.Outputs;

/// <summary>One publishing destination. The URL contains the stream key and is never shown.</summary>
public sealed record BroadcastTarget(string Id, string Name, string Protocol, string PublishUrl, string Platform = "custom")
{
    public override string ToString() => $"{Name} ({Protocol.ToUpperInvariant()})";
}

/// <summary>Turns FFmpeg's diagnostics about a failed publish into a sentence a creator can act on.</summary>
public static class PublishFailureClassifier
{
    public enum Category
    {
        Network,
        Address,
        Authorization,
        Tls,
        Unknown,
    }

    public static (Category Category, string Message) Classify(string diagnostics, string destinationName, TimeSpan runTime, int consecutiveFailures)
    {
        var text = diagnostics ?? "";
        bool Has(params string[] values) => values.Any(value => text.Contains(value, StringComparison.OrdinalIgnoreCase));

        if (Has("NetStream.Publish.BadName", "Authentication", "Unauthorized", "Forbidden", "401", "403", "connection rejected", "Publish.Rejected", "BadAuth"))
        {
            return (Category.Authorization,
                $"{destinationName} rejected the stream. The stream key or publish token is wrong, expired, or the stream is not set up in the platform's dashboard.");
        }

        if (Has("Failed to resolve", "getaddrinfo", "No such host", "Name or service not known", "host not found"))
        {
            return (Category.Address, $"{destinationName}: the server address could not be found. Check the server URL and your internet connection.");
        }

        if (Has("Connection refused"))
        {
            return (Category.Network, $"{destinationName} refused the connection. Check the server address and port.");
        }

        if (Has("certificate", "TLS handshake", "tls:", "SSL", "GnuTLS", "schannel") && !Has("Cannot read RTMP handshake"))
        {
            return (Category.Tls, $"{destinationName}: the secure (RTMPS) connection could not be established. Check the server URL, or try the platform's RTMP address.");
        }

        if (Has("Cannot read RTMP handshake", "timed out", "Network is unreachable", "Connection reset", "Broken pipe", "Input/output error", "End of file", "Error writing trailer", "Error number -10054", "Error number -10053"))
        {
            // A destination that drops the connection right after it opens, again and again,
            // is almost always refusing the key rather than having network trouble.
            if (runTime < TimeSpan.FromSeconds(8) && consecutiveFailures >= 3)
            {
                return (Category.Authorization,
                    $"{destinationName} keeps closing the connection right after it opens. This usually means the stream key is wrong or the stream is not ready in the platform's dashboard.");
            }

            return (Category.Network, $"Lost the connection to {destinationName}.");
        }

        var last = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return (Category.Unknown, $"{destinationName} stopped unexpectedly." + (last is null ? "" : $" FFmpeg reported: {last}"));
    }
}

/// <summary>
/// Sends the program to one platform. Every destination has its own process, queue and
/// reconnect loop, so stopping or losing one never affects the others or the recording.
/// </summary>
public sealed class BroadcastOutput : ProgramOutput
{
    private readonly BroadcastTarget _target;
    private readonly int _bitrateKbps;

    public BroadcastOutput(BroadcastTarget target, int bitrateKbps, ProgramBus bus, string executable, SecretRedactor redactor)
        : base(target.Id, target.Name, OutputKind.Broadcast, bus, executable, redactor)
    {
        if (target.Protocol is not ("rtmp" or "rtmps" or "srt"))
        {
            throw new ArgumentException("Choose an RTMP, RTMPS or SRT destination.", nameof(target));
        }

        if (!Uri.TryCreate(target.PublishUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, target.Protocol, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"The publish URL for {target.Name} is not a valid {target.Protocol.ToUpperInvariant()} URL.", nameof(target));
        }

        _target = target;
        _bitrateKbps = bitrateKbps;
        redactor.Register(target.PublishUrl);
        foreach (var segment in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1))
        {
            // Everything after the application name (for example "live2/<key>") is secret.
            redactor.Register(Uri.UnescapeDataString(segment));
        }

        redactor.Register(uri.Query.TrimStart('?'));
    }

    public BroadcastTarget Target => _target;

    protected override ProgramBusSubscriberOptions SubscriberOptions => new(
        Name,
        // About six seconds of program before a slow network starts dropping to keyframes.
        MaxQueuedBytes: Math.Max(16L << 20, (long)_bitrateKbps * 1000 / 8 * 6),
        StartFromCachedKeyframe: true);

    protected override string LiveDetail => $"Live on {Name}.";

    protected override string StoppedDetail => $"Stopped sending to {Name}.";

    protected override string StoppingDetail => $"Ending the stream to {Name}.";

    protected override ProcessStartInfo BuildStartInfo(int attempt)
    {
        var startInfo = CreateRemuxStartInfo(Executable);
        if (_target.Protocol == "srt")
        {
            Add(startInfo, "-f", "mpegts", "-mpegts_flags", "+resend_headers", _target.PublishUrl);
        }
        else
        {
            Add(startInfo, "-f", "flv", "-flvflags", "no_duration_filesize", _target.PublishUrl);
        }

        return startInfo;
    }

    protected override TimeSpan? RetryDelay(int consecutiveFailures, TimeSpan runTime, string diagnostics, out string detail)
    {
        var (category, message) = PublishFailureClassifier.Classify(diagnostics, Name, runTime, consecutiveFailures);
        detail = message;
        if (category == PublishFailureClassifier.Category.Authorization && consecutiveFailures >= 3)
        {
            // Retrying a rejected key forever can get an account rate-limited; stop and say why.
            return null;
        }

        if (category is PublishFailureClassifier.Category.Address or PublishFailureClassifier.Category.Tls && consecutiveFailures >= 5)
        {
            return null;
        }

        var seconds = Math.Min(30, 2 * Math.Pow(2, Math.Max(0, consecutiveFailures - 1)));
        return TimeSpan.FromSeconds(seconds);
    }
}
