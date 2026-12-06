using System.Runtime.InteropServices;

namespace WyvernCenter.Core.Features;

/// <summary>Refresh-rate switching for the internal panel (the display driven by the Intel iGPU on Optimus laptops).</summary>
public static class DisplayRefresh
{
    public static int[] RatesFor(IEnumerable<(int W, int H, int Hz)> modes, int width, int height) =>
        modes.Where(m => m.W == width && m.H == height && m.Hz > 1).Select(m => m.Hz).Distinct().OrderBy(h => h).ToArray();

    /// <summary>The device name (e.g. \\.\DISPLAY1) of the internal panel, or null if it can't be identified.</summary>
    /// <remarks>
    /// Asks Windows which active display is connected internally (eDP / LVDS / "internal"): an external monitor can be
    /// driven by the Intel iGPU too and can come first in the list (seen: an MSI monitor at 120 Hz listed before the
    /// laptop's own 144 Hz AUO panel). The older guess (first Intel display, else the primary) is the fallback.
    /// </remarks>
    public static string? InternalDisplay() => InternalByConnection() ?? FirstIntelDisplay();

    private static string? InternalByConnection()
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out var nPaths, out var nModes) != 0) return null;
            var paths = new PathInfo[nPaths];
            var modes = new ModeInfo[nModes];
            if (QueryDisplayConfig(QdcOnlyActivePaths, ref nPaths, paths, ref nModes, modes, IntPtr.Zero) != 0) return null;
            for (var i = 0; i < nPaths; i++)
            {
                var tech = paths[i].targetOutputTechnology;
                if (tech is not (TechInternal or TechLvds or TechEdp or TechUdiEmbedded)) continue;
                var name = new SourceDeviceName
                {
                    type = GetSourceName,
                    size = Marshal.SizeOf<SourceDeviceName>(),
                    adapterLow = paths[i].sourceAdapterLow,
                    adapterHigh = paths[i].sourceAdapterHigh,
                    id = paths[i].sourceId,
                };
                if (DisplayConfigGetDeviceInfo(ref name) == 0 && !string.IsNullOrEmpty(name.viewGdiDeviceName)) return name.viewGdiDeviceName;
            }
        }
        catch { /* older Windows or a driver without display config: fall back */ }
        return null;
    }

    private static string? FirstIntelDisplay()
    {
        var dd = new DisplayDevice { cb = Marshal.SizeOf<DisplayDevice>() };
        string? fallback = null;
        for (uint i = 0; EnumDisplayDevices(null, i, ref dd, 0); i++, dd.cb = Marshal.SizeOf<DisplayDevice>())
        {
            var attached = (dd.StateFlags & AttachedToDesktop) != 0;
            if (!attached || dd.DeviceString.Contains("Virtual", StringComparison.OrdinalIgnoreCase)) continue;
            if (dd.DeviceString.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return dd.DeviceName;
            if ((dd.StateFlags & PrimaryDevice) != 0) fallback = dd.DeviceName;
        }
        return fallback;
    }

    public static (int Width, int Height, int Hz)? Current(string device)
    {
        var dm = NewMode();
        return EnumDisplaySettings(device, CurrentSettings, ref dm) ? (dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency) : null;
    }

    public static int[] SupportedRates(string device)
    {
        if (Current(device) is not { } cur) return Array.Empty<int>();
        var modes = new List<(int, int, int)>();
        var dm = NewMode();
        for (var i = 0; EnumDisplaySettings(device, i, ref dm); i++)
            modes.Add((dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency));
        return RatesFor(modes, cur.Width, cur.Height);
    }

    public static bool Set(string device, int hz)
    {
        var dm = NewMode();
        if (!EnumDisplaySettings(device, CurrentSettings, ref dm)) return false;
        dm.dmDisplayFrequency = hz;
        dm.dmFields = DmDisplayFrequency;
        return ChangeDisplaySettingsEx(device, ref dm, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero) == 0;
    }

    private const uint QdcOnlyActivePaths = 2;
    private const uint TechLvds = 6, TechEdp = 11, TechUdiEmbedded = 13, TechInternal = 0x80000000;
    private const int GetSourceName = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public uint sourceAdapterLow; public int sourceAdapterHigh; public uint sourceId; public uint sourceModeIdx; public uint sourceFlags;
        public uint targetAdapterLow; public int targetAdapterHigh; public uint targetId; public uint targetModeIdx;
        public uint targetOutputTechnology; public uint targetRotation; public uint targetScaling;
        public uint refreshNum, refreshDen; public uint targetScanline; public int targetAvailable; public uint targetFlags;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct ModeInfo { public uint infoType; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceDeviceName
    {
        public int type; public int size; public uint adapterLow; public int adapterHigh; public uint id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PathInfo[] paths, ref uint numModes, [Out] ModeInfo[] modes, IntPtr topology);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceDeviceName request);

    private static DevMode NewMode() => new() { dmSize = (short)Marshal.SizeOf<DevMode>() };

    private const int CurrentSettings = -1;
    private const int DmDisplayFrequency = 0x400000;
    private const int CdsUpdateRegistry = 0x01;
    private const int AttachedToDesktop = 0x1;
    private const int PrimaryDevice = 0x4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public int dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice dd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string device, int mode, ref DevMode dm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string device, ref DevMode dm, IntPtr hwnd, int flags, IntPtr param);
}
