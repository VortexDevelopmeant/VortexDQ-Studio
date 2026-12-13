using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VortexDQStudio.Services;

/// <summary>
/// Ties every FFmpeg child process to a Windows Job Object configured with
/// KILL_ON_JOB_CLOSE. The job handle lives as long as the app process, so if the app
/// exits, crashes or is terminated, Windows ends all capture/encode processes with it:
/// no orphaned FFmpeg keeps the webcam, microphone or a stream key in use.
/// </summary>
public static class FfmpegProcessJob
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private static readonly Lazy<IntPtr> Job = new(CreateJob, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Starts the process and immediately assigns it to the app's job.</summary>
    public static Process? Start(ProcessStartInfo startInfo)
    {
        var process = Process.Start(startInfo);
        if (process is not null)
        {
            Assign(process);
        }

        return process;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, Process> Tracked = new();

    /// <summary>The media processes currently owned by the app (for CPU/GPU/memory diagnostics).</summary>
    public static IReadOnlyList<Process> ActiveProcesses
    {
        get
        {
            foreach (var (id, tracked) in Tracked)
            {
                try
                {
                    if (tracked.HasExited)
                    {
                        Tracked.TryRemove(id, out _);
                    }
                }
                catch (InvalidOperationException)
                {
                    Tracked.TryRemove(id, out _);
                }
            }

            return Tracked.Values.ToArray();
        }
    }

    public static void Assign(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            Tracked[process.Id] = process;
        }
        catch (InvalidOperationException)
        {
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var job = Job.Value;
        if (job == IntPtr.Zero)
        {
            return;
        }

        try
        {
            if (!AssignProcessToJobObject(job, process.Handle))
            {
                Trace.TraceWarning($"FFmpeg process could not be added to the cleanup job (error {Marshal.GetLastWin32Error()}).");
            }
        }
        catch (InvalidOperationException)
        {
            // The process already exited.
        }
    }

    private static IntPtr CreateJob()
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var information = new JobObjectExtendedLimitInformationData
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose },
        };
        var length = Marshal.SizeOf<JobObjectExtendedLimitInformationData>();
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(information, buffer, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)length))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        // Intentionally never closed: the OS closes it when this process ends, which is
        // exactly when the children must be terminated.
        return job;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformationData
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
