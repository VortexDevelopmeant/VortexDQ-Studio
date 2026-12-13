using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using VortexDQStudio.Services;

namespace VortexDQStudio.Tests;

public sealed class RelayControlClientTests
{
    private const string Endpoint = "wss://relay.example.test/relay";
    private const string ClientId = "studio-0123456789";
    private const string Token = "header.payload-signature-0123456789";

    /// <summary>An in-memory WebSocket fed by a test script.</summary>
    private sealed class ScriptedSocket : WebSocket
    {
        private readonly Channel<(string? Text, int? CloseCode)> _incoming = Channel.CreateUnbounded<(string?, int?)>();
        private WebSocketState _state = WebSocketState.Open;

        public List<string> Sent { get; } = [];

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _state;

        public override string? SubProtocol => null;

        public void Receive(object message) => _incoming.Writer.TryWrite((JsonSerializer.Serialize(message), null));

        public void Close(int code) => _incoming.Writer.TryWrite((null, code));

        public void Drop() => _incoming.Writer.TryWrite((null, null));

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var (text, close) = await _incoming.Reader.ReadAsync(cancellationToken);
            if (text is null && close is null)
            {
                _state = WebSocketState.Aborted;
                throw new WebSocketException("The remote party closed the WebSocket connection without completing the close handshake.");
            }

            if (text is null)
            {
                _state = WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, (WebSocketCloseStatus)close!.Value, "closed");
            }

            var bytes = Encoding.UTF8.GetBytes(text);
            bytes.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            lock (Sent)
            {
                Sent.Add(Encoding.UTF8.GetString(buffer));
            }

            return Task.CompletedTask;
        }
    }

    private static object Welcome(string clientId = ClientId) => new
    {
        type = "welcome",
        cid = clientId,
        room = "show42",
        scope = new[] { "recv", "send" },
        heartbeat = 20,
        exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
        server_time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    };

    [Fact]
    public async Task ConnectsAndReportsConnectedState()
    {
        var socket = new ScriptedSocket();
        socket.Receive(Welcome());
        await using var client = new RelayControlClient((_, _, _) => Task.FromResult<WebSocket>(socket));
        var states = new List<RelayConnectionState>();
        client.StateChanged += (state, _, _) => states.Add(state);

        await client.ConnectAsync(Endpoint, ClientId, Token);

        Assert.Equal(RelayConnectionState.Connected, client.State);
        Assert.Equal("show42", client.Room);
        Assert.Equal([RelayConnectionState.Connecting, RelayConnectionState.Connected], states.Take(2));
    }

    [Fact]
    public async Task AValueThatIsNotATokenIsNeverSent()
    {
        var attempts = 0;
        await using var client = new RelayControlClient((_, _, _) =>
        {
            attempts++;
            return Task.FromResult<WebSocket>(new ScriptedSocket());
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => client.ConnectAsync(Endpoint, ClientId, "123456"));

        Assert.Contains("not a relay token", error.Message);
        Assert.Equal(0, attempts);
    }

    [Fact]
    public async Task ARejectedTokenFailsOnceWithoutRetrying()
    {
        var attempts = 0;
        await using var client = new RelayControlClient((_, _, _) =>
        {
            attempts++;
            throw new WebSocketException("The server returned status code '401' when status code '101' was expected.");
        });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(Endpoint, ClientId, Token));
        await Task.Delay(1500);

        Assert.Contains("rejected this token", error.Message);
        Assert.Equal(RelayConnectionState.Failed, client.State);
        Assert.Equal(RelayFailure.TokenRejected, client.LastFailure);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task AWelcomeForAnotherIdentityIsRefused()
    {
        var socket = new ScriptedSocket();
        socket.Receive(Welcome("someone-else-012345"));
        await using var client = new RelayControlClient((_, _, _) => Task.FromResult<WebSocket>(socket));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ConnectAsync(Endpoint, ClientId, Token));

        Assert.Equal(RelayFailure.IdentityMismatch, client.LastFailure);
        Assert.Equal(RelayConnectionState.Failed, client.State);
    }

    [Fact]
    public async Task ANetworkDropReconnectsAutomatically()
    {
        var sockets = new Queue<ScriptedSocket>();
        var first = new ScriptedSocket();
        first.Receive(Welcome());
        var second = new ScriptedSocket();
        second.Receive(Welcome());
        sockets.Enqueue(first);
        sockets.Enqueue(second);
        await using var client = new RelayControlClient((_, _, _) => Task.FromResult<WebSocket>(sockets.Dequeue()));
        var states = new List<RelayConnectionState>();
        client.StateChanged += (state, _, _) => { lock (states) { states.Add(state); } };
        await client.ConnectAsync(Endpoint, ClientId, Token);

        first.Drop();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !(sockets.Count == 0 && client.State == RelayConnectionState.Connected))
        {
            await Task.Delay(50);
        }

        lock (states)
        {
            Assert.Contains(RelayConnectionState.Reconnecting, states);
        }

        Assert.Equal(RelayConnectionState.Connected, client.State);
        Assert.Empty(sockets);
    }

    [Fact]
    public async Task PeersAnswersMeasureTheRoundTripAndListThePeers()
    {
        var socket = new ScriptedSocket();
        socket.Receive(Welcome());
        await using var client = new RelayControlClient((_, _, _) => Task.FromResult<WebSocket>(socket));
        IReadOnlyList<string>? peers = null;
        client.PeersChanged += list => peers = list;
        await client.ConnectAsync(Endpoint, ClientId, Token);

        await client.RequestPeersAsync();
        string request;
        lock (socket.Sent)
        {
            request = socket.Sent.Last(message => message.Contains("\"peers\"", StringComparison.Ordinal));
        }

        var id = JsonDocument.Parse(request).RootElement.GetProperty("id").GetString();
        socket.Receive(new { type = "peers", id, peers = new[] { ClientId, "guest-alice-0001" } });
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (peers is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal([ClientId, "guest-alice-0001"], peers);
        Assert.NotNull(client.RoundTripMilliseconds);
    }

    [Fact]
    public void ExpiredOrUnknownFailuresGetUsefulMessages()
    {
        Assert.Equal(RelayFailure.TokenExpired, RelayControlClient.Describe(new WebSocketException("Relay closed the connection: token expired (4401).")).Failure);
        Assert.Equal(RelayFailure.Network, RelayControlClient.Describe(new WebSocketException("No such host is known.")).Failure);
        Assert.Equal(RelayFailure.Network, RelayControlClient.Describe(new TimeoutException()).Failure);
    }
}
