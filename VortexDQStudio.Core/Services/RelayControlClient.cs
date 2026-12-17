using System.Buffers;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VortexDQStudio.Services;

/// <summary>Explicit relay connection states shown in the UI.</summary>
public enum RelayConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Failed,
}

/// <summary>Why the relay refused or dropped the connection, for a useful message.</summary>
public enum RelayFailure
{
    None,
    InvalidToken,
    TokenRejected,
    TokenExpired,
    IdentityMismatch,
    Network,
    Protocol,
}

/// <summary>
/// The outbound, TLS-validated WebSocket connection to the VortexDQ relay. It reconnects with
/// backoff after network loss, refreshes the token before it expires, and stops (Failed) when
/// the relay rejects the token instead of retrying a credential that cannot work.
/// </summary>
public sealed class RelayControlClient : IAsyncDisposable
{
    public const int MinimumTokenLength = 20;
    private const int MaximumMessageBytes = 1_048_576;
    private static readonly Regex ClientIdPattern = new("^[A-Za-z0-9._:-]{1,128}$", RegexOptions.CultureInvariant);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _sync = new();
    private readonly Func<Uri, string, CancellationToken, Task<WebSocket>> _connect;
    private readonly Dictionary<string, long> _pendingPings = new(StringComparer.Ordinal);
    private WebSocket? _socket;
    private CancellationTokenSource? _lifetime;
    private Task? _supervisor;
    private RelayConnectionState _state = RelayConnectionState.Disconnected;

    public RelayControlClient(Func<Uri, string, CancellationToken, Task<WebSocket>>? connect = null)
    {
        _connect = connect ?? ConnectWebSocketAsync;
    }

    /// <summary>(state as lower-case text, detail) — kept for existing listeners.</summary>
    public event Action<string, string>? StatusChanged;

    public event Action<RelayConnectionState, RelayFailure, string>? StateChanged;

    public event Action<string, JsonElement>? ControlReceived;

    public event Action<IReadOnlyList<string>>? PeersChanged;

    public string ClientId { get; private set; } = "";

    public string Room { get; private set; } = "";

    public string Status { get; private set; } = "Not connected to the relay.";

    public RelayConnectionState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public RelayFailure LastFailure { get; private set; }

    public bool IsConnected => State == RelayConnectionState.Connected && _socket?.State == WebSocketState.Open;

    /// <summary>Last measured round trip to the relay, in milliseconds.</summary>
    public double? RoundTripMilliseconds { get; private set; }

    public DateTimeOffset? TokenExpiresAt { get; private set; }

    public IReadOnlyList<string> Peers { get; private set; } = [];

    /// <summary>
    /// Connects and keeps the connection alive until <see cref="DisconnectAsync"/>. Throws when
    /// the first attempt fails (so the caller can show why); later drops reconnect on their own.
    /// </summary>
    public Task ConnectAsync(string endpoint, string clientId, string token, CancellationToken cancellationToken = default) =>
        ConnectAsync(endpoint, clientId, () => token, cancellationToken);

    public async Task ConnectAsync(string endpoint, string clientId, Func<string?> tokenProvider, CancellationToken cancellationToken = default)
    {
        var uri = ValidateEndpoint(endpoint);
        if (!ClientIdPattern.IsMatch(clientId))
        {
            throw new InvalidDataException("The relay client ID must contain 1–128 letters, numbers, dots, colons, dashes or underscores.");
        }

        ValidateTokenFormat(tokenProvider());

        // One connect at a time. Two overlapping connects (automatic reconnection and a click on
        // Connect) each started a reconnect loop; the first was orphaned, never stopped, and the
        // two loops kept replacing each other at the relay under the same client ID.
        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Task firstAttemptTask;
        CancellationTokenRegistration registration;
        try
        {
            // The same relay and client ID is already connecting or connected: join that attempt
            // instead of tearing it down (tearing it down is what made two callers fight).
            var key = $"{uri.AbsoluteUri}|{clientId}";
            lock (_sync)
            {
                if (_lifetime is { IsCancellationRequested: false } && _connectionKey == key && _firstAttempt is { } inProgress
                    && State is not RelayConnectionState.Failed and not RelayConnectionState.Disconnected)
                {
                    registration = default;
                    firstAttemptTask = inProgress;
                    goto Joined;
                }
            }

            await DisconnectAsync().ConfigureAwait(false);
            var lifetime = new CancellationTokenSource();
            var firstAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                _lifetime = lifetime;
                ClientId = clientId;
                _connectionKey = key;
                _firstAttempt = firstAttempt.Task;
                _supervisor = Task.Run(() => SuperviseAsync(uri, clientId, tokenProvider, firstAttempt, lifetime.Token));
            }

            registration = cancellationToken.Register(() => firstAttempt.TrySetCanceled(cancellationToken));
            firstAttemptTask = firstAttempt.Task;
        Joined:;
        }
        finally
        {
            _connectGate.Release();
        }

        using (registration)
        {
            await firstAttemptTask.ConfigureAwait(false);
        }
    }

    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private string? _connectionKey;
    private Task? _firstAttempt;

    /// <summary>Checks that a pasted value can be a relay-signed token before it is used or saved.</summary>
    public static void ValidateTokenFormat(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidDataException("No relay token is saved for this client ID. Paste the token your relay administrator issued for it.");
        }

        if (token.Length < MinimumTokenLength || token.Length > 8192 || token.Any(char.IsWhiteSpace) || token.Any(char.IsControl))
        {
            throw new InvalidDataException($"That is not a relay token: tokens are signed by the relay, at least {MinimumTokenLength} characters long and contain no spaces. Paste the full token your relay administrator issued.");
        }
    }

    public async Task SendControlAsync(string targetClientId, object data, CancellationToken cancellationToken = default)
    {
        if (!ClientIdPattern.IsMatch(targetClientId))
        {
            throw new InvalidDataException("Relay target client ID is invalid.");
        }

        var message = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "control",
            to = targetClientId,
            id = Guid.NewGuid().ToString("N"),
            data,
        });
        await SendRawAsync(message, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks the relay who is in the room; the answer also measures the round trip.</summary>
    public async Task RequestPeersAsync(CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_pendingPings)
        {
            _pendingPings[id] = Stopwatch.GetTimestamp();
            if (_pendingPings.Count > 32)
            {
                _pendingPings.Remove(_pendingPings.Keys.First());
            }
        }

        await SendRawAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "peers", id }), cancellationToken).ConfigureAwait(false);
    }

    public async Task DisconnectAsync()
    {
        CancellationTokenSource? lifetime;
        Task? supervisor;
        WebSocket? socket;
        lock (_sync)
        {
            lifetime = _lifetime;
            supervisor = _supervisor;
            socket = _socket;
            _lifetime = null;
            _supervisor = null;
        }

        if (lifetime is null)
        {
            return;
        }

        if (socket?.State == WebSocketState.Open)
        {
            try
            {
                using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Client disconnecting", closeTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        lifetime.Cancel();
        if (supervisor is not null)
        {
            try
            {
                await supervisor.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        lifetime.Dispose();
        SetState(RelayConnectionState.Disconnected, RelayFailure.None, "Disconnected from the relay.");
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }

    private async Task SuperviseAsync(Uri uri, string clientId, Func<string?> tokenProvider, TaskCompletionSource firstAttempt, CancellationToken token)
    {
        var delay = TimeSpan.FromSeconds(1);
        var attempt = 0;
        while (!token.IsCancellationRequested)
        {
            SetState(attempt == 0 ? RelayConnectionState.Connecting : RelayConnectionState.Reconnecting, RelayFailure.None,
                attempt == 0 ? "Connecting to the relay…" : $"Reconnecting to the relay (attempt {attempt})…");
            var currentToken = tokenProvider();
            var connectedAt = Stopwatch.GetTimestamp();
            try
            {
                ValidateTokenFormat(currentToken);
                await RunConnectionAsync(uri, clientId, currentToken!, tokenProvider, firstAttempt, token).ConfigureAwait(false);
                if (token.IsCancellationRequested)
                {
                    return;
                }

                // The relay closed the connection: reconnect.
                LastFailure = RelayFailure.Network;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is WebSocketException or IOException or InvalidDataException
                or JsonException or TimeoutException or OperationCanceledException or HttpRequestException)
            {
                var (failure, message) = Describe(exception);
                LastFailure = failure;
                if (failure is RelayFailure.InvalidToken or RelayFailure.TokenRejected or RelayFailure.IdentityMismatch or RelayFailure.Protocol
                    || failure == RelayFailure.TokenExpired && tokenProvider() == currentToken)
                {
                    // Retrying a credential the relay refused cannot succeed and may get the
                    // client rate-limited: stop and say what to do.
                    SetState(RelayConnectionState.Failed, failure, message);
                    firstAttempt.TrySetException(new InvalidOperationException(message, exception));
                    return;
                }

                if (!firstAttempt.Task.IsCompleted)
                {
                    SetState(RelayConnectionState.Failed, failure, message);
                    firstAttempt.TrySetException(new InvalidOperationException(message, exception));
                    return;
                }

                SetState(RelayConnectionState.Reconnecting, failure, $"{message} Retrying in {delay.TotalSeconds:0} s.");
            }
            finally
            {
                lock (_sync)
                {
                    _socket?.Dispose();
                    _socket = null;
                }
            }

            attempt++;
            if (Stopwatch.GetElapsedTime(connectedAt) > TimeSpan.FromMinutes(1))
            {
                delay = TimeSpan.FromSeconds(1);
            }

            try
            {
                await Task.Delay(delay * (0.8 + Random.Shared.NextDouble() * 0.4), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }

    private async Task RunConnectionAsync(Uri uri, string clientId, string token, Func<string?> tokenProvider, TaskCompletionSource firstAttempt, CancellationToken cancellation)
    {
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        var socket = await _connect(uri, token, connectTimeout.Token).ConfigureAwait(false);
        lock (_sync)
        {
            _socket = socket;
        }

        using var welcomeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        welcomeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        var welcome = await ReceiveJsonAsync(socket, welcomeTimeout.Token).ConfigureAwait(false);
        var (room, expiresAt, clockOffset) = ValidateWelcome(welcome, clientId);
        Room = room;
        TokenExpiresAt = DateTimeOffset.FromUnixTimeSeconds(expiresAt);
        SetState(RelayConnectionState.Connected, RelayFailure.None, $"Connected to the relay as {clientId} in room {room}.");
        firstAttempt.TrySetResult();

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var receive = ReceiveLoopAsync(socket, connection.Token);
        var maintenance = MaintainAsync(socket, token, tokenProvider, expiresAt, clockOffset, connection.Token);
        var finished = await Task.WhenAny(receive, maintenance).ConfigureAwait(false);
        connection.Cancel();
        await Task.WhenAll(Swallow(receive), Swallow(maintenance)).ConfigureAwait(false);
        await finished.ConfigureAwait(false);
    }

    private async Task MaintainAsync(WebSocket socket, string token, Func<string?> tokenProvider, long expiresAt, double clockOffset, CancellationToken cancellation)
    {
        var lastPing = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 30;
        var offered = token;
        while (!cancellation.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(false);

            // The relay confirms a refreshed token with its new expiry ("refreshed"), which moves
            // TokenExpiresAt; every later renewal is offered the same way.
            var validUntil = Math.Max(expiresAt, TokenExpiresAt?.ToUnixTimeSeconds() ?? 0);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + clockOffset;
            if (now >= validUntil)
            {
                throw new InvalidDataException("token expired");
            }

            if (now >= validUntil - 60)
            {
                var replacement = tokenProvider();
                if (!string.IsNullOrWhiteSpace(replacement) && replacement != offered)
                {
                    await SendRawAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "refresh", id = Guid.NewGuid().ToString("N"), token = replacement }), cancellation).ConfigureAwait(false);
                    offered = replacement;
                }
            }

            if (Stopwatch.GetElapsedTime(lastPing) > TimeSpan.FromSeconds(15))
            {
                lastPing = Stopwatch.GetTimestamp();
                await RequestPeersAsync(cancellation).ConfigureAwait(false);
            }
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            var message = await ReceiveJsonAsync(socket, cancellation).ConfigureAwait(false);
            if (!message.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            switch (typeElement.GetString())
            {
                case "control"
                    when message.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.String
                        && ClientIdPattern.IsMatch(from.GetString() ?? "")
                        && message.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object:
                    ControlReceived?.Invoke(from.GetString()!, data.Clone());
                    break;
                case "peers":
                    RecordRoundTrip(message);
                    if (message.TryGetProperty("peers", out var peers) && peers.ValueKind == JsonValueKind.Array)
                    {
                        Peers = peers.EnumerateArray().Where(peer => peer.ValueKind == JsonValueKind.String).Select(peer => peer.GetString()!).ToArray();
                        PeersChanged?.Invoke(Peers);
                    }

                    break;
                case "ack":
                    RecordRoundTrip(message);
                    break;
                case "refreshed" when message.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var refreshedUntil):
                    TokenExpiresAt = DateTimeOffset.FromUnixTimeSeconds(refreshedUntil);
                    SetState(RelayConnectionState.Connected, RelayFailure.None, "Relay token refreshed.");
                    break;
                case "error":
                    var code = message.TryGetProperty("code", out var codeElement) ? codeElement.ToString() : "unknown";
                    SetState(State, RelayFailure.None, $"The relay reported an error ({code}).");
                    break;
            }
        }
    }

    private void RecordRoundTrip(JsonElement message)
    {
        if (!message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
        {
            return;
        }

        lock (_pendingPings)
        {
            if (_pendingPings.Remove(id.GetString()!, out var sent))
            {
                RoundTripMilliseconds = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
            }
        }
    }

    private async Task SendRawAsync(byte[] message, CancellationToken cancellationToken)
    {
        if (message.Length > MaximumMessageBytes)
        {
            throw new InvalidDataException("Relay message exceeds the size limit.");
        }

        WebSocket? socket;
        lock (_sync)
        {
            socket = _socket;
        }

        if (socket?.State != WebSocketState.Open || State != RelayConnectionState.Connected)
        {
            throw new InvalidOperationException("Connect to the relay first.");
        }

        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    internal static (RelayFailure Failure, string Message) Describe(Exception exception)
    {
        var text = exception.Message;
        if (exception is InvalidDataException data && data.Message.StartsWith("That is not a relay token", StringComparison.Ordinal)
            || exception is InvalidDataException { Message: var missing } && missing.StartsWith("No relay token", StringComparison.Ordinal))
        {
            return (RelayFailure.InvalidToken, text);
        }

        if (text.Contains("'401'", StringComparison.Ordinal) || text.Contains("403", StringComparison.Ordinal))
        {
            return (RelayFailure.TokenRejected,
                "The relay rejected this token (HTTP 401). It is not valid for this client ID, was revoked, or belongs to another relay. "
                + "Paste a current signed token issued for this exact client ID; Studio cannot generate relay tokens itself.");
        }

        if (text.Contains("token expired", StringComparison.OrdinalIgnoreCase) || text.Contains("4401", StringComparison.Ordinal))
        {
            return (RelayFailure.TokenExpired, "The relay token has expired. Paste a new token from your relay administrator.");
        }

        if (text.Contains("did not confirm this client identity", StringComparison.Ordinal))
        {
            return (RelayFailure.IdentityMismatch, "The relay accepted the token for a different identity, room or scope than this studio's client ID. Ask for a token issued for this client ID.");
        }

        if (exception is JsonException or InvalidDataException)
        {
            return (RelayFailure.Protocol, $"The relay sent something this version does not understand: {text}");
        }

        return (RelayFailure.Network, exception is OperationCanceledException or TimeoutException
            ? "The relay did not answer in time. Check your internet connection."
            : $"Could not reach the relay: {text}");
    }

    public static Uri ValidateEndpoint(string endpoint)
    {
        // WSS only; unencrypted WS is accepted for a relay on this computer (a local test server).
        if (!Uri.TryCreate(endpoint?.Trim(), UriKind.Absolute, out var uri)
            || !(uri.Scheme == "wss" || uri.Scheme == "ws" && uri.IsLoopback)
            || !uri.AbsolutePath.EndsWith("/relay", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidDataException("Relay endpoint must be a WSS URL ending in /relay.");
        }

        return uri;
    }

    public static string DescribeConnectionFailure(WebSocketException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return Describe(exception).Message;
    }

    internal static (string Room, long ExpiresAt, double ClockOffsetSeconds) ValidateWelcome(JsonElement message, string expectedClientId)
    {
        if (!message.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String
            || type.GetString() != "welcome"
            || !message.TryGetProperty("cid", out var cid)
            || cid.ValueKind != JsonValueKind.String
            || cid.GetString() != expectedClientId
            || !message.TryGetProperty("scope", out var scopes)
            || scopes.ValueKind != JsonValueKind.Array
            || !scopes.EnumerateArray().Any(scope => scope.ValueKind == JsonValueKind.String && scope.GetString() == "recv")
            || !scopes.EnumerateArray().Any(scope => scope.ValueKind == JsonValueKind.String && scope.GetString() == "send")
            || !message.TryGetProperty("room", out var room)
            || room.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(room.GetString())
            || !message.TryGetProperty("exp", out var expiry)
            || !expiry.TryGetInt64(out var expiresAt)
            || !message.TryGetProperty("server_time", out var serverTime)
            || !serverTime.TryGetDouble(out var serverTimeMilliseconds)
            || serverTimeMilliseconds <= 0
            || expiresAt <= serverTimeMilliseconds / 1000)
        {
            throw new InvalidDataException("Relay welcome did not confirm this client identity, room, scopes, and token expiry.");
        }

        var offset = serverTimeMilliseconds / 1000 - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        return (room.GetString()!, expiresAt, offset);
    }

    private static async Task<WebSocket> ConnectWebSocketAsync(Uri uri, string token, CancellationToken cancellationToken)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        try
        {
            await socket.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task<JsonElement> ReceiveJsonAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var message = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    var code = (int?)result.CloseStatus;
                    throw new WebSocketException(code == 4401
                        ? "Relay closed the connection: token expired (4401)."
                        : $"Relay closed the connection ({code}).");
                }

                if (result.MessageType != WebSocketMessageType.Text)
                {
                    throw new InvalidDataException("Binary relay messages are not supported.");
                }

                if (message.Length + result.Count > MaximumMessageBytes)
                {
                    throw new InvalidDataException("Relay message exceeds the size limit.");
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            using var document = JsonDocument.Parse(message.ToArray());
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("Relay message must be a JSON object.");
            }

            return document.RootElement.Clone();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private void SetState(RelayConnectionState state, RelayFailure failure, string detail)
    {
        lock (_sync)
        {
            _state = state;
        }

        if (failure != RelayFailure.None)
        {
            LastFailure = failure;
        }

        Status = detail;
        StateChanged?.Invoke(state, failure, detail);
        StatusChanged?.Invoke(state switch
        {
            RelayConnectionState.Connected => "connected",
            RelayConnectionState.Connecting => "connecting",
            RelayConnectionState.Reconnecting => "reconnecting",
            RelayConnectionState.Failed => "error",
            _ => "disconnected",
        }, detail);
    }

    private static async Task Swallow(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or WebSocketException or IOException
            or InvalidDataException or JsonException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }
}
