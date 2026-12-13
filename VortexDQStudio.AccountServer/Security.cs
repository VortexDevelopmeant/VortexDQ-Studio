using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VortexDQStudio.AccountServer;

/// <summary>PBKDF2-SHA256 password hashing with a per-password salt.</summary>
public static class PasswordHasher
{
    private const int Iterations = 600_000;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations))
        {
            return false;
        }

        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

/// <summary>Random secrets and their SHA-256 digests (only digests are stored).</summary>
public static class Secrets
{
    public static string NewToken(int bytes = 32) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>A six-digit code for email verification and password reset.</summary>
    public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("000000", System.Globalization.CultureInfo.InvariantCulture);

    public static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return Convert.FromBase64String(padded);
    }

    public static bool PkceMatches(string verifier, string challenge) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
            Encoding.ASCII.GetBytes(challenge));
}

/// <summary>Short-lived HS256 access tokens (JWT) for the desktop app.</summary>
public sealed class AccessTokens
{
    private readonly byte[] _key;
    private readonly string _issuer;
    private readonly TimeProvider _time;

    public AccessTokens(byte[] key, string issuer, TimeProvider time)
    {
        if (key.Length < 32)
        {
            throw new InvalidOperationException("The access-token signing key must be at least 32 bytes.");
        }

        _key = key;
        _issuer = issuer;
        _time = time;
    }

    public static TimeSpan Lifetime { get; } = TimeSpan.FromMinutes(15);

    public (string Token, DateTimeOffset ExpiresAt) Issue(string userId, string email)
    {
        var now = _time.GetUtcNow();
        var expires = now + Lifetime;
        var header = Secrets.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = Secrets.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = _issuer,
            ["sub"] = userId,
            ["email"] = email,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = expires.ToUnixTimeSeconds(),
        }));
        var signature = Secrets.Base64Url(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes($"{header}.{payload}")));
        return ($"{header}.{payload}.{signature}", expires);
    }

    /// <summary>Returns the user id of a valid, unexpired token from this issuer, or null.</summary>
    public string? Validate(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            return null;
        }

        var expected = HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));
        byte[] actual;
        try
        {
            actual = Secrets.FromBase64Url(parts[2]);
        }
        catch (FormatException)
        {
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(expected, actual))
        {
            return null;
        }

        using var payload = JsonDocument.Parse(Secrets.FromBase64Url(parts[1]));
        var root = payload.RootElement;
        return root.GetProperty("iss").GetString() == _issuer
            && root.GetProperty("exp").GetInt64() > _time.GetUtcNow().ToUnixTimeSeconds()
                ? root.GetProperty("sub").GetString()
                : null;
    }
}
