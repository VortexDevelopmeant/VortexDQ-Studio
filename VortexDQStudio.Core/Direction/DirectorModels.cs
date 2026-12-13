namespace VortexDQStudio.Direction;

public enum ParticipantRole
{
    Host,
    Guest,
}

/// <summary>Explicit connection states shared by guests and the relay.</summary>
public enum ParticipantConnection
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Failed,
}

/// <summary>What the director knows about one person in the production.</summary>
public sealed record ParticipantState(
    string Id,
    string DisplayName,
    ParticipantRole Role,
    ParticipantConnection Connection,
    bool CameraLive,
    bool ScreenLive,
    bool Speaking,
    DateTimeOffset? SpeakingSince,
    DateTimeOffset? LastSpokeAt,
    DateTimeOffset? JoinedAt,
    int Priority)
{
    public bool IsOnAir => Connection == ParticipantConnection.Connected && (CameraLive || ScreenLive);
}

public enum ShotKind
{
    /// <summary>Host capture with the host camera (or no one connected).</summary>
    Host,

    /// <summary>One participant large, others small.</summary>
    Speaker,

    /// <summary>Two participants side by side (a conversation).</summary>
    Conversation,

    /// <summary>Everyone on air in a grid.</summary>
    Grid,

    /// <summary>A participant's shared screen large with their camera.</summary>
    ScreenShare,

    /// <summary>A scene the host designed, used as is.</summary>
    Scene,
}

/// <summary>A director decision: what kind of picture and who is in it.</summary>
public sealed record Shot(ShotKind Kind, string? Focus, IReadOnlyList<string> Participants, string? SceneName = null)
{
    public string Describe(Func<string, string> name) => Kind switch
    {
        ShotKind.Host => "Host",
        ShotKind.Speaker => $"Speaker: {name(Focus!)}",
        ShotKind.Conversation => $"Conversation: {string.Join(" & ", Participants.Select(name))}",
        ShotKind.Grid => $"Everyone ({Participants.Count})",
        ShotKind.ScreenShare => $"Screen: {name(Focus!)}",
        ShotKind.Scene => $"Scene: {SceneName}",
        _ => Kind.ToString(),
    };

    public bool SameAs(Shot? other) =>
        other is not null
        && Kind == other.Kind
        && string.Equals(Focus, other.Focus, StringComparison.Ordinal)
        && string.Equals(SceneName, other.SceneName, StringComparison.Ordinal)
        && Participants.Order(StringComparer.Ordinal).SequenceEqual(other.Participants.Order(StringComparer.Ordinal), StringComparer.Ordinal);
}

public enum ProductionEventKind
{
    GuestJoined,
    GuestLeft,
    GuestReconnecting,
    SpeakingStarted,
    SpeakingStopped,
    ScreenShareStarted,
    ScreenShareStopped,
    GuestInactive,
    PrioritiesChanged,
    ManualSceneSelected,
    ManualOverrideReleased,
    Highlight,
    Tick,
}

/// <summary>Something that happened in the production that may change what should be on air.</summary>
public sealed record ProductionEvent(ProductionEventKind Kind, string? ParticipantId, DateTimeOffset At, string? Detail = null)
{
    public static ProductionEvent Tick(DateTimeOffset at) => new(ProductionEventKind.Tick, null, at);
}

public enum SwitchingBehavior
{
    Calm,
    Balanced,
    Active,
}

public enum GuestPriorityMode
{
    Automatic,
    HostPriority,
    EqualPriority,
}

public enum TransitionPreference
{
    Automatic,
    Smooth,
    Instant,
}

/// <summary>The simple controls shown in Standard settings.</summary>
public sealed record DirectorPreferences(
    bool Enabled = true,
    SwitchingBehavior Behavior = SwitchingBehavior.Balanced,
    GuestPriorityMode GuestPriority = GuestPriorityMode.Automatic,
    TransitionPreference Transitions = TransitionPreference.Automatic,
    bool ManualOverride = true);

/// <summary>Detailed tuning shown only in Advanced settings.</summary>
public sealed record DirectorTuning(
    double SpeechWeight = 60,
    double ScreenShareWeight = 85,
    double ConversationWeight = 55,
    double GridWeight = 30,
    double HostBaseWeight = 20,
    double StickinessBonus = 15,
    double SwitchMargin = 10,
    TimeSpan? MinimumShotOverride = null,
    TimeSpan? SpeechConfirmationOverride = null,
    int? MaxSwitchesPerMinuteOverride = null,
    TimeSpan? ManualOverrideHold = null,
    TimeSpan? InactiveAfter = null,
    string? FallbackScene = null,
    int MaxGridParticipants = 9,
    int DecisionLogSize = 200);

/// <summary>Effective timing rules derived from the behavior preset and any overrides.</summary>
public sealed record SwitchingRules(
    TimeSpan MinimumShot,
    TimeSpan SpeechConfirmation,
    TimeSpan MaximumShot,
    int MaxSwitchesPerMinute,
    TimeSpan ConversationWindow)
{
    public static SwitchingRules For(SwitchingBehavior behavior, DirectorTuning tuning)
    {
        var preset = behavior switch
        {
            SwitchingBehavior.Calm => new SwitchingRules(TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(45), 4, TimeSpan.FromSeconds(6)),
            SwitchingBehavior.Active => new SwitchingRules(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(0.4), TimeSpan.FromSeconds(12), 15, TimeSpan.FromSeconds(3)),
            _ => new SwitchingRules(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(0.8), TimeSpan.FromSeconds(25), 8, TimeSpan.FromSeconds(4)),
        };
        return preset with
        {
            MinimumShot = tuning.MinimumShotOverride ?? preset.MinimumShot,
            SpeechConfirmation = tuning.SpeechConfirmationOverride ?? preset.SpeechConfirmation,
            MaxSwitchesPerMinute = tuning.MaxSwitchesPerMinuteOverride ?? preset.MaxSwitchesPerMinute,
        };
    }
}

/// <summary>One entry of the decision log (Advanced settings).</summary>
public sealed record DirectorDecision(
    DateTimeOffset At,
    string Trigger,
    string Chosen,
    bool Switched,
    string Reason,
    IReadOnlyList<(string Shot, double Score)> Candidates);
