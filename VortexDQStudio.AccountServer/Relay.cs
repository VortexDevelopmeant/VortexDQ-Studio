using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VortexDQStudio.AccountServer;

/// <summary>An invite's guest pass after redemption: the host's room and how long the guest may stay.</summary>
public sealed record RelayPass(string Room, string HostClientId, DateTimeOffset SessionEndsAt)
{
    /// <summary>How long a guest who joined with an invite can keep renewing its relay token.</summary>
    public static TimeSpan GuestSession { get; } = TimeSpan.FromHours(12);
}

public sealed record RelayClaims(string ClientId, string Room, string Role, long ExpiresAt);

/// <summary>
/// Relay tokens: HS256 JWTs signed with a key derived from the account signing key, so an
/// account access token is never accepted as a relay token or the other way round.
/// </summary>
public sealed partial class RelayTokens
{
    public const string Audience = "vortexdq-relay";
    private readonly byte[] _key;
    private readonly string _issuer;
    private readonly TimeProvider _time;

    public RelayTokens(byte[] accountKey, string issuer, TimeProvider time)
    {
        _key = HMACSHA256.HashData(accountKey, "vortexdq-relay-token-v1"u8);
        _issuer = issuer;
        _time = time;
    }

    public static TimeSpan Lifetime { get; } = TimeSpan.FromHours(1);

    public static bool IsClientId(string? value) => value is not null && ClientIdPattern().IsMatch(value);

    public static string RoomFor(string userId) => "u-" + userId;

    public (string Token, DateTimeOffset ExpiresAt) Issue(string clientId, string room, string role, DateTimeOffset? notAfter = null)
    {
        var now = _time.GetUtcNow();
        var expires = now + Lifetime;
        if (notAfter is { } limit && limit < expires)
        {
            expires = limit;
        }

        var header = Secrets.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var payload = Secrets.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["iss"] = _issuer,
            ["aud"] = Audience,
            ["cid"] = clientId,
            ["room"] = room,
            ["role"] = role,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = expires.ToUnixTimeSeconds(),
        }));
        var signature = Secrets.Base64Url(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes($"{header}.{payload}")));
        return ($"{header}.{payload}.{signature}", expires);
    }

    /// <summary>The claims of a valid, unexpired relay token from this issuer, or null.</summary>
    public RelayClaims? Validate(string? token)
    {
        var parts = (token ?? "").Split('.');
        if (parts.Length != 3 || token!.Length > 4096)
        {
            return null;
        }

        try
        {
            var expected = HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));
            if (!CryptographicOperations.FixedTimeEquals(expected, Secrets.FromBase64Url(parts[2])))
            {
                return null;
            }

            using var payload = JsonDocument.Parse(Secrets.FromBase64Url(parts[1]));
            var root = payload.RootElement;
            var claims = new RelayClaims(
                root.GetProperty("cid").GetString() ?? "",
                root.GetProperty("room").GetString() ?? "",
                root.GetProperty("role").GetString() ?? "",
                root.GetProperty("exp").GetInt64());
            return root.GetProperty("iss").GetString() == _issuer
                && root.GetProperty("aud").GetString() == Audience
                && IsClientId(claims.ClientId)
                && claims.Room.Length > 0
                && claims.ExpiresAt > _time.GetUtcNow().ToUnixTimeSeconds()
                    ? claims
                    : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex ClientIdPattern();
}

/// <summary>
/// The VortexDQ relay: a WebSocket control channel between a studio and its guests. Every
/// connection proves a relay token for one client ID in one room; messages only travel inside
/// that room and carry the sender ID set here, so they cannot be forged. It is the protocol the
/// Studio app speaks (welcome, control, ack, peers, refresh, refreshed, error; close 4401 when a
/// token runs out). It carries invites, approvals and chat, not audio or video.
/// </summary>
public sealed partial class RelayHub
{
    public const int MaximumMessageBytes = 64 * 1024;
    public const int MaximumPeersPerRoom = 64;
    private const int HeartbeatSeconds = 20;
    private static readonly string[] Scope = ["recv", "send"];
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, RelayPeer>> _rooms = new(StringComparer.Ordinal);
    private readonly RelayTokens _tokens;
    private readonly TimeProvider _time;
    private readonly ILogger<RelayHub> _logger;

    public RelayHub(RelayTokens tokens, TimeProvider time, ILogger<RelayHub> logger)
    {
        _tokens = tokens;
        _time = time;
        _logger = logger;
    }

    public int ConnectionCount => _rooms.Values.Sum(room => room.Count);

    public async Task HandleAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            await RejectAsync(context, StatusCodes.Status401Unauthorized, "missing token");
            return;
        }

        if (_tokens.Validate(header["Bearer ".Length..].Trim()) is not { } claims)
        {
            await RejectAsync(context, StatusCodes.Status401Unauthorized, "invalid token");
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            await RejectAsync(context, StatusCodes.Status426UpgradeRequired, "websocket required");
            return;
        }

        var room = _rooms.GetOrAdd(claims.Room, _ => new ConcurrentDictionary<string, RelayPeer>(StringComparer.Ordinal));
        if (room.Count >= MaximumPeersPerRoom && !room.ContainsKey(claims.ClientId))
        {
            await RejectAsync(context, StatusCodes.Status503ServiceUnavailable, "room full");
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var peer = new RelayPeer(claims.ClientId, claims.Room, socket, claims.ExpiresAt);
        RelayPeer? replaced = null;
        room.AddOrUpdate(claims.ClientId, peer, (_, existing) =>
        {
            replaced = existing;
            return peer;
        });
        if (replaced is not null)
        {
            // The same studio connected again (a second window or a reconnect): the newest wins.
            await replaced.CloseAsync((WebSocketCloseStatus)4409, "replaced by a newer connection");
        }

        _logger.LogInformation("relay: {Role} connected to a room ({Peers} connected)", claims.Role, room.Count);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var expiry = WatchExpiryAsync(peer, lifetime.Token);
        try
        {
            await peer.SendAsync(new
            {
                type = "welcome",
                cid = claims.ClientId,
                room = claims.Room,
                scope = Scope,
                exp = claims.ExpiresAt,
                heartbeat = HeartbeatSeconds,
                server_time = _time.GetUtcNow().ToUnixTimeMilliseconds(),
            }, lifetime.Token);
            await ReceiveLoopAsync(peer, room, lifetime.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
        }
        finally
        {
            lifetime.Cancel();
            await expiry;
            room.TryRemove(new KeyValuePair<string, RelayPeer>(claims.ClientId, peer));
            if (room.IsEmpty)
            {
                _rooms.TryRemove(new KeyValuePair<string, ConcurrentDictionary<string, RelayPeer>>(claims.Room, room));
            }

            _logger.LogInformation("relay: {Role} left a room", claims.Role);
        }
    }

    private async Task ReceiveLoopAsync(RelayPeer peer, ConcurrentDictionary<string, RelayPeer> room, CancellationToken cancellation)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (peer.Socket.State == WebSocketState.Open && !cancellation.IsCancellationRequested)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await peer.Socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await peer.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye");
                    return;
                }

                if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > MaximumMessageBytes)
                {
                    await peer.CloseAsync(WebSocketCloseStatus.MessageTooBig, "text messages of at most 64 KB");
                    return;
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            if (!peer.TryTakeMessageAllowance(_time.GetUtcNow()))
            {
                if (peer.RateLimitStrikes > 20)
                {
                    await peer.CloseAsync(WebSocketCloseStatus.PolicyViolation, "too many messages");
                    return;
                }

                await peer.SendAsync(new { type = "error", code = "rate_limited" }, cancellation);
                continue;
            }

            await HandleMessageAsync(peer, room, message.ToArray(), cancellation);
        }
    }

    private async Task HandleMessageAsync(RelayPeer peer, ConcurrentDictionary<string, RelayPeer> room, byte[] bytes, CancellationToken cancellation)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            await peer.SendAsync(new { type = "error", code = "invalid_json" }, cancellation);
            return;
        }

        using (document)
        {
            var root = document.RootElement;
            var id = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var idElement)
                && idElement.ValueKind == JsonValueKind.String && IdPattern().IsMatch(idElement.GetString()!)
                    ? idElement.GetString()
                    : null;
            var type = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("type", out var typeElement)
                && typeElement.ValueKind == JsonValueKind.String
                    ? typeElement.GetString()
                    : null;
            switch (type)
            {
                case "control":
                    await ForwardControlAsync(peer, room, root, id, cancellation);
                    break;
                case "peers":
                    await peer.SendAsync(new
                    {
                        type = "peers",
                        id,
                        peers = room.Keys.Where(clientId => clientId != peer.ClientId).Order(StringComparer.Ordinal).ToArray(),
                    }, cancellation);
                    break;
                case "refresh":
                    var replacement = root.TryGetProperty("token", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
                        ? _tokens.Validate(tokenElement.GetString())
                        : null;
                    if (replacement is null || replacement.ClientId != peer.ClientId || replacement.Room != peer.Room)
                    {
                        await peer.SendAsync(new { type = "error", id, code = "invalid_token" }, cancellation);
                        break;
                    }

                    peer.ExpiresAt = Math.Max(peer.ExpiresAt, replacement.ExpiresAt);
                    await peer.SendAsync(new { type = "refreshed", id, exp = peer.ExpiresAt, scope = Scope }, cancellation);
                    break;
                default:
                    await peer.SendAsync(new { type = "error", id, code = "unknown_type" }, cancellation);
                    break;
            }
        }
    }

    private static async Task ForwardControlAsync(RelayPeer peer, ConcurrentDictionary<string, RelayPeer> room, JsonElement root, string? id, CancellationToken cancellation)
    {
        if (!root.TryGetProperty("to", out var toElement) || toElement.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            await peer.SendAsync(new { type = "error", id, code = "invalid_control" }, cancellation);
            return;
        }

        var to = toElement.GetString()!;
        var forwarded = JsonSerializer.SerializeToUtf8Bytes(new { type = "control", from = peer.ClientId, id, data });
        RelayPeer[] targets;
        if (to is "room" or "*")
        {
            targets = room.Values.Where(other => other != peer).ToArray();
        }
        else if (RelayTokens.IsClientId(to) && room.TryGetValue(to, out var target) && target != peer)
        {
            targets = [target];
        }
        else
        {
            await peer.SendAsync(new { type = "error", id, code = "peer_not_found" }, cancellation);
            return;
        }

        foreach (var target in targets)
        {
            await target.TrySendRawAsync(forwarded);
        }

        await peer.SendAsync(new { type = "ack", id }, cancellation);
    }

    private async Task WatchExpiryAsync(RelayPeer peer, CancellationToken cancellation)
    {
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var remaining = DateTimeOffset.FromUnixTimeSeconds(peer.ExpiresAt) - _time.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                {
                    await peer.CloseAsync((WebSocketCloseStatus)4401, "token expired");
                    return;
                }

                await Task.Delay(remaining < TimeSpan.FromSeconds(30) ? remaining : TimeSpan.FromSeconds(30), _time, cancellation);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task RejectAsync(HttpContext context, int status, string error)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { error });
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();
}

internal sealed class RelayPeer(string clientId, string room, WebSocket socket, long expiresAt)
{
    private const double MessagesPerSecond = 20;
    private const double Burst = 60;
    private readonly SemaphoreSlim _send = new(1, 1);
    private double _allowance = Burst;
    private DateTimeOffset _lastRefill = DateTimeOffset.MinValue;

    public string ClientId { get; } = clientId;

    public string Room { get; } = room;

    public WebSocket Socket { get; } = socket;

    public long ExpiresAt { get; set; } = expiresAt;

    public int RateLimitStrikes { get; private set; }

    public bool TryTakeMessageAllowance(DateTimeOffset now)
    {
        if (_lastRefill != DateTimeOffset.MinValue)
        {
            _allowance = Math.Min(Burst, _allowance + (now - _lastRefill).TotalSeconds * MessagesPerSecond);
        }

        _lastRefill = now;
        if (_allowance < 1)
        {
            RateLimitStrikes++;
            return false;
        }

        _allowance--;
        return true;
    }

    public Task SendAsync(object message, CancellationToken cancellation) =>
        SendRawAsync(JsonSerializer.SerializeToUtf8Bytes(message), cancellation);

    /// <summary>Delivers to another peer; a slow or closed peer never blocks the sender for long.</summary>
    public async Task TrySendRawAsync(byte[] message)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await SendRawAsync(message, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            Socket.Abort();
        }
    }

    public async Task CloseAsync(WebSocketCloseStatus status, string reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _send.WaitAsync(timeout.Token);
            try
            {
                if (Socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await Socket.CloseOutputAsync(status, reason, timeout.Token);
                }
            }
            finally
            {
                _send.Release();
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            Socket.Abort();
        }
    }

    private async Task SendRawAsync(byte[] message, CancellationToken cancellation)
    {
        await _send.WaitAsync(cancellation);
        try
        {
            if (Socket.State == WebSocketState.Open)
            {
                await Socket.SendAsync(new ReadOnlyMemory<byte>(message), WebSocketMessageType.Text, true, cancellation);
            }
        }
        finally
        {
            _send.Release();
        }
    }
}
