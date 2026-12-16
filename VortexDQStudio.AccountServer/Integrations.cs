using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VortexDQStudio.AccountServer;

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken);
}

/// <summary>Sends mail through the configured SMTP server (production).</summary>
public sealed class SmtpEmailSender(string host, int port, string from, string? user, string? password, bool enableSsl = true) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        using var client = new SmtpClient(host, port) { EnableSsl = enableSsl };
        if (!string.IsNullOrEmpty(user))
        {
            client.Credentials = new System.Net.NetworkCredential(user, password);
        }

        using var message = new MailMessage(from, to, subject, body);
        await client.SendMailAsync(message, cancellationToken);
    }
}

/// <summary>Writes mail to a folder instead of sending it. Only for development and tests.</summary>
public sealed class OutboxEmailSender(string folder) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string body, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, $"To: {to}\nSubject: {subject}\n\n{body}\n", cancellationToken);
    }
}

public sealed record GoogleOptions(
    string ClientId,
    string ClientSecret,
    string PublicBaseUrl,
    string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth",
    string TokenEndpoint = "https://oauth2.googleapis.com/token",
    string JwksUri = "https://www.googleapis.com/oauth2/v3/certs")
{
    public string CallbackUrl => $"{PublicBaseUrl.TrimEnd('/')}/v1/oauth/google/callback";
}

public sealed record GoogleIdentity(string Subject, string Email, bool EmailVerified, string? Name);

/// <summary>
/// Google sign-in done by the server: the client secret never leaves it. The server exchanges
/// the authorization code and validates the ID token signature (RS256 against Google's keys),
/// issuer, audience and expiry before trusting the identity.
/// </summary>
public sealed class GoogleSignIn(GoogleOptions options, HttpClient http, TimeProvider time)
{
    private readonly SemaphoreSlim _keysLock = new(1, 1);
    private Dictionary<string, RSAParameters> _keys = new(StringComparer.Ordinal);
    private DateTimeOffset _keysFetched;

    public GoogleOptions Options => options;

    public string AuthorizationUrl(string state) =>
        $"{options.AuthorizationEndpoint}?response_type=code&scope={Uri.EscapeDataString("openid email profile")}"
        + $"&client_id={Uri.EscapeDataString(options.ClientId)}&redirect_uri={Uri.EscapeDataString(options.CallbackUrl)}"
        + $"&state={Uri.EscapeDataString(state)}&prompt=select_account";

    public async Task<GoogleIdentity> ExchangeAsync(string code, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsync(options.TokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code,
            ["client_id"] = options.ClientId,
            ["client_secret"] = options.ClientSecret,
            ["redirect_uri"] = options.CallbackUrl,
            ["grant_type"] = "authorization_code",
        }), cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException("Google did not accept the sign-in.");
        }

        using var document = JsonDocument.Parse(json);
        var idToken = document.RootElement.GetProperty("id_token").GetString()
            ?? throw new InvalidOperationException("Google returned no identity.");
        return await ValidateIdTokenAsync(idToken, cancellationToken);
    }

    public async Task<GoogleIdentity> ValidateIdTokenAsync(string idToken, CancellationToken cancellationToken)
    {
        var parts = idToken.Split('.');
        if (parts.Length != 3)
        {
            throw new InvalidOperationException("The Google identity token is malformed.");
        }

        using var header = JsonDocument.Parse(Secrets.FromBase64Url(parts[0]));
        if (header.RootElement.GetProperty("alg").GetString() != "RS256")
        {
            throw new InvalidOperationException("Unexpected Google token algorithm.");
        }

        var keyId = header.RootElement.GetProperty("kid").GetString() ?? "";
        var key = await GetKeyAsync(keyId, cancellationToken);
        using var rsa = RSA.Create(key);
        if (!rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Secrets.FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            throw new InvalidOperationException("The Google identity token signature is invalid.");
        }

        using var payload = JsonDocument.Parse(Secrets.FromBase64Url(parts[1]));
        var root = payload.RootElement;
        var issuer = root.GetProperty("iss").GetString();
        var audience = root.GetProperty("aud").GetString();
        var expires = root.GetProperty("exp").GetInt64();
        if (issuer is not ("https://accounts.google.com" or "accounts.google.com")
            || audience != options.ClientId
            || expires <= time.GetUtcNow().ToUnixTimeSeconds())
        {
            throw new InvalidOperationException("The Google identity token is not valid for VortexDQ.");
        }

        return new GoogleIdentity(
            root.GetProperty("sub").GetString()!,
            root.GetProperty("email").GetString()!,
            root.TryGetProperty("email_verified", out var verified) && (verified.ValueKind == JsonValueKind.True || verified.ToString() == "true"),
            root.TryGetProperty("name", out var name) ? name.GetString() : null);
    }

    private async Task<RSAParameters> GetKeyAsync(string keyId, CancellationToken cancellationToken)
    {
        await _keysLock.WaitAsync(cancellationToken);
        try
        {
            if (!_keys.ContainsKey(keyId) || time.GetUtcNow() - _keysFetched > TimeSpan.FromHours(1))
            {
                using var document = JsonDocument.Parse(await http.GetStringAsync(options.JwksUri, cancellationToken));
                _keys = document.RootElement.GetProperty("keys").EnumerateArray()
                    .Where(entry => entry.GetProperty("kty").GetString() == "RSA")
                    .ToDictionary(
                        entry => entry.GetProperty("kid").GetString()!,
                        entry => new RSAParameters
                        {
                            Modulus = Secrets.FromBase64Url(entry.GetProperty("n").GetString()!),
                            Exponent = Secrets.FromBase64Url(entry.GetProperty("e").GetString()!),
                        },
                        StringComparer.Ordinal);
                _keysFetched = time.GetUtcNow();
            }

            return _keys.TryGetValue(keyId, out var key)
                ? key
                : throw new InvalidOperationException("The Google identity token was signed with an unknown key.");
        }
        finally
        {
            _keysLock.Release();
        }
    }
}
