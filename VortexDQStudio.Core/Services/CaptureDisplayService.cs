using System.Runtime.InteropServices;

namespace VortexDQStudio.Services;

public sealed record CaptureDisplay(
    string DeviceName,
    string DisplayName,
    int X,
    int Y,
    int Width,
    int Height,
    bool IsPrimary)
{
    public override string ToString() => DisplayName;
}

public sealed record ScreenCaptureRegion(int X, int Y, int Width, int Height)
{
    public void Validate()
    {
        if (Width is < 160 or > 16384
            || Height is < 90 or > 16384
            || X is < -32768 or > 32767
            || Y is < -32768 or > 32767)
        {
            throw new ArgumentOutOfRangeException(nameof(ScreenCaptureRegion), "The selected display bounds are outside supported capture limits.");
        }
    }
}

public static class CaptureDisplayService
{
    private const uint PrimaryDisplay = 0x00000001;

    public static IReadOnlyList<CaptureDisplay> GetDisplays()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Display enumeration is available only on Windows.");
        }

        var displays = new List<CaptureDisplay>();
        MonitorEnumerationCallback callback = (monitor, _, _, _) =>
        {
            var info = new MonitorInfoEx
            {
                Size = Marshal.SizeOf<MonitorInfoEx>(),
                DeviceName = new string('\0', 32),
            };
            if (!GetMonitorInfo(monitor, ref info))
            {
                return true;
            }

            var width = info.Monitor.Right - info.Monitor.Left;
            var height = info.Monitor.Bottom - info.Monitor.Top;
            if (width > 0 && height > 0 && !string.IsNullOrWhiteSpace(info.DeviceName))
            {
                var isPrimary = (info.Flags & PrimaryDisplay) != 0;
                var name = $"{info.DeviceName} · {width} × {height}" + (isPrimary ? " · Primary" : "");
                displays.Add(new CaptureDisplay(
                    info.DeviceName,
                    name,
                    info.Monitor.Left,
                    info.Monitor.Top,
                    width,
                    height,
                    isPrimary));
            }

            return true;
        };

        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero))
        {
            throw new InvalidOperationException("Windows could not enumerate the connected displays.");
        }

        return displays
            .OrderByDescending(display => display.IsPrimary)
            .ThenBy(display => display.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>The highest refresh rate among the connected displays (Hz), or null if unknown.</summary>
    public static int? GetMaximumRefreshRate()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        int? best = null;
        foreach (var display in GetDisplays())
        {
            var mode = new DevMode { Size = (short)Marshal.SizeOf<DevMode>() };
            if (EnumDisplaySettingsW(display.DeviceName, -1, ref mode) && mode.DisplayFrequency > 1)
            {
                best = Math.Max(best ?? 0, mode.DisplayFrequency);
            }
        }

        return best;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public short SpecVersion;
        public short DriverVersion;
        public short Size;
        public short DriverExtra;
        public int Fields;
        public int PositionX;
        public int PositionY;
        public int DisplayOrientation;
        public int DisplayFixedOutput;
        public short Color;
        public short Duplex;
        public short YResolution;
        public short TTOption;
        public short Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string FormName;
        public short LogPixels;
        public int BitsPerPel;
        public int PelsWidth;
        public int PelsHeight;
        public int DisplayFlags;
        public int DisplayFrequency;
        public int IcmMethod;
        public int IcmIntent;
        public int MediaType;
        public int DitherType;
        public int Reserved1;
        public int Reserved2;
        public int PanningWidth;
        public int PanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string deviceName, int modeNumber, ref DevMode devMode);

    /// <summary>
    /// Returns the DXGI Desktop Duplication output index (as used by FFmpeg's
    /// <c>ddagrab=output_idx=N</c>) of the display whose desktop bounds exactly match
    /// <paramref name="region"/>, or <c>null</c> when that display is not an output of the
    /// default adapter. ddagrab opens the default adapter, so only its outputs qualify.
    /// </summary>
    public static int? FindDesktopDuplicationOutput(ScreenCaptureRegion region)
    {
        ArgumentNullException.ThrowIfNull(region);
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var outputs = EnumerateDefaultAdapterOutputs();
            for (var index = 0; index < outputs.Count; index++)
            {
                var bounds = outputs[index];
                if (bounds.Left == region.X
                    && bounds.Top == region.Y
                    && bounds.Right - bounds.Left == region.Width
                    && bounds.Bottom - bounds.Top == region.Height)
                {
                    return index;
                }
            }
        }
        catch (Exception exception) when (
            exception is DllNotFoundException or EntryPointNotFoundException or COMException or SEHException)
        {
            System.Diagnostics.Trace.TraceWarning($"DXGI output enumeration failed; using GDI capture. {exception.Message}");
        }

        return null;
    }

    private static unsafe List<MonitorRectangle> EnumerateDefaultAdapterOutputs()
    {
        // Raw vtable calls keep this free of COM interop registration and trimming concerns.
        const int EnumAdaptersSlot = 7;  // IDXGIFactory::EnumAdapters
        const int EnumOutputsSlot = 7;   // IDXGIAdapter::EnumOutputs
        const int GetDescSlot = 7;       // IDXGIOutput::GetDesc
        var outputs = new List<MonitorRectangle>();
        var factoryId = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        if (CreateDXGIFactory1(&factoryId, out var factory) < 0 || factory == IntPtr.Zero)
        {
            return outputs;
        }

        try
        {
            IntPtr adapter;
            var enumAdapters = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(factory, EnumAdaptersSlot);
            if (enumAdapters(factory, 0, &adapter) < 0 || adapter == IntPtr.Zero)
            {
                return outputs;
            }

            try
            {
                var enumOutputs = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)VTable(adapter, EnumOutputsSlot);
                for (uint index = 0; index < 16; index++)
                {
                    IntPtr output;
                    if (enumOutputs(adapter, index, &output) < 0 || output == IntPtr.Zero)
                    {
                        break; // DXGI_ERROR_NOT_FOUND ends the list.
                    }

                    try
                    {
                        DxgiOutputDescription description;
                        var getDescription = (delegate* unmanaged[Stdcall]<IntPtr, DxgiOutputDescription*, int>)VTable(output, GetDescSlot);
                        outputs.Add(getDescription(output, &description) >= 0
                            ? description.DesktopCoordinates
                            : default);
                    }
                    finally
                    {
                        Marshal.Release(output);
                    }
                }
            }
            finally
            {
                Marshal.Release(adapter);
            }
        }
        finally
        {
            Marshal.Release(factory);
        }

        return outputs;
    }

    private static unsafe IntPtr VTable(IntPtr instance, int slot) => (*(IntPtr**)instance)[slot];

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiOutputDescription
    {
        public fixed char DeviceName[32];
        public MonitorRectangle DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public IntPtr Monitor;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern unsafe int CreateDXGIFactory1(Guid* riid, out IntPtr factory);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorRectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfoEx
    {
        public int Size;
        public MonitorRectangle Monitor;
        public MonitorRectangle WorkArea;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string? DeviceName;
    }

    private delegate bool MonitorEnumerationCallback(
        IntPtr monitor,
        IntPtr deviceContext,
        IntPtr monitorRectangle,
        IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDisplayMonitors(
        IntPtr deviceContext,
        IntPtr clipRectangle,
        MonitorEnumerationCallback callback,
        IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
}
