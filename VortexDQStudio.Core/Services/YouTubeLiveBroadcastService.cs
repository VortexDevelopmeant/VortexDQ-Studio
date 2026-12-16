using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VortexDQStudio.Services;

public sealed record YouTubeUpcomingBroadcast(string Id, string Title);

public sealed record YouTubeBroadcastDestination(
    string BroadcastId,
    string Title,
    string ServerUrl,
    string StreamKey);

public sealed class YouTubeLiveBroadcastService : IAsyncDisposable
{
    private const string CredentialService = "VortexDQ Studio YouTube Live Production";
    private const string CredentialAccount = "refresh-token";
    private const string YouTubeScope = "https://www.googleapis.com/auth/youtube";
    private readonly WindowsCredentialStore _credentials;
    private readonly HttpClient _httpClient;
    private readonly object _sync = new();
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;

    public YouTubeLiveBroadcastService(
        WindowsCredentialStore credentials,
        HttpClient? httpClient = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _httpClient = httpClient ?? new HttpClient();
    }

    public bool IsAuthorized =>
        !string.IsNullOrWhiteSpace(_credentials.Get(CredentialService, CredentialAccount));

    public async Task AuthorizeAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ValidateClientId(clientId);
        var refreshToken = await AuthorizeWithBrowserAsync(clientId.Trim(), cancellationToken)
            .ConfigureAwait(false);
        _credentials.Set(CredentialService, CredentialAccount, refreshToken);
        lock (_sync)
        {
            _accessToken = null;
            _accessTokenExpiresAt = default;
        }
    }

    /// <summary>Revokes the grant at Google (best effort) and removes the saved refresh token.</summary>
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var refreshToken = _credentials.Get(CredentialService, CredentialAccount);
        lock (_sync)
        {
            _accessToken = null;
            _accessTokenExpiresAt = default;
        }

        if (!string.IsNullOrWhiteSpace(refreshToken))
        {
            try
            {
                using var revoke = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refreshToken });
                using var response = await _httpClient.PostAsync("https://oauth2.googleapis.com/revoke", revoke, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // Offline: the local token is still removed below; it can be revoked in the Google account.
            }
        }

        _credentials.Delete(CredentialService, CredentialAccount);
    }

    public async Task<IReadOnlyList<YouTubeUpcomingBroadcast>> ListUpcomingBroadcastsAsync(
        string clientId,
        CancellationToken cancellationToken = default)
    {
        ValidateClientId(clientId);
        using var response = await SendAuthorizedJsonAsync(
            clientId.Trim(),
            HttpMethod.Get,
            "https://www.googleapis.com/youtube/v3/liveBroadcasts"
                + "?part=id%2Csnippet&mine=true&broadcastStatus=upcoming&maxResults=50",
            body: null,
            cancellationToken).ConfigureAwait(false);
        if (!response.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return items.EnumerateArray()
            .Where(item => item.TryGetProperty("id", out var id)
                && !string.IsNullOrWhiteSpace(id.GetString())
                && item.TryGetProperty("snippet", out var snippet)
                && snippet.TryGetProperty("title", out var title)
                && !string.IsNullOrWhiteSpace(title.GetString()))
            .Select(item => new YouTubeUpcomingBroadcast(
                item.GetProperty("id").GetString()!,
                item.GetProperty("snippet").GetProperty("title").GetString()!))
            .ToArray();
    }

    public async Task<YouTubeBroadcastDestination> CreateBroadcastAndStreamAsync(
        string clientId,
        string title,
        string description,
        string privacyStatus,
        string categoryId,
        bool madeForKids,
        int width,
        int height,
        int fps,
        CancellationToken cancellationToken = default)
    {
        ValidateClientId(clientId);
        ValidateBroadcastDetails(title, description, privacyStatus, categoryId);
        ValidateStreamProfile(width, height, fps);

        using var broadcastResponse = await SendAuthorizedJsonAsync(
            clientId.Trim(),
            HttpMethod.Post,
            "https://www.googleapis.com/youtube/v3/liveBroadcasts"
                + "?part=id%2Csnippet%2Cstatus%2CcontentDetails",
            BuildBroadcastRequest(title, description, privacyStatus, categoryId, madeForKids, width >= 3840 ? "normal" : "low"),
            cancellationToken).ConfigureAwait(false);
        var broadcastId = GetRequiredString(broadcastResponse.RootElement, "id", "YouTube did not return a broadcast ID.");

        try
        {
            return await CreateStreamAndBindAsync(
                clientId,
                broadcastId,
                title,
                width,
                height,
                fps,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException or InvalidDataException
                or InvalidOperationException or IOException)
        {
            throw new InvalidOperationException(
                $"The YouTube broadcast was created (ID {broadcastId}), but its stream could not be prepared: {exception.Message}",
                exception);
        }
    }

    public async Task<YouTubeBroadcastDestination> CreateStreamAndBindAsync(
        string clientId,
        string broadcastId,
        string title,
        int width,
        int height,
        int fps,
        CancellationToken cancellationToken = default)
    {
        ValidateClientId(clientId);
        ValidateResourceId(broadcastId, nameof(broadcastId));
        if (string.IsNullOrWhiteSpace(title) || title.Length > 100 || title.Any(char.IsControl))
        {
            throw new ArgumentException("Enter a broadcast title of 1–100 characters.", nameof(title));
        }

        ValidateStreamProfile(width, height, fps);
        var streamTitle = $"{title.Trim()} · VortexDQ Studio";
        using var streamResponse = await SendAuthorizedJsonAsync(
            clientId.Trim(),
            HttpMethod.Post,
            "https://www.googleapis.com/youtube/v3/liveStreams?part=id%2Csnippet%2Ccdn",
            BuildStreamRequest(streamTitle, width, height, fps),
            cancellationToken).ConfigureAwait(false);
        var streamId = GetRequiredString(streamResponse.RootElement, "id", "YouTube did not return a stream ID.");

        var bindUrl = "https://www.googleapis.com/youtube/v3/liveBroadcasts/bind"
            + $"?id={Uri.EscapeDataString(broadcastId)}&part=id%2CcontentDetails%2Cstatus"
            + $"&streamId={Uri.EscapeDataString(streamId)}";
        using var bindResponse = await SendAuthorizedJsonAsync(
            clientId.Trim(),
            HttpMethod.Post,
            bindUrl,
            body: null,
            cancellationToken).ConfigureAwait(false);

        if (!bindResponse.RootElement.TryGetProperty("cdn", out var cdn)
            || !cdn.TryGetProperty("ingestionInfo", out var ingestion))
        {
            throw new InvalidDataException("YouTube bound the stream but did not return its ingest details.");
        }

        var serverUrl = TryGetString(ingestion, "rtmpsIngestionAddress")
            ?? TryGetString(ingestion, "ingestionAddress");
        var streamKey = TryGetString(ingestion, "streamName");
        if (string.IsNullOrWhiteSpace(serverUrl) || string.IsNullOrWhiteSpace(streamKey))
        {
            throw new InvalidDataException("YouTube did not return a usable ingest URL and stream key.");
        }

        FfmpegService.ValidateDirectDestination(
            Uri.TryCreate(serverUrl, UriKind.Absolute, out var destination)
                ? destination.Scheme
                : "",
            serverUrl,
            streamKey);
        return new YouTubeBroadcastDestination(broadcastId, title.Trim(), serverUrl, streamKey);
    }

    internal static byte[] BuildBroadcastRequest(
        string title,
        string description,
        string privacyStatus,
        string categoryId,
        bool madeForKids,
        string latencyPreference = "low")
    {
        var scheduledStartTime = DateTimeOffset.UtcNow.AddMinutes(2);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            snippet = new
            {
                title = title.Trim(),
                description = description.Trim(),
                scheduledStartTime,
                categoryId,
            },
            status = new
            {
                privacyStatus,
                selfDeclaredMadeForKids = madeForKids,
            },
            contentDetails = new
            {
                enableAutoStart = true,
                enableAutoStop = true,
                enableDvr = true,
                // "low" (<10 s) instead of "normal" (no latency target). Ultra-low is more
                // fragile on weak networks; 4K only supports normal latency.
                latencyPreference,
            },
        });
    }

    internal static byte[] BuildStreamRequest(string title, int width, int height, int fps)
    {
        ValidateStreamProfile(width, height, fps);
        var resolution = width >= 3840 ? "2160p" : width >= 2560 ? "1440p" : "1080p";
        var frameRate = fps switch
        {
            <= 30 => "30fps",
            <= 48 => "48fps",
            <= 50 => "50fps",
            _ => "60fps",
        };
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            snippet = new { title = title.Trim() },
            cdn = new
            {
                frameRate,
                resolution,
                ingestionType = "rtmp",
            },
        });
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
        var port = GetAvailableLoopbackPort();
        var redirectUri = $"http://127.0.0.1:{port}/";
        var state = CreateRandomToken(32);
        var verifier = CreateRandomToken(48);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var registration = timeout.Token.Register(listener.Stop);

        var authorizationUrl = "https://accounts.google.com/o/oauth2/v2/auth?" + string.Join("&",
        [
            $"client_id={Uri.EscapeDataString(clientId)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            "response_type=code",
            $"scope={Uri.EscapeDataString(YouTubeScope)}",
            $"state={Uri.EscapeDataString(state)}",
            $"code_challenge={Uri.EscapeDataString(challenge)}",
            "code_challenge_method=S256",
            "access_type=offline",
            "prompt=consent",
        ]);
        if (Process.Start(new ProcessStartInfo(authorizationUrl) { UseShellExecute = true }) is null)
        {
            throw new InvalidOperationException("Could not open the system browser for Google sign-in.");
        }

        HttpListenerContext context;
        try
        {
            context = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Google sign-in was not completed within three minutes.");
        }

        var responseCode = context.Request.QueryString["code"];
        var returnedState = context.Request.QueryString["state"];
        var oauthError = context.Request.QueryString["error"];
        var responseText = string.IsNullOrWhiteSpace(oauthError)
            ? "Google sign-in finished. You can close this tab and return to VortexDQ Studio."
            : "Google sign-in was not completed. Return to VortexDQ Studio.";
        var responseBytes = Encoding.UTF8.GetBytes(responseText);
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.ContentLength64 = responseBytes.Length;
        await context.Response.OutputStream.WriteAsync(responseBytes, cancellationToken).ConfigureAwait(false);
        context.Response.Close();

        if (!string.IsNullOrWhiteSpace(oauthError))
        {
            throw new InvalidOperationException($"Google sign-in failed: {oauthError}.");
        }

        if (string.IsNullOrWhiteSpace(responseCode)
            || string.IsNullOrWhiteSpace(returnedState)
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(state),
                Encoding.UTF8.GetBytes(returnedState)))
        {
            throw new InvalidDataException("Google sign-in returned an invalid state or missing authorization code.");
        }

        using var tokenResponse = await _httpClient.PostAsync(
            "https://oauth2.googleapis.com/token",
            new FormUrlEncodedContent(VortexDQStudio.Accounts.OAuthClients.WithGoogleSecret(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["code"] = responseCode,
                ["code_verifier"] = verifier,
                ["grant_type"] = "authorization_code",
                ["redirect_uri"] = redirectUri,
            })),
            cancellationToken).ConfigureAwait(false);
        using var tokenJson = await ReadJsonResponseAsync(tokenResponse, "Google OAuth", cancellationToken)
            .ConfigureAwait(false);
        return GetRequiredString(tokenJson.RootElement, "refresh_token",
            "Google did not return a refresh token. Revoke VortexDQ Studio in your Google account permissions, then connect again.");
    }

    private async Task<JsonDocument> SendAuthorizedJsonAsync(
        string clientId,
        HttpMethod method,
        string url,
        byte[]? body,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var accessToken = await GetAccessTokenAsync(clientId, attempt > 0, cancellationToken)
                .ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            if (body is not null)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                continue;
            }

            using (response)
            {
                return await ReadJsonResponseAsync(response, "YouTube Live API", cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        throw new HttpRequestException("YouTube authorization expired. Connect Google again in Stream setup.");
    }

    private async Task<string> GetAccessTokenAsync(
        string clientId,
        bool forceRefresh,
        CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!forceRefresh
                && !string.IsNullOrWhiteSpace(_accessToken)
                && _accessTokenExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                return _accessToken;
            }
        }

        var refreshToken = _credentials.Get(CredentialService, CredentialAccount)
            ?? throw new InvalidOperationException("Connect your Google account in Stream setup first.");
        using var response = await _httpClient.PostAsync(
            "https://oauth2.googleapis.com/token",
            new FormUrlEncodedContent(VortexDQStudio.Accounts.OAuthClients.WithGoogleSecret(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token",
            })),
            cancellationToken).ConfigureAwait(false);
        using var tokenJson = await ReadJsonResponseAsync(response, "Google OAuth", cancellationToken)
            .ConfigureAwait(false);
        var accessToken = GetRequiredString(tokenJson.RootElement, "access_token",
            "Google OAuth did not return an access token.");
        var expiresIn = tokenJson.RootElement.TryGetProperty("expires_in", out var expires)
            && expires.TryGetInt32(out var seconds)
                ? seconds
                : 3600;
        lock (_sync)
        {
            _accessToken = accessToken;
            _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            if (tokenJson.RootElement.TryGetProperty("refresh_token", out var updatedRefreshToken)
                && !string.IsNullOrWhiteSpace(updatedRefreshToken.GetString()))
            {
                _credentials.Set(CredentialService, CredentialAccount, updatedRefreshToken.GetString()!);
            }
        }

        return accessToken;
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
                if (error.RootElement.TryGetProperty("error", out var errorElement))
                {
                    detail = errorElement.ValueKind == JsonValueKind.Object
                        && errorElement.TryGetProperty("message", out var message)
                            ? message.GetString() ?? errorElement.ToString()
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

    private static void ValidateBroadcastDetails(
        string title,
        string description,
        string privacyStatus,
        string categoryId)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > 100 || title.Any(char.IsControl))
        {
            throw new ArgumentException("Broadcast title must contain 1–100 characters.", nameof(title));
        }

        if (description is null
            || description.Length > 5000
            || description.Any(character =>
                char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
        {
            throw new ArgumentException("Broadcast description must contain at most 5000 characters.", nameof(description));
        }

        if (privacyStatus is not ("public" or "unlisted" or "private"))
        {
            throw new ArgumentException("Choose Public, Unlisted, or Private privacy.", nameof(privacyStatus));
        }

        if (categoryId is not ("10" or "20" or "22" or "24" or "27"))
        {
            throw new ArgumentException("Choose a supported YouTube category.", nameof(categoryId));
        }
    }

    private static void ValidateStreamProfile(int width, int height, int fps)
    {
        if ((width, height) is not ((1920, 1080) or (2560, 1440) or (3840, 2160))
            || fps is < 15 or > 60)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                "YouTube Live stream setup supports 1080p, 1440p, or 4K at up to 60 fps.");
        }
    }

    private static void ValidateResourceId(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 128
            || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
        {
            throw new ArgumentException("YouTube returned an invalid broadcast ID.", parameterName);
        }
    }

    private static void ValidateClientId(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)
            || clientId.Length > 512
            || clientId.Any(char.IsControl))
        {
            throw new ArgumentException("Enter a valid Google OAuth Desktop-app client ID.", nameof(clientId));
        }
    }

    private static string GetRequiredString(JsonElement element, string propertyName, string errorMessage)
    {
        if (element.TryGetProperty(propertyName, out var value)
            && !string.IsNullOrWhiteSpace(value.GetString()))
        {
            return value.GetString()!;
        }

        throw new InvalidDataException(errorMessage);
    }

    private static string? TryGetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int GetAvailableLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string CreateRandomToken(int byteCount) =>
        Base64Url(RandomNumberGenerator.GetBytes(byteCount));

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
