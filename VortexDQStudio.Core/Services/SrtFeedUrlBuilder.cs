using VortexDQStudio.Models;

namespace VortexDQStudio.Services;

public static class SrtFeedUrlBuilder
{
    private const string ReadTokenService = "VortexDQ Studio Media Read Tokens";
    private const string LegacyPassphraseService = "VortexDQ Studio SRT Feeds";

    public static string? ExtractLegacyPassphrase(CreatorConfiguration creator)
    {
        ArgumentNullException.ThrowIfNull(creator);
        if (!Uri.TryCreate(creator.SrtUrl.Trim(), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var query = new List<string>();
        string? passphrase = null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = DecodeQueryComponent(parts[0]);
            if (string.Equals(key, "passphrase", StringComparison.OrdinalIgnoreCase))
            {
                passphrase = parts.Length == 2 ? DecodeQueryComponent(parts[1]) : "";
            }
            else
            {
                query.Add(pair);
            }
        }

        if (passphrase is null)
        {
            return null;
        }

        creator.SrtUrl = new UriBuilder(uri) { Query = string.Join("&", query) }.Uri.AbsoluteUri;
        return passphrase;
    }

    public static string BuildCallerReadUrl(
        CreatorConfiguration creator,
        Func<string, string, string?> getCredential)
    {
        ArgumentNullException.ThrowIfNull(creator);
        ArgumentNullException.ThrowIfNull(getCredential);
        creator.Validate();

        if (!Uri.TryCreate(creator.SrtUrl.Trim(), UriKind.Absolute, out var uri))
        {
            throw new InvalidDataException($"Creator '{creator.Name}' does not have a valid SRT feed URL.");
        }

        var query = new List<string>();
        var hasMode = false;
        var streamId = "";
        var passphrase = "";
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = DecodeQueryComponent(parts[0]);
            var value = parts.Length == 2 ? DecodeQueryComponent(parts[1]) : "";
            switch (key.ToLowerInvariant())
            {
                case "mode":
                    hasMode = true;
                    query.Add(pair);
                    break;
                case "streamid":
                    streamId = value;
                    break;
                case "passphrase":
                    passphrase = value;
                    break;
                default:
                    query.Add(pair);
                    break;
            }
        }

        if (streamId.Length > 0)
        {
            var parts = streamId.Split(':');
            var token = getCredential(ReadTokenService, creator.Name);
            if (parts.Length != 3 || parts[0] != "read" || parts[2] != "any")
            {
                throw new InvalidDataException($"Creator '{creator.Name}' has an invalid read stream ID.");
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                throw new InvalidOperationException(
                    $"A read token for {creator.Name} is missing. Add it under Stream Sources.");
            }

            query.Add(EncodeQueryPair("streamid", $"read:{parts[1]}:any:{token}"));
        }

        if (streamId.Length == 0)
        {
            var savedPassphrase = getCredential(LegacyPassphraseService, creator.Name);
            var effectivePassphrase = string.IsNullOrWhiteSpace(savedPassphrase) ? passphrase : savedPassphrase;
            if (effectivePassphrase.Length > 0)
            {
                if (effectivePassphrase.Length is < 10 or > 79)
                {
                    throw new InvalidDataException($"Creator '{creator.Name}' has an invalid SRT passphrase.");
                }

                query.Add(EncodeQueryPair("passphrase", effectivePassphrase));
            }
        }

        if (!hasMode)
        {
            query.Add("mode=caller");
        }

        var builder = new UriBuilder(uri) { Query = string.Join("&", query) };
        return builder.Uri.AbsoluteUri;
    }

    private static string DecodeQueryComponent(string value) =>
        Uri.UnescapeDataString(value.Replace('+', ' '));

    private static string EncodeQueryPair(string key, string value) =>
        $"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}";
}
