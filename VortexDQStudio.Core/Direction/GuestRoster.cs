using VortexDQStudio.Production;
using VortexDQStudio.Production.Audio;
using VortexDQStudio.Production.Sources;

namespace VortexDQStudio.Direction;

/// <summary>A guest as shown in the Studio: identity, connection, feeds and health.</summary>
public sealed record GuestStatus(
    string Name,
    ParticipantConnection Connection,
    bool CameraLive,
    bool ScreenConfigured,
    bool ScreenLive,
    bool Speaking,
    double LevelDbfs,
    double FramesPerSecond,
    double? LastFrameAgeMilliseconds,
    int Reconnects,
    string? LastError,
    DateTimeOffset? ConnectedSince,
    int AudioBufferedMilliseconds,
    long AudioUnderruns,
    string? RelayClientId,
    int Priority);

/// <summary>
/// Keeps one independent state per guest (and the host) from source health and voice activity,
/// and turns changes into AutoDirector events. A guest's trouble only changes that guest's row.
/// </summary>
public sealed class GuestRoster
{
    private readonly object _sync = new();
    private readonly Dictionary<string, GuestEntry> _guests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Action<ProductionEvent> _post;
    private readonly TimeProvider _time;
    private bool _hostSpeaking;
    private DateTimeOffset? _hostSpeakingSince;
    private DateTimeOffset? _hostLastSpoke;
    private bool _hostCameraLive;

    public GuestRoster(Action<ProductionEvent> post, TimeProvider? time = null)
    {
        _post = post;
        _time = time ?? TimeProvider.System;
    }

    public event Action<IReadOnlyList<GuestStatus>>? Changed;

    public bool HostCameraLive
    {
        get
        {
            lock (_sync)
            {
                return _hostCameraLive;
            }
        }
    }

    /// <summary>Sets the configured guests (name, has screen feed, relay identity, priority).</summary>
    public void Configure(IEnumerable<(string Name, bool HasScreen, string? RelayClientId, int Priority)> guests)
    {
        lock (_sync)
        {
            var wanted = guests.ToDictionary(guest => guest.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var name in _guests.Keys.Where(name => !wanted.ContainsKey(name)).ToArray())
            {
                _guests.Remove(name);
            }

            foreach (var (name, guest) in wanted)
            {
                if (!_guests.TryGetValue(name, out var entry))
                {
                    entry = new GuestEntry(name);
                    _guests[name] = entry;
                }

                entry.ScreenConfigured = guest.HasScreen;
                entry.RelayClientId = guest.RelayClientId;
                entry.Priority = guest.Priority;
            }
        }

        RaiseChanged();
    }

    public IReadOnlyList<GuestStatus> Guests
    {
        get
        {
            lock (_sync)
            {
                return _guests.Values.Select(entry => entry.ToStatus()).OrderBy(status => status.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }
    }

    public IReadOnlyList<ParticipantState> Participants
    {
        get
        {
            lock (_sync)
            {
                var participants = new List<ParticipantState>
                {
                    new("host", "Host", ParticipantRole.Host, ParticipantConnection.Connected, _hostCameraLive, false,
                        _hostSpeaking, _hostSpeakingSince, _hostLastSpoke, null, 50),
                };
                participants.AddRange(_guests.Values.Select(entry => new ParticipantState(
                    entry.Name, entry.Name, ParticipantRole.Guest, entry.Connection, entry.CameraLive, entry.ScreenLive,
                    entry.Speaking, entry.SpeakingSince, entry.LastSpoke, entry.ConnectedSince, entry.Priority)));
                return participants;
            }
        }
    }

    public IReadOnlyCollection<string> OnAirGuests
    {
        get
        {
            lock (_sync)
            {
                return _guests.Values.Where(entry => entry.Connection == ParticipantConnection.Connected && entry.CameraLive)
                    .Select(entry => entry.Name).ToArray();
            }
        }
    }

    public IReadOnlyCollection<string> LiveScreens
    {
        get
        {
            lock (_sync)
            {
                return _guests.Values.Where(entry => entry.ScreenLive).Select(entry => entry.Name).ToArray();
            }
        }
    }

    public void OnSourceHealth(SourceHealth health)
    {
        var now = _time.GetUtcNow();
        ProductionEvent? productionEvent = null;
        lock (_sync)
        {
            if (health.SourceId == "webcam")
            {
                _hostCameraLive = health.State == SourceState.Live;
            }
            else if (health.SourceId.StartsWith("guest:", StringComparison.Ordinal))
            {
                var feed = health.SourceId["guest:".Length..];
                var isScreen = feed.EndsWith(" (screen)", StringComparison.Ordinal);
                var name = isScreen ? feed[..^" (screen)".Length] : feed;
                if (!_guests.TryGetValue(name, out var entry))
                {
                    return;
                }

                if (isScreen)
                {
                    var live = health.State == SourceState.Live;
                    if (live != entry.ScreenLive)
                    {
                        entry.ScreenLive = live;
                        productionEvent = new ProductionEvent(live ? ProductionEventKind.ScreenShareStarted : ProductionEventKind.ScreenShareStopped, name, now);
                    }
                }
                else
                {
                    entry.Health = health;
                    var connection = health.State switch
                    {
                        SourceState.Live => ParticipantConnection.Connected,
                        SourceState.Starting => ParticipantConnection.Connecting,
                        SourceState.Reconnecting => entry.Connection == ParticipantConnection.Connected || entry.Connection == ParticipantConnection.Reconnecting
                            ? ParticipantConnection.Reconnecting
                            : ParticipantConnection.Connecting,
                        SourceState.Failed => ParticipantConnection.Failed,
                        _ => ParticipantConnection.Disconnected,
                    };
                    var previous = entry.Connection;
                    entry.Connection = connection;
                    entry.CameraLive = connection == ParticipantConnection.Connected;
                    if (connection == ParticipantConnection.Connected && previous != ParticipantConnection.Connected)
                    {
                        entry.ConnectedSince = now;
                        productionEvent = new ProductionEvent(ProductionEventKind.GuestJoined, name, now, name);
                    }
                    else if (previous == ParticipantConnection.Connected && connection != ParticipantConnection.Connected)
                    {
                        entry.Speaking = false;
                        productionEvent = new ProductionEvent(
                            connection == ParticipantConnection.Reconnecting ? ProductionEventKind.GuestReconnecting : ProductionEventKind.GuestLeft,
                            name, now);
                    }
                }
            }
        }

        if (productionEvent is not null)
        {
            _post(productionEvent);
        }

        RaiseChanged();
    }

    public void OnSpeaking(SpeakingChange change)
    {
        ProductionEvent? productionEvent = null;
        lock (_sync)
        {
            if (change.ChannelId == "mic")
            {
                _hostSpeaking = change.Speaking;
                _hostSpeakingSince = change.Speaking ? change.At : null;
                _hostLastSpoke = change.At;
                productionEvent = new ProductionEvent(change.Speaking ? ProductionEventKind.SpeakingStarted : ProductionEventKind.SpeakingStopped, "host", change.At);
            }
            else if (change.ChannelId.StartsWith("guest:", StringComparison.Ordinal)
                && _guests.TryGetValue(change.ChannelId["guest:".Length..], out var entry))
            {
                entry.Speaking = change.Speaking && entry.Connection == ParticipantConnection.Connected;
                entry.SpeakingSince = entry.Speaking ? change.At : null;
                entry.LastSpoke = change.At;
                productionEvent = new ProductionEvent(change.Speaking ? ProductionEventKind.SpeakingStarted : ProductionEventKind.SpeakingStopped, entry.Name, change.At);
            }
        }

        if (productionEvent is not null)
        {
            _post(productionEvent);
            RaiseChanged();
        }
    }

    public void OnLevels(IReadOnlyList<AudioChannelLevel> levels)
    {
        lock (_sync)
        {
            foreach (var level in levels)
            {
                if (level.ChannelId.StartsWith("guest:", StringComparison.Ordinal)
                    && _guests.TryGetValue(level.ChannelId["guest:".Length..], out var entry))
                {
                    entry.LevelDbfs = level.RmsDbfs;
                }
            }
        }
    }

    private void RaiseChanged() => Changed?.Invoke(Guests);

    private sealed class GuestEntry(string name)
    {
        public string Name { get; } = name;

        public ParticipantConnection Connection { get; set; } = ParticipantConnection.Disconnected;

        public bool CameraLive { get; set; }

        public bool ScreenConfigured { get; set; }

        public bool ScreenLive { get; set; }

        public bool Speaking { get; set; }

        public DateTimeOffset? SpeakingSince { get; set; }

        public DateTimeOffset? LastSpoke { get; set; }

        public DateTimeOffset? ConnectedSince { get; set; }

        public double LevelDbfs { get; set; } = -120;

        public SourceHealth? Health { get; set; }

        public string? RelayClientId { get; set; }

        public int Priority { get; set; } = 50;

        public GuestStatus ToStatus() => new(
            Name, Connection, CameraLive, ScreenConfigured, ScreenLive, Speaking, LevelDbfs,
            Health?.FramesPerSecond ?? 0, Health?.LastFrameAgeMilliseconds, Health?.Reconnects ?? 0, Health?.LastError,
            ConnectedSince, Health?.AudioBufferedMilliseconds ?? 0, Health?.AudioUnderruns ?? 0, RelayClientId, Priority);
    }
}
