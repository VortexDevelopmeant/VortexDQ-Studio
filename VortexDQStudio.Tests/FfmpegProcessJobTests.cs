using System.Diagnostics;
using System.Runtime.InteropServices;
using VortexDQStudio.Services;

namespace VortexDQStudio.Tests;

public sealed class FfmpegProcessJobTests
{
    [Fact]
    public void FfmpegChildProcessesJoinTheKillOnCloseJob()
    {
        using var process = FfmpegProcessJob.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        try
        {
            Assert.True(IsProcessInJob(process.Handle, IntPtr.Zero, out var inJob));
            Assert.True(inJob);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
}
