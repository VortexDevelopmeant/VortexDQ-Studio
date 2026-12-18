using System.Net.Http.Json;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using VortexDQStudio.Accounts;
using VortexDQStudio.Services;

namespace VortexDQStudio.Tests.Accounts;

/// <summary>
/// The relay inside the account service, end to end: the real service in-process, the app's own
/// relay client, coordinator and account client talking to it over WebSockets.
/// </summary>
public sealed class AccountRelayTests : IDisposable
{
    private const string Password = "correct horse 42";
    private const string Endpoint = "ws://localhost/relay";
    private readonly AccountServerFactory _server = new();

    public void Dispose() => _server.Dispose();

    [Fact]
    public async Task AGuestJoinsWithOnlyTheInviteAndChatsWithTheApprovedHost()
    {
        using var host = await SignedInAsync("host@example.com");
        await using var studio = Coordinator();
        await studio.ConnectWithCredentialsAsync(Endpoint, "studio-host1", token => host.GetRelayTokenAsync("studio-host1", token));
        Assert.True(studio.IsConnected);
        Assert.StartsWith("u-", studio.Room, StringComparison.Ordinal);

        var invitation = await studio.CreateAccountInvitationAsync(
            "studio-host1",
            new Uri(Endpoint),
            (digest, expires, token) => host.RegisterRelayInviteAsync("studio-host1", digest, expires, token));
        Assert.StartsWith($"VORTEXDQ-INVITE-V2|{Endpoint}|studio-host1|", invitation.ShareText, StringComparison.Ordinal);

        var requested = Signal<IReadOnlyList<PendingRelayJoin>>(handler => studio.PendingRequestsChanged += handler, requests => requests.Count > 0);
        await using var guest = Coordinator();
        var approved = Signal<string>(handler => guest.JoinStatusChanged += (state, _) => handler(state), state => state == "approved");
        await guest.JoinWithInviteAsync(invitation.ShareText, "Guest One", GuestToken);
        Assert.True(guest.IsConnected);
        Assert.Equal(studio.Room, guest.Room);
        Assert.StartsWith("guest-", guest.ClientId, StringComparison.Ordinal);

        var request = Assert.Single(await requested);
        Assert.Equal("Guest One", request.DisplayName);
        await studio.ResolveRequestAsync(request.RequestId, approved: true);
        await approved;

        var hostHears = Signal<IReadOnlyList<RelayChatMessage>>(handler => studio.ChatMessagesChanged += handler, messages => messages.Any(message => message.Text == "hello host"));
        await guest.SendChatMessageAsync("hello host");
        Assert.Equal("Guest One", (await hostHears).Single(message => message.Text == "hello host").SenderName);

        var guestHears = Signal<IReadOnlyList<RelayChatMessage>>(handler => guest.ChatMessagesChanged += handler, messages => messages.Any(message => message.Text == "hi guest"));
        await studio.SendChatMessageAsync("hi guest");
        await guestHears;

        // The invite now belongs to that guest: someone else cannot use it.
        var reuse = await Assert.ThrowsAsync<AccountException>(() => GuestToken(AccountRelay.ServiceFor(new Uri(Endpoint)), RelayInvitationManager.ParseInvite(invitation.ShareText).Code, "guest-someone-else", default));
        Assert.Equal("invite_invalid", reuse.Code);
    }

    [Fact]
    public async Task AnApprovedGuestGetsItsCameraCredentialAndTheHostCanReadIt()
    {
        // Regression: approving a guest used to end at "configure your media feed separately",
        // so the guest never appeared on the host's stream.
        using var host = await SignedInAsync("media-host@example.com");
        await using var studio = Coordinator();
        await studio.ConnectWithCredentialsAsync(Endpoint, "studio-media1", token => host.GetRelayTokenAsync("studio-media1", token));
        studio.GuestMediaProvider = async (request, token) =>
        {
            var media = await host.GetMediaCredentialsAsync([("g-test", "publish"), ("g-test", "read")], token);
            var publish = media.Credentials.Single(credential => credential.Action == "publish");
            var read = media.Credentials.Single(credential => credential.Action == "read");
            return new GuestMediaGrant(request.ClientId, request.DisplayName, media.SrtHost, media.SrtPort, publish.Name, publish.Token,
                $"srt://{media.SrtHost}:{media.SrtPort}?streamid=read:{read.Name}:any:{read.Token}");
        };
        var invitation = await studio.CreateAccountInvitationAsync(
            "studio-media1",
            new Uri(Endpoint),
            (digest, expires, token) => host.RegisterRelayInviteAsync("studio-media1", digest, expires, token));

        var requested = Signal<IReadOnlyList<PendingRelayJoin>>(handler => studio.PendingRequestsChanged += handler, requests => requests.Count > 0);
        var hostReady = Signal<GuestMediaGrant>(handler => studio.GuestMediaReady += handler, _ => true);
        await using var guest = Coordinator();
        var guestGrant = Signal<GuestMediaGrant>(handler => guest.MediaGrantReceived += handler, _ => true);
        await guest.JoinWithInviteAsync(invitation.ShareText, "Camera Guest", GuestToken);
        var request = Assert.Single(await requested);
        await studio.ResolveRequestAsync(request.RequestId, approved: true);

        var received = await guestGrant;
        var ready = await hostReady;
        Assert.Equal("Camera Guest", ready.DisplayName);
        Assert.Equal(guest.ClientId, ready.GuestClientId);
        Assert.Equal(ready.StreamName, received.StreamName);
        Assert.Null(received.ReadUrl); // the guest never gets the host's read credential
        Assert.Contains("publish%3A", received.PublishUrl, StringComparison.Ordinal);

        // The media server (MediaMTX auth hook) accepts the guest's token only to publish its own stream.
        using var http = _server.CreateClient();
        var allowed = await http.PostAsJsonAsync("/v1/media/auth", new { password = received.PublishToken, action = "publish", path = received.StreamName });
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var readAttempt = await http.PostAsJsonAsync("/v1/media/auth", new { password = received.PublishToken, action = "read", path = received.StreamName });
        Assert.Equal(HttpStatusCode.Unauthorized, readAttempt.StatusCode);
    }

    [Fact]
    public async Task TheHostCanRemoveAGuestAndAGuestCanLeave()
    {
        using var host = await SignedInAsync("kick-host@example.com");
        await using var studio = Coordinator();
        await studio.ConnectWithCredentialsAsync(Endpoint, "studio-kick1", token => host.GetRelayTokenAsync("studio-kick1", token));

        async Task<(RelayInvitationCoordinator Guest, string ClientId)> JoinAsync(string name)
        {
            var invitation = await studio.CreateAccountInvitationAsync("studio-kick1", new Uri(Endpoint),
                (digest, expires, token) => host.RegisterRelayInviteAsync("studio-kick1", digest, expires, token));
            var requested = Signal<IReadOnlyList<PendingRelayJoin>>(handler => studio.PendingRequestsChanged += handler, requests => requests.Count > 0);
            var guest = Coordinator();
            var approved = Signal<string>(handler => guest.JoinStatusChanged += (state, _) => handler(state), state => state == "approved");
            await guest.JoinWithInviteAsync(invitation.ShareText, name, GuestToken);
            await studio.ResolveRequestAsync(Assert.Single(await requested).RequestId, approved: true);
            await approved;
            return (guest, guest.ClientId);
        }

        // Kick: the guest is told, and is no longer a participant.
        var (kicked, kickedId) = await JoinAsync("Kicked Guest");
        await using (kicked)
        {
            var removed = Signal<string>(handler => kicked.RemovedByHost += handler, _ => true);
            var departedKick = Signal<string>(handler => studio.GuestDeparted += (id, why) => handler($"{id}|{why}"), value => value.StartsWith(kickedId, StringComparison.Ordinal));
            await studio.RemoveGuestAsync(kickedId, "Thanks for joining");
            Assert.Equal("Thanks for joining", await removed);
            Assert.Equal($"{kickedId}|removed", await departedKick);
            Assert.DoesNotContain(studio.ChatParticipants, participant => participant.ClientId == kickedId);
        }

        // Leave: the host hears it from that guest.
        var (leaving, leavingId) = await JoinAsync("Leaving Guest");
        await using (leaving)
        {
            var departed = Signal<string>(handler => studio.GuestDeparted += (id, why) => handler($"{id}|{why}"), value => value.StartsWith(leavingId, StringComparison.Ordinal));
            await leaving.LeaveShowAsync();
            Assert.Equal($"{leavingId}|left", await departed);
            Assert.Contains("left the show", leaving.JoinStatus, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OverlappingConnectsSettleIntoOneStableConnection()
    {
        // Regression: automatic reconnection plus a click on Connect left two reconnect loops
        // running under one client ID, and they replaced each other at the relay forever.
        using var host = await SignedInAsync("race-host@example.com");
        await using var studio = Coordinator();
        var states = new System.Collections.Concurrent.ConcurrentQueue<string>();
        studio.StatusChanged += (state, _) => states.Enqueue(state);
        await Task.WhenAll(
            studio.ConnectWithCredentialsAsync(Endpoint, "studio-race1", token => host.GetRelayTokenAsync("studio-race1", token)),
            studio.ConnectWithCredentialsAsync(Endpoint, "studio-race1", token => host.GetRelayTokenAsync("studio-race1", token)));
        Assert.True(studio.IsConnected);
        while (states.TryDequeue(out _))
        {
        }

        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.True(studio.IsConnected);
        Assert.DoesNotContain(states, state => state is "reconnecting" or "connecting" or "failed");
    }

    [Fact]
    public async Task AJoinedGuestStaysAGuestSession()
    {
        using var host = await SignedInAsync("flag-host@example.com");
        await using var studio = Coordinator();
        await studio.ConnectWithCredentialsAsync(Endpoint, "studio-flag1", token => host.GetRelayTokenAsync("studio-flag1", token));
        var invitation = await studio.CreateAccountInvitationAsync("studio-flag1", new Uri(Endpoint),
            (digest, expires, token) => host.RegisterRelayInviteAsync("studio-flag1", digest, expires, token));
        await using var guest = Coordinator();
        await guest.JoinWithInviteAsync(invitation.ShareText, "Flag Guest", GuestToken);
        Assert.True(guest.IsGuestSession); // the host's automatic relay connection must leave it alone
        await guest.LeaveShowAsync();
        Assert.False(guest.IsGuestSession);
    }

    // 2026-12-18: the host only saw "no stream" while the guest's app failed to start sending; the
    // guest now reports its own state, and only an approved guest's report reaches the host.
    [Fact]
    public async Task AnApprovedGuestsStatusReachesTheHost()
    {
        using var host = await SignedInAsync("report-host@example.com");
        await using var studio = Coordinator();
        await studio.ConnectWithCredentialsAsync(Endpoint, "studio-report1", token => host.GetRelayTokenAsync("studio-report1", token));
        var invitation = await studio.CreateAccountInvitationAsync("studio-report1", new Uri(Endpoint),
            (digest, expires, token) => host.RegisterRelayInviteAsync("studio-report1", digest, expires, token));
        var requested = Signal<IReadOnlyList<PendingRelayJoin>>(handler => studio.PendingRequestsChanged += handler, requests => requests.Count > 0);
        var reported = Signal<string>(handler => studio.GuestStatusReported += (id, state, detail) => handler($"{id}|{state}|{detail}"), _ => true);
        await using var guest = Coordinator();
        var approved = Signal<string>(handler => guest.JoinStatusChanged += (state, _) => handler(state), state => state == "approved");
        await guest.JoinWithInviteAsync(invitation.ShareText, "Report Guest", GuestToken);

        // Not approved yet: nothing is sent.
        await guest.ReportToHostAsync("starting", "too early");
        await studio.ResolveRequestAsync(Assert.Single(await requested).RequestId, approved: true);
        await approved;

        await guest.ReportToHostAsync("error", "Screen capture failed\nline two " + new string('x', 400));
        var report = await reported;
        Assert.StartsWith($"{guest.ClientId}|error|Screen capture failed line two ", report, StringComparison.Ordinal);
        Assert.True(report.Split('|')[2].Length <= RelayInvitationCoordinator.MaxGuestStatusLength);
    }

    // 2026-12-18: a guest pressed Request to join again after joining. Each press made a new guest
    // client ID, which ended the working session and was then refused as "invite already used".
    [Fact]
    public async Task JoiningTheSameInviteAgainKeepsTheSessionAndRejoinsWithTheSameId()
    {
        using var host = await SignedInAsync("rejoin-host@example.com");
        await using var studio = Coordinator();
        await studio.ConnectWithCredentialsAsync(Endpoint, "studio-rejoin1", token => host.GetRelayTokenAsync("studio-rejoin1", token));
        var invitation = await studio.CreateAccountInvitationAsync("studio-rejoin1", new Uri(Endpoint),
            (digest, expires, token) => host.RegisterRelayInviteAsync("studio-rejoin1", digest, expires, token));
        await using var guest = Coordinator();
        await guest.JoinWithInviteAsync(invitation.ShareText, "Rejoin Guest", GuestToken);
        var firstId = guest.ClientId;
        Assert.True(guest.IsInShow(invitation.ShareText));

        // A second press while waiting for approval changes nothing.
        await guest.JoinWithInviteAsync(invitation.ShareText, "Rejoin Guest", GuestToken);
        Assert.True(guest.IsConnected);
        Assert.Equal(firstId, guest.ClientId);

        // After leaving, the same invite joins again under the same guest ID, which the service accepts.
        await guest.LeaveShowAsync();
        Assert.False(guest.IsInShow(invitation.ShareText));
        await guest.JoinWithInviteAsync(invitation.ShareText, "Rejoin Guest", GuestToken);
        Assert.True(guest.IsConnected);
        Assert.Equal(firstId, guest.ClientId);
        Assert.True(guest.IsInShow(invitation.ShareText));
    }

    [Fact]
    public async Task TheRelayRefusesTokensItDidNotIssue()
    {
        using var host = await SignedInAsync("owner@example.com");
        var accessToken = await host.GetAccessTokenAsync();
        foreach (var token in new[] { "not-a-relay-token-but-long-enough-0123456789", accessToken })
        {
            var client = new RelayControlClient(Connect);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(Endpoint, "studio-owner", token));
            Assert.Equal(RelayConnectionState.Failed, client.State);
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task AStudioClientIdBelongsToTheFirstAccountThatUsesIt()
    {
        using var first = await SignedInAsync("first@example.com");
        using var second = await SignedInAsync("second@example.com");
        await first.GetRelayTokenAsync("studio-shared");
        var taken = await Assert.ThrowsAsync<AccountException>(() => second.GetRelayTokenAsync("studio-shared"));
        Assert.Equal("client_id_taken", taken.Code);
        Assert.Equal(HttpStatusCode.Conflict, taken.Status);

        // ...and cannot be used as a guest ID to speak as that studio in someone's room.
        await using var studio = Coordinator();
        await studio.ConnectWithCredentialsAsync(Endpoint, "studio-second", token => second.GetRelayTokenAsync("studio-second", token));
        var invitation = await studio.CreateAccountInvitationAsync("studio-second", new Uri(Endpoint),
            (digest, expires, token) => second.RegisterRelayInviteAsync("studio-second", digest, expires, token));
        var code = RelayInvitationManager.ParseInvite(invitation.ShareText).Code;
        var impersonation = await Assert.ThrowsAsync<AccountException>(() => GuestToken(AccountRelay.ServiceFor(new Uri(Endpoint)), code, "studio-shared", default));
        Assert.Equal("client_id_taken", impersonation.Code);
    }

    [Fact]
    public async Task ARenewedTokenIsAcceptedOnTheOpenConnectionOnlyForTheSameStudio()
    {
        using var host = await SignedInAsync("renew@example.com");
        var first = await host.GetRelayTokenAsync("studio-renew");
        using var socket = await Connect(new Uri(Endpoint), first.Token, default);
        var welcome = await ReceiveAsync(socket);
        Assert.Equal("welcome", welcome.GetProperty("type").GetString());
        Assert.Equal("studio-renew", welcome.GetProperty("cid").GetString());

        var renewed = await host.GetRelayTokenAsync("studio-renew");
        await SendAsync(socket, new { type = "refresh", id = "r1", token = renewed.Token });
        var refreshed = await ReceiveAsync(socket);
        Assert.Equal("refreshed", refreshed.GetProperty("type").GetString());
        Assert.Equal("r1", refreshed.GetProperty("id").GetString());

        var other = await host.GetRelayTokenAsync("studio-other");
        await SendAsync(socket, new { type = "refresh", id = "r2", token = other.Token });
        var refused = await ReceiveAsync(socket);
        Assert.Equal("error", refused.GetProperty("type").GetString());
        Assert.Equal("invalid_token", refused.GetProperty("code").GetString());

        // Messages only reach peers in the same room; an unknown peer is reported, not delivered.
        await SendAsync(socket, new { type = "control", to = "studio-elsewhere", id = "c1", data = new { @event = "ping" } });
        var missing = await ReceiveAsync(socket);
        Assert.Equal("peer_not_found", missing.GetProperty("code").GetString());
    }

    [Fact]
    public void InvitesNameTheirRelayAndEndpointsMapToTheirService()
    {
        var v2 = RelayInvitationManager.ParseInvite("VORTEXDQ-INVITE-V2|wss://accounts.example.com/relay|studio-1|" + new string('a', 43));
        Assert.Equal(new Uri("wss://accounts.example.com/relay"), v2.RelayEndpoint);
        Assert.Equal("studio-1", v2.HostClientId);
        var v1 = RelayInvitationManager.ParseInvite("VORTEXDQ-INVITE-V1|studio-1|" + new string('a', 43));
        Assert.Null(v1.RelayEndpoint);
        Assert.Throws<InvalidDataException>(() => RelayInvitationManager.ParseInvite("VORTEXDQ-INVITE-V2|http://evil.example/relay|studio-1|" + new string('a', 43)));

        Assert.Equal(new Uri("wss://accounts.example.com/relay"), AccountRelay.EndpointFor(new Uri("https://accounts.example.com/")));
        Assert.Equal(new Uri("wss://example.com/vdq/relay"), AccountRelay.EndpointFor(new Uri("https://example.com/vdq/")));
        Assert.Equal(new Uri("ws://127.0.0.1:5080/relay"), AccountRelay.EndpointFor(new Uri("http://127.0.0.1:5080")));
        Assert.Equal(new Uri("https://example.com/vdq/"), AccountRelay.ServiceFor(new Uri("wss://example.com/vdq/relay")));
        Assert.Equal(new Uri("http://127.0.0.1:5080/"), AccountRelay.ServiceFor(new Uri("ws://127.0.0.1:5080/relay")));

        // Unencrypted relays are accepted only on this computer.
        RelayControlClient.ValidateEndpoint("ws://localhost/relay");
        Assert.Throws<InvalidDataException>(() => RelayControlClient.ValidateEndpoint("ws://relay.example.com/relay"));
    }

    private async Task<AccountClient> SignedInAsync(string email)
    {
        var client = _server.CreateAccountClient(new MemorySecretStore());
        await client.RegisterAsync(email, Password, email.Split('@')[0]);
        await client.VerifyEmailAsync(email, _server.LatestCode(email), Password);
        return client;
    }

    private RelayInvitationCoordinator Coordinator() => new(client: new RelayControlClient(Connect));

    private Task<RelayCredential> GuestToken(Uri service, string code, string clientId, CancellationToken cancellation) =>
        AccountClient.GetGuestRelayTokenAsync(service, code, clientId, _server.Server.CreateHandler(), cancellation);

    private async Task<WebSocket> Connect(Uri uri, string token, CancellationToken cancellation)
    {
        var client = _server.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {token}";
        try
        {
            return await client.ConnectAsync(uri, cancellation);
        }
        catch (InvalidOperationException exception)
        {
            // The in-memory server reports a refused upgrade this way; a real socket reports it as a WebSocketException.
            throw new WebSocketException(exception.Message.Contains("401", StringComparison.Ordinal)
                ? "The server returned status code '401' when status code '101' was expected."
                : exception.Message);
        }
    }

    private static async Task<T> Signal<T>(Action<Action<T>> subscribe, Func<T, bool> done)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(value =>
        {
            if (done(value))
            {
                completion.TrySetResult(value);
            }
        });
        return await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static Task SendAsync(WebSocket socket, object message) =>
        socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)), WebSocketMessageType.Text, true, default);

    private static async Task<JsonElement> ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[65536];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
        return JsonDocument.Parse(Encoding.UTF8.GetString(buffer, 0, result.Count)).RootElement.Clone();
    }
}
