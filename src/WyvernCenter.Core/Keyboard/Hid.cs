using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace WyvernCenter.Core.Keyboard;

/// <summary>One HID collection Windows lists. The lengths include the report ID byte.</summary>
public sealed record HidDevice(string Path, int Vid, int Pid, int Version, int UsagePage, int Usage, int FeatureLength, int OutputLength);

/// <summary>The USB HID devices of this laptop, through Windows' own HID driver (no driver of Wyvern's).</summary>
public interface IHid
{
    /// <summary>The devices of these makers; opens them for their description only.</summary>
    IReadOnlyList<HidDevice> List(IReadOnlySet<int> vendors);
    IHidLink Open(HidDevice device);
}

/// <summary>An open device; reports start with their report ID. Failures throw <see cref="Win32Exception"/>.</summary>
public interface IHidLink : IDisposable
{
    void SetFeature(byte[] report);
}

public sealed class WindowsHid : IHid
{
    public IReadOnlyList<HidDevice> List(IReadOnlySet<int> vendors)
    {
        HidD_GetHidGuid(out var hid);
        var set = SetupDiGetClassDevsW(ref hid, null, IntPtr.Zero, 0x12 /* present, interfaces */);
        if (set == new IntPtr(-1)) throw new Win32Exception();
        try
        {
            var found = new List<HidDevice>();
            var item = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
            for (var i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hid, i, ref item); i++)
                if (PathOf(set, ref item) is { } path && Id(path, "vid") is int vid && vendors.Contains(vid) && Id(path, "pid") is int pid
                    && Describe(path, vid, pid) is { } device) found.Add(device);
            return found;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    public IHidLink Open(HidDevice device)
    {
        var handle = CreateFileW(device.Path, 0xC0000000 /* read, write */, 3 /* shared */, IntPtr.Zero, 3 /* existing */, 0, IntPtr.Zero);
        if (!handle.IsInvalid) return new Link(handle);
        var error = new Win32Exception();
        handle.Dispose();
        throw error;
    }

    private static int? Id(string path, string name) =>
        Regex.Match(path, name + "_([0-9a-f]{4})", RegexOptions.IgnoreCase) is { Success: true } m ? int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture) : null;

    private static string? PathOf(IntPtr set, ref InterfaceData item)
    {
        SetupDiGetDeviceInterfaceDetailW(set, ref item, IntPtr.Zero, 0, out var size, IntPtr.Zero);
        if (size <= 4) return null;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
            return SetupDiGetDeviceInterfaceDetailW(set, ref item, buffer, size, out _, IntPtr.Zero) ? Marshal.PtrToStringUni(buffer + 4) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Opened without read or write access: that also works for keyboards, and changes nothing.</summary>
    private static HidDevice? Describe(string path, int vid, int pid)
    {
        using var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var attributes = new Attributes { Size = Marshal.SizeOf<Attributes>() };
        if (!HidD_GetAttributes(handle, ref attributes) || !HidD_GetPreparsedData(handle, out var data)) return null;
        try
        {
            return HidP_GetCaps(data, out var caps) == 0x110000 /* HIDP_STATUS_SUCCESS */
                ? new HidDevice(path, vid, pid, attributes.Version, caps.UsagePage, caps.Usage, caps.FeatureLength, caps.OutputLength) : null;
        }
        finally { HidD_FreePreparsedData(data); }
    }

    private sealed class Link : IHidLink
    {
        private readonly SafeFileHandle _handle;
        public Link(SafeFileHandle handle) => _handle = handle;

        public void SetFeature(byte[] report)
        {
            if (!HidD_SetFeature(_handle, report, report.Length)) throw new Win32Exception();
        }

        public void Dispose() => _handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct Attributes { public int Size; public ushort Vid, Pid, Version; }
    [StructLayout(LayoutKind.Sequential, Size = 64)] private struct Caps { public ushort Usage, UsagePage, InputLength, OutputLength, FeatureLength; }

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")][return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_GetAttributes(SafeFileHandle device, ref Attributes attributes);
    [DllImport("hid.dll")][return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
    [DllImport("hid.dll")][return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, out Caps caps);
    [DllImport("hid.dll", SetLastError = true)][return: MarshalAs(UnmanagedType.U1)] private static extern bool HidD_SetFeature(SafeFileHandle device, byte[] report, int length);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr SetupDiGetClassDevsW(ref Guid cls, string? enumerator, IntPtr parent, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid cls, int index, ref InterfaceData item);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceData item, IntPtr detail, int size, out int needed, IntPtr info);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateFileW(string path, uint access, int share, IntPtr security, int create, int flags, IntPtr template);
}
