namespace WyvernCenter.Core.Update;

/// <summary>
/// The version folders in Program Files. A version that hasn't been up and running yet carries a mark file; until the
/// mark is gone, the launcher and an old download prefer any other version, so one that can't start is never the only
/// thing Windows tries.
/// </summary>
public static partial class UpdateInstaller
{
    /// <summary>The launcher looks for this name too (LauncherPick.NotStartedName).</summary>
    public const string NotStartedName = "not-started-yet";

    public static void MarkNotStarted(string versionDir) => File.WriteAllText(Path.Combine(versionDir, NotStartedName), "");

    public static bool IsNotStarted(string versionDir) => File.Exists(Path.Combine(versionDir, NotStartedName));

    /// <summary>Called by a version once it is up and running.</summary>
    public static void MarkStarted(string versionDir) => File.Delete(Path.Combine(versionDir, NotStartedName));

    /// <summary>
    /// Updaters up to 0.6.1 leave no mark and quit without waiting for a signal: a version they start marks itself, so
    /// one that then can't start goes back to the version before, like after a later update.
    /// </summary>
    public static void MarkIfFromOlderUpdater(string versionDir, IReadOnlyCollection<string> args)
    {
        if (args.Contains("--after-update") && UpdateHandover.NameFrom(args) is null && IsVersionFolder(Path.GetFileName(versionDir)))
            MarkNotStarted(versionDir);
    }

    /// <summary>
    /// The launcher (any version of it) is at its fixed place. It is a couple of MB; a far bigger file there is still the
    /// pre-0.6 single exe (~147 MB), which must never be taken for it.
    /// </summary>
    public static bool HasLauncher(string installDir)
    {
        try { return new FileInfo(LauncherPath(installDir)) is { Exists: true, Length: < 20 * 1024 * 1024 }; }
        catch (IOException) { return false; }
    }

    /// <summary>Whole versions that have run before (never links), newest first.</summary>
    public static IReadOnlyList<(Version Version, string Dir)> Started(string installDir)
    {
        var found = new List<(Version Version, string Dir)>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(installDir))
            {
                var info = new DirectoryInfo(dir);
                if (FolderVersion(info.Name) is not { } v || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (File.Exists(Path.Combine(dir, AppManifest.ExeName)) && File.Exists(Path.Combine(dir, AppManifest.FileName)) && !IsNotStarted(dir))
                    found.Add((v, dir));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found.OrderByDescending(f => f.Version).ToList();
    }

    /// <summary>The exe of the newest installed version above <paramref name="mine"/>: what an old download starts instead of itself.</summary>
    public static string? NewerExe(string installDir, Version mine) =>
        Started(installDir) is [var (v, dir), ..] && v > mine ? Path.Combine(dir, AppManifest.ExeName) : null;

    /// <summary>The exe to go back to when the version in <paramref name="runningDir"/> can't start.</summary>
    public static string? OtherExe(string installDir, string runningDir) =>
        Started(installDir).Where(s => !SameDir(s.Dir, runningDir)).Select(s => Path.Combine(s.Dir, AppManifest.ExeName)).FirstOrDefault();

    /// <summary>A copy of the launcher on its way to its fixed place.</summary>
    public const string LauncherTempName = "WyvernCenter.new.exe";

    /// <summary>
    /// Copies <paramref name="source"/> next to <paramref name="target"/>, makes sure it's really on the disk, then swaps
    /// it in with one rename: a power cut leaves the old file or the new one, never half of one.
    /// </summary>
    private static void SwapIn(string source, string target, string old)
    {
        var temp = Path.Combine(Path.GetDirectoryName(target)!, LauncherTempName);
        using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var to = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            from.CopyTo(to);
            to.Flush(flushToDisk: true);
        }
        if (AppManifest.FileSha(temp) != AppManifest.FileSha(source)) throw new IOException("The launcher didn't copy properly.");
        try { File.Move(temp, target, overwrite: true); }
        catch (Exception ex) when (File.Exists(target) && ex is IOException or UnauthorizedAccessException)
        {
            // It's running (Windows won't replace it then, but it may be renamed): aside with it, and straight back if
            // the new one can't take its place.
            if (File.Exists(old)) File.Delete(old);
            File.Move(target, old);
            try { File.Move(temp, target); }
            catch { if (!File.Exists(target)) File.Move(old, target); throw; }
        }
    }
}
