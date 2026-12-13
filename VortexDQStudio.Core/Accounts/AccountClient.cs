using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VortexDQStudio.Accounts;

/// <summary>SRT tokens from <c>POST /v1/media/credentials</c>.</summary>
public sealed record MediaCredentials(string SrtHost, int SrtPort, string Room, IReadOnlyList<MediaCredential> Credentials);

public sealed record MediaCredential(string Name, string Action, string Token, DateTimeOffset ExpiresAt);

/// <summary>Where the app keeps secrets (Windows Credential Manager in the app, memory in tests).</summary>
public interface ISecretStore
{
    string? Get(string service, string account);

    void Set(string service, string account, string secret);

    void Delete(string service, string account);
}

public sealed record VortexUser(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("emailVerified")] bool EmailVerified,
    [property: JsonPropertyName("googleLinked")] bool GoogleLinked,
    [property: JsonPropertyName("hasPassword")] bool HasPassword);

/// <summary>A failure the account service reported, with a message meant for the user.</summary>
public sealed class AccountException(string code, string message, HttpStatusCode? status = null) : Exception(message)
{
    public string Code { get; } = code;

    public HttpStatusCode? Status { get; } = status;
}

/// <summary>
/// Client for the VortexDQ account service. The refresh token is the only long-lived secret and
/// lives in the secret store (Windows Credential Manager); the access token stays in memory and is
/// renewed shortly before it expires. Refresh tokens rotate on every use.
/// </summary>
public sealed class AccountClient : IDisposable
{
    public const string CredentialService = "VortexDQ Studio account";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly ISecretStore _secrets;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _accessExpires;

    public AccountClient(Uri serviceUrl, ISecretStore secrets, HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        if (serviceUrl.Scheme != Uri.UriSchemeHttps && !(serviceUrl.Scheme == Uri.UriSchemeHttp && serviceUrl.IsLoopback))
        {
            throw new ArgumentException("The account service must use HTTPS.", nameof(serviceUrl));
        }

        ServiceUrl = serviceUrl;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.BaseAddress = new Uri(serviceUrl.AbsoluteUri.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(20);
        _secrets = secrets;
        _time = time ?? TimeProvider.System;
    }

    public event EventHandler? Changed;

    public Uri ServiceUrl { get; }

    public VortexUser? User { get; private set; }

    public bool IsSignedIn => User is not null;

    public async Task<bool> IsGoogleAvailableAsync(CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "v1/capabilities", null, null, cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        return document.RootElement.TryGetProperty("google", out var google) && google.ValueKind == JsonValueKind.True;
    }

    /// <summary>Creates the account and emails a verification code.</summary>
    public async Task RegisterAsync(string email, string password, string displayName, CancellationToken cancellationToken = default)
    {
        using var _ = await SendAsync(HttpMethod.Post, "v1/accounts", new { email, password, displayName }, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Confirms the emailed code (with the chosen password) and signs in.</summary>
    public Task<VortexUser> VerifyEmailAsync(string email, string code, string password, CancellationToken cancellationToken = default) =>
        StartSessionAsync("v1/accounts/verify", new { email, code, password }, cancellationToken);

    public async Task ResendVerificationAsync(string email, CancellationToken cancellationToken = default)
    {
        using var _ = await SendAsync(HttpMethod.Post, "v1/accounts/resend", new { email }, null, cancellationToken).ConfigureAwait(false);
    }

    public Task<VortexUser> SignInAsync(string email, string password, CancellationToken cancellationToken = default) =>
        StartSessionAsync("v1/sessions", new { email, password }, cancellationToken);

    public async Task RequestPasswordResetAsync(string email, CancellationToken cancellationToken = default)
    {
        using var _ = await SendAsync(HttpMethod.Post, "v1/password/forgot", new { email }, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets a new password with the emailed code. Every existing session is ended.</summary>
    public async Task ResetPasswordAsync(string email, string code, string newPassword, CancellationToken cancellationToken = default)
    {
        using var _ = await SendAsync(HttpMethod.Post, "v1/password/reset", new { email, code, newPassword }, null, cancellationToken).ConfigureAwait(false);
        if (User is not null && string.Equals(User.Email, email, StringComparison.OrdinalIgnoreCase))
        {
            ForgetLocalSession(User.Email);
        }
    }

    /// <summary>Restores the saved session for <paramref name="email"/>; returns null when there is none or it ended.</summary>
    public async Task<VortexUser?> RestoreAsync(string email, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(email) || _secrets.Get(CredentialService, email) is not { Length: > 0 } refresh)
        {
            return null;
        }

        try
        {
            return await RefreshAsync(email, refresh, cancellationToken).ConfigureAwait(false);
        }
        catch (AccountException exception) when (exception.Status == HttpStatusCode.Unauthorized)
        {
            ForgetLocalSession(email);
            return null;
        }
    }

    /// <summary>A valid access token for calls to VortexDQ services, refreshed when close to expiry.</summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        var user = User ?? throw new AccountException("signed_out", "Sign in to your VortexDQ account first.");
        if (_accessToken is not null && _accessExpires - _time.GetUtcNow() > TimeSpan.FromMinutes(1))
        {
            return _accessToken;
        }

        var refresh = _secrets.Get(CredentialService, user.Email)
            ?? throw new AccountException("signed_out", "Your session has ended. Sign in again.");
        await RefreshAsync(user.Email, refresh, cancellationToken).ConfigureAwait(false);
        return _accessToken!;
    }

    /// <summary>A relay token for this studio's client ID, issued to the signed-in account.</summary>
    public async Task<VortexDQStudio.Services.RelayCredential> GetRelayTokenAsync(string clientId, CancellationToken cancellationToken = default)
    {
        var access = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        using var response = await SendAsync(HttpMethod.Post, "v1/relay/token", new { clientId }, access, cancellationToken).ConfigureAwait(false);
        return await ReadRelayCredentialAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Registers an invite with the relay so the guest can get a relay token with it. Only the
    /// digest of the invite code is sent.
    /// </summary>
    public async Task RegisterRelayInviteAsync(string clientId, string codeDigest, DateTimeOffset expiresAt, CancellationToken cancellationToken = default)
    {
        var access = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        using var _ = await SendAsync(HttpMethod.Post, "v1/relay/passes", new { clientId, codeDigest, expiresAt }, access, cancellationToken).ConfigureAwait(false);
    }

    public async Task RevokeRelayInviteAsync(string codeDigest, CancellationToken cancellationToken = default)
    {
        var access = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        using var _ = await SendAsync(HttpMethod.Post, "v1/relay/passes/revoke", new { codeDigest }, access, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A guest's relay token, obtained with the host's invite code; no account is needed.</summary>
    public static async Task<VortexDQStudio.Services.RelayCredential> GetGuestRelayTokenAsync(
        Uri serviceUrl, string code, string clientId, HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        using var client = new AccountClient(serviceUrl, NoSecrets.Instance, handler);
        using var response = await client.SendAsync(HttpMethod.Post, "v1/relay/guest-token", new { code, clientId }, null, cancellationToken).ConfigureAwait(false);
        return await ReadRelayCredentialAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Signs out here (or on every device) and removes the saved refresh token.</summary>
    public async Task SignOutAsync(bool everywhere = false, CancellationToken cancellationToken = default)
    {
        var user = User;
        if (user is null)
        {
            return;
        }

        try
        {
            if (everywhere)
            {
                var access = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                using var _ = await SendAsync(HttpMethod.Post, "v1/sessions/revoke-all", null, access, cancellationToken).ConfigureAwait(false);
            }
            else if (_secrets.Get(CredentialService, user.Email) is { } refresh)
            {
                using var _ = await SendAsync(HttpMethod.Post, "v1/sessions/revoke", new { refreshToken = refresh }, null, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ForgetLocalSession(user.Email);
        }
    }

    /// <summary>
    /// Google sign-in through the account service (which holds the Google client secret). The
    /// browser returns to a loopback address on this computer with a one-time code that only this
    /// process can redeem, because it holds the PKCE verifier.
    /// </summary>
    public async Task<VortexUser> SignInWithGoogleAsync(Func<Uri, Task>? openBrowser = null, CancellationToken cancellationToken = default)
    {
        var port = FreeLoopbackPort();
        var redirect = $"http://127.0.0.1:{port}/";
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var stop = timeout.Token.Register(listener.Stop);
        var start = new Uri(_http.BaseAddress!, $"v1/oauth/google/start?redirect_uri={Uri.EscapeDataString(redirect)}&code_challenge={challenge}&code_challenge_method=S256");
        await (openBrowser ?? OpenSystemBrowser)(start).ConfigureAwait(false);

        string? code = null;
        string? error = null;
        while (code is null && error is null)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new AccountException("timeout", "Google sign-in was not finished within five minutes.");
            }

            if (context.Request.Url?.AbsolutePath != "/")
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                continue;
            }

            code = context.Request.QueryString["code"];
            error = code is null ? context.Request.QueryString["error"] ?? "missing_code" : null;
            var page = Encoding.UTF8.GetBytes(error is null
                ? "Signed in. You can close this tab and return to VortexDQ Studio."
                : "Sign-in was not completed. Return to VortexDQ Studio for details.");
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength64 = page.Length;
            await context.Response.OutputStream.WriteAsync(page, cancellationToken).ConfigureAwait(false);
            context.Response.Close();
        }

        if (error is not null)
        {
            throw new AccountException(error, error switch
            {
                "access_denied" => "Google sign-in was cancelled.",
                "email_not_verified" => "Your Google account's email address is not verified.",
                "account_conflict" => "This email belongs to a VortexDQ account linked to a different Google account.",
                _ => "Google sign-in failed. Try again.",
            });
        }

        return await StartSessionAsync("v1/sessions/exchange", new { code, codeVerifier = verifier }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sign-in on the VortexDQ website (<c>/signin</c>). The password is entered and checked on the
    /// website; the browser returns to a loopback address with a one-time code bound to this
    /// process's PKCE verifier and a random state that must match.
    /// </summary>
    public async Task<VortexUser> SignInWithWebsiteAsync(Func<Uri, Task>? openBrowser = null, CancellationToken cancellationToken = default)
    {
        var port = FreeLoopbackPort();
        var redirect = $"http://127.0.0.1:{port}/";
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(24));
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var stop = timeout.Token.Register(listener.Stop);
        var start = new Uri(_http.BaseAddress!,
            $"signin?redirect_uri={Uri.EscapeDataString(redirect)}&code_challenge={challenge}&code_challenge_method=S256&state={state}");
        await (openBrowser ?? OpenSystemBrowser)(start).ConfigureAwait(false);

        string? code = null;
        while (code is null)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new AccountException("timeout", "Sign-in on vortexdq.com was not finished within ten minutes.");
            }

            // Ignore anything that is not the sign-in redirect carrying our state (for example a
            // favicon request or a forged link opened in another tab).
            var valid = context.Request.Url?.AbsolutePath == "/"
                && string.Equals(context.Request.QueryString["state"], state, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(context.Request.QueryString["code"]);
            if (valid)
            {
                code = context.Request.QueryString["code"];
            }

            var page = Encoding.UTF8.GetBytes(valid
                ? "Signed in. You can close this tab and return to VortexDQ Studio."
                : "This sign-in link is not for this VortexDQ Studio window.");
            context.Response.StatusCode = valid ? 200 : 400;
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength64 = page.Length;
            await context.Response.OutputStream.WriteAsync(page, cancellationToken).ConfigureAwait(false);
            context.Response.Close();
        }

        return await StartSessionAsync("v1/sessions/exchange", new { code, codeVerifier = verifier }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Short-lived SRT tokens for streams in this account's room: publish tokens to hand to an
    /// approved guest and read tokens for the studio itself.
    /// </summary>
    public async Task<MediaCredentials> GetMediaCredentialsAsync(
        IReadOnlyList<(string Name, string Action)> streams,
        CancellationToken cancellationToken = default)
    {
        var access = await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        using var response = await SendAsync(HttpMethod.Post, "v1/media/credentials",
            new { streams = streams.Select(stream => new { name = stream.Name, action = stream.Action }).ToArray() },
            access, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<MediaCredentials>(Json, cancellationToken).ConfigureAwait(false)
            ?? throw new AccountException("invalid_response", "The account service returned no media credentials.");
    }

    public void Dispose()
    {
        _http.Dispose();
        _refreshLock.Dispose();
    }

    private async Task<VortexUser> RefreshAsync(string email, string refreshToken, CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another caller may have refreshed while this one waited.
            if (User is not null && _accessToken is not null && _accessExpires - _time.GetUtcNow() > TimeSpan.FromMinutes(1))
            {
                return User;
            }

            var current = _secrets.Get(CredentialService, email) ?? refreshToken;
            return await StartSessionCoreAsync("v1/sessions/refresh", new { refreshToken = current }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<VortexUser> StartSessionAsync(string path, object body, CancellationToken cancellationToken)
    {
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StartSessionCoreAsync(path, body, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task<VortexUser> StartSessionCoreAsync(string path, object body, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, path, body, null, cancellationToken).ConfigureAwait(false);
        var session = await response.Content.ReadFromJsonAsync<SessionPayload>(Json, cancellationToken).ConfigureAwait(false)
            ?? throw new AccountException("protocol", "The account service sent an unexpected answer.");
        if (string.IsNullOrEmpty(session.AccessToken) || string.IsNullOrEmpty(session.RefreshToken) || session.User is null)
        {
            throw new AccountException("protocol", "The account service sent an unexpected answer.");
        }

        if (User is not null && !string.Equals(User.Email, session.User.Email, StringComparison.OrdinalIgnoreCase))
        {
            _secrets.Delete(CredentialService, User.Email);
        }

        _secrets.Set(CredentialService, session.User.Email, session.RefreshToken);
        _accessToken = session.AccessToken;
        _accessExpires = session.AccessTokenExpiresAt;
        User = session.User;
        Changed?.Invoke(this, EventArgs.Empty);
        return session.User;
    }

    private void ForgetLocalSession(string email)
    {
        _secrets.Delete(CredentialService, email);
        _accessToken = null;
        _accessExpires = default;
        User = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, string? accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        if (accessToken is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new AccountException("unreachable", $"Could not reach the VortexDQ account service ({ServiceUrl.Host}): {exception.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AccountException("unreachable", $"The VortexDQ account service ({ServiceUrl.Host}) did not answer in time.");
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new AccountException("rate_limited", "Too many attempts. Wait a minute and try again.", response.StatusCode);
            }

            ErrorPayload? error = null;
            try
            {
                error = await response.Content.ReadFromJsonAsync<ErrorPayload>(Json, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is JsonException or NotSupportedException)
            {
            }

            throw new AccountException(
                error?.Code ?? "http_" + (int)response.StatusCode,
                error?.Message ?? $"The account service answered {(int)response.StatusCode} {response.ReasonPhrase}.",
                response.StatusCode);
        }
    }

    private static async Task<VortexDQStudio.Services.RelayCredential> ReadRelayCredentialAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var payload = await response.Content.ReadFromJsonAsync<RelayTokenPayload>(Json, cancellationToken).ConfigureAwait(false);
        if (payload is not { Token.Length: > 0, Room.Length: > 0, ClientId.Length: > 0 })
        {
            throw new AccountException("protocol", "The relay service sent an unexpected answer.");
        }

        return new VortexDQStudio.Services.RelayCredential(payload.Token, payload.ExpiresAt, payload.Room, payload.ClientId);
    }

    private sealed record RelayTokenPayload(string Token, DateTimeOffset ExpiresAt, string Room, string ClientId);

    private sealed class NoSecrets : ISecretStore
    {
        public static NoSecrets Instance { get; } = new();

        public string? Get(string service, string account) => null;

        public void Set(string service, string account, string secret)
        {
        }

        public void Delete(string service, string account)
        {
        }
    }

    private static Task OpenSystemBrowser(Uri uri)
    {
        if (Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }) is null)
        {
            throw new AccountException("browser", "Could not open the web browser for Google sign-in.");
        }

        return Task.CompletedTask;
    }

    private static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record SessionPayload(string? AccessToken, DateTimeOffset AccessTokenExpiresAt, string? RefreshToken, VortexUser? User);

    private sealed record ErrorPayload(string? Code, string? Message);
}
