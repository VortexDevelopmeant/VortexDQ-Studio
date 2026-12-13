using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VortexDQStudio.AccountServer;

/// <summary>
/// Browser sign-in at <c>/signin</c>. VortexDQ Studio opens
/// <c>https://vortexdq.com/signin?redirect_uri=http://127.0.0.1:PORT/&amp;code_challenge=…&amp;code_challenge_method=S256&amp;state=…</c>;
/// the person signs in with their VortexDQ account on the website, and the server redirects to
/// the app's loopback address with a one-time code that only the app holding the PKCE verifier
/// can exchange (<c>POST /v1/sessions/exchange</c>) for a session. Passwords never touch the app.
/// </summary>
public static class WebSignIn
{
    public sealed record SignInForm(string RedirectUri, string CodeChallenge, string State, string? Email = null, string? Error = null);

    /// <summary>Validates the app's loopback redirect and PKCE challenge, or returns an error message.</summary>
    public static string? ValidateAppRequest(string? redirectUri, string? codeChallenge, string? method, string? state)
    {
        if (!Uri.TryCreate(redirectUri, UriKind.Absolute, out var redirect)
            || redirect.Scheme != Uri.UriSchemeHttp || !redirect.IsLoopback
            || redirect.Query.Length > 0 || redirect.Fragment.Length > 0)
        {
            return "Sign-in can only return to VortexDQ Studio on this computer. Start it from the app.";
        }

        if (method is not (null or "" or "S256") || codeChallenge is not { Length: >= 43 and <= 128 })
        {
            return "This sign-in link is incomplete. Start sign-in again from VortexDQ Studio.";
        }

        return state is { Length: >= 16 and <= 256 } && state.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? null
            : "This sign-in link is incomplete. Start sign-in again from VortexDQ Studio.";
    }

    public static string RedirectWithCode(string redirectUri, string code, string state) =>
        $"{redirectUri}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}";

    public static IResult Page(SignInForm form, bool googleAvailable, int status = 200)
    {
        var e = HtmlEncoder.Default;
        var google = googleAvailable
            ? $"<p class=alt><a href=\"/v1/oauth/google/start?redirect_uri={e.Encode(Uri.EscapeDataString(form.RedirectUri))}&code_challenge={e.Encode(form.CodeChallenge)}&code_challenge_method=S256\">Continue with Google</a></p>"
            : "";
        var error = form.Error is null ? "" : $"<p class=err role=alert>{e.Encode(form.Error)}</p>";
        var html = $$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Sign in · VortexDQ</title>
            <style>
            body{font:16px/1.5 system-ui,sans-serif;background:#0b0d12;color:#e8eaf0;display:grid;place-items:center;min-height:100vh;margin:0}
            form{background:#151922;padding:32px;border-radius:12px;width:min(360px,90vw)}
            h1{font-size:22px;margin:0 0 4px}p{margin:0 0 16px;color:#a7adbb}
            label{display:block;margin:12px 0 4px}input{width:100%;box-sizing:border-box;padding:10px;border-radius:8px;border:1px solid #2b3140;background:#0b0d12;color:inherit}
            button{margin-top:20px;width:100%;padding:11px;border:0;border-radius:8px;background:#6c7bff;color:#fff;font-weight:600;cursor:pointer}
            .err{color:#ff8a8a}.alt{margin-top:16px;text-align:center}a{color:#9aa6ff}
            </style></head><body>
            <form method="post" action="/signin">
            <h1>Sign in to VortexDQ</h1><p>to continue in VortexDQ Studio</p>{{error}}
            <input type="hidden" name="redirect_uri" value="{{e.Encode(form.RedirectUri)}}">
            <input type="hidden" name="code_challenge" value="{{e.Encode(form.CodeChallenge)}}">
            <input type="hidden" name="state" value="{{e.Encode(form.State)}}">
            <label for="email">Email</label><input id="email" name="email" type="email" autocomplete="email" required value="{{e.Encode(form.Email ?? "")}}">
            <label for="password">Password</label><input id="password" name="password" type="password" autocomplete="current-password" required>
            <button type="submit">Sign in</button>{{google}}
            </form></body></html>
            """;
        return new HtmlResult(html, status);
    }

    public static IResult Message(string text, int status) =>
        new HtmlResult($"<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>VortexDQ</title></head><body style=\"font:16px system-ui;background:#0b0d12;color:#e8eaf0;padding:40px\"><p>{HtmlEncoder.Default.Encode(text)}</p></body></html>", status);

    private sealed class HtmlResult(string html, int status) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = "text/html; charset=utf-8";
            // The sign-in form must never be framed (clickjacking) or cached.
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'";
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            return context.Response.WriteAsync(html);
        }
    }
}

/// <summary>
/// Short-lived, path-scoped tokens for the MediaMTX SRT server. A studio mints them for streams
/// in its own room (<c>u-&lt;account id&gt;-…</c>): a publish token for each approved guest and read
/// tokens for itself. MediaMTX checks them through <c>POST /v1/media/auth</c>
/// (<c>authMethod: http</c>). Format: base64url(json payload) "." base64url(HMAC-SHA256).
/// </summary>
public sealed class MediaTokens(byte[] signingKey, TimeProvider time)
{
    private static readonly Regex StreamName = new("^[A-Za-z0-9_-]{1,96}$", RegexOptions.CultureInvariant);
    private readonly byte[] _key = HMACSHA256.HashData(signingKey, "vortexdq-media-token-v1"u8.ToArray());

    public static bool IsValidStream(string? name) => name is not null && StreamName.IsMatch(name);

    public string Issue(string path, string action, TimeSpan lifetime)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Payload(path, action, time.GetUtcNow().Add(lifetime).ToUnixTimeSeconds()));
        return $"{Base64Url(payload)}.{Base64Url(HMACSHA256.HashData(_key, payload))}";
    }

    public bool Validate(string? token, string? path, string? action)
    {
        if (string.IsNullOrEmpty(token) || path is null || action is null || token.Split('.') is not [var body, var signature])
        {
            return false;
        }

        try
        {
            var payloadBytes = FromBase64Url(body);
            if (!CryptographicOperations.FixedTimeEquals(FromBase64Url(signature), HMACSHA256.HashData(_key, payloadBytes)))
            {
                return false;
            }

            var payload = JsonSerializer.Deserialize<Payload>(payloadBytes);
            return payload is not null
                && payload.Path == path
                && payload.Action == action
                && payload.Expires > time.GetUtcNow().ToUnixTimeSeconds();
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return false;
        }
    }

    private sealed record Payload(string Path, string Action, long Expires);

    private static string Base64Url(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(padded + new string('=', (4 - padded.Length % 4) % 4));
    }
}

public sealed record MediaServerOptions(string SrtHost, int SrtPort);

public sealed record MediaStreamRequest(string? Name, string? Action);

public sealed record MediaCredentialsRequest(IReadOnlyList<MediaStreamRequest>? Streams);

public sealed record MediaCredential(string Name, string Action, string Token, DateTimeOffset ExpiresAt);

public sealed record MediaCredentialsResponse(string SrtHost, int SrtPort, string Room, IReadOnlyList<MediaCredential> Credentials);

/// <summary>The body MediaMTX posts to its HTTP authentication hook.</summary>
public sealed record MediaMtxAuthRequest(string? User, string? Password, string? Token, string? Action, string? Path, string? Protocol, string? Query);
