using System.Diagnostics;
using VortexDQStudio.Production.Transport;

namespace VortexDQStudio.Production.Outputs;

public enum RecordingFormat
{
    /// <summary>Fragmented MP4: plays everywhere, survives a crash, and stops instantly.</summary>
    Mp4,

    /// <summary>Matroska: the most crash-resistant container.</summary>
    Mkv,
}

/// <summary>
/// Writes the program to disk by remuxing the shared encode (or its own recording encode).
/// Recording prioritises completeness: it has a large queue, and if its writer fails it
/// continues in a new file part instead of stopping, without affecting a live broadcast.
/// </summary>
public sealed class RecordingOutput : ProgramOutput
{
    private readonly string _directory;
    private readonly string _baseName;
    private readonly RecordingFormat _format;
    private readonly List<string> _files = [];
    private readonly object _sync = new();

    public RecordingOutput(string id, string directory, string baseName, RecordingFormat format, ProgramBus bus, string executable, SecretRedactor redactor)
        : base(id, "Recording", OutputKind.Recording, bus, executable, redactor)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathRooted(directory))
        {
            throw new ArgumentException("Choose an absolute recording folder.", nameof(directory));
        }

        if (string.IsNullOrWhiteSpace(baseName) || baseName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("The recording name contains characters that are not allowed in file names.", nameof(baseName));
        }

        Directory.CreateDirectory(directory);
        _directory = directory;
        _baseName = baseName;
        _format = format;
    }

    public IReadOnlyList<string> Files
    {
        get
        {
            lock (_sync)
            {
                return _files.ToArray();
            }
        }
    }

    public override string? FilePath
    {
        get
        {
            lock (_sync)
            {
                return _files.Count == 0 ? null : _files[^1];
            }
        }
    }

    protected override ProgramBusSubscriberOptions SubscriberOptions => new(
        "Recording",
        MaxQueuedBytes: 256L << 20,
        StartFromCachedKeyframe: true);

    protected override string LiveDetail => $"Recording to {FilePath}.";

    protected override string StoppedDetail => Files.Count switch
    {
        0 => "Recording stopped.",
        1 => $"Recording saved to {Files[0]}.",
        _ => $"Recording saved in {Files.Count} parts, starting with {Files[0]}.",
    };

    protected override string StoppingDetail => "Finishing the recording file.";

    protected override TimeSpan GracefulStopTimeout => TimeSpan.FromSeconds(30);

    protected override TimeSpan ConfirmLiveAfter => TimeSpan.FromSeconds(1);

    protected override ProcessStartInfo BuildStartInfo(int attempt)
    {
        var extension = _format == RecordingFormat.Mkv ? ".mkv" : ".mp4";
        var name = attempt == 0 ? _baseName : $"{_baseName}-part{attempt + 1}";
        var path = Path.Combine(_directory, name + extension);
        var counter = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(_directory, $"{name}-{counter++}{extension}");
        }

        lock (_sync)
        {
            _files.Add(path);
        }

        var startInfo = CreateRemuxStartInfo(Executable);
        if (_format == RecordingFormat.Mkv)
        {
            Add(startInfo, "-f", "matroska", path);
        }
        else
        {
            // A fragmented MP4 writes its header before the first packet, so the ADTS-to-ASC
            // conversion that FFmpeg inserts automatically for plain MP4 must be explicit.
            Add(startInfo, "-bsf:a", "aac_adtstoasc", "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", path);
        }

        return startInfo;
    }

    protected override TimeSpan? RetryDelay(int consecutiveFailures, TimeSpan runTime, string diagnostics, out string detail)
    {
        if (diagnostics.Contains("No space left", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("disk full", StringComparison.OrdinalIgnoreCase))
        {
            detail = $"The recording drive is full. Saved so far: {string.Join(", ", Files)}.";
            return null;
        }

        if (diagnostics.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || diagnostics.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
        {
            detail = "The recording folder cannot be written. Choose another folder in Settings.";
            return null;
        }

        if (consecutiveFailures > 5)
        {
            var last = diagnostics.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            detail = $"The recording kept failing and was stopped. Saved so far: {string.Join(", ", Files)}."
                + (last is null ? "" : $" FFmpeg reported: {last}");
            return null;
        }

        var reason = diagnostics.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        detail = $"The recording writer stopped unexpectedly; continuing in a new file (part {Files.Count + 1})."
            + (reason is null ? "" : $" FFmpeg reported: {reason}");
        return TimeSpan.FromSeconds(1);
    }
}
