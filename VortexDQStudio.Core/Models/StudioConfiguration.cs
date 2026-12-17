using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace VortexDQStudio.Models;

public sealed class StudioConfiguration
{
    private const int CurrentPerformanceProfileVersion = 5;

    [JsonPropertyName("workspace")]
    public string Workspace { get; set; } = "Primary Broadcast";

    [JsonPropertyName("performance_profile_version")]
    public int PerformanceProfileVersion { get; set; }

    [JsonPropertyName("capture")]
    public CaptureConfiguration Capture { get; set; } = new();

    [JsonPropertyName("recording")]
    public RecordingConfiguration Recording { get; set; } = new();

    [JsonPropertyName("broadcast")]
    public BroadcastConfiguration Broadcast { get; set; } = new();

    [JsonPropertyName("audio_mixer")]
    public AudioMixerConfiguration AudioMixer { get; set; } = new();

    [JsonPropertyName("scenes")]
    public List<StudioSceneConfiguration> Scenes { get; set; } =
    [
        new StudioSceneConfiguration(),
    ];

    [JsonPropertyName("active_scene")]
    public string ActiveSceneName { get; set; } = "Main";

    [JsonPropertyName("creators")]
    public List<CreatorConfiguration> Creators { get; set; } = [];

    [JsonPropertyName("remote_sessions")]
    public RemoteSessionConfiguration RemoteSessions { get; set; } = new();

    [JsonPropertyName("database_path")]
    public string? DatabasePath { get; set; }

    [JsonPropertyName("quick_tutorial_completed")]
    public bool QuickTutorialCompleted { get; set; }

    [JsonPropertyName("director")]
    public DirectorConfiguration Director { get; set; } = new();

    [JsonPropertyName("interface")]
    public InterfaceConfiguration Interface { get; set; } = new();

    [JsonPropertyName("accounts")]
    public AccountsConfiguration Accounts { get; set; } = new();

    internal bool MigratePerformanceDefaults()
    {
        if (PerformanceProfileVersion >= CurrentPerformanceProfileVersion)
        {
            return false;
        }

        if (PerformanceProfileVersion < 1)
        {
            if (Capture is not null
                && Capture.PreviewWidth == 1920
                && Capture.PreviewHeight == 1080
                && Capture.PreviewFps == 144)
            {
                Capture.PreviewFps = 60;
            }

            if (Broadcast is not null
                && Broadcast.Width == 1920
                && Broadcast.Height == 1080
                && Broadcast.Fps == 144
                && Broadcast.VideoBitrateKbps == 12000)
            {
                Broadcast.Width = 3840;
                Broadcast.Height = 2160;
                Broadcast.Fps = 60;
                Broadcast.VideoBitrateKbps = 40000;
            }

            if (Recording is not null
                && Recording.Width == 1920
                && Recording.Height == 1080
                && Recording.Fps == 144)
            {
                Recording.Fps = 60;
            }

            PerformanceProfileVersion = 1;
        }

        if (PerformanceProfileVersion < 2)
        {
            if (Capture is not null
                && Capture.PreviewWidth == 1280
                && Capture.PreviewHeight == 720
                && Capture.PreviewFps == 30
                && Capture.PreviewJpegQuality == 2)
            {
                Capture.PreviewFps = 20;
                Capture.PreviewJpegQuality = 5;
            }

            PerformanceProfileVersion = 2;
        }

        if (PerformanceProfileVersion < 3)
        {
            if (Capture is not null
                && Capture.PreviewWidth == 1280
                && Capture.PreviewHeight == 720
                && Capture.PreviewFps == 20
                && Capture.PreviewJpegQuality == 5)
            {
                Capture.PreviewWidth = 3840;
                Capture.PreviewHeight = 2160;
                Capture.PreviewFps = 60;
            }

            PerformanceProfileVersion = 3;
        }

        if (PerformanceProfileVersion < 4)
        {
            if (Capture is not null
                && Capture.PreviewWidth == 3840
                && Capture.PreviewHeight == 2160
                && Capture.PreviewFps == 60
                && Capture.PreviewJpegQuality == 5)
            {
                Capture.PreviewWidth = 1280;
                Capture.PreviewHeight = 720;
                Capture.PreviewFps = 30;
            }

            PerformanceProfileVersion = 4;
        }

        if (PerformanceProfileVersion < 5)
        {
            // 4K60 at 40 Mb/s (the old default) needs ~50 Mb/s of steady upload and an encoder
            // that composes and encodes 2160p60 in real time; on most connections YouTube viewers
            // got constant buffering. Move untouched installs to 1080p60 at 12 Mb/s, YouTube's
            // recommended 1080p60 setting.
            if (Broadcast is not null
                && Broadcast.Width == 3840
                && Broadcast.Height == 2160
                && Broadcast.Fps == 60
                && Broadcast.VideoBitrateKbps == 40000)
            {
                Broadcast.Width = 1920;
                Broadcast.Height = 1080;
                Broadcast.Fps = 60;
                Broadcast.VideoBitrateKbps = 12000;
                Broadcast.QualityPreset = "high";
            }

            // 120 ms SRT latency is too little for publishing over the internet: lost packets
            // cannot be resent in time and the stream stutters. 500 ms recovers them.
            if (Broadcast is not null && Broadcast.SrtLatencyMilliseconds == 120)
            {
                Broadcast.SrtLatencyMilliseconds = 500;
            }

            PerformanceProfileVersion = 5;
        }

        return true;
    }

    public string GetDatabasePath(string configPath)
    {
        if (!string.IsNullOrWhiteSpace(DatabasePath))
        {
            return Path.IsPathRooted(DatabasePath)
                ? DatabasePath
                : Path.GetFullPath(DatabasePath, Path.GetDirectoryName(configPath)!);
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VortexDQ",
            "events.sqlite3");
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Workspace) || Workspace.Length > 100)
        {
            throw new InvalidDataException("Workspace must contain 1–100 characters.");
        }

        RemoteSessions.Validate();
        if (Creators.Count is < 3 or > 32)
        {
            throw new InvalidDataException("Configuration must contain between 3 and 32 creators.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var passphrases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var creator in Creators)
        {
            creator.Validate();
            if (!names.Add(creator.Name))
            {
                throw new InvalidDataException("Creator names must be unique.");
            }

            var passphrase = creator.GetPassphrase();
            if (passphrase is not null && !passphrases.Add(passphrase))
            {
                throw new InvalidDataException("Each configured creator feed must have a unique SRT passphrase.");
            }
        }

        if (Capture is null)
        {
            throw new InvalidDataException("Capture settings are required.");
        }

        if (Recording is null || Broadcast is null || AudioMixer is null || Scenes is null)
        {
            throw new InvalidDataException("Recording, broadcast, audio mixer, and scene settings are required.");
        }

        Director ??= new DirectorConfiguration();
        Interface ??= new InterfaceConfiguration();
        Accounts ??= new AccountsConfiguration();
        Capture.Validate();
        Recording.Validate();
        Broadcast.Validate();
        AudioMixer.Validate(Creators);
        Director.Validate();
        Accounts.Validate();
        if (Scenes.Count is < 1 or > 32
            || Scenes.Any(scene => scene is null)
            || Scenes.Any(scene => !scene.Validate())
            || Scenes.Select(scene => scene.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Scenes.Count
            || !Scenes.Any(scene => string.Equals(scene.Name, ActiveSceneName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Add 1–32 uniquely named scenes and select an existing active scene.");
        }

        // A guest layer names a configured guest or a guest who joins over the relay (by the name
        // shown on the show); it stays empty while that guest is not connected.
        if (Scenes.SelectMany(scene => scene.Layers)
            .Any(layer => layer.Type == "guest"
                && (string.IsNullOrWhiteSpace(layer.SourceName) || layer.SourceName.Length > 80 || layer.SourceName.Any(char.IsControl))))
        {
            throw new InvalidDataException("Guest video layers must name a guest.");
        }

        if (Capture.BreakParticipants.Any(name => !names.Contains(name)))
        {
            throw new InvalidDataException("Capture break settings may only refer to configured creators.");
        }
    }
}

public sealed class RecordingConfiguration
{
    [JsonPropertyName("output_directory")]
    public string OutputDirectory { get; set; } = "";

    [JsonPropertyName("width")]
    public int Width { get; set; } = 1920;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 1080;

    [JsonPropertyName("fps")]
    public int Fps { get; set; } = 60;

    [JsonPropertyName("quality")]
    public int Quality { get; set; } = 18;

    /// <summary>"mp4" (fragmented, crash-safe) or "mkv".</summary>
    [JsonPropertyName("format")]
    public string Format { get; set; } = "mp4";

    /// <summary>While broadcasting, record the stream's encode instead of running a second encoder.</summary>
    [JsonPropertyName("share_stream_encode")]
    public bool ShareStreamEncode { get; set; } = true;

    /// <summary>"low", "balanced", "high", "best" or "custom".</summary>
    [JsonPropertyName("quality_preset")]
    public string QualityPreset { get; set; } = "custom";

    /// <summary>Start a recording whenever the stream goes live.</summary>
    [JsonPropertyName("auto_record_with_stream")]
    public bool AutoRecordWithStream { get; set; }

    public void Validate()
    {
        if (Format is not ("mp4" or "mkv") || QualityPreset is not ("low" or "balanced" or "high" or "best" or "custom"))
        {
            throw new InvalidDataException("Recording format must be MP4 or MKV and the quality preset must be Low, Balanced, High, Best or Custom.");
        }

        if (OutputDirectory is null
            || OutputDirectory.Length > 1024
            || OutputDirectory.Any(char.IsControl)
            || OutputDirectory.Length > 0 && !Path.IsPathRooted(OutputDirectory))
        {
            throw new InvalidDataException("Recording folder must be an absolute path of at most 1024 characters.");
        }

        if (Width is < 640 or > 3840 || Width % 2 != 0
            || Height is < 360 or > 2160 || Height % 2 != 0
            || Fps is < 15 or > 240
            || Quality is < 14 or > 30)
        {
            throw new InvalidDataException("Quick recording must use even dimensions within 640×360–3840×2160, 15–240 fps, and quality 14–30.");
        }
    }
}

public sealed class BroadcastConfiguration
{
    private static readonly Regex StreamNamePattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);

    [JsonPropertyName("protocol")]
    public string Protocol { get; set; } = "srt";

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 8890;

    [JsonPropertyName("stream_name")]
    public string StreamName { get; set; } = "";

    [JsonPropertyName("width")]
    public int Width { get; set; } = 1920;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 1080;

    [JsonPropertyName("fps")]
    public int Fps { get; set; } = 60;

    [JsonPropertyName("video_bitrate_kbps")]
    public int VideoBitrateKbps { get; set; } = 12000;

    [JsonPropertyName("additional_destinations")]
    public List<BroadcastDestinationConfiguration> AdditionalDestinations { get; set; } = [];

    [JsonPropertyName("chat_overlay_enabled")]
    public bool ChatOverlayEnabled { get; set; } = true;

    [JsonPropertyName("youtube_chat_enabled")]
    public bool YouTubeChatEnabled { get; set; }

    [JsonPropertyName("youtube_oauth_client_id")]
    public string YouTubeOAuthClientId { get; set; } = "";

    [JsonPropertyName("twitch_oauth_client_id")]
    public string TwitchOAuthClientId { get; set; } = "";

    /// <summary>"low", "balanced", "high", "best" or "custom".</summary>
    [JsonPropertyName("quality_preset")]
    public string QualityPreset { get; set; } = "high";

    /// <summary>
    /// Before going live, measure the upload and lower the quality for that stream when it would
    /// not fit (viewers get a smooth stream instead of a buffering one). Never raises it.
    /// </summary>
    [JsonPropertyName("match_quality_to_upload")]
    public bool MatchQualityToUpload { get; set; } = true;

    /// <summary>
    /// While live, lower the quality one step when the stream stays unhealthy (the PC cannot
    /// encode in real time, frames are dropped, or the upload backs up). Never raises it.
    /// </summary>
    [JsonPropertyName("keep_stream_smooth")]
    public bool KeepStreamSmooth { get; set; } = true;

    /// <summary>Advanced: keep the stream encoder running while previewing so Go Live needs no hand-over.</summary>
    [JsonPropertyName("keep_encoder_ready")]
    public bool KeepEncoderReady { get; set; }

    /// <summary>SRT latency in milliseconds for publishing (Advanced).</summary>
    [JsonPropertyName("srt_latency_ms")]
    public int SrtLatencyMilliseconds { get; set; } = 500;

    public void Validate()
    {
        if (QualityPreset is not ("low" or "balanced" or "high" or "best" or "custom")
            || SrtLatencyMilliseconds is < 20 or > 8000)
        {
            throw new InvalidDataException("Broadcast quality preset or SRT latency is invalid.");
        }

        if (AdditionalDestinations is null
            || AdditionalDestinations.Any(destination => destination is null || !destination.Validate())
            || AdditionalDestinations.Select(destination => destination.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != AdditionalDestinations.Count
            || AdditionalDestinations.Select(destination => destination.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != AdditionalDestinations.Count)
        {
            throw new InvalidDataException("Additional publishing destinations must have unique IDs and names.");
        }

        if (Protocol is not ("srt" or "rtmp" or "rtmps"))
        {
            throw new InvalidDataException("Broadcast protocol must be SRT, RTMP, or RTMPS.");
        }

        if (Platform is not ("" or "vortexdq" or "youtube" or "twitch" or "custom"))
        {
            throw new InvalidDataException("Choose VortexDQ, YouTube, Twitch, or a custom RTMP platform.");
        }

        if (YouTubeOAuthClientId is null
            || YouTubeOAuthClientId.Length > 512
            || YouTubeOAuthClientId.Any(char.IsControl))
        {
            throw new InvalidDataException("YouTube OAuth client ID must be 512 characters or fewer and contain no control characters.");
        }

        if (TwitchOAuthClientId is null
            || TwitchOAuthClientId.Length > 256
            || TwitchOAuthClientId.Any(char.IsControl))
        {
            throw new InvalidDataException("Twitch OAuth client ID must be 256 characters or fewer and contain no control characters.");
        }

        if (Protocol == "srt" && (Port is < 1 or > 65535))
        {
            throw new InvalidDataException("SRT port must be between 1 and 65535.");
        }

        if (Protocol == "srt" && (StreamName is null
            || StreamName.Length > 64
            || StreamName.Length > 0 && !StreamNamePattern.IsMatch(StreamName)))
        {
            throw new InvalidDataException("Stream name must use 1–64 letters, numbers, underscores, or hyphens.");
        }

        if (Width is < 640 or > 3840 || Width % 2 != 0
            || Height is < 360 or > 2160 || Height % 2 != 0
            || Fps is < 15 or > 240
            || VideoBitrateKbps is < 2500 or > 50000)
        {
            throw new InvalidDataException("Broadcast settings must use even 640×360–3840×2160 output, 15–240 fps, and 2500–50000 kbps.");
        }
    }
}

public sealed class BroadcastDestinationConfiguration
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("name")]
    public string Name { get; set; } = "Platform";

    /// <summary>A <see cref="VortexDQStudio.Studio.StreamingPlatforms"/> id ("youtube", "twitch", …, "custom").</summary>
    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "custom";

    /// <summary>Off: kept in the list but not streamed to.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    public bool Validate() =>
        Guid.TryParseExact(Id, "N", out _)
        && !string.IsNullOrWhiteSpace(Name)
        && Name.Length <= 64
        && !Name.Any(char.IsControl)
        && Platform is { Length: > 0 and <= 32 }
        && Platform.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');
}

public sealed class CaptureConfiguration
{
    [JsonPropertyName("target")]
    public string Target { get; set; } = "desktop";

    [JsonPropertyName("display_device")]
    public string DisplayDevice { get; set; } = "";

    [JsonPropertyName("auto_start_preview")]
    public bool AutoStartPreview { get; set; } = true;

    [JsonPropertyName("preview_width")]
    public int PreviewWidth { get; set; } = 1280;

    [JsonPropertyName("preview_height")]
    public int PreviewHeight { get; set; } = 720;

    [JsonPropertyName("preview_fps")]
    public int PreviewFps { get; set; } = 30;

    [JsonPropertyName("preview_jpeg_quality")]
    public int PreviewJpegQuality { get; set; } = 5;

    [JsonPropertyName("video_encoder")]
    public string VideoEncoder { get; set; } = "h264_nvenc";

    [JsonPropertyName("webcam_device")]
    public string WebcamDevice { get; set; } = "";

    [JsonPropertyName("webcam_enabled")]
    public bool WebcamEnabled { get; set; } = true;

    [JsonPropertyName("preview_participant_slots")]
    public int PreviewParticipantSlots { get; set; } = 4;

    [JsonPropertyName("microphone_device")]
    public string MicrophoneDevice { get; set; } = "";

    [JsonPropertyName("party_mode")]
    public bool PartyMode { get; set; }

    [JsonPropertyName("local_on_break")]
    public bool LocalOnBreak { get; set; }

    [JsonPropertyName("break_participants")]
    public List<string> BreakParticipants { get; set; } = [];

    /// <summary>Advanced: DirectShow microphone buffer in milliseconds (lower is less latency).</summary>
    [JsonPropertyName("microphone_buffer_ms")]
    public int MicrophoneBufferMilliseconds { get; set; } = 20;

    /// <summary>Never draw more preview frames per second than the monitor can show.</summary>
    [JsonPropertyName("limit_preview_to_display")]
    public bool LimitPreviewToDisplay { get; set; } = true;

    /// <summary>"low", "balanced", "high", "best" or "custom".</summary>
    [JsonPropertyName("preview_preset")]
    public string PreviewPreset { get; set; } = "custom";

    /// <summary>Basic FFT noise reduction on the microphone (FFmpeg afftdn).</summary>
    [JsonPropertyName("noise_suppression")]
    public bool NoiseSuppression { get; set; }

    public void Validate()
    {
        if (MicrophoneBufferMilliseconds is < 10 or > 1000
            || PreviewPreset is not ("low" or "balanced" or "high" or "best" or "custom"))
        {
            throw new InvalidDataException("Microphone buffer or preview preset is invalid.");
        }

        if (Target is null || DisplayDevice is null || WebcamDevice is null || MicrophoneDevice is null || BreakParticipants is null
            || string.IsNullOrWhiteSpace(Target)
            || Target.Length > 256
            || Target.Any(char.IsControl)
            || DisplayDevice.Length > 32
            || DisplayDevice.Any(char.IsControl)
            || WebcamDevice.Length > 256
            || WebcamDevice.Any(char.IsControl)
            || MicrophoneDevice.Length > 256
            || MicrophoneDevice.Any(char.IsControl)
            || PreviewWidth is < 640 or > 3840 || PreviewWidth % 2 != 0
            || PreviewHeight is < 360 or > 2160 || PreviewHeight % 2 != 0
            || PreviewFps is < 15 or > 240
            || PreviewJpegQuality is < 2 or > 10
            || PreviewParticipantSlots is < 1 or > 16
            || VideoEncoder is not ("libx264" or "h264_nvenc" or "h264_qsv" or "h264_amf"))
        {
            throw new InvalidDataException("Capture settings are invalid. Choose a supported H.264 encoder and preview output with even 640×360–3840×2160 dimensions, 15–240 fps, and JPEG quality 2–10.");
        }

        if (BreakParticipants.Count > 32
            || BreakParticipants.Any(name =>
                string.IsNullOrWhiteSpace(name) || name.Length > 100 || name.Any(char.IsControl))
            || BreakParticipants.Distinct(StringComparer.OrdinalIgnoreCase).Count() != BreakParticipants.Count)
        {
            throw new InvalidDataException("Capture break settings contain invalid or duplicate creator names.");
        }
    }
}

public sealed class AudioMixerConfiguration
{
    [JsonPropertyName("master_muted")]
    public bool MasterMuted { get; set; }

    [JsonPropertyName("master_gain_db")]
    public int MasterGainDb { get; set; }

    [JsonPropertyName("microphone")]
    public AudioChannelConfiguration Microphone { get; set; } = new();

    [JsonPropertyName("creators")]
    public Dictionary<string, AudioChannelConfiguration> Creators { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public void Validate(IReadOnlyCollection<CreatorConfiguration> creators)
    {
        if (MasterGainDb is < -20 or > 12 || Microphone is null || Creators is null
            || Creators.Count > 32)
        {
            throw new InvalidDataException("Audio mixer settings are outside supported limits.");
        }

        Microphone.Validate();
        var knownCreators = creators.Select(creator => creator.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in Creators)
        {
            if (string.IsNullOrWhiteSpace(channel.Key)
                || !knownCreators.Contains(channel.Key)
                || channel.Value is null)
            {
                throw new InvalidDataException("Audio mixer channels must refer to configured creators.");
            }

            channel.Value.Validate();
        }
    }

    public AudioChannelConfiguration GetCreatorChannel(string name) =>
        Creators.TryGetValue(name, out var channel) ? channel : new AudioChannelConfiguration();
}

public sealed class AudioChannelConfiguration
{
    [JsonPropertyName("gain_db")]
    public int GainDb { get; set; }

    [JsonPropertyName("muted")]
    public bool Muted { get; set; }

    public void Validate()
    {
        if (GainDb is < -60 or > 12)
        {
            throw new InvalidDataException("Audio channel gain must be between -60 and +12 dB.");
        }
    }
}

public sealed class StudioSceneConfiguration
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "Main";

    [JsonPropertyName("capture_target")]
    public string CaptureTarget { get; set; } = "desktop";

    [JsonPropertyName("webcam_enabled")]
    public bool WebcamEnabled { get; set; } = true;

    [JsonPropertyName("party_mode")]
    public bool PartyMode { get; set; }

    [JsonPropertyName("layers")]
    public List<StudioSceneLayerConfiguration> Layers { get; set; } = [];

    public bool Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 64
            || Name.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(CaptureTarget) || CaptureTarget.Length > 256
            || CaptureTarget.Any(char.IsControl)
            || Layers is null
            || Layers.Count > 64
            || Layers.Any(layer => layer is null || !layer.Validate())
            || Layers.Select(layer => layer.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != Layers.Count)
        {
            return false;
        }

        return true;
    }

    public override string ToString() => Name;
}

public sealed class StudioSceneLayerConfiguration
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("type")]
    public string Type { get; set; } = "text";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "Text";

    [JsonPropertyName("x_permille")]
    public int X { get; set; } = 50;

    [JsonPropertyName("y_permille")]
    public int Y { get; set; } = 50;

    [JsonPropertyName("width_permille")]
    public int Width { get; set; } = 250;

    [JsonPropertyName("height_permille")]
    public int Height { get; set; } = 150;

    [JsonPropertyName("rotation_degrees")]
    public int RotationDegrees { get; set; }

    [JsonPropertyName("crop_left_permille")]
    public int CropLeft { get; set; }

    [JsonPropertyName("crop_top_permille")]
    public int CropTop { get; set; }

    [JsonPropertyName("crop_right_permille")]
    public int CropRight { get; set; }

    [JsonPropertyName("crop_bottom_permille")]
    public int CropBottom { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    [JsonPropertyName("source_name")]
    public string SourceName { get; set; } = "";

    [JsonPropertyName("image_path")]
    public string ImagePath { get; set; } = "";

    [JsonPropertyName("media_path")]
    public string MediaPath { get; set; } = "";

    [JsonPropertyName("timer_mode")]
    public string TimerMode { get; set; } = "count_up";

    [JsonPropertyName("duration_seconds")]
    public int DurationSeconds { get; set; } = 300;

    public bool Validate()
    {
        if (!Guid.TryParseExact(Id, "N", out _)
            || string.IsNullOrWhiteSpace(Name)
            || Name.Length > 64
            || Name.Any(char.IsControl)
            || Type is not ("webcam" or "guest" or "text" or "symbol" or "image" or "video" or "screen" or "game" or "timer")
            || X is < 0 or > 999
            || Y is < 0 or > 999
            || Width is < 1 or > 1000
            || Height is < 1 or > 1000
            || X + Width > 1000
            || Y + Height > 1000
            || RotationDegrees is < -180 or > 180
            || CropLeft is < 0 or > 499
            || CropTop is < 0 or > 499
            || CropRight is < 0 or > 499
            || CropBottom is < 0 or > 499
            || CropLeft + CropRight >= 1000
            || CropTop + CropBottom >= 1000
            || Text is null
            || Text.Length > 512
            || Text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'))
            || SourceName is null
            || SourceName.Length > 80
            || SourceName.Any(char.IsControl)
            || ImagePath is null
            || ImagePath.Length > 1024
            || ImagePath.Any(char.IsControl)
            || MediaPath is null
            || MediaPath.Length > 1024
            || MediaPath.Any(char.IsControl))
        {
            return false;
        }

        if (Type == "guest" && string.IsNullOrWhiteSpace(SourceName))
        {
            return false;
        }

        if ((Type is "text" or "symbol") && string.IsNullOrWhiteSpace(Text))
        {
            return false;
        }

        if (Type == "image" && (string.IsNullOrWhiteSpace(ImagePath) || !Path.IsPathRooted(ImagePath)))
        {
            return false;
        }

        if (Type == "video" && (string.IsNullOrWhiteSpace(MediaPath) || !Path.IsPathRooted(MediaPath)))
        {
            return false;
        }

        if (Type == "timer"
            && (TimerMode is not ("count_up" or "count_down")
                || DurationSeconds is < 1 or > 86400))
        {
            return false;
        }

        return true;
    }
}

public sealed class CreatorConfiguration
{
    private static readonly Regex StreamNamePattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("srt_url")]
    public string SrtUrl { get; set; } = "";

    [JsonPropertyName("width")]
    public int Width { get; set; } = 960;

    [JsonPropertyName("height")]
    public int Height { get; set; } = 540;

    [JsonPropertyName("fps")]
    public int Fps { get; set; } = 15;

    [JsonPropertyName("reconnect_max_seconds")]
    public int ReconnectMaxSeconds { get; set; } = 30;

    /// <summary>Optional second SRT feed carrying the guest's shared screen.</summary>
    [JsonPropertyName("screen_srt_url")]
    public string ScreenSrtUrl { get; set; } = "";

    /// <summary>AutoDirector source priority, 0–100.</summary>
    [JsonPropertyName("priority")]
    public int Priority { get; set; } = 50;

    /// <summary>The guest's relay identity, linked when the host approves their invite.</summary>
    [JsonPropertyName("relay_client_id")]
    public string RelayClientId { get; set; } = "";

    public void Validate()
    {
        if (Priority is < 0 or > 100
            || ScreenSrtUrl is null || ScreenSrtUrl.Length > 4096 || ScreenSrtUrl.Any(char.IsControl)
            || RelayClientId is null || RelayClientId.Length > 128)
        {
            throw new InvalidDataException($"Creator '{Name}' has an invalid priority, screen feed or relay identity.");
        }

        if (!string.IsNullOrWhiteSpace(ScreenSrtUrl)
            && (!Uri.TryCreate(ScreenSrtUrl.Trim(), UriKind.Absolute, out var screenUri)
                || !string.Equals(screenUri.Scheme, "srt", StringComparison.OrdinalIgnoreCase)
                || !string.IsNullOrEmpty(screenUri.UserInfo)))
        {
            throw new InvalidDataException($"Creator '{Name}' screen feed must be an SRT URL without embedded credentials.");
        }

        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 80)
        {
            throw new InvalidDataException("Creator names must contain 1–80 characters.");
        }

        if (Width is < 160 or > 3840 || Height is < 90 or > 2160
            || Fps is < 1 or > 60 || ReconnectMaxSeconds is < 1 or > 300)
        {
            throw new InvalidDataException($"Creator '{Name}' has unsupported output or reconnect settings.");
        }

        if (string.IsNullOrWhiteSpace(SrtUrl))
        {
            return;
        }

        if (!Uri.TryCreate(SrtUrl.Trim(), UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "srt", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(uri.Host)
            || uri.Port is < 1 or > 65535)
        {
            throw new InvalidDataException($"Creator '{Name}' must use an SRT URL in the form srt://host:port.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new InvalidDataException("SRT credentials must be stored in Windows Credential Manager, not in the URL.");
        }

        var query = ParseQuery(uri.Query);
        if (query.TryGetValue("mode", out var modes)
            && (modes.Count != 1 || !string.Equals(modes[0], "caller", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("SRT client connections must use caller mode.");
        }

        if (query.TryGetValue("streamid", out var streamIds))
        {
            if (streamIds.Count != 1)
            {
                throw new InvalidDataException("SRT URLs may contain only one streamid.");
            }

            var parts = streamIds[0].Split(':');
            if (parts.Length != 3 || parts[0] != "read" || parts[2] != "any"
                || !StreamNamePattern.IsMatch(parts[1]))
            {
                throw new InvalidDataException("Media SRT streamid must be read:<stream-name>:any; keep its token separate.");
            }

            if (query.ContainsKey("passphrase"))
            {
                throw new InvalidDataException("MediaMTX SRT reads use a token, not an SRT passphrase.");
            }
        }

        if (query.TryGetValue("passphrase", out var passphrases)
            && (passphrases.Count != 1 || passphrases[0].Length is < 10 or > 79))
        {
            throw new InvalidDataException("SRT passphrases must be between 10 and 79 characters.");
        }
    }

    public string? GetPassphrase()
    {
        if (!Uri.TryCreate(SrtUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var query = ParseQuery(uri.Query);
        return query.TryGetValue("passphrase", out var values) && values.Count == 1
            ? values[0]
            : null;
    }

    private static Dictionary<string, List<string>> ParseQuery(string query)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0].Replace('+', ' '));
            var value = parts.Length == 2
                ? Uri.UnescapeDataString(parts[1].Replace('+', ' '))
                : "";
            if (!result.TryGetValue(key, out var values))
            {
                values = [];
                result.Add(key, values);
            }

            values.Add(value);
        }

        return result;
    }
}

public sealed class RemoteSessionConfiguration
{
    public const string AccountRelayMode = "account";
    public const string CustomRelayMode = "custom";

    /// <summary>
    /// "account": the relay of the VortexDQ account service, with tokens issued to the signed-in
    /// account (no administrator needed). "custom": the relay below, with a token from its administrator.
    /// </summary>
    [JsonPropertyName("relay_mode")]
    public string RelayMode { get; set; } = AccountRelayMode;

    [JsonPropertyName("relay_endpoint")]
    public string RelayEndpoint { get; set; } = "wss://status.vortexdq.com/relay";

    [JsonPropertyName("client_id")]
    public string ClientId { get; set; } = "";

    [JsonPropertyName("target_client_id")]
    public string TargetClientId { get; set; } = "";

    [JsonPropertyName("control_bind_host")]
    public string ControlBindHost { get; set; } = "127.0.0.1";

    [JsonPropertyName("public_control_host")]
    public string PublicControlHost { get; set; } = "";

    [JsonPropertyName("control_port")]
    public int ControlPort { get; set; } = 9443;

    [JsonPropertyName("tls_certificate")]
    public string? TlsCertificate { get; set; }

    [JsonPropertyName("tls_private_key")]
    public string? TlsPrivateKey { get; set; }

    [JsonPropertyName("media_bind_host")]
    public string MediaBindHost { get; set; } = "127.0.0.1";

    [JsonPropertyName("media_public_host")]
    public string MediaPublicHost { get; set; } = "";

    [JsonPropertyName("media_port_start")]
    public int MediaPortStart { get; set; } = 12000;

    [JsonPropertyName("media_port_end")]
    public int MediaPortEnd { get; set; } = 12015;

    [JsonPropertyName("local_output_port_start")]
    public int LocalOutputPortStart { get; set; } = 30000;

    [JsonPropertyName("max_participants")]
    public int MaxParticipants { get; set; } = 16;

    public void Validate()
    {
        VortexDQStudio.Services.RelayControlClient.ValidateEndpoint(RelayEndpoint);
        if (RelayMode is not (AccountRelayMode or CustomRelayMode))
        {
            throw new InvalidDataException("Relay mode must be \"account\" or \"custom\".");
        }

        if (ControlPort is < 1 or > 65535
            || MediaPortStart is < 1 or > 65535
            || MediaPortEnd is < 1 or > 65535
            || LocalOutputPortStart is < 1 or > 65535
            || MaxParticipants is < 1 or > 128
            || MediaPortStart > MediaPortEnd)
        {
            throw new InvalidDataException("Remote session port or participant settings are outside supported ranges.");
        }

        var capacity = MediaPortEnd - MediaPortStart + 1;
        if (capacity < MaxParticipants
            || LocalOutputPortStart + capacity - 1 > 65535
            || LocalOutputPortStart <= MediaPortEnd && LocalOutputPortStart + capacity - 1 >= MediaPortStart)
        {
            throw new InvalidDataException("Remote media and local output port ranges are invalid or overlap.");
        }

        foreach (var clientId in new[] { ClientId, TargetClientId })
        {
            if (clientId.Length > 128
                || clientId.Length > 0 && !Regex.IsMatch(clientId, "^[A-Za-z0-9._:-]+$", RegexOptions.CultureInvariant))
            {
                throw new InvalidDataException("Relay client IDs must contain at most 128 safe characters.");
            }
        }
    }
}

