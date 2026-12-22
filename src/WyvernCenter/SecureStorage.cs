namespace WyvernCenter;

/// <summary>
/// Wyvern Center runs elevated, so everything it reads back or executes must be admin-only. Both the installed copy and
/// its data live under %ProgramFiles%\Wyvern Center: only administrators can create or change anything there, so no
/// non-admin process can pre-create, swap (junction/symlink) or edit these files. If the data folder can't be
/// prepared, Wyvern Center fails closed: read-only, nothing persisted.
/// </summary>
public static class SecureStorage
{
    public static readonly string InstallDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Wyvern Center");

    /// <summary>Where earlier versions lived, newest name first (MSI-Helper, then M-Helper); data is moved from them on first start.</summary>
    public static readonly IReadOnlyList<string> LegacyInstallDirs = new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MSI-Helper"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "M-Helper"),
    };

    public static readonly string DataDir =
#if DEBUG
        Demo.On ? Demo.DataDir :
#endif
        Path.Combine(InstallDir, "data");

    /// <summary>True once <see cref="PrepareDataDir"/> succeeded; nothing may be read from or written to DataDir otherwise.</summary>
    public static bool Ready { get; private set; }

    /// <summary>Creates the data folder. Returns a warning, or null when all is well.</summary>
    private static bool _prepared;
    private static string? _prepareWarning;

    /// <remarks>Runs once per process: Program (instance lock) and AppController must see the same answer, or a
    /// folder freed in between could leave a writable instance that doesn't hold the lock.</remarks>
    public static string? PrepareDataDir()
    {
        if (_prepared) return _prepareWarning;
        _prepared = true;
        return _prepareWarning = PrepareOnce();
    }

    private static string? PrepareOnce()
    {
        try
        {
#if DEBUG
            if (Demo.On)
            {
                Directory.CreateDirectory(DataDir); // a temp folder: no migration, nothing shared with the real copy
                Ready = true;
                return null;
            }
#endif
            // One rename keeps the snapshot of original values (what Restore puts back) in one place, never two.
            foreach (var legacy in LegacyInstallDirs)
                if (WyvernCenter.Core.Safety.DataFolderMigration.Run(Path.Combine(legacy, "data"), DataDir) == WyvernCenter.Core.Safety.DataFolderMigration.Result.Blocked)
                    return $"The data folder in {legacy} couldn't be moved (is an older copy still running?). Close it and restart Wyvern Center.";
            var di = Directory.CreateDirectory(DataDir);
            if (di.Attributes.HasFlag(FileAttributes.ReparsePoint) || new DirectoryInfo(InstallDir).Attributes.HasFlag(FileAttributes.ReparsePoint))
                return "Wyvern Center's data folder is a link; refusing to use it.";
            var probe = Path.Combine(DataDir, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            Ready = true;
            return null;
        }
        catch (Exception ex)
        {
            return "Couldn't prepare the data folder (read-only mode): " + ex.Message;
        }
    }

    /// <summary>The folder this copy runs from.</summary>
    public static string RunningDir => Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');

    /// <summary>
    /// True for the installed copy: a version folder (Program Files\Wyvern Center\app-x.y.z, from 0.6) or, for the
    /// single-exe versions before it, the install folder itself.
    /// </summary>
    public static bool RunningInstalled =>
        string.Equals(RunningDir, InstallDir, StringComparison.OrdinalIgnoreCase)
        || (string.Equals(Path.GetDirectoryName(RunningDir), InstallDir, StringComparison.OrdinalIgnoreCase)
            && WyvernCenter.Core.Update.UpdateInstaller.IsVersionFolder(Path.GetFileName(RunningDir)));

    /// <summary>
    /// What starts the installed copy: the launcher (the install folder's WyvernCenter.exe) when this copy runs from a
    /// version folder and the launcher is there; otherwise this exe itself.
    /// </summary>
    public static string StartPath
    {
        get
        {
            var inVersionFolder = RunningInstalled && !string.Equals(RunningDir, InstallDir, StringComparison.OrdinalIgnoreCase);
            return inVersionFolder && WyvernCenter.Core.Update.UpdateInstaller.HasLauncher(InstallDir)
                ? WyvernCenter.Core.Update.UpdateInstaller.LauncherPath(InstallDir) : Environment.ProcessPath!;
        }
    }

    /// <summary>
    /// This build's file list, read once when the process starts (null for a dev build or the single exe). Installing
    /// checks every copied file against THIS copy of the list, not one re-read later: between start-up and "Run when
    /// Windows starts" a program without admin rights could swap files in a download folder, and the list with them;
    /// anything swapped after start-up then fails its hash and nothing is installed.
    /// </summary>
    private static byte[]? startupManifest;
    private static bool startupManifestRead;

    /// <summary>Reads the file list now. Called first thing in Main, before anything else runs.</summary>
    public static void CaptureStartupManifest()
    {
        if (startupManifestRead) return;
        startupManifestRead = true;
        if (IsSingleFile) return;
        try
        {
            var file = Path.Combine(RunningDir, WyvernCenter.Core.Update.AppManifest.FileName);
            if (File.Exists(file) && new FileInfo(file).Length <= 1024 * 1024) startupManifest = File.ReadAllBytes(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A published folder build: it carries its signed-off file list (dev builds don't).</summary>
    public static bool IsFolderBuild
    {
        get { CaptureStartupManifest(); return startupManifest is not null; }
    }

    /// <summary>A build that can be installed and updated (the published folder, or the old single exe).</summary>
    public static bool IsPublished => IsSingleFile || IsFolderBuild;

    /// <summary>True for the published single-file build (no loose DLLs that could be swapped or planted).</summary>
    public static readonly string[] NativeCompanions =
    {
        "D3DCompiler_47_cor3.dll", "PenImc_cor3.dll", "PresentationNative_cor3.dll", "vcruntime140_cor3.dll", "wpfgfx_cor3.dll",
    };

    public static bool IsSingleFile => string.IsNullOrEmpty(typeof(SecureStorage).Assembly.Location);

    /// <summary>
    /// Copies this folder build into its version folder in Program Files (exactly the files its start-up file list names,
    /// each copy checked against it) and returns that folder. A folder of this version with the very same file list is
    /// already this build: it is used as it is (it may be running).
    /// </summary>
    private static string InstallFolder()
    {
        var manifestBytes = startupManifest!; // as read at start-up, never re-read from the (user-writable) folder
        var entries = WyvernCenter.Core.Update.AppManifest.Parse(System.Text.Encoding.UTF8.GetString(manifestBytes));
        var version = WyvernCenter.Core.Update.UpdateRelease.ParseVersion(AppController.Version);
        var dir = Path.Combine(InstallDir, WyvernCenter.Core.Update.UpdateInstaller.FolderName(version));
        var installed = Path.Combine(dir, WyvernCenter.Core.Update.AppManifest.FileName);
        if (File.Exists(installed) && File.ReadAllBytes(installed).AsSpan().SequenceEqual(manifestBytes)) return dir;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); // a half-finished attempt, or another build of this version
        try
        {
            Directory.CreateDirectory(dir);
            WyvernCenter.Core.Update.UpdateInstaller.MarkNotStarted(dir);
            WyvernCenter.Core.Update.AppManifest.CopyVerified(RunningDir, dir, entries, manifestBytes);
        }
        catch { try { Directory.Delete(dir, recursive: true); } catch { } throw; }
        return dir;
    }

    /// <summary>
    /// A folder build started from anywhere else (a download folder) copies itself to Program Files and carries on from
    /// there: true when the installed copy was started and this one should exit. Why: a folder build loads its DLLs as
    /// it needs them, all session long; from a folder a normal program can write to, any of them could be swapped for
    /// another after the administrator prompt. From Program Files nothing can. (The single exe had no loose DLLs.)
    /// When the copy can't be made, this copy just runs where it is, as before.
    /// An old download never takes over from a newer version that is installed: that one is started instead.
    /// </summary>
    public static bool ContinueFromProgramFiles(string[] args)
    {
        if (!IsFolderBuild || RunningInstalled) return false;
        var mine = WyvernCenter.Core.Update.UpdateRelease.ParseVersion(AppController.Version);
        if (WyvernCenter.Core.Update.UpdateInstaller.NewerExe(InstallDir, mine) is { } newer)
            try { StartCopy(newer, args); return true; }
            catch (System.ComponentModel.Win32Exception) { } // Windows won't start it: this version will do
        try
        {
            StartCopy(Path.Combine(InstallFolder(), WyvernCenter.Core.Update.AppManifest.ExeName), args);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static void StartCopy(string exe, IEnumerable<string> args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var a in args) psi.ArgumentList.Add(a);
        WyvernCenter.Core.Update.UpdateInstaller.ScrubRuntimeSettings(psi);
        System.Diagnostics.Process.Start(psi)?.Dispose();
    }

    /// <summary>This installed version has never been up and running (see <see cref="WyvernCenter.Core.Update.UpdateInstaller.NotStartedName"/>).</summary>
    public static bool RunningUnproven => RunningInstalled && WyvernCenter.Core.Update.UpdateInstaller.IsNotStarted(RunningDir);

    /// <summary>Up and running: from now on the launcher starts this version. Throws when the mark can't be removed.</summary>
    public static void MarkStarted()
    {
        if (RunningUnproven) WyvernCenter.Core.Update.UpdateInstaller.MarkStarted(RunningDir);
    }

    /// <summary>
    /// This version can't start: goes back to one that has run before. It waits for this copy to exit. False when there
    /// is no other version, or it can't be started either.
    /// </summary>
    public static bool StartOtherVersion()
    {
        if (WyvernCenter.Core.Update.UpdateInstaller.OtherExe(InstallDir, RunningDir) is not { } exe) return false;
        try { StartCopy(exe, new[] { Program.RestartedArg }); return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>A file this version needs that isn't there (an antivirus may have taken it), or null.</summary>
    public static string? MissingFile() => IsFolderBuild
        ? WyvernCenter.Core.Update.AppManifest.Parse(System.Text.Encoding.UTF8.GetString(startupManifest!))
            .Select(e => e.Path).FirstOrDefault(p => !File.Exists(WyvernCenter.Core.Update.AppManifest.Under(RunningDir, p)))
        : null;

    /// <summary>
    /// Copies this build into Program Files and returns the installed exe. A folder build goes to its own version folder
    /// (app-x.y.z), exactly the files its file list names, each checked against it; the old single exe is copied as
    /// before. Dev builds are refused: their folder is user-writable and full of unlisted DLLs, which an elevated logon
    /// task must never load.
    /// </summary>
    public static string Install()
    {
        if (RunningInstalled) return StartPath;
        if (IsFolderBuild)
        {
            var dir = InstallFolder();
            WyvernCenter.Core.Update.UpdateInstaller.MarkStarted(dir); // the very same files are running now
            // The startup task gets the launcher's fixed path (it starts the newest version), so updates never move it.
            return WyvernCenter.Core.Update.UpdateInstaller.InstallLauncher(InstallDir, dir)
                   ?? Path.Combine(dir, WyvernCenter.Core.Update.AppManifest.ExeName);
        }
        var name = Path.GetFileName(Environment.ProcessPath!);
        var target = Path.Combine(InstallDir, name);
        if (!IsSingleFile)
            throw new InvalidOperationException("This is a development build. Run publish.ps1 and start dist\\WyvernCenter\\WyvernCenter.exe to install for startup.");
        Directory.CreateDirectory(InstallDir);
        File.Copy(Environment.ProcessPath!, target, overwrite: true);
        // The runtime's few native companions that can't live inside the bundle; an explicit list, never a wildcard.
        var source = Path.GetDirectoryName(Environment.ProcessPath!)!;
        foreach (var dll in NativeCompanions)
        {
            var from = Path.Combine(source, dll);
            if (File.Exists(from)) File.Copy(from, Path.Combine(InstallDir, dll), overwrite: true);
        }
        return target;
    }
}
