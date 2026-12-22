using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace WyvernCenter.Core.Update;

/// <summary>
/// A Start-menu entry for the launcher, so opening Wyvern Center doesn't need the download. It goes in the all-users
/// Start menu: Wyvern is installed for the whole laptop, and only administrators can change that folder.
/// </summary>
public static class StartMenuShortcut
{
    public const string FileName = "Wyvern Center.lnk";

    /// <summary>
    /// Makes the shortcut unless one is there already. Call it once per laptop only: someone who deletes it doesn't want
    /// it back. True when it was made.
    /// </summary>
    public static bool Create(string programsDir, string launcher)
    {
        var file = Path.Combine(programsDir, FileName);
        if (File.Exists(file)) return false; // theirs: left as it is
        var link = (IShellLinkW)new ShellLink();
        try
        {
            link.SetPath(launcher);
            link.SetWorkingDirectory(Path.GetDirectoryName(launcher)!);
            link.SetDescription("Fans, performance and battery on MSI laptops");
            ((IPersistFile)link).Save(file, false);
        }
        finally { Marshal.FinalReleaseComObject(link); }
        return true;
    }

    /// <summary>What a shortcut starts.</summary>
    public static string Target(string file)
    {
        var link = (IShellLinkW)new ShellLink();
        try
        {
            ((IPersistFile)link).Load(file, 0);
            var path = new System.Text.StringBuilder(1024);
            link.GetPath(path, path.Capacity, IntPtr.Zero, 4 /* as written */);
            return path.ToString();
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    // The methods in the order Windows declares them; the unused ones only keep the places.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int size, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription(IntPtr name, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory(IntPtr dir, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments(IntPtr args, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation(IntPtr path, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
