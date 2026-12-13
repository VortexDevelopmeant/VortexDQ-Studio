using System.Text.RegularExpressions;

namespace VortexDQStudio.Production.Outputs;

/// <summary>
/// Removes stream keys, tokens and publish URLs from anything that may be shown or logged.
/// Exact secrets are registered by the outputs that use them; URL patterns are a second line
/// of defence for values that were never registered.
/// </summary>
public sealed partial class SecretRedactor
{
    private readonly object _sync = new();
    private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);
    private string[] _ordered = [];

    public void Register(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 4)
        {
            return;
        }

        lock (_sync)
        {
            if (_secrets.Add(secret))
            {
                var escaped = Uri.EscapeDataString(secret);
                if (!string.Equals(escaped, secret, StringComparison.Ordinal))
                {
                    _secrets.Add(escaped);
                }

                _ordered = _secrets.OrderByDescending(value => value.Length).ToArray();
            }
        }
    }

    public string Redact(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string[] secrets;
        lock (_sync)
        {
            secrets = _ordered;
        }

        foreach (var secret in secrets)
        {
            text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }

        text = MediaUrl().Replace(text, match => $"{match.Groups["scheme"].Value}://{match.Groups["host"].Value}/[redacted]");
        text = SecretParameter().Replace(text, "${name}=[redacted]");
        return text;
    }

    [GeneratedRegex(@"(?<scheme>srt|rtmps?|rist|udp|tcp)://(?<host>[^/\s'""<>?:]+(:\d+)?)[^\s'""<>]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MediaUrl();

    [GeneratedRegex(@"(?<name>streamid|passphrase|token|key|access_token|refresh_token|client_secret|password)=[^&\s'""<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretParameter();
}
