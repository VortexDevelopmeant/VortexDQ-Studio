using System.Threading.Channels;

namespace VortexDQStudio.Direction;

/// <summary>
/// The AutoDirector decides what is on air from production events: who is speaking, who joined
/// or left, who shares a screen, and the host's own choices. It runs on its own task and only
/// ever *requests* a shot; capture, composition, audio and encoding never wait for it.
/// <para>
/// Decisions are score-based: every candidate shot (host, a speaker, a conversation, everyone,
/// a shared screen, a host-designed scene) gets a score from activity, priorities and the
/// configured weights. The current shot is sticky; a switch needs a clear margin, a minimum
/// shot length and stays under a per-minute limit, except when the current shot became
/// impossible (its guest left), which switches immediately.
/// </para>
/// </summary>
public sealed class AutoDirector : IAsyncDisposable
{
    private const string HostId = "host";
    private readonly Channel<Message> _messages = Channel.CreateUnbounded<Message>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, ParticipantState> _participants = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _highlights = new(StringComparer.Ordinal);
    private readonly Queue<DateTimeOffset> _recentSwitches = new();
    private readonly Queue<(DateTimeOffset At, string Id)> _turns = new();
    private readonly LinkedList<DirectorDecision> _log = new();
    private readonly object _logLock = new();
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _cancellation = new();
    private DirectorPreferences _preferences;
    private DirectorTuning _tuning;
    private SwitchingRules _rules;
    private Shot? _current;
    private DateTimeOffset _currentSince;
    private Shot? _override;
    private DateTimeOffset _overrideSince;
    private Task? _loop;
    private int _faults;

    public AutoDirector(DirectorPreferences preferences, DirectorTuning? tuning = null, TimeProvider? time = null)
    {
        _preferences = preferences;
        _tuning = tuning ?? new DirectorTuning();
        _rules = SwitchingRules.For(preferences.Behavior, _tuning);
        _time = time ?? TimeProvider.System;
        _participants[HostId] = new ParticipantState(HostId, "Host", ParticipantRole.Host, ParticipantConnection.Connected,
            CameraLive: true, ScreenLive: false, Speaking: false, null, null, _time.GetUtcNow(), Priority: 50);
    }

    /// <summary>Raised on the director task when the program should change.</summary>
    public event Action<Shot, DirectorDecision>? ShotChanged;

    /// <summary>Raised for every evaluation that was logged.</summary>
    public event Action<DirectorDecision>? DecisionLogged;

    public Shot? CurrentShot => Volatile.Read(ref _current);

    public bool IsOverridden => Volatile.Read(ref _override) is not null;

    public bool IsHealthy => _loop is null || !_loop.IsFaulted;

    public DirectorPreferences Preferences => _preferences;

    public IReadOnlyList<DirectorDecision> DecisionLog
    {
        get
        {
            lock (_logLock)
            {
                return _log.ToArray();
            }
        }
    }

    public IReadOnlyList<ParticipantState> Participants
    {
        get
        {
            lock (_participants)
            {
                return _participants.Values.ToArray();
            }
        }
    }

    public void Start()
    {
        _loop ??= Task.Run(() => RunAsync(_cancellation.Token));
    }

    /// <summary>Queues an event; never blocks the caller (media threads call this).</summary>
    public void Post(ProductionEvent productionEvent) =>
        _messages.Writer.TryWrite(new Message(productionEvent, null, null, null));

    /// <summary>Replaces what the director knows about participants (from the guest registry).</summary>
    public void UpdateParticipants(IReadOnlyList<ParticipantState> participants) =>
        _messages.Writer.TryWrite(new Message(null, participants, null, null));

    public void UpdatePreferences(DirectorPreferences preferences, DirectorTuning tuning) =>
        _messages.Writer.TryWrite(new Message(null, null, (preferences, tuning), null));

    /// <summary>The host chose a shot by hand. With manual override on, the director holds it.</summary>
    public void SelectManually(Shot shot) =>
        _messages.Writer.TryWrite(new Message(new ProductionEvent(ProductionEventKind.ManualSceneSelected, null, _time.GetUtcNow(), shot.SceneName), null, null, shot));

    public void ReleaseOverride() =>
        Post(new ProductionEvent(ProductionEventKind.ManualOverrideReleased, null, _time.GetUtcNow()));

    public async ValueTask DisposeAsync()
    {
        _messages.Writer.TryComplete();
        _cancellation.Cancel();
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cancellation.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var ticker = new PeriodicTimer(TimeSpan.FromMilliseconds(250), _time);
        var tick = ticker.WaitForNextTickAsync(cancellationToken).AsTask();
        var reader = _messages.Reader;
        while (!cancellationToken.IsCancellationRequested)
        {
            var read = reader.WaitToReadAsync(cancellationToken).AsTask();
            var completed = await Task.WhenAny(read, tick).ConfigureAwait(false);
            if (completed == tick)
            {
                if (!await tick.ConfigureAwait(false))
                {
                    return;
                }

                tick = ticker.WaitForNextTickAsync(cancellationToken).AsTask();
                Process(new Message(ProductionEvent.Tick(_time.GetUtcNow()), null, null, null));
                continue;
            }

            if (!await read.ConfigureAwait(false))
            {
                return;
            }

            while (reader.TryRead(out var message))
            {
                Process(message);
            }
        }
    }

    private void Process(Message message)
    {
        try
        {
            Apply(message);
            if (message.Event is { } productionEvent)
            {
                var decision = Evaluate(productionEvent.At, Describe(productionEvent));
                if (decision is not null)
                {
                    Record(decision);
                }
            }

            _faults = 0;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or KeyNotFoundException or NullReferenceException)
        {
            // A decision failure must never touch the program: keep the last valid shot.
            if (++_faults <= 3)
            {
                Record(new DirectorDecision(_time.GetUtcNow(), "error", _current?.Describe(Name) ?? "(none)", false,
                    $"Decision skipped after an error; keeping the current shot. {exception.Message}", []));
            }
        }
    }

    internal void Apply(Message message)
    {
        if (message.Preferences is { } preferences)
        {
            _preferences = preferences.Preferences;
            _tuning = preferences.Tuning;
            _rules = SwitchingRules.For(_preferences.Behavior, _tuning);
        }

        if (message.Snapshot is { } snapshot)
        {
            lock (_participants)
            {
                var host = _participants[HostId];
                _participants.Clear();
                _participants[HostId] = host;
                foreach (var participant in snapshot)
                {
                    if (participant.Role == ParticipantRole.Host)
                    {
                        _participants[HostId] = participant with { Id = HostId };
                    }
                    else
                    {
                        // Keep speech state the director observed if the snapshot does not carry it.
                        var previous = _participants.GetValueOrDefault(participant.Id);
                        _participants[participant.Id] = participant.Speaking || previous is null
                            ? participant
                            : participant with { LastSpokeAt = participant.LastSpokeAt ?? previous.LastSpokeAt };
                    }
                }
            }
        }

        if (message.Event is not { } productionEvent)
        {
            return;
        }

        var id = productionEvent.ParticipantId;
        lock (_participants)
        {
            switch (productionEvent.Kind)
            {
                case ProductionEventKind.GuestJoined when id is not null:
                    _participants[id] = (_participants.GetValueOrDefault(id) ?? NewGuest(id, productionEvent))
                        with { Connection = ParticipantConnection.Connected, JoinedAt = productionEvent.At, CameraLive = true };
                    break;
                case ProductionEventKind.GuestLeft when id is not null && _participants.TryGetValue(id, out var leaving):
                    _participants[id] = leaving with { Connection = ParticipantConnection.Disconnected, CameraLive = false, ScreenLive = false, Speaking = false };
                    break;
                case ProductionEventKind.GuestReconnecting when id is not null && _participants.TryGetValue(id, out var reconnecting):
                    _participants[id] = reconnecting with { Connection = ParticipantConnection.Reconnecting, Speaking = false };
                    break;
                case ProductionEventKind.SpeakingStarted when id is not null && _participants.TryGetValue(id, out var speaker):
                    _participants[id] = speaker with { Speaking = true, SpeakingSince = productionEvent.At, LastSpokeAt = productionEvent.At };
                    _turns.Enqueue((productionEvent.At, id));
                    while (_turns.Count > 0 && (productionEvent.At - _turns.Peek().At > TimeSpan.FromMinutes(1) || _turns.Count > 256))
                    {
                        _turns.Dequeue();
                    }

                    break;
                case ProductionEventKind.SpeakingStopped when id is not null && _participants.TryGetValue(id, out var quiet):
                    _participants[id] = quiet with { Speaking = false, SpeakingSince = null, LastSpokeAt = productionEvent.At };
                    break;
                case ProductionEventKind.ScreenShareStarted when id is not null && _participants.TryGetValue(id, out var sharing):
                    _participants[id] = sharing with { ScreenLive = true };
                    _highlights[$"screen:{id}"] = productionEvent.At;
                    break;
                case ProductionEventKind.ScreenShareStopped when id is not null && _participants.TryGetValue(id, out var stopped):
                    _participants[id] = stopped with { ScreenLive = false };
                    break;
                case ProductionEventKind.Highlight when id is not null:
                    _highlights[id] = productionEvent.At;
                    break;
                case ProductionEventKind.ManualSceneSelected:
                    if (message.ManualShot is { } manual)
                    {
                        if (_preferences.ManualOverride)
                        {
                            Volatile.Write(ref _override, manual);
                            _overrideSince = productionEvent.At;
                        }

                        SetCurrent(manual, productionEvent.At);
                    }

                    break;
                case ProductionEventKind.ManualOverrideReleased:
                    Volatile.Write(ref _override, null);
                    break;
            }
        }
    }

    /// <summary>
    /// Scores the candidate shots and returns a decision when something should change (or when
    /// the evaluation is worth logging), or null for an uneventful tick.
    /// </summary>
    internal DirectorDecision? Evaluate(DateTimeOffset now, string trigger)
    {
        if (!_preferences.Enabled)
        {
            return null;
        }

        ParticipantState[] participants;
        lock (_participants)
        {
            participants = _participants.Values.ToArray();
        }

        if (_override is { } held)
        {
            var hold = _tuning.ManualOverrideHold;
            var stillValid = IsValid(held, participants);
            if (stillValid && (hold is null || now - _overrideSince < hold))
            {
                return trigger == "tick" ? null : Log(now, trigger, held, false, "Holding the host's manual choice.", []);
            }

            Volatile.Write(ref _override, null);
            trigger = stillValid ? "manual hold ended" : "manual shot no longer possible";
        }

        var candidates = Score(now, participants);
        var best = candidates.OrderByDescending(candidate => candidate.Score).First();
        var current = _current;
        if (current is not null && best.Shot.SameAs(current))
        {
            return trigger is "tick" ? null : Log(now, trigger, current, false, "Current shot is still the best.", candidates);
        }

        var currentValid = current is not null && IsValid(current, participants);
        var currentScore = current is null ? double.MinValue : candidates.FirstOrDefault(candidate => candidate.Shot.SameAs(current)).Score;
        if (current is null || !currentValid)
        {
            SetCurrent(best.Shot, now);
            return Log(now, trigger, best.Shot, true, current is null ? "First shot." : "The previous shot is no longer possible.", candidates, raise: true);
        }

        var onAirFor = now - _currentSince;
        if (onAirFor < _rules.MinimumShot)
        {
            return trigger is "tick" ? null : Log(now, trigger, current, false, $"Cooldown: the current shot has been on air for {onAirFor.TotalSeconds:0.0} s.", candidates);
        }

        if (best.Score < currentScore + _tuning.SwitchMargin)
        {
            return trigger is "tick" ? null : Log(now, trigger, current, false, "No candidate is clearly better.", candidates);
        }

        while (_recentSwitches.Count > 0 && now - _recentSwitches.Peek() > TimeSpan.FromMinutes(1))
        {
            _recentSwitches.Dequeue();
        }

        if (_recentSwitches.Count >= _rules.MaxSwitchesPerMinute)
        {
            return Log(now, trigger, current, false, $"Switch limit reached ({_rules.MaxSwitchesPerMinute} per minute).", candidates);
        }

        SetCurrent(best.Shot, now);
        _recentSwitches.Enqueue(now);
        return Log(now, trigger, best.Shot, true, $"Scored {best.Score:0} against {currentScore:0}.", candidates, raise: true);
    }

    internal List<(Shot Shot, double Score)> Score(DateTimeOffset now, IReadOnlyList<ParticipantState> participants)
    {
        var candidates = new List<(Shot Shot, double Score)>();
        var host = participants.First(participant => participant.Role == ParticipantRole.Host);
        var guests = participants.Where(participant => participant.Role == ParticipantRole.Guest && participant.IsOnAir).ToArray();
        var everyone = participants.Where(participant => participant.Role == ParticipantRole.Host || participant.IsOnAir).ToArray();

        double Priority(ParticipantState participant) => _preferences.GuestPriority switch
        {
            GuestPriorityMode.EqualPriority => 0,
            GuestPriorityMode.HostPriority => participant.Role == ParticipantRole.Host ? 25 : 0,
            _ => Math.Clamp(participant.Priority, 0, 100) * 0.2,
        };

        double Activity(ParticipantState participant)
        {
            var score = 0.0;
            if (participant.Speaking && participant.SpeakingSince is { } since && now - since >= _rules.SpeechConfirmation)
            {
                score += _tuning.SpeechWeight;
            }
            else if (participant.LastSpokeAt is { } spoke && now - spoke < TimeSpan.FromSeconds(3))
            {
                score += _tuning.SpeechWeight * 0.5;
            }

            if (_highlights.TryGetValue(participant.Id, out var highlighted) && now - highlighted < TimeSpan.FromSeconds(8))
            {
                score += 40;
            }

            var inactiveAfter = _tuning.InactiveAfter ?? TimeSpan.FromMinutes(5);
            if (participant.Role == ParticipantRole.Guest
                && (participant.LastSpokeAt ?? participant.JoinedAt) is { } last
                && now - last > inactiveAfter)
            {
                score -= 15;
            }

            return score;
        }

        var hostScore = _tuning.HostBaseWeight + Priority(host) + Activity(host) + (guests.Length == 0 ? 100 : 0);
        var hostShot = !string.IsNullOrWhiteSpace(_tuning.FallbackScene) && guests.Length == 0 && !host.Speaking
            ? new Shot(ShotKind.Scene, null, [], _tuning.FallbackScene)
            : new Shot(ShotKind.Host, HostId, [HostId]);
        candidates.Add((hostShot, hostScore));

        foreach (var guest in guests)
        {
            if (guest.CameraLive)
            {
                candidates.Add((new Shot(ShotKind.Speaker, guest.Id, Others(everyone, guest.Id)), Priority(guest) + Activity(guest) + 10));
            }

            if (guest.ScreenLive)
            {
                var fresh = _highlights.TryGetValue($"screen:{guest.Id}", out var started) && now - started < TimeSpan.FromSeconds(10) ? 20 : 0;
                candidates.Add((new Shot(ShotKind.ScreenShare, guest.Id, [guest.Id, HostId]),
                    _tuning.ScreenShareWeight + fresh + (guest.Speaking ? 20 : 0) + Priority(guest) * 0.5));
            }
        }

        var recentSpeakers = everyone
            .Where(participant => participant.Speaking || participant.LastSpokeAt is { } spoke && now - spoke < _rules.ConversationWindow)
            .OrderByDescending(participant => participant.LastSpokeAt ?? participant.SpeakingSince ?? DateTimeOffset.MinValue)
            .ToArray();
        // People talking at the same moment: a two-person exchange favours the conversation
        // shot, three or more favour everyone on screen over any single speaker.
        var speakingNow = everyone.Count(participant => participant.Speaking);
        if (recentSpeakers.Length >= 2)
        {
            // The same two people are one shot whoever spoke last, in a fixed order, so a
            // back-and-forth never re-cuts to swap them on screen.
            var pair = recentSpeakers.Take(2).Select(participant => participant.Id).Order(StringComparer.Ordinal).ToArray();

            // A dialogue is two people taking turns (A, B, A within twice the conversation window),
            // or talking over each other; either favours the two-shot over cutting to each speaker.
            var turns = _turns.Where(turn => now - turn.At <= _rules.ConversationWindow * 2 && pair.Contains(turn.Id))
                .Select(turn => turn.Id).ToArray();
            var alternations = turns.Zip(turns.Skip(1)).Count(step => step.First != step.Second);
            var exchange = alternations >= 2 || recentSpeakers.Take(2).All(participant => participant.Speaking) ? _tuning.SpeechWeight * 0.5 : 0;
            candidates.Add((new Shot(ShotKind.Conversation, null, pair),
                _tuning.ConversationWeight + exchange + 5 * (recentSpeakers.Length - 2)));
        }

        if (guests.Length >= 1 && everyone.Length >= 2)
        {
            var members = everyone.Take(_tuning.MaxGridParticipants).Select(participant => participant.Id).ToArray();
            var quietRoom = everyone.All(participant => participant.LastSpokeAt is null || now - participant.LastSpokeAt > TimeSpan.FromSeconds(10));
            candidates.Add((new Shot(ShotKind.Grid, null, members),
                _tuning.GridWeight
                + (recentSpeakers.Length >= 3 ? 30 : 0)
                + (speakingNow >= 3 ? _tuning.SpeechWeight : 0)
                + (quietRoom ? 15 : 0)));
        }

        // The shot on air keeps a bonus (no flicker between near-equal choices) that fades
        // once it has run longer than the maximum shot length.
        if (_current is { } current)
        {
            for (var index = 0; index < candidates.Count; index++)
            {
                if (candidates[index].Shot.SameAs(current))
                {
                    var fatigue = _currentSince + _rules.MaximumShot < now ? 20 : 0;
                    candidates[index] = (candidates[index].Shot, candidates[index].Score + _tuning.StickinessBonus - fatigue);
                }
            }
        }

        return candidates;
    }

    internal static bool IsValid(Shot shot, IReadOnlyList<ParticipantState> participants)
    {
        bool OnAir(string id) => participants.Any(participant => participant.Id == id
            && (participant.Role == ParticipantRole.Host || participant.IsOnAir));

        return shot.Kind switch
        {
            ShotKind.Host or ShotKind.Scene => true,
            ShotKind.ScreenShare => participants.Any(participant => participant.Id == shot.Focus && participant.ScreenLive && participant.IsOnAir),
            ShotKind.Speaker => shot.Focus is not null && OnAir(shot.Focus),
            _ => shot.Participants.Count(OnAir) >= Math.Min(2, shot.Participants.Count),
        };
    }

    private static string[] Others(IReadOnlyList<ParticipantState> everyone, string focus) =>
        [focus, .. everyone.Where(participant => participant.Id != focus).Select(participant => participant.Id)];

    private static ParticipantState NewGuest(string id, ProductionEvent productionEvent) =>
        new(id, productionEvent.Detail ?? id, ParticipantRole.Guest, ParticipantConnection.Connected, true, false, false, null, null, productionEvent.At, 50);

    private void SetCurrent(Shot shot, DateTimeOffset now)
    {
        Volatile.Write(ref _current, shot);
        _currentSince = now;
    }

    private DirectorDecision Log(DateTimeOffset now, string trigger, Shot chosen, bool switched, string reason,
        IReadOnlyList<(Shot Shot, double Score)> candidates, bool raise = false)
    {
        var decision = new DirectorDecision(now, trigger, chosen.Describe(Name), switched, reason,
            candidates.Select(candidate => (candidate.Shot.Describe(Name), Math.Round(candidate.Score, 1))).ToArray());
        if (raise)
        {
            ShotChanged?.Invoke(chosen, decision);
        }

        return decision;
    }

    private void Record(DirectorDecision decision)
    {
        lock (_logLock)
        {
            _log.AddLast(decision);
            while (_log.Count > Math.Max(10, _tuning.DecisionLogSize))
            {
                _log.RemoveFirst();
            }
        }

        DecisionLogged?.Invoke(decision);
    }

    private string Name(string id)
    {
        lock (_participants)
        {
            return _participants.TryGetValue(id, out var participant) ? participant.DisplayName : id;
        }
    }

    private string Describe(ProductionEvent productionEvent) => productionEvent.Kind switch
    {
        ProductionEventKind.Tick => "tick",
        _ when productionEvent.ParticipantId is { } id => $"{productionEvent.Kind} ({Name(id)})",
        _ => productionEvent.Kind.ToString(),
    };

    internal sealed record Message(
        ProductionEvent? Event,
        IReadOnlyList<ParticipantState>? Snapshot,
        (DirectorPreferences Preferences, DirectorTuning Tuning)? Preferences,
        Shot? ManualShot);
}
