using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VortexDQStudio.Updates;

/// <summary>One release as the update feed describes it. This is the signed part of the feed.</summary>
public sealed record UpdateRelease(
    [property: JsonPropertyName("app")] string App,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("runtime")] string Runtime,
    [property: JsonPropertyName("published_at")] DateTimeOffset PublishedAt,
    [property: JsonPropertyName("package")] string Package,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("notes")] string Notes)
{
    public const string AppId = "vortexdq-studio";

    [JsonIgnore]
    public Version ParsedVersion => UpdateFeed.ParseVersion(Version);
}

/// <summary>
/// The update feed the publisher puts on their own web server: the release JSON (base64) and an
/// ECDSA P-256 / SHA-256 signature over exactly those bytes. The app holds only the public key
/// (set at build time), so a changed feed or package on the server is refused, not installed.
/// </summary>
public static partial class UpdateFeed
{
    public const int Format = 1;
    public const int MaximumFeedBytes = 64 * 1024;
    public const long MaximumPackageBytes = 2L * 1024 * 1024 * 1024;

    private sealed record Envelope(
        [property: JsonPropertyName("format")] int Format,
        [property: JsonPropertyName("release")] string Release,
        [property: JsonPropertyName("signature")] string Signature);

    /// <summary>Signs a release with the publisher's private key and returns the feed file's text.</summary>
    public static string Create(UpdateRelease release, ECDsa signingKey)
    {
        Check(release);
        var payload = JsonSerializer.SerializeToUtf8Bytes(release);
        var signature = signingKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return JsonSerializer.Serialize(new Envelope(Format, Convert.ToBase64String(payload), Convert.ToBase64String(signature)),
            new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// Verifies the feed's signature with the build's public key, then checks that the release is
    /// for this app and this runtime. Throws <see cref="InvalidDataException"/> otherwise.
    /// </summary>
    public static UpdateRelease Read(ReadOnlySpan<byte> feed, byte[] publicKey, string runtime)
    {
        if (feed.Length is 0 or > MaximumFeedBytes)
        {
            throw new InvalidDataException("The update feed is empty or too large.");
        }

        Envelope? envelope;
        byte[] payload;
        byte[] signature;
        try
        {
            envelope = JsonSerializer.Deserialize<Envelope>(feed);
            if (envelope is null || envelope.Format != Format)
            {
                throw new InvalidDataException("The update feed has an unknown format.");
            }

            payload = Convert.FromBase64String(envelope.Release ?? "");
            signature = Convert.FromBase64String(envelope.Signature ?? "");
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            throw new InvalidDataException("The update feed is not valid.", exception);
        }

        using (var key = ImportPublicKey(publicKey))
        {
            if (!key.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            {
                throw new InvalidDataException("The update feed's signature is not valid for this build. Nothing was downloaded.");
            }
        }

        UpdateRelease? release;
        try
        {
            release = JsonSerializer.Deserialize<UpdateRelease>(payload);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The signed release description is not valid.", exception);
        }

        if (release is null)
        {
            throw new InvalidDataException("The signed release description is empty.");
        }

        Check(release);
        if (!string.Equals(release.Runtime, runtime, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"The update is for {release.Runtime}, but this computer needs {runtime}.");
        }

        return release;
    }

    /// <summary>Reads a base64 SubjectPublicKeyInfo and checks that it is an ECDSA P-256 key.</summary>
    public static byte[] ParsePublicKey(string base64)
    {
        try
        {
            var bytes = Convert.FromBase64String(base64.Trim());
            using var key = ImportPublicKey(bytes);
            return bytes;
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException("The update public key is not valid base64.", exception);
        }
    }

    public static string ExportPublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    /// <summary>Versions compare as four numbers, so 1.2 and 1.2.0.0 are the same version.</summary>
    public static Version ParseVersion(string value)
    {
        if (!System.Version.TryParse(value, out var version))
        {
            throw new InvalidDataException($"'{value}' is not a version number.");
        }

        return Normalize(version);
    }

    public static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private static ECDsa ImportPublicKey(byte[] publicKey)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportSubjectPublicKeyInfo(publicKey, out var read);
            if (read != publicKey.Length || key.KeySize != 256)
            {
                throw new InvalidDataException("The update public key must be an ECDSA P-256 key.");
            }

            return key;
        }
        catch (CryptographicException exception)
        {
            key.Dispose();
            throw new InvalidDataException("The update public key is not valid.", exception);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static void Check(UpdateRelease release)
    {
        if (!string.Equals(release.App, UpdateRelease.AppId, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The update feed is for a different app.");
        }

        _ = ParseVersion(release.Version ?? "");
        if (string.IsNullOrWhiteSpace(release.Runtime) || release.Runtime.Length > 32
            || string.IsNullOrWhiteSpace(release.Package) || release.Package.Length > 1024
            || release.Size is <= 0 or > MaximumPackageBytes
            || release.Sha256 is null || !Sha256Pattern().IsMatch(release.Sha256)
            || release.Notes is null || release.Notes.Length > 4000)
        {
            throw new InvalidDataException("The update feed describes its package incompletely.");
        }
    }

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Sha256Pattern();

    internal static string Hex(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();

    internal static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
