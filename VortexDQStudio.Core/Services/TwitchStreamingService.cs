using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VortexDQStudio.Models;

namespace VortexDQStudio.Services;

public sealed record TwitchStreamKey(string Login, string Key);

public sealed class TwitchStreamingService : IAsyncDisposable
{
    public const string StreamServerUrl = "rtmps://live.twitch.tv/app";
    public const string RedirectUri = "http://localhost:17593/";
    private const string CredentialService = "VortexDQ Studio Twitch OAuth";
    private const string CredentialAccount = "refresh-token";
    private const string StreamKeyCredentialService = "VortexDQ Studio Direct Stream Keys";
    private const string StreamKeyCredentialAccount = "platform-twitch";
    private const string RequiredScope = "channel:read:stream_key";
    private readonly WindowsCredentialStore _credentials;
    private readonly HttpClient _httpClient;

    public TwitchStreamingService(WindowsCredentialStore credentials, HttpClient? httpClient = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _httpClient = httpClient ?? new HttpClient();
    }

    public bool IsConnected =>
        !string.IsNullOrWhiteSpace(_credentials.Get(CredentialService, CredentialAccount));

    public async Task ConnectAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ValidateClientId(clientId);
        var refreshToken = await AuthorizeWithBrowserAsync(clientId.Trim(), cancellationToken)
            .ConfigureAwait(false);
        _credentials.Set(CredentialService, CredentialAccount, refreshToken);
    }

    public async Task<TwitchStreamKey> GetStreamKeyAsync(
        string clientId,
        CancellationToken cancellationToken = default)
    {
        ValidateClientId(clientId);
        var accessToken = await RefreshAccessTokenAsync(clientId.Trim(), cancellationToken)
            .ConfigureAwait(false);
        using var validation = await ValidateAccessTokenAsync(accessToken, cancellationToken).ConfigureAwait(false);
        if (!validation.RootElement.TryGetProperty("client_id", out var returnedClientId)
            || !string.Equals(returnedClientId.GetString(), clientId.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidDataException("The Twitch access token belongs to a different registered client.");
        }

        var userId = RequiredString(validation.RootElement, "user_id",
            "Twitch did not identify the signed-in broadcaster.");
        if (!validation.RootElement.TryGetProperty("scopes", out var scopes)
            || scopes.ValueKind != JsonValueKind.Array
            || !scopes.EnumerateArray().Any(scope =>
                string.Equals(scope.GetString(), RequiredScope, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                "The Twitch authorization is missing the channel:read:stream_key permission. Disconnect and sign in again.");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.twitch.tv/helix/streams/key?broadcaster_id={Uri.EscapeDataString(userId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("Client-Id", clientId.Trim());
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        using var json = await ReadJsonResponseAsync(response, "Twitch API", cancellationToken)
            .ConfigureAwait(false);
        if (!json.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() == 0)
        {
            throw new InvalidDataException("Twitch did not return a stream key for this account.");
        }

        var streamKey = RequiredString(data[0], "stream_key", "Twitch returned an empty stream key.");
        var login = RequiredString(validation.RootElement, "login", "Twitch did not return the account name.");
        return new TwitchStreamKey(login, streamKey);
    }

    public async Task DisconnectAsync()
    {
        _credentials.Delete(CredentialService, CredentialAccount);
        _credentials.Delete(StreamKeyCredentialService, StreamKeyCredentialAccount);
        await Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _httpClient.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<string> AuthorizeWithBrowserAsync(
        string clientId,
        CancellationToken cancellationToken)
    {
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var listener = new HttpListener();
        listener.Prefixes.Add(RedirectUri);
        try
        {
            listener.Start();
        }
        catch (HttpListenerException exception)
        {
            throw new InvalidOperationException(
                $"Could not open Twitch's local sign-in callback on port 17593. Close the other app using that port and try again. {exception.Message}",
                exception);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var registration = timeout.Token.Register(listener.Stop);
        var authorizationUrl = "https://id.twitch.tv/oauth2/authorize?" + string.Join("&",
        [
            $"client_id={Uri.EscapeDataString(clientId)}",
            $"redirect_uri={Uri.EscapeDataString(RedirectUri)}",
            "response_type=code",
            $"scope={Uri.EscapeDataString(RequiredScope)}",
            $"state={Uri.EscapeDataString(state)}",
            $"code_challenge={Uri.EscapeDataString(challenge)}",
            "code_challenge_method=S256",
        ]);
        if (Process.Start(new ProcessStartInfo(authorizationUrl) { UseShellExecute = true }) is null)
        {
            throw new InvalidOperationException("Could not open the system browser for Twitch sign-in.");
        }

        HttpListenerContext context;
        try
        {
            context = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Twitch sign-in was not completed within three minutes.");
        }

        var code = context.Request.QueryString["code"];
        var returnedState = context.Request.QueryString["state"];
        var oauthError = context.Request.QueryString["error"];
        var responseBytes = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(oauthError)
            ? "Twitch sign-in finished. Return to VortexDQ Studio."
            : "Twitch sign-in was not completed. Return to VortexDQ Studio.");
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength64 = responseBytes.Length;
        await context.Response.OutputStream.WriteAsync(responseBytes, cancellationToken).ConfigureAwait(false);
        context.Response.Close();

        if (!string.IsNullOrWhiteSpace(oauthError))
        {
            throw new InvalidOperationException($"Twitch sign-in failed: {oauthError}.");
        }

        if (string.IsNullOrWhiteSpace(code)
            || string.IsNullOrWhiteSpace(returnedState)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(state),
                Encoding.UTF8.GetBytes(returnedState)))
        {
            throw new InvalidDataException("Twitch sign-in returned an invalid state or missing authorization code.");
        }

        using var tokenResponse = await _httpClient.PostAsync(
            "https://id.twitch.tv/oauth2/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["grant_type"] = "authorization_code",
                ["redirect_uri"] = RedirectUri,
            }),
            cancellationToken).ConfigureAwait(false);
        using var tokenJson = await ReadJsonResponseAsync(tokenResponse, "Twitch OAuth", cancellationToken)
            .ConfigureAwait(false);
        return RequiredString(tokenJson.RootElement, "refresh_token",
            "Twitch did not return a refresh token. Reconnect the Twitch account.");
    }

    private async Task<string> RefreshAccessTokenAsync(string clientId, CancellationToken cancellationToken)
    {
        var refreshToken = _credentials.Get(CredentialService, CredentialAccount)
            ?? throw new InvalidOperationException("Connect your Twitch account in Stream setup first.");
        using var response = await _httpClient.PostAsync(
            "https://id.twitch.tv/oauth2/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
            }),
            cancellationToken).ConfigureAwait(false);
        using var json = await ReadJsonResponseAsync(response, "Twitch OAuth", cancellationToken)
            .ConfigureAwait(false);
        var accessToken = RequiredString(json.RootElement, "access_token",
            "Twitch OAuth did not return an access token.");
        var rotatedRefreshToken = RequiredString(json.RootElement, "refresh_token",
            "Twitch OAuth did not return a replacement refresh token.");
        _credentials.Set(CredentialService, CredentialAccount, rotatedRefreshToken);
        return accessToken;
    }

    private async Task<JsonDocument> ValidateAccessTokenAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://id.twitch.tv/oauth2/validate");
        request.Headers.Authorization = new AuthenticationHeaderValue("OAuth", accessToken);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        return await ReadJsonResponseAsync(response, "Twitch token validation", cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadJsonResponseAsync(
        HttpResponseMessage response,
        string service,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var detail = body;
            try
            {
                using var error = JsonDocument.Parse(body);
                if (error.RootElement.TryGetProperty("message", out var message))
                {
                    detail = message.GetString() ?? message.ToString();
                }
                else if (error.RootElement.TryGetProperty("error", out var errorElement))
                {
                    detail = errorElement.ValueKind == JsonValueKind.Object
                        && errorElement.TryGetProperty("message", out var nestedMessage)
                            ? nestedMessage.GetString() ?? nestedMessage.ToString()
                            : errorElement.ToString();
                }
            }
            catch (JsonException)
            {
            }

            throw new HttpRequestException(
                $"{service} returned {(int)response.StatusCode} ({response.ReasonPhrase}): {detail}",
                null,
                response.StatusCode);
        }

        return JsonDocument.Parse(body);
    }

    private static string RequiredString(JsonElement element, string propertyName, string errorMessage)
    {
        if (element.TryGetProperty(propertyName, out var value)
            && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()))
        {
            return value.GetString()!;
        }

        throw new InvalidDataException(errorMessage);
    }

    private static void ValidateClientId(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)
            || clientId.Length > 256
            || clientId.Any(char.IsControl))
        {
            throw new ArgumentException("Enter a valid Twitch OAuth client ID.", nameof(clientId));
        }
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
