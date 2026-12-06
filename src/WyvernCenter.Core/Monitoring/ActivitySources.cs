using System.Runtime.InteropServices;
using WyvernCenter.Core.Features;

namespace WyvernCenter.Core.Monitoring;

/// <summary>
/// Auto mode's readings, from calls that cost microseconds and hold nothing open: time since the last input, CPU
/// use since the previous reading (whole-system times, no performance counters), and whether a full-screen app is in
/// front. Not thread-safe: one caller.
/// </summary>
public sealed class ActivitySources
{
    private ulong _lastIdle, _lastBusyTotal;
    private bool _primed;

    public ActivityInput Read()
    {
        return new ActivityInput(IdleSeconds(), CoresBusy(), Fullscreen(out var exclusive), exclusive);
    }

    private static double IdleSeconds()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return 0;
        return unchecked((uint)Environment.TickCount - info.dwTime) / 1000.0;
    }

    private double CoresBusy()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        ulong idleNow = idle, total = kernel + user; // kernel time includes idle time
        if (!_primed)
        {
            (_lastIdle, _lastBusyTotal, _primed) = (idleNow, total, true);
            return 0;
        }
        var dTotal = total - _lastBusyTotal;
        var dIdle = idleNow - _lastIdle;
        (_lastIdle, _lastBusyTotal) = (idleNow, total);
        if (dTotal == 0 || dIdle > dTotal) return 0;
        return (double)(dTotal - dIdle) / dTotal * Environment.ProcessorCount;
    }

    /// <summary>QUNS_BUSY = a full-screen app; QUNS_RUNNING_D3D_FULL_SCREEN = exclusive full-screen game; QUNS_PRESENTATION_MODE.</summary>
    private static bool Fullscreen(out bool exclusive)
    {
        exclusive = false;
        try
        {
            if (SHQueryUserNotificationState(out var state) != 0) return false;
            exclusive = state == 3;
            return state is 2 or 3 or 4;
        }
        catch
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
}
