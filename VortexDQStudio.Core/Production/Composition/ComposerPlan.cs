using System.Globalization;
using System.Text;
using VortexDQStudio.Models;
using VortexDQStudio.Services;

namespace VortexDQStudio.Production.Composition;

/// <summary>A live video source the app routes into the composer as raw yuv420p frames.</summary>
/// <param name="SourceId">"webcam", "guest:&lt;name&gt;" or "guest-screen:&lt;name&gt;".</param>
public sealed record RoutedVideoInput(string SourceId, int Width, int Height);

public enum EncodeRateControl
{
    /// <summary>Constant bitrate for live destinations.</summary>
    ConstantBitrate,

    /// <summary>Constant quality for local recordings.</summary>
    ConstantQuality,
}

/// <summary>One H.264/AAC encode of the program, published on its own <see cref="Transport.ProgramBus"/>.</summary>
public sealed record EncodeBranch(
    string BusId,
    int Width,
    int Height,
    int Fps,
    string Encoder,
    EncodeRateControl RateControl,
    int BitrateKbps,
    int Quality,
    int AudioBitrateKbps)
{
    public string Key => string.Create(CultureInfo.InvariantCulture,
        $"{BusId}|{Width}x{Height}@{Fps}|{Encoder}|{RateControl}|{BitrateKbps}|{Quality}|{AudioBitrateKbps}");
}

/// <summary>The Studio preview: BGRA frames, at most <paramref name="Fps"/> per second.</summary>
public sealed record PreviewSpec(int Width, int Height, int Fps);

/// <summary>Desktop or window capture, which stays inside the composer (GPU frames).</summary>
public sealed record DesktopCaptureSpec(string Target, ScreenCaptureRegion? Region, bool UseDesktopDuplication, int? DuplicationOutput);

/// <summary>
/// Everything one composer process needs: the canvas, the sources, the scene layers and the
/// outputs. Two plans with the same <see cref="Fingerprint"/> produce identical pictures, so
/// the engine only starts a new composer when the fingerprint changes.
/// </summary>
public sealed record ComposerPlan(
    int CanvasWidth,
    int CanvasHeight,
    int CanvasFps,
    DesktopCaptureSpec Desktop,
    RoutedVideoInput? Webcam,
    IReadOnlyList<(string Name, RoutedVideoInput Input)> Guests,
    IReadOnlyList<StudioSceneLayerConfiguration> Layers,
    PreviewSpec? Preview,
    IReadOnlyList<EncodeBranch> Encodes,
    string? ChatOverlayTextFile,
    bool MeasureLatency = true)
{
    public string Fingerprint
    {
        get
        {
            var builder = new StringBuilder();
            builder.Append(CultureInfo.InvariantCulture, $"{CanvasWidth}x{CanvasHeight}@{CanvasFps}|");
            builder.Append(Desktop.Target).Append('|').Append(Desktop.Region?.ToString() ?? "").Append('|')
                .Append(Desktop.UseDesktopDuplication).Append('|').Append(Desktop.DuplicationOutput).Append('|');
            builder.Append(Webcam?.ToString() ?? "no-webcam").Append('|');
            foreach (var (name, input) in Guests)
            {
                builder.Append(name).Append('=').Append(input).Append(';');
            }

            builder.Append('|');
            foreach (var layer in Layers)
            {
                AppendLayerKey(builder, layer);
            }

            builder.Append('|').Append(Preview?.ToString() ?? "no-preview").Append('|');
            foreach (var encode in Encodes)
            {
                builder.Append(encode.Key).Append(';');
            }

            builder.Append('|').Append(ChatOverlayTextFile ?? "").Append('|').Append(MeasureLatency);
            return builder.ToString();
        }
    }

    private static void AppendLayerKey(StringBuilder builder, StudioSceneLayerConfiguration layer) =>
        builder.Append(CultureInfo.InvariantCulture,
            $"{layer.Id}:{layer.Type}:{layer.X},{layer.Y},{layer.Width},{layer.Height}:{layer.RotationDegrees}:")
            .Append(CultureInfo.InvariantCulture, $"{layer.CropLeft},{layer.CropTop},{layer.CropRight},{layer.CropBottom}:")
            .Append(layer.SourceName).Append(':').Append(layer.Text.Length).Append(':').Append(layer.Text).Append(':')
            .Append(layer.ImagePath).Append(':').Append(layer.MediaPath).Append(':')
            .Append(layer.TimerMode).Append(':').Append(layer.DurationSeconds).Append(';');

    public void Validate()
    {
        if (CanvasWidth is < 160 or > 3840 || CanvasWidth % 2 != 0
            || CanvasHeight is < 90 or > 2160 || CanvasHeight % 2 != 0
            || CanvasFps is < 1 or > 240)
        {
            throw new ArgumentOutOfRangeException(nameof(CanvasWidth), "The composition canvas must use even 160×90–3840×2160 dimensions at 1–240 fps.");
        }

        if (Preview is null && Encodes.Count == 0)
        {
            throw new InvalidOperationException("A composer needs a preview or at least one encode.");
        }

        if (Layers.Count > 64 || Layers.Any(layer => layer is null || !layer.Validate()))
        {
            throw new ArgumentException("Scene layers must be valid and contain no more than 64 items.", nameof(Layers));
        }

        if (Guests.Count > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(Guests), "At most 16 guest feeds can be composed at once.");
        }

        foreach (var encode in Encodes)
        {
            if (encode.Width is < 160 or > 3840 || encode.Width % 2 != 0
                || encode.Height is < 90 or > 2160 || encode.Height % 2 != 0
                || encode.Fps is < 1 or > 240
                || encode.Encoder is not ("libx264" or "h264_nvenc" or "h264_qsv" or "h264_amf")
                || encode.RateControl == EncodeRateControl.ConstantBitrate && encode.BitrateKbps is < 500 or > 100_000
                || encode.RateControl == EncodeRateControl.ConstantQuality && encode.Quality is < 10 or > 40
                || encode.AudioBitrateKbps is < 64 or > 320)
            {
                throw new ArgumentOutOfRangeException(nameof(Encodes), $"Encode '{encode.BusId}' has unsupported settings.");
            }
        }

        if (Encodes.Select(encode => encode.BusId).Distinct(StringComparer.Ordinal).Count() != Encodes.Count)
        {
            throw new ArgumentException("Each encode needs its own bus.", nameof(Encodes));
        }
    }
}
