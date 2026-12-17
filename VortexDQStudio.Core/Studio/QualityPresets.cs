using VortexDQStudio.Models;

namespace VortexDQStudio.Studio;

/// <summary>A named quality level mapped to concrete settings.</summary>
public sealed record QualityPreset(string Id, string Label, string Description, int Width, int Height, int Fps, int BitrateKbps, int Quality);

/// <summary>
/// Low / Balanced / High / Best presets. Each maps to real resolution, frame rate and bitrate
/// (streaming) or constant-quality value (recording). Values the user set by hand show as
/// "Custom" and are never changed behind their back.
/// </summary>
public static class QualityPresets
{
    public const string Custom = "custom";

    public static IReadOnlyList<QualityPreset> Streaming { get; } =
    [
        new("low", "Low", "720p at 30 fps · 4 Mb/s. For slow uploads (needs about 6 Mb/s).", 1280, 720, 30, 4000, 0),
        new("balanced", "Balanced", "1080p at 30 fps · 6 Mb/s. Works on every platform, including Twitch (needs about 8 Mb/s).", 1920, 1080, 30, 6000, 0),
        new("high", "High", "1080p at 60 fps · 12 Mb/s. YouTube's recommended 1080p60; needs about 16 Mb/s upload.", 1920, 1080, 60, 12000, 0),
        new("best", "Best", "1440p at 60 fps · 24 Mb/s. YouTube only; needs about 30 Mb/s upload.", 2560, 1440, 60, 24000, 0),
    ];

    public static IReadOnlyList<QualityPreset> Recording { get; } =
    [
        new("low", "Low", "720p at 30 fps. Small files.", 1280, 720, 30, 0, 26),
        new("balanced", "Balanced", "1080p at 30 fps.", 1920, 1080, 30, 0, 22),
        new("high", "High", "1080p at 60 fps.", 1920, 1080, 60, 0, 20),
        new("best", "Best", "1440p at 60 fps, near-lossless. Large files.", 2560, 1440, 60, 0, 17),
    ];

    public static IReadOnlyList<QualityPreset> Preview { get; } =
    [
        new("low", "Low", "640×360 at 30 fps. Lightest on older PCs.", 640, 360, 30, 0, 0),
        new("balanced", "Balanced", "1280×720 at 30 fps.", 1280, 720, 30, 0, 0),
        new("high", "High", "1280×720 at 60 fps.", 1280, 720, 60, 0, 0),
        new("best", "Best", "1920×1080 at 60 fps.", 1920, 1080, 60, 0, 0),
    ];

    public static string DetectStreaming(BroadcastConfiguration broadcast) =>
        Streaming.FirstOrDefault(preset => preset.Width == broadcast.Width && preset.Height == broadcast.Height
            && preset.Fps == broadcast.Fps && preset.BitrateKbps == broadcast.VideoBitrateKbps)?.Id ?? Custom;

    public static string DetectRecording(RecordingConfiguration recording) =>
        Recording.FirstOrDefault(preset => preset.Width == recording.Width && preset.Height == recording.Height
            && preset.Fps == recording.Fps && preset.Quality == recording.Quality)?.Id ?? Custom;

    public static string DetectPreview(CaptureConfiguration capture) =>
        Preview.FirstOrDefault(preset => preset.Width == capture.PreviewWidth && preset.Height == capture.PreviewHeight
            && preset.Fps == capture.PreviewFps)?.Id ?? Custom;

    /// <summary>
    /// Upload a stream needs per platform: video + 160 kb/s audio, plus 35% headroom for
    /// container overhead, retransmits and everything else on the line.
    /// </summary>
    public static int RequiredUploadKbps(int videoBitrateKbps, int platforms) =>
        (int)Math.Ceiling((videoBitrateKbps + 160) * 1.35 * Math.Max(1, platforms));

    /// <summary>
    /// The best streaming preset that fits the measured upload for this many platforms, or null
    /// when the current settings already fit. Never picks more than the creator chose. When even
    /// Low does not fit, Low is returned (the stream will still struggle; the caller should say so).
    /// </summary>
    public static QualityPreset? FitToUpload(BroadcastConfiguration broadcast, int uploadKbps, int platforms)
    {
        if (RequiredUploadKbps(broadcast.VideoBitrateKbps, platforms) <= uploadKbps)
        {
            return null;
        }

        return Streaming
            .Where(preset => preset.BitrateKbps < broadcast.VideoBitrateKbps)
            .Where(preset => preset.Height <= broadcast.Height && preset.Fps <= Math.Max(broadcast.Fps, 30))
            .OrderByDescending(preset => preset.BitrateKbps)
            .FirstOrDefault(preset => RequiredUploadKbps(preset.BitrateKbps, platforms) <= uploadKbps)
            ?? Streaming[0];
    }

    public static void ApplyStreaming(BroadcastConfiguration broadcast, string id)
    {
        var preset = Find(Streaming, id);
        broadcast.Width = preset.Width;
        broadcast.Height = preset.Height;
        broadcast.Fps = preset.Fps;
        broadcast.VideoBitrateKbps = preset.BitrateKbps;
        broadcast.QualityPreset = preset.Id;
    }

    public static void ApplyRecording(RecordingConfiguration recording, string id)
    {
        var preset = Find(Recording, id);
        recording.Width = preset.Width;
        recording.Height = preset.Height;
        recording.Fps = preset.Fps;
        recording.Quality = preset.Quality;
        recording.QualityPreset = preset.Id;
    }

    public static void ApplyPreview(CaptureConfiguration capture, string id)
    {
        var preset = Find(Preview, id);
        capture.PreviewWidth = preset.Width;
        capture.PreviewHeight = preset.Height;
        capture.PreviewFps = preset.Fps;
        capture.PreviewPreset = preset.Id;
    }

    private static QualityPreset Find(IReadOnlyList<QualityPreset> presets, string id) =>
        presets.FirstOrDefault(preset => string.Equals(preset.Id, id, StringComparison.Ordinal))
            ?? throw new ArgumentException($"Unknown quality preset '{id}'.", nameof(id));
}

/// <summary>
/// One searchable setting. <paramref name="Card"/> names the settings card that holds it when
/// that card has another title; search scrolls to <see cref="Heading"/>.
/// </summary>
public sealed record SettingDescriptor(string Category, string Title, string Keywords, bool Advanced, string? Card = null)
{
    public string Heading => Card ?? Title;
}

/// <summary>
/// Every setting the Settings page offers, for search. Standard and Advanced settings are both
/// searchable; Advanced results are labelled and opening one reveals Advanced Settings.
/// </summary>
public static class SettingsCatalog
{
    public static IReadOnlyList<string> Categories { get; } =
        ["General", "Video", "Audio", "Streaming", "Recording", "Guests", "AutoDirector", "Accounts", "Quick fixes"];

    public static IReadOnlyList<SettingDescriptor> All { get; } =
    [
        new("General", "Start preview when Studio opens", "startup launch automatic camera on open", false),
        new("General", "Ask before ending a stream", "confirm end stop live dialog", false),
        new("General", "Status notifications", "notifications messages pop-up alerts", false),
        new("General", "Show the quick start again", "tutorial help onboarding guide", false),
        new("Video", "Screen or window to capture", "display monitor desktop game window capture source", false),
        new("Video", "Camera", "webcam device camera selection", false),
        new("Video", "Show camera", "webcam on off visible", false),
        new("Video", "Preview quality", "preview resolution frame rate fps low balanced high best", false),
        new("Video", "Match preview to monitor refresh rate", "refresh hz preview fps limit power", false),
        new("Audio", "Microphone", "mic input device", false),
        new("Audio", "Volume and mute", "mixer gain volume mute master microphone guest faders", false),
        new("Audio", "Noise suppression", "noise reduction denoise background hiss fan", false),
        new("Streaming", "Where to stream", "platform destination youtube twitch rtmp custom stream key server", false),
        new("Streaming", "Stream quality", "quality preset resolution bitrate low balanced high best", false),
        new("Streaming", "Keep my stream smooth", "lag stutter smooth buffering automatic quality performance drop frames", false, "Stream quality"),
        new("Streaming", "Connect YouTube", "youtube google account broadcast create select", false, "Where to stream"),
        new("Streaming", "Connect Twitch", "twitch login stream key", false, "Where to stream"),
        new("Streaming", "More platforms (multistream)", "multistream additional destinations several platforms", false, "Where to stream"),
        new("Streaming", "Show chat on the stream", "chat overlay relay youtube chat", false, "Where to stream"),
        new("Recording", "Recording folder", "folder location path directory save", false),
        new("Recording", "Recording format", "mp4 mkv container file type", false),
        new("Recording", "Recording quality", "quality preset low balanced high best", false),
        new("Recording", "Record automatically when going live", "auto record stream start", false),
        new("Recording", "Use the stream's encoding while live", "share encoder gpu save recording during stream", false),
        new("Guests", "Guest feeds", "guest creator srt feed camera url token", false),
        new("Guests", "Guest screen sharing", "screen share second feed presentation", false, "Guest feeds"),
        new("Guests", "Guest priority", "priority importance autodirector guest", false, "Guest feeds"),
        new("Guests", "Maximum guests", "limit participants simultaneous capacity", false),
        new("Guests", "Invites and approvals", "invite relay approve join access", false),
        new("AutoDirector", "Automatic directing", "autodirector ai director automatic switching on off", false),
        new("AutoDirector", "Switching behavior", "calm balanced active cuts speed", false),
        new("AutoDirector", "Guest priority mode", "host priority equal automatic", false),
        new("AutoDirector", "Scene transitions", "transition cut smooth instant", false),
        new("AutoDirector", "Manual override", "manual control override hold scene", false),
        new("Accounts", "VortexDQ account", "sign in sign out account email password", false),
        new("Accounts", "Google and YouTube", "google youtube authorization connected", false),
        new("Accounts", "Twitch", "twitch authorization connected", false),
        new("Quick fixes", "Guests can't connect", "guest connect test srt network dns firewall udp media server troubleshoot problem", false),
        new("Quick fixes", "Camera or microphone in use", "camera busy webcam microphone in use release device", false),
        new("Quick fixes", "Debug mode", "debug log diagnostics ffmpeg errors troubleshoot", false),
        new("Advanced", "Video encoder", "nvenc qsv amf x264 hardware acceleration gpu encoder", true),
        new("Advanced", "Custom resolution and bitrate", "custom resolution fps bitrate buffer constant quality crf", true),
        new("Advanced", "Keep the stream encoder ready", "warm encoder go live instant", true),
        new("Advanced", "SRT and media server", "srt latency port media server host token protocol", true),
        new("Advanced", "Microphone buffer", "audio buffer latency directshow", true),
        new("Advanced", "Relay connection", "relay endpoint client id websocket network", true),
        new("Advanced", "AutoDirector tuning", "weights cooldown thresholds fallback scene decision log", true),
        new("Advanced", "Performance diagnostics", "diagnostics latency fps dropped cpu gpu metrics", true),
        new("Advanced", "Debug logging", "debug log file logging", true),
        new("Advanced", "Developer OAuth client IDs", "developer oauth client id google twitch override", true),
        new("Advanced", "Cache and resources", "cache clear assets images unused", true),
    ];

    /// <summary>Settings whose title or keywords contain every word of the query.</summary>
    public static IReadOnlyList<SettingDescriptor> Search(string query, bool includeAdvanced = true)
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            return [];
        }

        return All
            .Where(setting => includeAdvanced || !setting.Advanced)
            .Where(setting => words.All(word =>
                setting.Title.Contains(word, StringComparison.OrdinalIgnoreCase)
                || setting.Keywords.Contains(word, StringComparison.OrdinalIgnoreCase)
                || setting.Category.Contains(word, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(setting => setting.Advanced)
            .ThenBy(setting => setting.Title.Contains(words[0], StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ToArray();
    }
}
