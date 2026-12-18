using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using VortexDQStudio.Models;

namespace VortexDQStudio.Services;

public sealed record CaptureDevices(IReadOnlyList<string> Video, IReadOnlyList<string> Audio);
public sealed record DirectShowVideoMode(
    int Width,
    int Height,
    double FramesPerSecond,
    string? PixelFormat = null,
    string? VideoCodec = null);

public static partial class FfmpegService
{
    private static readonly Regex DeviceLine = new(
        "\\[(?:dshow|in#\\d+)[^\\]]*\\]\\s+\"(?<name>.+)\"\\s+\\((?<kind>video|audio)\\)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex DirectShowVideoModeLine = new(
        @"(?:(?:pixel_format=(?<pixelFormat>\S+)|vcodec=(?<videoCodec>\S+))\s+)?min\s+s=(?<minWidth>\d+)x(?<minHeight>\d+)\s+fps=(?<minFps>\d+(?:\.\d+)?)\s+max\s+s=(?<width>\d+)x(?<height>\d+)\s+fps=(?<fps>\d+(?:\.\d+)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, Lazy<bool>> DdagrabSupportCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IReadOnlyList<DirectShowVideoMode>> DirectShowVideoModeCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool SupportsDdagrab(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
        {
            return false;
        }

        return DdagrabSupportCache.GetOrAdd(
            executable,
            path => new Lazy<bool>(() => ProbeDdagrabSupport(path))).Value;
    }

    internal static bool SupportsSingleOutputDdagrab(string executable, ScreenCaptureRegion? displayRegion)
    {
        if (!SupportsDdagrab(executable))
        {
            return false;
        }

        try
        {
            var displays = CaptureDisplayService.GetDisplays();
            return displays.Count == 1
                && (displayRegion is null
                    || displayRegion == new ScreenCaptureRegion(
                        displays[0].X,
                        displays[0].Y,
                        displays[0].Width,
                        displays[0].Height));
        }
        catch (Exception exception) when (
            exception is PlatformNotSupportedException
                or InvalidOperationException
                or System.ComponentModel.Win32Exception
                or DllNotFoundException
                or EntryPointNotFoundException)
        {
            Trace.TraceWarning($"Could not verify a single-output desktop capture; using GDI. {exception.Message}");
            return false;
        }
    }

    private static bool ProbeDdagrabSupport(string executable)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        AddArguments(startInfo, "-hide_banner", "-filters");

        try
        {
            using var process = FfmpegProcessJob.Start(startInfo)
                ?? throw new InvalidOperationException("FFmpeg capability check did not start.");
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                process.Kill(entireProcessTree: true);
                Trace.TraceWarning("FFmpeg filter check timed out; using GDI desktop capture.");
                return false;
            }

            var filters = output.GetAwaiter().GetResult();
            return process.ExitCode == 0
                && filters.Contains("ddagrab", StringComparison.Ordinal);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
                or System.ComponentModel.Win32Exception
                or IOException
                or UnauthorizedAccessException)
        {
            Trace.TraceWarning($"Could not check FFmpeg DXGI capture support; using GDI capture. {exception.Message}");
            return false;
        }
    }

    public static string? FindExecutable()
    {
        // A copy delivered with the app (installer-downloaded or bundled) is preferred: it is a
        // known-good build and needs no setup. The installer unpacks FFmpeg into <app>\ffmpeg, and
        // the first-run fallback downloads it into %LOCALAPPDATA%\VortexDQ\ffmpeg.
        if (FindBundledExecutable() is { } bundled)
        {
            return bundled;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory.Trim('"'), "ffmpeg.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            return null;
        }

        var linksCandidate = Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
        if (File.Exists(linksCandidate))
        {
            return linksCandidate;
        }

        var packageRoot = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
        if (!Directory.Exists(packageRoot))
        {
            return null;
        }

        foreach (var package in Directory.EnumerateDirectories(packageRoot, "Gyan.FFmpeg.Shared_*"))
        {
            foreach (var build in Directory.EnumerateDirectories(package, "ffmpeg-*-full_build-shared"))
            {
                var candidate = Path.Combine(build, "bin", "ffmpeg.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>The directory where the app keeps a private FFmpeg copy it downloaded itself.</summary>
    public static string LocalFfmpegDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VortexDQ", "ffmpeg");

    /// <summary>
    /// A copy of FFmpeg delivered with the app: directly beside the executable, in an
    /// <c>ffmpeg</c> subfolder of the install directory (the installer unpacks it there), or in the
    /// app's local-data FFmpeg folder (the first-run download). Both flat and <c>…\bin\ffmpeg.exe</c>
    /// layouts, and the versioned folder the Gyan build unpacks to, are recognized.
    /// </summary>
    public static string? FindBundledExecutable()
    {
        foreach (var root in new[] { AppContext.BaseDirectory, LocalFfmpegDirectory })
        {
            if (FindFfmpegUnder(root) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    internal static string? FindFfmpegUnder(string? root)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            return null;
        }

        foreach (var candidate in new[]
        {
            Path.Combine(root, "ffmpeg.exe"),
            Path.Combine(root, "bin", "ffmpeg.exe"),
            Path.Combine(root, "ffmpeg", "ffmpeg.exe"),
            Path.Combine(root, "ffmpeg", "bin", "ffmpeg.exe"),
        })
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // The Gyan build unpacks to ffmpeg-<version>-essentials_build\bin\ffmpeg.exe.
        foreach (var baseDirectory in new[] { root, Path.Combine(root, "ffmpeg") })
        {
            if (!Directory.Exists(baseDirectory))
            {
                continue;
            }

            foreach (var build in Directory.EnumerateDirectories(baseDirectory, "ffmpeg-*"))
            {
                var candidate = Path.Combine(build, "bin", "ffmpeg.exe");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The device in <paramref name="available"/> that <paramref name="wanted"/> names: the exact
    /// name, else the same name ignoring case and every non-ASCII character. The second rule finds
    /// the real device for a name saved while device lists were decoded wrongly ("IntelÂ®" for
    /// "Intel®"). Null when nothing matches.
    /// </summary>
    public static string? MatchDevice(string? wanted, IReadOnlyList<string> available)
    {
        if (string.IsNullOrWhiteSpace(wanted))
        {
            return null;
        }

        if (available.FirstOrDefault(device => string.Equals(device, wanted, StringComparison.Ordinal)) is { } exact)
        {
            return exact;
        }

        static string Key(string name) =>
            new(name.Where(c => c < 128 && !char.IsWhiteSpace(c)).Select(char.ToLowerInvariant).ToArray());
        var key = Key(wanted);
        return key.Length == 0 ? null : available.FirstOrDefault(device => Key(device) == key);
    }

    public static async Task<CaptureDevices> ListDirectShowDevicesAsync(
        string? executable = null,
        CancellationToken cancellationToken = default)
    {
        executable ??= FindExecutable();
        if (executable is null)
        {
            throw new FileNotFoundException("FFmpeg was not found on PATH or in the WinGet install directories.");
        }

        var output = await RunFfmpegQueryAsync(
            executable,
            ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"],
            "capture-device enumeration",
            cancellationToken);
        var video = new List<string>();
        var audio = new List<string>();
        foreach (var line in output.SplitLines())
        {
            var match = DeviceLine.Match(line);
            if (!match.Success)
            {
                continue;
            }

            var devices = match.Groups["kind"].Value == "video" ? video : audio;
            var name = match.Groups["name"].Value;
            if (!devices.Contains(name, StringComparer.Ordinal))
            {
                devices.Add(name);
            }
        }

        if (video.Count == 0 && audio.Count == 0)
        {
            throw new InvalidOperationException("FFmpeg did not report any DirectShow webcam or microphone devices.");
        }

        return new CaptureDevices(video, audio);
    }

    public static async Task<IReadOnlyList<DirectShowVideoMode>> ListDirectShowVideoModesAsync(
        string webcamDevice,
        string? executable = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(webcamDevice)
            || webcamDevice.Length > 256
            || webcamDevice.Any(char.IsControl))
        {
            throw new ArgumentException("Choose a valid webcam device name.", nameof(webcamDevice));
        }

        if (DirectShowVideoModeCache.TryGetValue(webcamDevice, out var cachedModes))
        {
            return cachedModes;
        }

        executable ??= FindExecutable();
        if (executable is null)
        {
            throw new FileNotFoundException("FFmpeg was not found on PATH or in the WinGet install directories.");
        }

        var output = await RunFfmpegQueryAsync(
            executable,
            ["-hide_banner", "-list_options", "true", "-f", "dshow", "-i", $"video={webcamDevice}"],
            "webcam format enumeration",
            cancellationToken);
        var modes = ParseDirectShowVideoModes(output);
        return modes.Count == 0
            ? modes
            : DirectShowVideoModeCache.GetOrAdd(webcamDevice, modes);
    }

    public static async Task<DirectShowVideoMode?> SelectBestDirectShowVideoModeAsync(
        string webcamDevice,
        int targetWidth,
        int targetHeight,
        int targetFps,
        CancellationToken cancellationToken = default)
    {
        var modes = await ListDirectShowVideoModesAsync(
            webcamDevice,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return SelectBestWebcamMode(modes, targetWidth, targetHeight, targetFps);
    }

    public static void InvalidateDirectShowVideoModeCache(string? webcamDevice = null)
    {
        if (string.IsNullOrWhiteSpace(webcamDevice))
        {
            DirectShowVideoModeCache.Clear();
            return;
        }

        DirectShowVideoModeCache.TryRemove(webcamDevice, out _);
    }

    /// <summary>
    /// The webcam mode to open: the highest frame rate (capped at the target), then the largest
    /// picture that fits the output; larger modes are used only when nothing fits.
    /// </summary>
    internal static DirectShowVideoMode? SelectBestWebcamMode(
        IReadOnlyList<DirectShowVideoMode> modes,
        int targetWidth,
        int targetHeight,
        int targetFps)
    {
        var supportedModes = modes
            .Where(mode => mode.Width > 0
                && mode.Height > 0
                && double.IsFinite(mode.FramesPerSecond)
                && mode.FramesPerSecond > 0)
            .Select(mode => mode with { FramesPerSecond = Math.Min(mode.FramesPerSecond, targetFps) })
            .ToArray();
        var modesWithinOutput = supportedModes
            .Where(mode => mode.Width <= targetWidth && mode.Height <= targetHeight)
            .ToArray();
        var candidates = modesWithinOutput.Length > 0 ? modesWithinOutput : supportedModes;
        return candidates
            .OrderByDescending(mode => mode.FramesPerSecond)
            .ThenByDescending(mode => (long)mode.Width * mode.Height)
            .FirstOrDefault();
    }

    internal static IReadOnlyList<DirectShowVideoMode> ParseDirectShowVideoModes(string output)
    {
        var modes = new List<DirectShowVideoMode>();
        foreach (var line in output.SplitLines())
        {
            var match = DirectShowVideoModeLine.Match(line);
            if (!match.Success
                || !int.TryParse(match.Groups["width"].Value, out var width)
                || !int.TryParse(match.Groups["height"].Value, out var height)
                || !double.TryParse(
                    match.Groups["fps"].Value,
                    System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var fps)
                || width <= 0
                || height <= 0
                || !double.IsFinite(fps)
                || fps <= 0)
            {
                continue;
            }

            var mode = new DirectShowVideoMode(
                width,
                height,
                fps,
                match.Groups["pixelFormat"].Success ? match.Groups["pixelFormat"].Value : null,
                match.Groups["videoCodec"].Success ? match.Groups["videoCodec"].Value : null);
            if (!modes.Contains(mode))
            {
                modes.Add(mode);
            }
        }

        return modes;
    }

    private static async Task<string> RunFfmpegQueryAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string operation,
        CancellationToken cancellationToken)
    {
        // FFmpeg writes UTF-8 on Windows. Without saying so, .NET decodes it with the ANSI code
        // page and a device such as "Intel® Smart Sound" comes back as "IntelÂ® Smart Sound",
        // a name FFmpeg then cannot open (2026-12-18, a guest's microphone).
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException($"FFmpeg {operation} did not start.");
            }

            FfmpegProcessJob.Assign(process);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException($"Unable to start FFmpeg for {operation}.", exception);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"FFmpeg {operation} exceeded 15 seconds.");
        }

        return (await stdout) + Environment.NewLine + (await stderr);
    }

    public static async Task ValidateVideoEncoderAsync(
        string encoder,
        CancellationToken cancellationToken = default)
    {
        if (encoder is not ("libx264" or "h264_nvenc" or "h264_qsv" or "h264_amf"))
        {
            throw new InvalidDataException("Choose a supported H.264 video encoder.");
        }

        var executable = FindExecutable()
            ?? throw new FileNotFoundException("FFmpeg was not found on PATH or in the WinGet install directories.");
        var startInfo = BuildVideoEncoderValidationStartInfo(encoder, executable);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not test the {encoder} encoder.");
        }

        FfmpegProcessJob.Assign(process);

        var errorOutput = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException($"Testing the {encoder} encoder exceeded 15 seconds.");
        }

        var diagnostic = await errorOutput.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(diagnostic)
                ? "No further diagnostic was provided."
                : diagnostic.Trim();
            throw new InvalidOperationException(
                $"The configured {encoder} encoder is unavailable or failed to initialize. Select another encoder in Settings. {detail}");
        }
    }

    internal static ProcessStartInfo BuildVideoEncoderValidationStartInfo(string encoder, string executable)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        AddArguments(startInfo, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i",
            "color=c=black:s=320x240:r=1", "-frames:v", "1", "-an", "-c:v", encoder, "-f", "null", "-");
        return startInfo;
    }

    public static void ValidateDirectDestination(string protocol, string serverUrl, string streamKey)
    {
        if (protocol is not ("rtmp" or "rtmps"))
        {
            throw new ArgumentException("Choose RTMP or RTMPS for a direct destination.", nameof(protocol));
        }

        if (string.IsNullOrWhiteSpace(serverUrl)
            || serverUrl.Length > 2048
            || serverUrl.Any(char.IsControl)
            || !Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var destination)
            || !string.Equals(destination.Scheme, protocol, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(destination.Host)
            || !string.IsNullOrEmpty(destination.UserInfo)
            || !string.IsNullOrEmpty(destination.Query)
            || !string.IsNullOrEmpty(destination.Fragment))
        {
            throw new ArgumentException(
                $"Enter a valid {protocol.ToUpperInvariant()} server URL without embedded credentials, query, or fragment.",
                nameof(serverUrl));
        }

        if (string.IsNullOrWhiteSpace(streamKey))
        {
            if (string.IsNullOrWhiteSpace(destination.AbsolutePath.Trim('/')))
            {
                throw new ArgumentException(
                    "A complete publish URL must include the platform's stream path and key.",
                    nameof(serverUrl));
            }

            return;
        }

        if (streamKey.Length > 1024 || streamKey.Any(char.IsControl))
        {
            throw new ArgumentException("Enter a valid stream key.", nameof(streamKey));
        }
    }

    internal static string BuildChatOverlayFilter(string textFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(textFilePath);
        var escapedPath = EscapeFilterValue(textFilePath);
        return $"drawtext=fontfile='C\\:/Windows/Fonts/segoeui.ttf':" +
            $"textfile='{escapedPath}':reload=30:expansion=none:fontsize=max(18\\,h*0.022):fontcolor=white:" +
            "x=28:y=h-th-28:box=1:boxcolor=black@0.68:boxborderw=14[out]";
    }

    private static string EscapeFilterValue(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(":", "\\:", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal);

    internal static string AppendSceneComposition(
        System.Text.StringBuilder filter,
        string previous,
        Func<string>? webcamInput,
        IReadOnlyList<(string Name, Func<string> Input)> guestVideoInputs,
        IReadOnlyList<(StudioSceneLayerConfiguration Layer, int Input)> imageInputs,
        IReadOnlyList<(StudioSceneLayerConfiguration Layer, int Input)>? videoInputs,
        IReadOnlyDictionary<string, string> captureLayerInputs,
        IReadOnlyList<StudioSceneLayerConfiguration>? sceneLayers,
        int width,
        int height)
    {
        var layers = sceneLayers ?? [];
        var nextVideoLayer = 0;
        var guestTileWidth = width / 4;
        var guestTileHeight = height / 4;

        for (var index = 0; index < guestVideoInputs.Count; index++)
        {
            var guest = guestVideoInputs[index];
            if (!layers.Any(layer =>
                layer.Type == "guest"
                && string.Equals(layer.SourceName, guest.Name, StringComparison.OrdinalIgnoreCase)))
            {
                previous = AppendVideoTile(
                    filter,
                    previous,
                    guest.Input(),
                    nextVideoLayer++,
                    index % 4 * guestTileWidth,
                    index / 4 * guestTileHeight,
                    guestTileWidth,
                    guestTileHeight,
                    "sceneVideo");
            }
        }

        if (webcamInput is { } camera)
        {
            if (!layers.Any(layer => layer.Type == "webcam"))
            {
                previous = AppendVideoTile(
                    filter,
                    previous,
                    camera(),
                    nextVideoLayer++,
                    width - guestTileWidth,
                    height - guestTileHeight,
                    guestTileWidth,
                    guestTileHeight,
                    "sceneVideo");
            }
        }

        var imageInputById = imageInputs.ToDictionary(input => input.Layer.Id, input => input.Input);
        var guestInputByName = guestVideoInputs.ToDictionary(
            guest => guest.Name,
            guest => guest.Input,
            StringComparer.OrdinalIgnoreCase);
        var videoInputById = (videoInputs ?? []).ToDictionary(input => input.Layer.Id, input => input.Input);
        foreach (var layer in layers)
        {
            if (layer.Type == "webcam" && webcamInput is { } webcam)
            {
                previous = AppendConfiguredVideoLayer(
                    filter,
                    previous,
                    webcam(),
                    layer,
                    nextVideoLayer++,
                    width,
                    height);
            }
            else if (layer.Type == "guest"
                && guestInputByName.TryGetValue(layer.SourceName, out var guestInput))
            {
                previous = AppendConfiguredVideoLayer(
                    filter,
                    previous,
                    guestInput(),
                    layer,
                    nextVideoLayer++,
                    width,
                    height);
            }
            else if (layer.Type == "image")
            {
                if (!imageInputById.TryGetValue(layer.Id, out var imageInput))
                {
                    throw new InvalidOperationException($"Scene image layer '{layer.Name}' has no media input.");
                }

                var label = $"sceneImage{layer.Id}";
                var composed = $"sceneComposed{layer.Id}";
                var imageWidth = Math.Max(2, width * layer.Width / 1000);
                var imageHeight = Math.Max(2, height * layer.Height / 1000);
                filter.Append(";[").Append(imageInput).Append(":v:0]");
                AppendLayerCropAndRotation(filter, layer);
                filter.Append("scale=").Append(imageWidth).Append(':').Append(imageHeight)
                    .Append(":force_original_aspect_ratio=decrease,format=rgba[")
                    .Append(label).Append("];[").Append(previous).Append("][")
                    .Append(label).Append("]overlay=x=w*").Append(layer.X).Append("/1000:y=h*")
                    .Append(layer.Y).Append("/1000")
                    .Append(":shortest=0:repeatlast=1:format=auto[")
                    .Append(composed).Append(']');
                previous = composed;
            }
            else if (layer.Type == "video" && videoInputById.TryGetValue(layer.Id, out var videoInput))
            {
                previous = AppendConfiguredVideoLayer(
                    filter,
                    previous,
                    videoInput,
                    layer,
                    nextVideoLayer++,
                    width,
                    height);
            }
            else if (layer.Type is "screen" or "game"
                && captureLayerInputs.TryGetValue(layer.Id, out var captureLayerInput))
            {
                previous = AppendConfiguredVideoLayer(
                    filter,
                    previous,
                    captureLayerInput,
                    layer,
                    nextVideoLayer++,
                    width,
                    height);
            }
            else if (layer.Type is "text" or "symbol" or "timer")
            {
                var text = layer.Type == "timer"
                    ? layer.TimerMode == "count_down"
                        ? $"%{{eif\\:max(0\\,{layer.DurationSeconds}-t)\\:d}}"
                        : "%{eif\\:t\\:d}"
                    : EscapeFilterValue(layer.Text);
                var fontSize = Math.Clamp(
                    Math.Min(width * layer.Width / 1000, height * layer.Height / 1000) * 2 / 3,
                    10,
                    256);
                var composed = $"sceneText{layer.Id}";
                filter.Append(";[").Append(previous)
                    .Append("]drawtext=fontfile='C\\:/Windows/Fonts/segoeui.ttf':text='")
                    .Append(text)
                    .Append("':expansion=").Append(layer.Type == "timer" ? "normal" : "none")
                    .Append(":fontsize=").Append(fontSize)
                    .Append(":fontcolor=white:x=w*").Append(layer.X).Append("/1000:y=h*")
                    .Append(layer.Y).Append("/1000:box=1:boxcolor=black@0.55:boxborderw=8[")
                    .Append(composed).Append(']');
                previous = composed;
            }
        }

        return previous;
    }

    internal static IReadOnlyDictionary<string, string> AppendCaptureLayerInputs(
        System.Text.StringBuilder filter,
        IReadOnlyList<StudioSceneLayerConfiguration>? sceneLayers)
    {
        var sourceLayers = (sceneLayers ?? [])
            .Where(layer => layer.Type is "screen" or "game")
            .ToArray();
        if (sourceLayers.Length == 0)
        {
            filter.Append("[base]");
            return new Dictionary<string, string>();
        }

        filter.Append(",split=").Append(sourceLayers.Length + 1);
        var captureInputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < sourceLayers.Length; index++)
        {
            var label = $"captureSource{index}";
            filter.Append('[').Append(label).Append(']');
            captureInputs.Add(sourceLayers[index].Id, label);
        }

        filter.Append("[captureBackground];[captureBackground]")
            .Append("drawbox=x=0:y=0:w=iw:h=ih:color=black:t=fill[base]");
        return captureInputs;
    }

    private static void AppendLayerCropAndRotation(
        System.Text.StringBuilder filter,
        StudioSceneLayerConfiguration layer)
    {
        var cropWidth = 1000 - layer.CropLeft - layer.CropRight;
        var cropHeight = 1000 - layer.CropTop - layer.CropBottom;
        if (cropWidth < 1000 || cropHeight < 1000)
        {
            filter.Append("crop=iw*").Append(cropWidth).Append("/1000:ih*")
                .Append(cropHeight).Append("/1000:iw*").Append(layer.CropLeft)
                .Append("/1000:ih*").Append(layer.CropTop).Append(',');
        }

        if (layer.RotationDegrees != 0)
        {
            var radians = (layer.RotationDegrees * Math.PI / 180)
                .ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
            filter.Append("format=yuva420p,rotate=").Append(radians)
                .Append(":ow=rotw(iw):oh=roth(ih):c=none,");
        }
    }

    private static string AppendConfiguredVideoLayer(
        System.Text.StringBuilder filter,
        string previous,
        int input,
        StudioSceneLayerConfiguration layer,
        int index,
        int width,
        int height)
        => AppendConfiguredVideoLayer(
            filter,
            previous,
            $"{input}:v:0",
            layer,
            index,
            width,
            height);

    private static string AppendConfiguredVideoLayer(
        System.Text.StringBuilder filter,
        string previous,
        string input,
        StudioSceneLayerConfiguration layer,
        int index,
        int width,
        int height)
    {
        var x = RoundDownToEven(width * layer.X / 1000);
        var y = RoundDownToEven(height * layer.Y / 1000);
        var tileWidth = EvenDimension(width * layer.Width / 1000);
        var tileHeight = EvenDimension(height * layer.Height / 1000);
        var tile = $"sceneVideoLayer{index}";
        var composed = $"sceneVideoComposed{index}";
        filter.Append(";[").Append(input).Append(']');
        AppendLayerCropAndRotation(filter, layer);
        filter.Append("scale=").Append(tileWidth).Append(':').Append(tileHeight)
            .Append(":force_original_aspect_ratio=decrease,pad=")
            .Append(tileWidth).Append(':').Append(tileHeight)
            .Append(":(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuva420p[")
            .Append(tile).Append("];[").Append(previous).Append("][")
            .Append(tile).Append("]overlay=").Append(x).Append(':').Append(y)
            .Append(":shortest=0:repeatlast=1:format=auto[")
            .Append(composed).Append(']');
        return composed;
    }

    private static int RoundDownToEven(int value) => Math.Max(0, value / 2 * 2);

    private static int EvenDimension(int value) => Math.Max(2, value / 2 * 2);

    private static string AppendVideoTile(
        System.Text.StringBuilder filter,
        string previous,
        string input,
        int index,
        int x,
        int y,
        int tileWidth,
        int tileHeight,
        string labelPrefix)
    {
        var tile = $"tile{index}";
        var composed = $"{labelPrefix}{index}";
        filter.Append(";[").Append(input).Append(']')
            .Append("scale=").Append(tileWidth).Append(':').Append(tileHeight)
            .Append(":force_original_aspect_ratio=decrease,")
            .Append("pad=").Append(tileWidth).Append(':').Append(tileHeight)
            .Append(":(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuva420p[")
            .Append(tile).Append("];[").Append(previous).Append("][").Append(tile).Append(']')
            .Append("overlay=").Append(x).Append(':').Append(y)
            .Append(":shortest=0:repeatlast=1:format=auto[").Append(composed).Append(']');
        return composed;
    }

    private static void AddArguments(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
    }

}

internal static class StringExtensions
{
    public static IEnumerable<string> SplitLines(this string value) =>
        value.Split(["\r\n", "\n"], StringSplitOptions.None);
}
