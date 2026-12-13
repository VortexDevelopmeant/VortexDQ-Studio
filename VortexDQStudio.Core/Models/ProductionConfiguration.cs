using System.Text.Json.Serialization;
using VortexDQStudio.Direction;

namespace VortexDQStudio.Models;

/// <summary>AutoDirector settings: the five Standard controls plus Advanced tuning.</summary>
public sealed class DirectorConfiguration
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("behavior")]
    public string Behavior { get; set; } = "balanced";

    [JsonPropertyName("guest_priority")]
    public string GuestPriority { get; set; } = "automatic";

    [JsonPropertyName("transitions")]
    public string Transitions { get; set; } = "automatic";

    [JsonPropertyName("manual_override")]
    public bool ManualOverride { get; set; } = true;

    // ---- Advanced

    [JsonPropertyName("speech_weight")]
    public double SpeechWeight { get; set; } = 60;

    [JsonPropertyName("screen_share_weight")]
    public double ScreenShareWeight { get; set; } = 85;

    [JsonPropertyName("conversation_weight")]
    public double ConversationWeight { get; set; } = 55;

    [JsonPropertyName("grid_weight")]
    public double GridWeight { get; set; } = 30;

    [JsonPropertyName("host_weight")]
    public double HostWeight { get; set; } = 20;

    [JsonPropertyName("stickiness")]
    public double Stickiness { get; set; } = 15;

    [JsonPropertyName("switch_margin")]
    public double SwitchMargin { get; set; } = 10;

    /// <summary>0 uses the switching-behavior preset.</summary>
    [JsonPropertyName("minimum_shot_seconds")]
    public double MinimumShotSeconds { get; set; }

    /// <summary>0 uses the switching-behavior preset.</summary>
    [JsonPropertyName("speech_confirmation_ms")]
    public int SpeechConfirmationMilliseconds { get; set; }

    /// <summary>0 uses the switching-behavior preset.</summary>
    [JsonPropertyName("max_switches_per_minute")]
    public int MaxSwitchesPerMinute { get; set; }

    /// <summary>0 holds a manual choice until the host resumes automatic directing.</summary>
    [JsonPropertyName("manual_hold_seconds")]
    public int ManualHoldSeconds { get; set; }

    [JsonPropertyName("inactive_minutes")]
    public int InactiveMinutes { get; set; } = 5;

    [JsonPropertyName("fallback_scene")]
    public string FallbackScene { get; set; } = "";

    [JsonPropertyName("max_grid_participants")]
    public int MaxGridParticipants { get; set; } = 9;

    [JsonPropertyName("decision_log_size")]
    public int DecisionLogSize { get; set; } = 200;

    public DirectorPreferences ToPreferences() => new(
        Enabled,
        Behavior switch { "calm" => SwitchingBehavior.Calm, "active" => SwitchingBehavior.Active, _ => SwitchingBehavior.Balanced },
        GuestPriority switch { "host" => GuestPriorityMode.HostPriority, "equal" => GuestPriorityMode.EqualPriority, _ => GuestPriorityMode.Automatic },
        Transitions switch { "smooth" => TransitionPreference.Smooth, "instant" => TransitionPreference.Instant, _ => TransitionPreference.Automatic },
        ManualOverride);

    public DirectorTuning ToTuning() => new(
        SpeechWeight,
        ScreenShareWeight,
        ConversationWeight,
        GridWeight,
        HostWeight,
        Stickiness,
        SwitchMargin,
        MinimumShotSeconds > 0 ? TimeSpan.FromSeconds(MinimumShotSeconds) : null,
        SpeechConfirmationMilliseconds > 0 ? TimeSpan.FromMilliseconds(SpeechConfirmationMilliseconds) : null,
        MaxSwitchesPerMinute > 0 ? MaxSwitchesPerMinute : null,
        ManualHoldSeconds > 0 ? TimeSpan.FromSeconds(ManualHoldSeconds) : null,
        TimeSpan.FromMinutes(Math.Max(1, InactiveMinutes)),
        string.IsNullOrWhiteSpace(FallbackScene) ? null : FallbackScene,
        MaxGridParticipants,
        DecisionLogSize);

    public void Validate()
    {
        if (Behavior is not ("calm" or "balanced" or "active")
            || GuestPriority is not ("automatic" or "host" or "equal")
            || Transitions is not ("automatic" or "smooth" or "instant"))
        {
            throw new InvalidDataException("AutoDirector settings contain an unknown option.");
        }

        if (new[] { SpeechWeight, ScreenShareWeight, ConversationWeight, GridWeight, HostWeight, Stickiness, SwitchMargin }
                .Any(weight => !double.IsFinite(weight) || weight is < 0 or > 500)
            || MinimumShotSeconds is < 0 or > 600
            || SpeechConfirmationMilliseconds is < 0 or > 10_000
            || MaxSwitchesPerMinute is < 0 or > 120
            || ManualHoldSeconds is < 0 or > 86_400
            || InactiveMinutes is < 1 or > 600
            || MaxGridParticipants is < 2 or > 16
            || DecisionLogSize is < 10 or > 5000
            || FallbackScene is null || FallbackScene.Length > 64)
        {
            throw new InvalidDataException("AutoDirector advanced settings are outside supported ranges.");
        }
    }
}

/// <summary>Interface preferences.</summary>
public sealed class InterfaceConfiguration
{
    /// <summary>Advanced Settings are hidden until the user opens them.</summary>
    [JsonPropertyName("show_advanced_settings")]
    public bool ShowAdvancedSettings { get; set; }

    [JsonPropertyName("notifications")]
    public bool Notifications { get; set; } = true;

    [JsonPropertyName("confirm_before_ending_stream")]
    public bool ConfirmBeforeEndingStream { get; set; } = true;

    [JsonPropertyName("debug_logging")]
    public bool DebugLogging { get; set; }
}

/// <summary>Non-secret account information. Tokens live in Windows Credential Manager.</summary>
public sealed class AccountsConfiguration
{
    /// <summary>The VortexDQ account service (Advanced). Empty when this build has none configured.</summary>
    [JsonPropertyName("account_service_url")]
    public string AccountServiceUrl { get; set; } = "";

    [JsonPropertyName("signed_in_email")]
    public string SignedInEmail { get; set; } = "";

    public void Validate()
    {
        if (AccountServiceUrl is null || SignedInEmail is null
            || AccountServiceUrl.Length > 512 || SignedInEmail.Length > 320
            || AccountServiceUrl.Length > 0
                && (!Uri.TryCreate(AccountServiceUrl, UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new InvalidDataException("The account service must be an HTTPS URL (HTTP only for a local test server).");
        }
    }
}
