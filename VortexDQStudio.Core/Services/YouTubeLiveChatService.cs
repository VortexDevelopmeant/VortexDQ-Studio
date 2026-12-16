using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VortexDQStudio.Services;

public sealed class YouTubeLiveChatService : IAsyncDisposable
{
    private const string CredentialService = "VortexDQ Studio YouTube OAuth";
    private const string CredentialAccount = "refresh-token";
    private const string YouTubeScope = "https://www.googleapis.com/auth/youtube.readonly";
    private readonly object _sync = new();
    private readonly WindowsCredentialStore _credentials;
    private readonly HttpClient _httpClient;
    private readonly List<BroadcastChatLine> _messages = [];
    private CancellationTokenSource? _listenCancellation;
    private Task? _listenTask;
    private string? _accessToken;
    private DateTimeOffset _accessTokenExpiresAt;
    private string _status = "YouTube chat is not connected.";

    public YouTubeLiveChatService(WindowsCredentialStore credentials, HttpClient? httpClient = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _httpClient = httpClient ?? new HttpClient();
    }

    public event Action<IReadOnlyList<BroadcastChatLine>>? MessagesChanged;

    public event Action<string, string>? StatusChanged;

    public string Status
    {
        get
        {
            lock (_sync)
            {
                return _status;
            }
        }
    }

    public IReadOnlyList<BroadcastChatLine> Messages
    {
        get
        {
            lock (_sync)
            {
                return _messages.ToArray();
            }
        }
    }

    public async Task AuthorizeAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ValidateClientId(clientId);
        await StopAsync().ConfigureAwait(false);
        SetStatus("authorizing", "Complete Google sign-in in your browser to enable YouTube Live chat.");
        var refreshToken = await AuthorizeWithBrowserAsync(clientId.Trim(), cancellationToken).ConfigureAwait(false);
        _credentials.Set(CredentialService, CredentialAccount, refreshToken);
        lock (_sync)
        {
            _accessToken = null;
            _messages.Clear();
        }

        MessagesChanged?.Invoke([]);
        SetStatus("authorized", "YouTube chat is authorized. Start a live broadcast to receive messages.");
    }

    public async Task StartAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ValidateClientId(clientId);
        var refreshToken = _credentials.Get(CredentialService, CredentialAccount);
        if (string.IsNullOrWhiteSpace(refreshToken))
        {
            throw new InvalidOperationException("Connect a Google account for YouTube chat in Settings first.");
        }

        await StopAsync().ConfigureAwait(false);
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        SetStatus("connecting", "Looking for an active YouTube Live broadcast.");
        lock (_sync)
        {
            _messages.Clear();
            _listenCancellation = cancellation;
            _listenTask = Task.Run(() => ListenAsync(clientId.Trim(), cancellation.Token));
        }

        MessagesChanged?.Invoke([]);
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cancellation;
        Task? task;
        lock (_sync)
        {
            cancellation = _listenCancellation;
            task = _listenTask;
            _listenCancellation = null;
            _listenTask = null;
        }

        if (cancellation is null)
        {
            return;
        }

        cancellation.Cancel();
        if (task is not null)
        {
            await task.ConfigureAwait(false);
        }

        cancellation.Dispose();
        SetStatus("stopped", "YouTube chat connection stopped.");
    }

    public async Task DisconnectAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _credentials.Delete(CredentialService, CredentialAccount);
        lock (_sync)
        {
            _accessToken = null;
            _messages.Clear();
        }

        MessagesChanged?.Invoke([]);
        SetStatus("disconnected", "YouTube account disconnected.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }

    private async Task<string> AuthorizeWithBrowserAsync(string clientId, CancellationToken cancellationToken)
    {
        var port = GetAvailableLoopbackPort();
        var redirectUri = $"http://127.0.0.1:{port}/";
        var state = CreateRandomToken(32);
        var verifier = CreateRandomToken(48);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();
        using var authorizationTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        authorizationTimeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var registration = authorizationTimeout.Token.Register(listener.Stop);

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
            context = await listener.GetContextAsync().WaitAsync(authorizationTimeout.Token).ConfigureAwait(false);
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
        var tokenJson = await ReadJsonResponseAsync(tokenResponse, "Google OAuth", cancellationToken).ConfigureAwait(false);
        using (tokenJson)
        {
            if (!tokenJson.RootElement.TryGetProperty("refresh_token", out var refreshToken)
                || string.IsNullOrWhiteSpace(refreshToken.GetString()))
            {
                throw new InvalidDataException(
                    "Google did not return a refresh token. Revoke VortexDQ Studio in your Google account permissions, then connect again.");
            }

            return refreshToken.GetString()!;
        }
    }

    private async Task ListenAsync(string clientId, CancellationToken cancellationToken)
    {
        try
        {
            string? liveChatId = null;
            while (liveChatId is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                liveChatId = await FindActiveLiveChatIdAsync(clientId, cancellationToken).ConfigureAwait(false);
                if (liveChatId is null)
                {
                    SetStatus("waiting", "Waiting for an active YouTube Live broadcast with chat enabled.");
                    await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                }
            }

            SetStatus("connected", "Connected to the active YouTube Live chat.");
            string? pageToken = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                var response = await ReadLiveChatMessagesAsync(
                    clientId,
                    liveChatId,
                    pageToken,
                    cancellationToken).ConfigureAwait(false);
                pageToken = response.NextPageToken ?? pageToken;
                if (response.Messages.Count > 0)
                {
                    AddMessages(response.Messages);
                }

                if (response.IsOffline)
                {
                    SetStatus("stopped", "The YouTube Live chat has ended.");
                    return;
                }

                await Task.Delay(response.PollingInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (
            exception is HttpRequestException or JsonException or InvalidOperationException
                or InvalidDataException or IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception or HttpListenerException)
        {
            SetStatus("error", $"YouTube chat stopped: {exception.Message}");
        }
    }

    private async Task<string?> FindActiveLiveChatIdAsync(string clientId, CancellationToken cancellationToken)
    {
        using var response = await GetAuthorizedJsonAsync(
            clientId,
            "https://www.googleapis.com/youtube/v3/liveBroadcasts?part=snippet&mine=true&broadcastStatus=active&maxResults=50",
            cancellationToken).ConfigureAwait(false);
        if (!response.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("snippet", out var snippet)
                && snippet.TryGetProperty("liveChatId", out var liveChatId)
                && !string.IsNullOrWhiteSpace(liveChatId.GetString()))
            {
                return liveChatId.GetString();
            }
        }

        return null;
    }

    private async Task<LiveChatResponse> ReadLiveChatMessagesAsync(
        string clientId,
        string liveChatId,
        string? pageToken,
        CancellationToken cancellationToken)
    {
        var url = "https://www.googleapis.com/youtube/v3/liveChat/messages"
            + $"?liveChatId={Uri.EscapeDataString(liveChatId)}&part=snippet%2CauthorDetails&maxResults=200"
            + (string.IsNullOrWhiteSpace(pageToken) ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
        using var response = await GetAuthorizedJsonAsync(clientId, url, cancellationToken).ConfigureAwait(false);
        var root = response.RootElement;
        var messages = new List<BroadcastChatLine>();
        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("snippet", out var snippet)
                    || !snippet.TryGetProperty("displayMessage", out var displayMessage))
                {
                    continue;
                }

                var text = displayMessage.GetString();
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                var sender = item.TryGetProperty("authorDetails", out var authorDetails)
                    && authorDetails.TryGetProperty("displayName", out var displayName)
                    ? displayName.GetString()
                    : null;
                var sentAt = snippet.TryGetProperty("publishedAt", out var publishedAt)
                    && DateTimeOffset.TryParse(publishedAt.GetString(), out var parsedTime)
                        ? parsedTime
                        : DateTimeOffset.UtcNow;
                messages.Add(new BroadcastChatLine($"YouTube · {sender ?? "Viewer"}", text, sentAt));
            }
        }

        var nextPageToken = root.TryGetProperty("nextPageToken", out var nextToken)
            ? nextToken.GetString()
            : null;
        var pollingInterval = root.TryGetProperty("pollingIntervalMillis", out var interval)
            && interval.TryGetInt32(out var milliseconds)
                ? TimeSpan.FromMilliseconds(Math.Max(1000, milliseconds))
                : TimeSpan.FromSeconds(5);
        return new LiveChatResponse(
            messages,
            nextPageToken,
            pollingInterval,
            root.TryGetProperty("offlineAt", out _));
    }

    private async Task<JsonDocument> GetAuthorizedJsonAsync(
        string clientId,
        string url,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var accessToken = await GetAccessTokenAsync(
                clientId,
                forceRefresh: attempt > 0,
                cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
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
                return await ReadJsonResponseAsync(response, "YouTube API", cancellationToken).ConfigureAwait(false);
            }
        }

        throw new HttpRequestException("YouTube authorization expired. Reconnect the Google account in Settings.");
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
            ?? throw new InvalidOperationException("Connect a Google account for YouTube chat in Settings first.");
        using var response = await _httpClient.PostAsync(
            "https://oauth2.googleapis.com/token",
            new FormUrlEncodedContent(VortexDQStudio.Accounts.OAuthClients.WithGoogleSecret(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token",
            })),
            cancellationToken).ConfigureAwait(false);
        var tokenJson = await ReadJsonResponseAsync(response, "Google OAuth", cancellationToken).ConfigureAwait(false);
        using (tokenJson)
        {
            var root = tokenJson.RootElement;
            if (!root.TryGetProperty("access_token", out var token)
                || string.IsNullOrWhiteSpace(token.GetString()))
            {
                throw new InvalidDataException("Google OAuth did not return an access token.");
            }

            var accessToken = token.GetString()
                ?? throw new InvalidDataException("Google OAuth returned an empty access token.");
            var expiresIn = root.TryGetProperty("expires_in", out var expires)
                && expires.TryGetInt32(out var seconds)
                    ? seconds
                    : 3600;
            lock (_sync)
            {
                _accessToken = accessToken;
                _accessTokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
                if (root.TryGetProperty("refresh_token", out var updatedRefreshToken)
                    && !string.IsNullOrWhiteSpace(updatedRefreshToken.GetString()))
                {
                    _credentials.Set(CredentialService, CredentialAccount, updatedRefreshToken.GetString()!);
                }

                return accessToken;
            }
        }
    }

    private async Task<JsonDocument> ReadJsonResponseAsync(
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

    private void AddMessages(IEnumerable<BroadcastChatLine> messages)
    {
        IReadOnlyList<BroadcastChatLine> snapshot;
        lock (_sync)
        {
            _messages.AddRange(messages);
            if (_messages.Count > 200)
            {
                _messages.RemoveRange(0, _messages.Count - 200);
            }

            snapshot = _messages.ToArray();
        }

        MessagesChanged?.Invoke(snapshot);
    }

    private void SetStatus(string state, string detail)
    {
        lock (_sync)
        {
            _status = detail;
        }

        StatusChanged?.Invoke(state, detail);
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

    private sealed record LiveChatResponse(
        IReadOnlyList<BroadcastChatLine> Messages,
        string? NextPageToken,
        TimeSpan PollingInterval,
        bool IsOffline);
}
