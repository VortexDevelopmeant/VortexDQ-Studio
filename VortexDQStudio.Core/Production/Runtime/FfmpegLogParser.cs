using System.Globalization;
using System.Text.RegularExpressions;

namespace VortexDQStudio.Production.Runtime;

public enum FfmpegLogLineKind
{
    /// <summary>A <c>key=value</c> line of the <c>-progress</c> report.</summary>
    Progress,

    /// <summary>The per-frame timing line of the latency probe (showinfo).</summary>
    LatencyProbe,

    /// <summary>A warning, error or fatal message worth showing to the user.</summary>
    Diagnostic,

    /// <summary>Informational output (stream summaries, filter side data).</summary>
    Information,
}

public readonly record struct FfmpegLogLine(FfmpegLogLineKind Kind, string Text, string? Key = null, string? Value = null, double? PtsSeconds = null);

/// <summary>
/// Classifies FFmpeg stderr when it carries both the <c>-progress pipe:2</c> report and the
/// log (with <c>-loglevel level+…</c> prefixes). Progress lines never reach the diagnostics
/// tail and diagnostics never break progress parsing.
/// </summary>
public static partial class FfmpegLogParser
{
    private static readonly HashSet<string> ProgressKeys = new(StringComparer.Ordinal)
    {
        "frame", "fps", "bitrate", "total_size", "out_time_us", "out_time_ms", "out_time",
        "dup_frames", "drop_frames", "speed", "progress",
    };

    public static FfmpegLogLine Classify(string line)
    {
        if (line.Length == 0)
        {
            return new FfmpegLogLine(FfmpegLogLineKind.Information, line);
        }

        // Progress lines are bare key=value pairs; log lines start with '[' or contain spaces.
        if (line[0] != '[')
        {
            var separator = line.IndexOf('=');
            if (separator > 0 && line.IndexOf(' ', 0, separator) < 0)
            {
                var key = line[..separator];
                if (ProgressKeys.Contains(key) || StreamQualityKey().IsMatch(key))
                {
                    return new FfmpegLogLine(FfmpegLogLineKind.Progress, line, key, line[(separator + 1)..].Trim());
                }
            }
        }

        if (line.Contains("showinfo@" + Composition.ComposerArguments.ShowInfoLabel, StringComparison.Ordinal))
        {
            var match = PtsTime().Match(line);
            return match.Success
                && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)
                    ? new FfmpegLogLine(FfmpegLogLineKind.LatencyProbe, line, PtsSeconds: pts)
                    : new FfmpegLogLine(FfmpegLogLineKind.Information, line);
        }

        if (line.Contains("[warning]", StringComparison.Ordinal)
            || line.Contains("[error]", StringComparison.Ordinal)
            || line.Contains("[fatal]", StringComparison.Ordinal)
            || line.Contains("[panic]", StringComparison.Ordinal))
        {
            return new FfmpegLogLine(FfmpegLogLineKind.Diagnostic, line);
        }

        // Lines without a level prefix (for example "Error opening output ...") are diagnostics
        // unless they carry an explicit lower level.
        return line.Contains("[info]", StringComparison.Ordinal)
            || line.Contains("[verbose]", StringComparison.Ordinal)
            || line.Contains("[debug]", StringComparison.Ordinal)
            || line.StartsWith("  ", StringComparison.Ordinal)
                ? new FfmpegLogLine(FfmpegLogLineKind.Information, line)
                : new FfmpegLogLine(FfmpegLogLineKind.Diagnostic, line);
    }

    [GeneratedRegex("^stream_\\d+_\\d+_q$", RegexOptions.CultureInvariant)]
    private static partial Regex StreamQualityKey();

    [GeneratedRegex("pts_time:\\s*(-?[0-9.]+)", RegexOptions.CultureInvariant)]
    private static partial Regex PtsTime();
}

/// <summary>Bounded, sanitized tail of diagnostic lines for user-facing error messages.</summary>
public sealed class DiagnosticTail
{
    private readonly int _maxLines;
    private readonly int _maxCharacters;
    private readonly Func<string, string> _sanitize;
    private readonly Queue<string> _lines = new();
    private readonly object _sync = new();
    private int _characters;

    public DiagnosticTail(Func<string, string> sanitize, int maxLines = 12, int maxCharacters = 2000)
    {
        _sanitize = sanitize;
        _maxLines = maxLines;
        _maxCharacters = maxCharacters;
    }

    public void Add(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var sanitized = _sanitize(line.Trim());
        if (sanitized.Length > _maxCharacters)
        {
            sanitized = sanitized[^_maxCharacters..];
        }

        lock (_sync)
        {
            _lines.Enqueue(sanitized);
            _characters += sanitized.Length;
            while (_lines.Count > _maxLines || _characters > _maxCharacters)
            {
                _characters -= _lines.Dequeue().Length;
            }
        }
    }

    public string Text
    {
        get
        {
            lock (_sync)
            {
                return string.Join(Environment.NewLine, _lines);
            }
        }
    }
}
