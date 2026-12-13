using System.Diagnostics;
using System.Globalization;

namespace VortexDQStudio.Services;

public sealed record MediaPipelineMetrics(
    long FrameCount,
    double FramesPerSecond,
    long DroppedFrames,
    long DuplicatedFrames,
    double? BitrateKbps,
    long TotalBytes,
    TimeSpan OutputTime,
    double? PipelineLagMilliseconds,
    double? CpuPercent,
    long MemoryBytes,
    DateTimeOffset UpdatedAt);

internal static class FfmpegProgressReader
{
    public static async Task ReadAsync(
        StreamReader output,
        Process process,
        Stopwatch elapsed,
        Action<MediaPipelineMetrics> report)
    {
        long frameCount = 0;
        double framesPerSecond = 0;
        long droppedFrames = 0;
        long duplicatedFrames = 0;
        double? bitrateKbps = null;
        long totalBytes = 0;
        long outputTimeMicroseconds = 0;
        var previousCpuTime = TimeSpan.Zero;
        var previousSampleTime = elapsed.Elapsed;

        while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line.AsSpan(0, separator);
            var value = line.AsSpan(separator + 1);
            if (key.SequenceEqual("frame"))
            {
                TryParseInt64(value, out frameCount);
            }
            else if (key.SequenceEqual("fps"))
            {
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedFps)
                    && double.IsFinite(parsedFps))
                {
                    framesPerSecond = parsedFps;
                }
            }
            else if (key.SequenceEqual("drop_frames"))
            {
                TryParseInt64(value, out droppedFrames);
            }
            else if (key.SequenceEqual("dup_frames"))
            {
                TryParseInt64(value, out duplicatedFrames);
            }
            else if (key.SequenceEqual("bitrate"))
            {
                bitrateKbps = ParseBitrate(value);
            }
            else if (key.SequenceEqual("total_size"))
            {
                TryParseInt64(value, out totalBytes);
            }
            else if (key.SequenceEqual("out_time_us"))
            {
                TryParseInt64(value, out outputTimeMicroseconds);
            }
            else if (key.SequenceEqual("progress"))
            {
                var now = elapsed.Elapsed;
                var cpuPercent = ReadCpuPercent(process, now - previousSampleTime, ref previousCpuTime);
                previousSampleTime = now;
                var lagMilliseconds = Math.Max(
                    0,
                    now.TotalMilliseconds - outputTimeMicroseconds / 1000d);
                long memoryBytes;
                try
                {
                    memoryBytes = process.WorkingSet64;
                }
                catch (InvalidOperationException)
                {
                    memoryBytes = 0;
                }

                report(new MediaPipelineMetrics(
                    frameCount,
                    framesPerSecond,
                    droppedFrames,
                    duplicatedFrames,
                    bitrateKbps,
                    totalBytes,
                    TimeSpan.FromMilliseconds(outputTimeMicroseconds / 1000d),
                    lagMilliseconds,
                    cpuPercent,
                    memoryBytes,
                    DateTimeOffset.UtcNow));
            }
        }
    }

    private static double? ReadCpuPercent(
        Process process,
        TimeSpan elapsedSinceSample,
        ref TimeSpan previousCpuTime)
    {
        if (elapsedSinceSample <= TimeSpan.Zero)
        {
            return null;
        }

        try
        {
            var currentCpuTime = process.TotalProcessorTime;
            var cpuMilliseconds = (currentCpuTime - previousCpuTime).TotalMilliseconds;
            previousCpuTime = currentCpuTime;
            return Math.Clamp(
                cpuMilliseconds / (elapsedSinceSample.TotalMilliseconds * Environment.ProcessorCount) * 100,
                0,
                100);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static double? ParseBitrate(ReadOnlySpan<char> value)
    {
        var scale = value.EndsWith("Mbits/s", StringComparison.OrdinalIgnoreCase)
            ? 1000d
            : value.EndsWith("kbits/s", StringComparison.OrdinalIgnoreCase)
                ? 1d
                : value.EndsWith("bits/s", StringComparison.OrdinalIgnoreCase)
                    ? 0.001d
                    : 0d;
        if (scale == 0)
        {
            return null;
        }

        var suffixLength = value.EndsWith("Mbits/s", StringComparison.OrdinalIgnoreCase)
            ? 7
            : value.EndsWith("kbits/s", StringComparison.OrdinalIgnoreCase)
                ? 7
                : 6;
        return double.TryParse(
            value[..^suffixLength],
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var bitrate)
            && double.IsFinite(bitrate)
                ? bitrate * scale
                : null;
    }

    private static bool TryParseInt64(ReadOnlySpan<char> value, out long result) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
}
