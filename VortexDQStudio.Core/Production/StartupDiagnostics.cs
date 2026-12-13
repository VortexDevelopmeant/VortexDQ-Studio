using System.Text.RegularExpressions;

namespace VortexDQStudio.Production;

/// <summary>
/// Turns the FFmpeg composer's output into a message a streamer can act on. FFmpeg prints the
/// useful line ("Could not find video device [X]", "Capture area extends outside…") and then a
/// generic last line ("Error opening input files: Invalid argument"). Showing only the last line
/// — which the engine used to do — leaves users with a cryptic error they cannot fix. This reads
/// the whole output and explains the most likely cause.
/// </summary>
public static partial class StartupDiagnostics
{
    [GeneratedRegex(@"Could not find (?<kind>video|audio) device with name \[(?<name>[^\]]*)\]", RegexOptions.IgnoreCase)]
    private static partial Regex MissingDevice();

    [GeneratedRegex(@"(?:video|audio)=(?<name>[^\r\n'""]+)")]
    private static partial Regex DeviceInput();

    /// <summary>
    /// A clear, actionable sentence about why the composition could not start, or null when the
    /// output has nothing recognizable (the caller then falls back to the raw last line).
    /// </summary>
    public static string? Explain(string? diagnostics)
    {
        if (string.IsNullOrWhiteSpace(diagnostics))
        {
            return null;
        }

        var text = diagnostics;

        if (MissingDevice().Match(text) is { Success: true } missing)
        {
            var name = missing.Groups["name"].Value.Trim();
            return missing.Groups["kind"].Value.Equals("audio", StringComparison.OrdinalIgnoreCase)
                ? $"Your microphone “{name}” was not found. It may be unplugged or renamed — pick it again in Settings, or turn the microphone off."
                : $"Your webcam “{name}” was not found. It may be unplugged or renamed — pick it again in Settings, or turn the webcam off.";
        }

        if (Contains(text, "Could not set video options", "Could not set audio options"))
        {
            return "Your webcam does not support the selected resolution or frame rate. Lower the resolution or frame rate in Settings.";
        }

        if (Contains(text, "in use", "0x800700aa", "0x80070005", "Device or resource busy", "Access is denied", "Access denied"))
        {
            return DeviceInUseMessage(text);
        }

        if (text.Contains("Capture area", StringComparison.OrdinalIgnoreCase)
            && text.Contains("extends outside", StringComparison.OrdinalIgnoreCase))
        {
            return "The screen or window being captured changed. Re-pick your display or game window in Settings.";
        }

        if (text.Contains("ddagrab", StringComparison.OrdinalIgnoreCase)
            || (text.Contains("Desktop Duplication", StringComparison.OrdinalIgnoreCase) && text.Contains("error", StringComparison.OrdinalIgnoreCase)))
        {
            return "The screen could not be captured. A full-screen game, a locked screen, or another capture tool can block this — try windowed or borderless mode, or pick a specific window in Settings.";
        }

        // A dshow device that FFmpeg could not open (present but unavailable) reports an I/O error.
        if (text.Contains("I/O error", StringComparison.OrdinalIgnoreCase) && FindDeviceName(text) is { } busy)
        {
            return DeviceInUseMessage(text, busy);
        }

        return null;
    }

    private static string DeviceInUseMessage(string text, string? name = null)
    {
        name ??= FindDeviceName(text);
        var device = name is null ? "Your camera or microphone" : $"“{name}”";
        return $"{device} could not be opened. It is most likely in use by another app (Zoom, Teams, Discord, OBS or a browser) — close that app, then start again.";
    }

    private static string? FindDeviceName(string text)
    {
        // Prefer the device named on the "Error opening input file video=…" line.
        foreach (var line in text.Split('\n'))
        {
            if (line.Contains("Error opening input file", StringComparison.OrdinalIgnoreCase)
                && DeviceInput().Match(line) is { Success: true } match)
            {
                return match.Groups["name"].Value.Trim().TrimEnd('.');
            }
        }

        return DeviceInput().Match(text) is { Success: true } any ? any.Groups["name"].Value.Trim().TrimEnd('.') : null;
    }

    private static bool Contains(string text, params string[] needles) =>
        needles.Any(needle => text.Contains(needle, StringComparison.OrdinalIgnoreCase));
}
