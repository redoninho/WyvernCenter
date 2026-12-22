using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace WyvernCenter.Launcher
{
    internal static class Program
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

        private static int Main(string[] args)
        {
            // Only ever looks next to itself: in Program Files that is admin-only, so nothing a normal user can write is run.
            var installDir = Path.GetDirectoryName(Environment.ProcessPath);
            var exes = installDir == null ? new List<string>() : LauncherPick.Candidates(installDir);
            if (exes.Count == 0)
            {
                MessageBoxW(IntPtr.Zero, "Wyvern Center isn't installed here any more (no app folder next to this launcher).\n\n" +
                    "Download it again from noptic.net/software.", "Wyvern Center", 0x10);
                return 1;
            }
            string problem = null;
            foreach (var exe in exes) // the next one only if Windows refuses to start this one
            {
                try
                {
                    var psi = new ProcessStartInfo(exe)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(exe),
                        Arguments = string.Join(" ", args.Select(LauncherPick.Quote)),
                    };
                    // Wyvern Center starts without the user's .NET runtime settings (see LauncherPick.IsRuntimeSetting).
                    LauncherPick.Scrub(psi.Environment);
                    using (Process.Start(psi)) { }
                    return 0;
                }
                catch (Exception ex) { problem ??= ex.Message; }
            }
            MessageBoxW(IntPtr.Zero, "Wyvern Center couldn't be started:\n\n" + problem, "Wyvern Center", 0x10);
            return 1;
        }
    }
}
