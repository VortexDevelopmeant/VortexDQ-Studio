using System.Security.Cryptography;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VortexDQStudio.Services;

public sealed record RelayInvitation(string ShareText, DateTimeOffset ExpiresAt);

/// <summary>
/// A parsed invite. Version 2 invites name the relay they belong to, so a guest can get a relay
/// token with the invite itself; version 1 invites need a token from the relay's administrator.
/// </summary>
public sealed record RelayInvite(string HostClientId, string Code, Uri? RelayEndpoint);

public sealed record PendingRelayJoin(
    string RequestId,
    string RelayRequestId,
    string ClientId,
    string DisplayName,
    DateTimeOffset RequestedAt);

public sealed record RelayChatMessage(
    string Id,
    string SenderClientId,
    string SenderName,
    string Text,
    DateTimeOffset SentAt,
    bool IsOutgoing);

public sealed record RelayChatParticipant(string ClientId, string DisplayName);

public sealed class RelayInvitationManager
{
    private const int MaximumPendingRequests = 128;
    private static readonly Regex ClientIdPattern = new(
        "^[A-Za-z0-9._:-]{1,128}$",
        RegexOptions.CultureInvariant);
    private static readonly Regex CodePattern = new(
        "^[A-Za-z0-9_-]{43}$",
        RegexOptions.CultureInvariant);
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _invitations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRelayJoin> _pendingRequests = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _utcNow;
    private RelayInvitation? _currentInvitation;
    private string? _currentInvitationHash;

    public RelayInvitationManager(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public RelayInvitation? CurrentInvitation
    {
        get
        {
            var now = _utcNow().ToUniversalTime();
            lock (_sync)
            {
                RemoveExpiredInvitations(now);
                return _currentInvitation;
            }
        }
    }

    public RelayInvitation CreateInvitation(
        string hostClientId,
        TimeSpan? lifetime = null,
        Uri? relayEndpoint = null)
    {
        if (!ClientIdPattern.IsMatch(hostClientId))
        {
            throw new InvalidDataException("Relay client ID must contain 1–128 safe characters.");
        }

        var duration = lifetime ?? TimeSpan.FromHours(1);
        if (duration < TimeSpan.FromMinutes(1) || duration > TimeSpan.FromHours(24))
        {
            throw new InvalidDataException("Invitation expiry must be between 1 minute and 24 hours.");
        }

        var code = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        var now = _utcNow().ToUniversalTime();
        var expiresAt = now.Add(duration);
        var hash = HashCode(code);
        var invitation = new RelayInvitation(
            relayEndpoint is null
                ? $"VORTEXDQ-INVITE-V1|{hostClientId}|{code}"
                : $"VORTEXDQ-INVITE-V2|{RelayControlClient.ValidateEndpoint(relayEndpoint.AbsoluteUri).AbsoluteUri}|{hostClientId}|{code}",
            expiresAt);

        lock (_sync)
        {
            RemoveExpiredInvitations(now);
            _invitations.Clear();
            _invitations.Add(hash, expiresAt);
            _currentInvitation = invitation;
            _currentInvitationHash = hash;
        }

        return invitation;
    }

    public static (string HostClientId, string Code) ParseShareText(string shareText)
    {
        var invite = ParseInvite(shareText);
        return (invite.HostClientId, invite.Code);
    }

    public static RelayInvite ParseInvite(string shareText)
    {
        var parts = (shareText ?? "").Trim().Split('|');
        Uri? relay = null;
        if (parts.Length == 4 && parts[0] == "VORTEXDQ-INVITE-V2")
        {
            try
            {
                relay = RelayControlClient.ValidateEndpoint(parts[1]);
            }
            catch (InvalidDataException)
            {
                throw new InvalidDataException("Invitation text is invalid or incomplete.");
            }

            parts = [parts[0], parts[2], parts[3]];
        }
        else if (parts.Length != 3 || parts[0] != "VORTEXDQ-INVITE-V1")
        {
            throw new InvalidDataException("Invitation text is invalid or incomplete.");
        }

        if (!ClientIdPattern.IsMatch(parts[1]) || !CodePattern.IsMatch(parts[2]))
        {
            throw new InvalidDataException("Invitation text is invalid or incomplete.");
        }

        return new RelayInvite(parts[1], parts[2], relay);
    }

    /// <summary>The SHA-256 digest of an invite code (hex), the only form the relay service ever sees.</summary>
    public static string Digest(string code) => HashCode(code);

    public bool TryClaim(
        string code,
        string clientId,
        string relayRequestId,
        string displayName,
        out PendingRelayJoin? pendingRequest)
    {
        pendingRequest = null;
        var name = displayName.Trim();
        if (!ClientIdPattern.IsMatch(clientId)
            || !Regex.IsMatch(relayRequestId, "^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant)
            || name.Length is < 1 or > 80
            || name.Any(char.IsControl))
        {
            return false;
        }

        if (!CodePattern.IsMatch(code))
        {
            return false;
        }

        var hash = HashCode(code);
        var now = _utcNow().ToUniversalTime();
        lock (_sync)
        {
            RemoveExpiredInvitations(now);
            if (_pendingRequests.Count >= MaximumPendingRequests
                || _pendingRequests.Values.Any(request =>
                    string.Equals(request.ClientId, clientId, StringComparison.Ordinal)))
            {
                return false;
            }

            if (!_invitations.Remove(hash))
            {
                return false;
            }

            if (string.Equals(_currentInvitationHash, hash, StringComparison.Ordinal))
            {
                _currentInvitation = null;
                _currentInvitationHash = null;
            }

            pendingRequest = new PendingRelayJoin(
                Guid.NewGuid().ToString("N"),
                relayRequestId,
                clientId,
                name,
                now);
            _pendingRequests.Add(pendingRequest.RequestId, pendingRequest);
            return true;
        }
    }

    public IReadOnlyList<PendingRelayJoin> PendingRequests()
    {
        lock (_sync)
        {
            return _pendingRequests.Values
                .OrderBy(request => request.RequestedAt)
                .ToArray();
        }
    }

    public bool TryGetPendingRequest(string requestId, out PendingRelayJoin? request)
    {
        lock (_sync)
        {
            return _pendingRequests.TryGetValue(requestId, out request);
        }
    }

    public bool RemovePendingRequest(string requestId)
    {
        lock (_sync)
        {
            return _pendingRequests.Remove(requestId);
        }
    }

    public bool RevokeInvitation(string code)
    {
        if (!CodePattern.IsMatch(code))
        {
            return false;
        }

        lock (_sync)
        {
            var hash = HashCode(code);
            if (!_invitations.Remove(hash))
            {
                return false;
            }

            if (string.Equals(_currentInvitationHash, hash, StringComparison.Ordinal))
            {
                _currentInvitation = null;
                _currentInvitationHash = null;
            }

            return true;
        }
    }

    private void RemoveExpiredInvitations(DateTimeOffset now)
    {
        foreach (var invitation in _invitations
            .Where(item => item.Value <= now)
            .Select(item => item.Key)
            .ToArray())
        {
            _invitations.Remove(invitation);
        }

        if (_currentInvitation is { } current && current.ExpiresAt <= now)
        {
            _currentInvitation = null;
            _currentInvitationHash = null;
        }
    }

    private static string HashCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));
}

public sealed class RelayInvitationCoordinator : IAsyncDisposable
{
    private const int MaximumChatMessages = 200;
    private const int MaximumChatTextLength = 1000;
    private static readonly Regex RequestIdPattern = new(
        "^[A-Za-z0-9_-]{1,128}$",
        RegexOptions.CultureInvariant);
    private readonly RelayControlClient _client;
    private readonly RelayInvitationManager _invitations;
    private RelayTokenSource? _tokenSource;
    private readonly object _joinLock = new();
    private readonly SemaphoreSlim _requestResolutionLock = new(1, 1);
    private readonly Dictionary<string, string> _outgoingJoins = new(StringComparer.Ordinal);
    private readonly object _chatLock = new();
    private readonly Dictionary<string, string> _chatPeers = new(StringComparer.Ordinal);
    private readonly List<RelayChatMessage> _chatMessages = [];
    private string? _chatHostClientId;
    private string? _pendingChatHostClientId;
    private string _localDisplayName = "Guest";
    private string _joinStatus = "Connect to the relay, then request to join.";
    private string _joinState = "";
    // Guest side: the invite code last joined with and the guest client ID used for it. The
    // account service ties an invite to the first guest client ID that redeems it, so a retry
    // with the same invite must reuse that ID or the service refuses it as "already used".
    private string? _guestInviteCode;
    private string? _guestInviteClientId;

    public RelayInvitationCoordinator(RelayInvitationManager? invitations = null, RelayControlClient? client = null)
    {
        _client = client ?? new RelayControlClient();
        _invitations = invitations ?? new RelayInvitationManager();
        _client.StatusChanged += OnStatusChanged;
        _client.ControlReceived += OnControlReceived;
    }

    /// <summary>
    /// Host side: provides SRT credentials for an approved guest (publish for the guest, read for
    /// the host). Set by the app; when null, guests are approved for chat only.
    /// </summary>
    public Func<PendingRelayJoin, CancellationToken, Task<GuestMediaGrant>>? GuestMediaProvider { get; set; }

    /// <summary>Host side: an approved guest's camera stream can be read at this SRT URL.</summary>
    public event Action<GuestMediaGrant>? GuestMediaReady;

    /// <summary>Host side: a guest left the show or was removed (client ID, "left" or "removed").</summary>
    public event Action<string, string>? GuestDeparted;

    /// <summary>Guest side: the host removed this guest from the show (the reason, possibly empty).</summary>
    public event Action<string>? RemovedByHost;

    /// <summary>Guest side: the host sent credentials; start publishing the webcam and microphone.</summary>
    public event Action<GuestMediaGrant>? MediaGrantReceived;

    /// <summary>
    /// Host side: an approved guest reported how sending is going (client ID, state, detail), so
    /// the host sees the guest's own error instead of only "no stream".
    /// </summary>
    public event Action<string, string, string>? GuestStatusReported;

    public event Action<string, string>? StatusChanged;

    public event Action<IReadOnlyList<PendingRelayJoin>>? PendingRequestsChanged;

    public event Action<string, string>? JoinStatusChanged;

    public event Action<IReadOnlyList<RelayChatMessage>>? ChatMessagesChanged;

    public event Action<IReadOnlyList<RelayChatParticipant>>? ChatParticipantsChanged;

    public string Status => _client.Status;

    public string ClientId => _client.ClientId;

    public string JoinStatus => _joinStatus;

    /// <summary>
    /// True when this computer is connected as a guest with this invite and the join is waiting
    /// for, or has, the host's approval. Joining again would only end that session.
    /// </summary>
    public bool IsInShow(string shareText)
    {
        RelayInvite invite;
        try
        {
            invite = RelayInvitationManager.ParseInvite(shareText);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        return IsGuestSession
            && _client.IsConnected
            && string.Equals(_guestInviteCode, invite.Code, StringComparison.Ordinal)
            && string.Equals(_client.ClientId, _guestInviteClientId, StringComparison.Ordinal)
            && (_joinState is "pending" or "approved");
    }

    public bool IsConnected => _client.IsConnected;

    public RelayInvitation? CurrentInvitation => _invitations.CurrentInvitation;

    public IReadOnlyList<PendingRelayJoin> PendingRequests => _invitations.PendingRequests();

    public IReadOnlyList<RelayChatMessage> ChatMessages
    {
        get
        {
            lock (_chatLock)
            {
                return _chatMessages.ToArray();
            }
        }
    }

    public IReadOnlyList<RelayChatParticipant> ChatParticipants
    {
        get
        {
            lock (_chatLock)
            {
                if (_chatHostClientId is not null)
                {
                    return [new RelayChatParticipant(_chatHostClientId, "Host")];
                }

                return _chatPeers
                    .Select(peer => new RelayChatParticipant(peer.Key, peer.Value))
                    .ToArray();
            }
        }
    }

    public Task ConnectAsync(
        string endpoint,
        string clientId,
        string token,
        CancellationToken cancellationToken = default) =>
        ConnectAsync(endpoint, clientId, () => token, cancellationToken);

    /// <summary>Connects with a token provider so a replacement token (refresh, reconnect) is picked up.</summary>
    public async Task ConnectAsync(
        string endpoint,
        string clientId,
        Func<string?> tokenProvider,
        CancellationToken cancellationToken = default)
    {
        RelayControlClient.ValidateTokenFormat(tokenProvider());
        await DisconnectAsync().ConfigureAwait(false);
        await _client.ConnectAsync(endpoint, clientId, tokenProvider, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects with tokens from a VortexDQ account relay: the first is fetched now and the
    /// connection keeps getting renewed ones, so it does not end when a token expires.
    /// </summary>
    public async Task ConnectWithCredentialsAsync(
        string endpoint,
        string clientId,
        Func<CancellationToken, Task<RelayCredential>> fetchToken,
        CancellationToken cancellationToken = default)
    {
        RelayControlClient.ValidateEndpoint(endpoint);
        await DisconnectAsync().ConfigureAwait(false);
        var source = new RelayTokenSource(fetchToken);
        try
        {
            var credential = await source.StartAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(credential.ClientId, clientId, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The relay service issued a token for a different client ID.");
            }

            _tokenSource = source;
            await _client.ConnectAsync(endpoint, clientId, () => source.Current, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (ReferenceEquals(_tokenSource, source))
            {
                _tokenSource = null;
            }

            source.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Guest side of a version 2 invite: gets a relay token with the invite, connects to the
    /// invite's relay and asks the host to approve. A guest client ID is made once per invite (so
    /// a studio's own ID is never reused) and reused when the same invite is joined again, which
    /// the account service requires. Joining an invite this computer is already in, while that
    /// session is still connected and not ended, changes nothing.
    /// </summary>
    public async Task JoinWithInviteAsync(
        string shareText,
        string displayName,
        Func<Uri, string, string, CancellationToken, Task<RelayCredential>> guestToken,
        CancellationToken cancellationToken = default)
    {
        var invite = RelayInvitationManager.ParseInvite(shareText);
        if (invite.RelayEndpoint is null)
        {
            throw new InvalidDataException(
                "This invite is for a relay that needs a token from its administrator. Connect with that token first, then request to join.");
        }

        var name = displayName.Trim();
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl))
        {
            throw new InvalidDataException("Enter a display name of 1–80 characters.");
        }

        if (IsInShow(shareText))
        {
            return;
        }

        if (!string.Equals(_guestInviteCode, invite.Code, StringComparison.Ordinal) || _guestInviteClientId is null)
        {
            _guestInviteCode = invite.Code;
            _guestInviteClientId = "guest-" + Guid.NewGuid().ToString("N");
        }

        var guestClientId = _guestInviteClientId;
        var service = AccountRelay.ServiceFor(invite.RelayEndpoint);
        IsGuestSession = true;
        await ConnectWithCredentialsAsync(
            invite.RelayEndpoint.AbsoluteUri,
            guestClientId,
            cancellation => guestToken(service, invite.Code, guestClientId, cancellation),
            cancellationToken).ConfigureAwait(false);
        // Connecting replaces the previous connection through DisconnectAsync, which ends any guest
        // session; this connection is the guest session.
        IsGuestSession = true;
        await RequestToJoinAsync(shareText, name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates an invite for the account relay and registers it there, so the guest can connect with it.</summary>
    public async Task<RelayInvitation> CreateAccountInvitationAsync(
        string hostClientId,
        Uri relayEndpoint,
        Func<string, DateTimeOffset, CancellationToken, Task> register,
        CancellationToken cancellationToken = default)
    {
        if (!_client.IsConnected || !string.Equals(_client.ClientId, hostClientId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Connect this studio to the relay before creating an invite.");
        }

        var invitation = _invitations.CreateInvitation(hostClientId, relayEndpoint: relayEndpoint);
        var code = RelayInvitationManager.ParseInvite(invitation.ShareText).Code;
        try
        {
            await register(RelayInvitationManager.Digest(code), invitation.ExpiresAt, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _invitations.RevokeInvitation(code);
            throw;
        }

        return invitation;
    }

    public RelayConnectionState State => _client.State;

    public RelayFailure LastFailure => _client.LastFailure;

    public double? RoundTripMilliseconds => _client.RoundTripMilliseconds;

    public IReadOnlyList<string> Peers => _client.Peers;

    public string Room => _client.Room;

    public DateTimeOffset? TokenExpiresAt => _client.TokenExpiresAt;

    /// <summary>
    /// True while this computer takes part in another studio's show as a guest (from joining
    /// with an invite until leaving, being removed or disconnecting). The host's automatic relay
    /// connection must not replace a guest session.
    /// </summary>
    public bool IsGuestSession { get; private set; }

    /// <summary>Which client ID the relay connection speaks as ("" when not connected).</summary>
    public string ConnectedClientId => _client.IsConnected ? _client.ClientId : "";

    public async Task DisconnectAsync()
    {
        IsGuestSession = false;
        await _client.DisconnectAsync().ConfigureAwait(false);
        var source = _tokenSource;
        _tokenSource = null;
        source?.Dispose();
    }

    public RelayInvitation CreateInvitation(string hostClientId)
    {
        if (_client.IsConnected
            && !string.Equals(_client.ClientId, hostClientId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The invite client ID must match the connected relay identity.");
        }

        return _invitations.CreateInvitation(hostClientId);
    }

    public RelayInvitation CreateInvitation() => CreateInvitation(_client.ClientId);

    public void RevokeInvitation(string shareText)
    {
        var (hostClientId, code) = RelayInvitationManager.ParseShareText(shareText);
        if (!string.Equals(hostClientId, _client.ClientId, StringComparison.Ordinal))
        {
            throw new InvalidDataException("This invitation was not created by the connected host.");
        }

        if (!_invitations.RevokeInvitation(code))
        {
            throw new InvalidOperationException("This invitation is no longer active.");
        }
    }

    public async Task RequestToJoinAsync(
        string shareText,
        string displayName,
        CancellationToken cancellationToken = default)
    {
        if (!_client.IsConnected)
        {
            throw new InvalidOperationException("Connect to the relay before requesting to join.");
        }

        var (hostClientId, code) = RelayInvitationManager.ParseShareText(shareText);
        if (string.Equals(hostClientId, _client.ClientId, StringComparison.Ordinal))
        {
            throw new InvalidDataException("You cannot use your own invitation.");
        }

        var requestId = Guid.NewGuid().ToString("N");
        lock (_joinLock)
        {
            _outgoingJoins[requestId] = hostClientId;
        }

        lock (_chatLock)
        {
            _pendingChatHostClientId = hostClientId;
            _localDisplayName = displayName.Trim();
        }

        SetJoinStatus("pending", "Join request sent. Waiting for the host to approve it.");
        try
        {
            await _client.SendControlAsync(hostClientId, new
            {
                @event = "invite_request",
                version = 1,
                request_id = requestId,
                code,
                display_name = displayName,
            }, cancellationToken);
        }
        catch
        {
            lock (_joinLock)
            {
                _outgoingJoins.Remove(requestId);
            }

            lock (_chatLock)
            {
                if (string.Equals(_pendingChatHostClientId, hostClientId, StringComparison.Ordinal))
                {
                    _pendingChatHostClientId = null;
                }
            }

            SetJoinStatus("error", "Could not send the join request.");
            throw;
        }
    }

    public async Task ResolveRequestAsync(
        string requestId,
        bool approved,
        CancellationToken cancellationToken = default)
    {
        await _requestResolutionLock.WaitAsync(cancellationToken);
        try
        {
            if (!_invitations.TryGetPendingRequest(requestId, out var request) || request is null)
            {
                throw new InvalidOperationException("This join request is no longer pending.");
            }

            await _client.SendControlAsync(request.ClientId, new
            {
                @event = "invite_response",
                request_id = request.RelayRequestId,
                status = approved ? "approved" : "rejected",
            }, cancellationToken);

            if (approved)
            {
                lock (_chatLock)
                {
                    _chatPeers[request.ClientId] = request.DisplayName;
                }

                NotifyChatParticipantsChanged();
                if (GuestMediaProvider is { } provider)
                {
                    try
                    {
                        var grant = await provider(request, cancellationToken);
                        await _client.SendControlAsync(request.ClientId, new
                        {
                            @event = "media_grant",
                            srt_host = grant.SrtHost,
                            srt_port = grant.SrtPort,
                            stream = grant.StreamName,
                            publish_token = grant.PublishToken,
                            display_name = grant.DisplayName,
                        }, cancellationToken);
                        GuestMediaReady?.Invoke(grant);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        StatusChanged?.Invoke("error", $"{request.DisplayName} was approved, but their camera could not be connected: {exception.Message}");
                    }
                }
            }

            if (_invitations.RemovePendingRequest(requestId))
            {
                PendingRequestsChanged?.Invoke(PendingRequests);
            }
        }
        finally
        {
            _requestResolutionLock.Release();
        }
    }

    /// <summary>Host side: removes an approved guest from the show and tells their app to stop sending.</summary>
    public async Task RemoveGuestAsync(string guestClientId, string? reason = null, CancellationToken cancellationToken = default)
    {
        bool known;
        lock (_chatLock)
        {
            known = _chatPeers.Remove(guestClientId);
        }

        if (known)
        {
            NotifyChatParticipantsChanged();
        }

        if (_client.IsConnected)
        {
            try
            {
                await _client.SendControlAsync(guestClientId, new
                {
                    @event = "guest_removed",
                    reason = (reason ?? "").Trim() is { Length: > 0 and <= 200 } text ? text : "",
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException
                or System.Net.WebSockets.WebSocketException)
            {
                // The guest may already be gone; removing them from the show is what matters.
            }
        }

        GuestDeparted?.Invoke(guestClientId, "removed");
    }

    /// <summary>Guest side: leaves the host's show (the host stops showing this guest).</summary>
    public async Task LeaveShowAsync(CancellationToken cancellationToken = default)
    {
        string? host;
        lock (_chatLock)
        {
            host = _chatHostClientId;
            _chatHostClientId = null;
            _pendingChatHostClientId = null;
        }

        if (host is not null && _client.IsConnected)
        {
            try
            {
                await _client.SendControlAsync(host, new { @event = "guest_left" }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException
                or System.Net.WebSockets.WebSocketException)
            {
            }
        }

        IsGuestSession = false;
        NotifyChatParticipantsChanged();
        SetJoinStatus("left", "You left the show. Paste an invite to join again.");
    }

    public async Task SendChatMessageAsync(
        string text,
        CancellationToken cancellationToken = default)
    {
        if (!_client.IsConnected)
        {
            throw new InvalidOperationException("Connect to the relay before sending chat messages.");
        }

        var messageText = text.Trim();
        if (messageText.Length is < 1 or > MaximumChatTextLength
            || messageText.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t'))
        {
            throw new InvalidDataException("Chat messages must contain 1–1000 characters and no control characters.");
        }

        string[] targets;
        string senderName;
        lock (_chatLock)
        {
            targets = _chatHostClientId is not null
                ? [_chatHostClientId]
                : _chatPeers.Keys.ToArray();
            senderName = _chatHostClientId is not null ? _localDisplayName : "Host";
        }

        if (targets.Length == 0)
        {
            throw new InvalidOperationException("Invite and approve a guest before starting a chat.");
        }

        var messageId = Guid.NewGuid().ToString("N");
        var sentAt = DateTimeOffset.UtcNow;
        foreach (var targetClientId in targets)
        {
            await _client.SendControlAsync(targetClientId, new
            {
                @event = "chat_message",
                version = 1,
                message_id = messageId,
                sender_id = _client.ClientId,
                sender_name = senderName,
                text = messageText,
                sent_at = sentAt.ToUnixTimeMilliseconds(),
            }, cancellationToken);
        }

        AddChatMessage(new RelayChatMessage(
            messageId,
            _client.ClientId,
            "You",
            messageText,
            sentAt,
            IsOutgoing: true));
    }

    public async ValueTask DisposeAsync()
    {
        _client.StatusChanged -= OnStatusChanged;
        _client.ControlReceived -= OnControlReceived;
        await _client.DisposeAsync();
        _requestResolutionLock.Dispose();
    }

    private void OnStatusChanged(string state, string detail) =>
        StatusChanged?.Invoke(state, detail);

    private void OnControlReceived(string senderClientId, JsonElement data)
    {
        if (!TryGetString(data, "event", out var eventName))
        {
            return;
        }

        if (eventName == "invite_request")
        {
            HandleJoinRequest(senderClientId, data);
            return;
        }

        if (eventName == "invite_response")
        {
            HandleJoinResponse(senderClientId, data);
            return;
        }

        if (eventName == "chat_message")
        {
            HandleChatMessage(senderClientId, data);
            return;
        }

        if (eventName == "media_grant")
        {
            HandleMediaGrant(senderClientId, data);
            return;
        }

        if (eventName == "guest_status")
        {
            HandleGuestStatus(senderClientId, data);
            return;
        }

        if (eventName == "guest_removed")
        {
            // Only the host that approved this guest can remove it.
            lock (_chatLock)
            {
                if (!string.Equals(_chatHostClientId, senderClientId, StringComparison.Ordinal))
                {
                    return;
                }

                _chatHostClientId = null;
            }

            var reason = TryGetString(data, "reason", out var text) && text.Length <= 200 ? text : "";
            IsGuestSession = false;
            NotifyChatParticipantsChanged();
            SetJoinStatus("removed", reason.Length > 0 ? $"The host removed you from the show: {reason}" : "The host removed you from the show.");
            RemovedByHost?.Invoke(reason);
            return;
        }

        if (eventName == "guest_left")
        {
            // Only a guest this host approved can leave.
            bool known;
            lock (_chatLock)
            {
                known = _chatPeers.Remove(senderClientId);
            }

            if (known)
            {
                NotifyChatParticipantsChanged();
                GuestDeparted?.Invoke(senderClientId, "left");
            }
        }
    }

    /// <summary>
    /// Guest side: tells the approving host how sending is going ("starting", "live",
    /// "reconnecting", "error", ...). Best effort: a failed report never affects sending.
    /// </summary>
    public async Task ReportToHostAsync(string state, string detail, CancellationToken cancellationToken = default)
    {
        string? host;
        lock (_chatLock)
        {
            host = _chatHostClientId;
        }

        if (!IsGuestSession || host is null || !_client.IsConnected)
        {
            return;
        }

        try
        {
            await _client.SendControlAsync(host, new
            {
                @event = "guest_status",
                state = CleanStatus(state, 20),
                detail = CleanStatus(detail, MaxGuestStatusLength),
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Reporting is diagnostics only.
        }
    }

    public const int MaxGuestStatusLength = 300;

    private static string CleanStatus(string text, int max)
    {
        var clean = new string((text ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..(max - 1)] + "…";
    }

    private void HandleGuestStatus(string senderClientId, JsonElement data)
    {
        // Only guests this host approved may report.
        lock (_chatLock)
        {
            if (!_chatPeers.ContainsKey(senderClientId) || _chatHostClientId is not null)
            {
                return;
            }
        }

        if (!TryGetString(data, "state", out var state) || !Regex.IsMatch(state, "^[a-z_]{1,20}$", RegexOptions.CultureInvariant))
        {
            return;
        }

        var detail = TryGetString(data, "detail", out var text) ? CleanStatus(text, MaxGuestStatusLength) : "";
        GuestStatusReported?.Invoke(senderClientId, state, detail);
    }

    private void HandleMediaGrant(string senderClientId, JsonElement data)
    {
        // Only the host that approved this guest may tell it where to send its camera.
        lock (_chatLock)
        {
            if (!string.Equals(_chatHostClientId, senderClientId, StringComparison.Ordinal))
            {
                return;
            }
        }

        if (!TryGetString(data, "srt_host", out var host)
            || Uri.CheckHostName(host) == UriHostNameType.Unknown
            || !data.TryGetProperty("srt_port", out var portElement)
            || !portElement.TryGetInt32(out var port) || port is < 1 or > 65535
            || !TryGetString(data, "stream", out var stream)
            || !Regex.IsMatch(stream, "^[A-Za-z0-9_-]{1,96}$", RegexOptions.CultureInvariant)
            || !TryGetString(data, "publish_token", out var token)
            || token.Length is < 16 or > 2048)
        {
            _ = ReportToHostAsync("error", "Got the approval, but the send details from the host were not valid.");
            return;
        }

        var name = TryGetString(data, "display_name", out var displayName) ? displayName : "Guest";
        SetJoinStatus("approved", "Approved. Sending your camera and microphone to the host's show.");
        MediaGrantReceived?.Invoke(new GuestMediaGrant(senderClientId, name, host, port, stream, token, ReadUrl: null));
    }

    private void HandleJoinRequest(string senderClientId, JsonElement data)
    {
        if (!TryGetString(data, "request_id", out var relayRequestId)
            || !RequestIdPattern.IsMatch(relayRequestId)
            || !TryGetString(data, "code", out var code)
            || !TryGetString(data, "display_name", out var displayName)
            || !data.TryGetProperty("version", out var version)
            || !version.TryGetInt32(out var versionNumber)
            || versionNumber != 1)
        {
            return;
        }

        if (_invitations.TryClaim(
            code,
            senderClientId,
            relayRequestId,
            displayName,
            out _))
        {
            PendingRequestsChanged?.Invoke(PendingRequests);
            return;
        }

        _ = SendInvalidInvitationResponseAsync(senderClientId, relayRequestId);
    }

    private async Task SendInvalidInvitationResponseAsync(string senderClientId, string relayRequestId)
    {
        try
        {
            await _client.SendControlAsync(senderClientId, new
            {
                @event = "invite_response",
                request_id = relayRequestId,
                status = "rejected",
                message = "Invitation is invalid, expired, or already used.",
            });
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or IOException or WebSocketException)
        {
            StatusChanged?.Invoke("error", $"Could not return invitation status: {exception.Message}");
        }
    }

    private void HandleJoinResponse(string senderClientId, JsonElement data)
    {
        if (!TryGetString(data, "request_id", out var requestId)
            || !TryGetString(data, "status", out var responseStatus)
            || responseStatus is not ("approved" or "rejected"))
        {
            return;
        }

        string expectedHost;
        lock (_joinLock)
        {
            if (!_outgoingJoins.TryGetValue(requestId, out var hostClientId)
                || hostClientId is null
                || !string.Equals(hostClientId, senderClientId, StringComparison.Ordinal))
            {
                return;
            }

            expectedHost = hostClientId;
            _outgoingJoins.Remove(requestId);
        }

        var message = responseStatus == "approved"
            ? "The host approved your invitation. Waiting for the host to connect your camera…"
            : TryGetString(data, "message", out var reason)
                ? reason
                : "The host declined the invitation.";
        if (responseStatus == "rejected")
        {
            lock (_chatLock)
            {
                if (string.Equals(_pendingChatHostClientId, expectedHost, StringComparison.Ordinal))
                {
                    _pendingChatHostClientId = null;
                }
            }

            NotifyChatParticipantsChanged();
        }
        else
        {
            lock (_chatLock)
            {
                if (string.Equals(_pendingChatHostClientId, expectedHost, StringComparison.Ordinal))
                {
                    _pendingChatHostClientId = null;
                    _chatHostClientId = expectedHost;
                    _chatPeers[expectedHost] = "Host";
                }
            }

            NotifyChatParticipantsChanged();
        }

        SetJoinStatus(responseStatus, message);
    }

    private void HandleChatMessage(string senderClientId, JsonElement data)
    {
        if (!data.TryGetProperty("version", out var version)
            || !version.TryGetInt32(out var versionNumber)
            || versionNumber != 1
            || !TryGetString(data, "message_id", out var messageId)
            || !Regex.IsMatch(messageId, "^[A-Fa-f0-9]{32}$", RegexOptions.CultureInvariant)
            || !TryGetString(data, "sender_id", out var claimedSenderId)
            || !TryGetString(data, "sender_name", out var senderName)
            || !TryGetString(data, "text", out var text)
            || text.Length > MaximumChatTextLength
            || text.Any(character => char.IsControl(character) && character is not '\r' and not '\n' and not '\t')
            || !data.TryGetProperty("sent_at", out var sentAtElement)
            || !sentAtElement.TryGetInt64(out var sentAtMilliseconds))
        {
            return;
        }

        bool isHost;
        string displayName;
        lock (_chatLock)
        {
            isHost = _chatHostClientId is null;
            if (isHost)
            {
                if (!_chatPeers.TryGetValue(senderClientId, out var participantName)
                    || !string.Equals(claimedSenderId, senderClientId, StringComparison.Ordinal)
                    || !string.Equals(senderName, participantName, StringComparison.Ordinal))
                {
                    return;
                }

                displayName = participantName;
            }
            else
            {
                if (!string.Equals(senderClientId, _chatHostClientId, StringComparison.Ordinal))
                {
                    return;
                }

                displayName = string.Equals(claimedSenderId, senderClientId, StringComparison.Ordinal)
                    ? "Host"
                    : senderName;
            }
        }

        if (sentAtMilliseconds < DateTimeOffset.MinValue.ToUnixTimeMilliseconds()
            || sentAtMilliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
        {
            return;
        }

        var sentAt = DateTimeOffset.FromUnixTimeMilliseconds(sentAtMilliseconds);
        var chatMessage = new RelayChatMessage(
            messageId,
            claimedSenderId,
            displayName,
            text,
            sentAt,
            IsOutgoing: false);
        AddChatMessage(chatMessage);

        if (isHost)
        {
            _ = ForwardChatMessageAsync(senderClientId, messageId, claimedSenderId, displayName, text, sentAtMilliseconds);
        }
    }

    private async Task ForwardChatMessageAsync(
        string senderClientId,
        string messageId,
        string claimedSenderId,
        string senderName,
        string text,
        long sentAtMilliseconds)
    {
        string[] targets;
        lock (_chatLock)
        {
            targets = _chatPeers.Keys
                .Where(clientId => !string.Equals(clientId, senderClientId, StringComparison.Ordinal))
                .ToArray();
        }

        foreach (var targetClientId in targets)
        {
            try
            {
                await _client.SendControlAsync(targetClientId, new
                {
                    @event = "chat_message",
                    version = 1,
                    message_id = messageId,
                    sender_id = claimedSenderId,
                    sender_name = senderName,
                    text,
                    sent_at = sentAtMilliseconds,
                });
            }
            catch (Exception exception) when (
                exception is InvalidOperationException or InvalidDataException or IOException or WebSocketException)
            {
                StatusChanged?.Invoke("error", $"Could not forward a chat message to {targetClientId}: {exception.Message}");
            }
        }
    }

    private void AddChatMessage(RelayChatMessage message)
    {
        IReadOnlyList<RelayChatMessage> snapshot;
        lock (_chatLock)
        {
            if (_chatMessages.Any(existing => existing.Id == message.Id))
            {
                return;
            }

            _chatMessages.Add(message);
            if (_chatMessages.Count > MaximumChatMessages)
            {
                _chatMessages.RemoveAt(0);
            }

            snapshot = _chatMessages.ToArray();
        }

        ChatMessagesChanged?.Invoke(snapshot);
    }

    private void NotifyChatParticipantsChanged() =>
        ChatParticipantsChanged?.Invoke(ChatParticipants);

    private void SetJoinStatus(string state, string detail)
    {
        _joinStatus = detail;
        _joinState = state;
        JoinStatusChanged?.Invoke(state, detail);
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = "";
        if (!element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? "";
        return value.Length > 0;
    }
}

/// <summary>
/// Where an approved guest sends its webcam and microphone (SRT publish, used by the guest) and
/// where the host reads it (<see cref="ReadUrl"/>, host side only; it contains a read token).
/// </summary>
public sealed record GuestMediaGrant(
    string GuestClientId,
    string DisplayName,
    string SrtHost,
    int SrtPort,
    string StreamName,
    string PublishToken,
    string? ReadUrl)
{
    public string PublishUrl =>
        $"srt://{SrtHost}:{SrtPort}?mode=caller&latency=500000&streamid={Uri.EscapeDataString($"publish:{StreamName}:any:{PublishToken}")}";

    public override string ToString() => $"{DisplayName} ({StreamName})";
}
