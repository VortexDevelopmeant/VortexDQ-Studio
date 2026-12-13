using System.Diagnostics;

namespace VortexDQStudio.Updates;

/// <summary>
/// Installs a staged update over the app folder once the running app has exited. The new
/// version's own executable does this: the app starts
/// <c>&lt;staged&gt;\VortexDQStudio.exe --apply-update --pid &lt;app&gt; --target &lt;app folder&gt; --restart</c>
/// and closes. Every file it overwrites is backed up first and put back if anything fails, so a
/// failed update leaves the previous version working. Files that are not part of the package
/// (anything the user put in the folder) are left alone.
/// </summary>
public static class UpdateInstaller
{
    public const string ExecutableName = "VortexDQStudio.exe";
    public const string ApplyArgument = "--apply-update";
    public const string FailedFile = "install-failed.txt";
    public const string InstalledFile = "installed.txt";

    public static bool IsApplyCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && string.Equals(args[0], ApplyArgument, StringComparison.Ordinal);

    /// <summary>The command that installs <paramref name="staged"/> into <paramref name="installDirectory"/> after process <paramref name="processId"/> exits.</summary>
    public static ProcessStartInfo CreateApplyCommand(StagedUpdate staged, int processId, string installDirectory, bool restart)
    {
        var start = new ProcessStartInfo(staged.Executable)
        {
            UseShellExecute = false,
            WorkingDirectory = staged.ApplicationDirectory,
        };
        start.ArgumentList.Add(ApplyArgument);
        start.ArgumentList.Add("--pid");
        start.ArgumentList.Add(processId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--target");
        start.ArgumentList.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory)));
        if (restart)
        {
            start.ArgumentList.Add("--restart");
        }

        return start;
    }

    /// <summary>True when this process can replace files in <paramref name="directory"/> (not, for example, under Program Files without elevation).</summary>
    public static bool CanWrite(string directory)
    {
        var probe = Path.Combine(directory, $".vortexdq-update-probe-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies every file of <paramref name="source"/> into <paramref name="target"/>. Files it
    /// replaces are copied to <paramref name="backup"/> first; on any failure the replaced files are
    /// restored and the added ones removed, then the exception is rethrown.
    /// </summary>
    public static void Install(string source, string target, string backup, Action<string>? log = null)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target));
        backup = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backup));
        if (!File.Exists(Path.Combine(source, ExecutableName)) || !File.Exists(Path.Combine(target, ExecutableName)))
        {
            throw new InvalidOperationException($"Both the update and the app folder must contain {ExecutableName}.");
        }

        if (Inside(source, target) || Inside(target, source) || Inside(backup, target) || Inside(backup, source))
        {
            throw new InvalidOperationException("The update, the app folder and the backup must be separate folders.");
        }

        if (Directory.Exists(backup))
        {
            Directory.Delete(backup, recursive: true);
        }

        Directory.CreateDirectory(backup);

        // The executable goes last, so the folder never holds a new launcher with old libraries.
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(source, file))
            .OrderBy(file => string.Equals(file, ExecutableName, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(file => file, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var replaced = new List<string>();
        var added = new List<string>();
        try
        {
            foreach (var file in files)
            {
                var destination = Path.Combine(target, file);
                if (File.Exists(destination))
                {
                    var saved = Path.Combine(backup, file);
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    File.Copy(destination, saved, overwrite: true);
                    replaced.Add(file);
                }
                else
                {
                    added.Add(file);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Retry(() => File.Copy(Path.Combine(source, file), destination, overwrite: true));
            }

            log?.Invoke($"installed {files.Count} files ({replaced.Count} replaced, {added.Count} new)");
        }
        catch (Exception exception)
        {
            log?.Invoke($"install failed ({exception.GetType().Name}: {exception.Message}); restoring {replaced.Count} files");
            foreach (var file in added)
            {
                try
                {
                    File.Delete(Path.Combine(target, file));
                }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"could not remove new file {file}: {cleanup.Message}");
                }
            }

            foreach (var file in replaced)
            {
                try
                {
                    Retry(() => File.Copy(Path.Combine(backup, file), Path.Combine(target, file), overwrite: true));
                }
                catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                {
                    log?.Invoke($"could not restore {file}: {restore.Message}");
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Runs the <c>--apply-update</c> command from the staged version's folder. Returns the exit
    /// code: 0 installed, 1 failed (previous version kept), 2 the app did not exit, 64 bad arguments.
    /// </summary>
    public static int Run(IReadOnlyList<string> args, string logDirectory)
    {
        void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(logDirectory);
                File.AppendAllText(Path.Combine(logDirectory, "update.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        int? processId = null;
        string? target = null;
        var restart = false;
        for (var index = 1; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--pid" when index + 1 < args.Count && int.TryParse(args[index + 1], out var pid):
                    processId = pid;
                    index++;
                    break;
                case "--target" when index + 1 < args.Count:
                    target = args[++index];
                    break;
                case "--restart":
                    restart = true;
                    break;
                default:
                    Log($"apply-update: unknown argument {args[index]}");
                    return 64;
            }
        }

        if (processId is null || string.IsNullOrWhiteSpace(target))
        {
            Log("apply-update: --pid and --target are required");
            return 64;
        }

        var source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var staging = Path.GetDirectoryName(source)!;
        Log($"apply-update: installing {Path.GetFileName(staging)} into {target}");
        if (!WaitForExit(processId.Value, TimeSpan.FromMinutes(2)))
        {
            Log("apply-update: the app is still running after 2 minutes; nothing was changed");
            return 2;
        }

        var code = 0;
        try
        {
            Install(source, target, Path.Combine(staging, "backup"), Log);
            File.WriteAllText(Path.Combine(staging, InstalledFile), DateTimeOffset.Now.ToString("O"));
            TryDelete(Path.Combine(staging, FailedFile));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            code = 1;
            try
            {
                File.WriteAllText(Path.Combine(staging, FailedFile), exception.Message);
            }
            catch (Exception write) when (write is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (restart)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Path.Combine(target, ExecutableName)) { UseShellExecute = true, WorkingDirectory = target })?.Dispose();
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Log($"apply-update: could not start the app again: {exception.Message}");
            }
        }

        Log(code == 0 ? "apply-update: done" : "apply-update: failed; the previous version was kept");
        return code;
    }

    private static bool WaitForExit(int processId, TimeSpan timeout)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit(timeout);
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < 10)
            {
                // Antivirus scanners and Explorer previews hold files briefly after the app exits.
                Thread.Sleep(300);
            }
        }
    }

    private static bool Inside(string path, string folder) =>
        string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
