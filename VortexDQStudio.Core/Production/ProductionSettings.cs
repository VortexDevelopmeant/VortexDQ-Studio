using VortexDQStudio.Models;
using VortexDQStudio.Production.Composition;
using VortexDQStudio.Production.Outputs;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production;

/// <summary>The host's webcam as one long-lived source.</summary>
public sealed record WebcamSourceSpec(string Device, DirectShowVideoMode Mode);

/// <summary>One remote guest: an independent identity with camera, audio and optional screen feed.</summary>
public sealed record GuestSourceSpec(
    string Name,
    string CameraUrl,
    int Width,
    int Height,
    string? ScreenUrl = null,
    int ReconnectMaxSeconds = 30);

/// <summary>A stream or recording encode profile.</summary>
public sealed record EncodeProfile(
    int Width,
    int Height,
    int Fps,
    string Encoder,
    EncodeRateControl RateControl,
    int BitrateKbps,
    int Quality,
    int AudioBitrateKbps = 160);

public sealed record RecordingSpec(
    string Directory,
    RecordingFormat Format,
    EncodeProfile Profile,
    bool ShareStreamEncodeWhenCompatible = true);

/// <summary>
/// What the production engine should run. The engine reconciles towards it: sources that did
/// not change keep running, and the composer is only replaced when the picture changes.
/// </summary>
public sealed record ProductionSettings(
    DesktopCaptureSpec Desktop,
    PreviewSpec Preview,
    WebcamSourceSpec? Webcam,
    string? MicrophoneDevice,
    IReadOnlyList<GuestSourceSpec> Guests,
    EncodeProfile StreamProfile,
    RecordingSpec Recording,
    string? ChatOverlayTextFile = null,
    bool KeepStreamEncoderReady = false,
    int MicrophoneBufferMilliseconds = 20,
    bool NoiseSuppression = false);

/// <summary>
/// What is on the program: scene layers plus which routed sources they need. Built by the
/// scene system (manual) or the AutoDirector, never by the media engine itself.
/// </summary>
public sealed record ProgramComposition(
    string SceneName,
    IReadOnlyList<StudioSceneLayerConfiguration> Layers,
    bool ShowWebcam,
    IReadOnlyList<string> GuestFeeds)
{
    public static ProgramComposition Empty { get; } = new("Desktop", [], false, []);
}
