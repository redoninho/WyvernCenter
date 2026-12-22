using System;
using System.Collections.Generic;
using System.IO;

namespace WyvernCenter.Launcher
{
    /// <summary>The launcher's decisions, kept apart from Main so the tests can run them.</summary>
    public static class LauncherPick
    {
        public const string ExeName = "WyvernCenter.exe";
        public const string ManifestName = "WyvernCenter.manifest";
        /// <summary>In a version's folder until that version has been up and running once (UpdateInstaller.NotStartedName).</summary>
        public const string NotStartedName = "not-started-yet";

        private const char Backslash = (char)92;

        /// <summary>The version in a folder name of the form app-x.y.z (digits only, 1-4 each), or null.</summary>
        public static Version ParseFolder(string name)
        {
            if (!name.StartsWith("app-", StringComparison.Ordinal)) return null;
            var parts = name.Substring(4).Split('.');
            if (parts.Length != 3) return null;
            var n = new int[3];
            for (var i = 0; i < 3; i++)
            {
                var p = parts[i];
                if (p.Length < 1 || p.Length > 4) return null;
                foreach (var c in p) if (c < '0' || c > '9') return null;
                n[i] = int.Parse(p, System.Globalization.CultureInfo.InvariantCulture);
            }
            return new Version(n[0], n[1], n[2]);
        }

        /// <summary>
        /// The exe of the highest version under <paramref name="installDir"/>, or null when there is none. A folder counts
        /// only if it is a real folder (never a link), is named app-x.y.z, and holds both the exe and its file list (the
        /// list is written last, so a half-copied folder is skipped).
        /// </summary>
        public static string NewestExe(string installDir)
        {
            var all = Candidates(installDir);
            return all.Count == 0 ? null : all[0];
        }

        /// <summary>
        /// Every exe worth trying, best first: the versions that have run before, newest first, then the ones that never
        /// got going. A new version that can't start is so passed over, but still tried when there is nothing else.
        /// </summary>
        public static List<string> Candidates(string installDir)
        {
            var found = new List<KeyValuePair<Version, string>>();
            var unproven = new List<KeyValuePair<Version, string>>();
            string[] dirs;
            try { dirs = Directory.GetDirectories(installDir, "app-*"); }
            catch (Exception) { return new List<string>(); }
            foreach (var dir in dirs)
            {
                var version = ParseFolder(Path.GetFileName(dir));
                if (version == null) continue;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    var exe = Path.Combine(dir, ExeName);
                    if (!File.Exists(exe) || !File.Exists(Path.Combine(dir, ManifestName))) continue;
                    (File.Exists(Path.Combine(dir, NotStartedName)) ? unproven : found).Add(new KeyValuePair<Version, string>(version, exe));
                }
                catch (Exception) { }
            }
            found.Sort((a, b) => b.Key.CompareTo(a.Key));
            unproven.Sort((a, b) => b.Key.CompareTo(a.Key));
            found.AddRange(unproven);
            return found.ConvertAll(f => f.Value);
        }

        /// <summary>
        /// True for environment variables that tell a .NET runtime to load or change code: the profiler settings
        /// (COR_*, CORECLR_*: "load this DLL into every .NET process"), start-up hooks and the runtime's other knobs
        /// (DOTNET_*, COMPlus_*). Any program can set these for the user without admin rights; a task that starts
        /// elevated at logon would then load that DLL elevated, with no prompt. The launcher (native, so it has no
        /// such settings itself) removes them before it starts Wyvern Center.
        /// </summary>
        public static bool IsRuntimeSetting(string name) =>
            name.StartsWith("COR_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase);

        /// <summary>Removes every <see cref="IsRuntimeSetting"/> variable from <paramref name="environment"/>.</summary>
        public static void Scrub(IDictionary<string, string> environment)
        {
            var remove = new List<string>();
            foreach (var key in environment.Keys) if (IsRuntimeSetting(key)) remove.Add(key);
            foreach (var key in remove) environment.Remove(key);
        }

        /// <summary>One argument, quoted the way Windows programs read their command line.</summary>
        public static string Quote(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
            var sb = new System.Text.StringBuilder("\"");
            var slashes = 0;
            foreach (var c in arg)
            {
                if (c == Backslash) { slashes++; continue; }
                if (c == '"') sb.Append(Backslash, slashes * 2 + 1);
                else sb.Append(Backslash, slashes);
                slashes = 0;
                sb.Append(c);
            }
            sb.Append(Backslash, slashes * 2).Append('"');
            return sb.ToString();
        }
    }
}
