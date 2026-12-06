using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace WyvernCenter.Core.Update;

/// <summary>
/// Asks GitHub for the latest release and downloads it. Only Wyvern Center's version goes out (in the User-Agent GitHub
/// requires); nothing about the laptop or the user. A download is used only if the zip and the exe inside it both match the
/// release's SHA-256 checksum, the maintainer's signature covers this tag and the zip's file list, every file matches that
/// list (<see cref="AppManifest"/>), and the exe carries the release's version.
/// </summary>
public sealed class UpdateDownloader : IDisposable
{
    /// <summary>Generous cap on the zip and on what it unpacks to (the folder is ~150 MB).</summary>
    public const long MaxBytes = 400L * 1024 * 1024;
    private const int MaxSmallBytes = 1024 * 1024;

    private readonly HttpClient http;
    private readonly IReadOnlyList<System.Security.Cryptography.ECParameters> keys;

    /// <param name="keys">Release signing keys (tests only; the app uses <see cref="UpdateSignature.ReleaseKeys"/>).</param>
    public UpdateDownloader(string currentVersion, HttpMessageHandler? handler = null, IReadOnlyList<System.Security.Cryptography.ECParameters>? keys = null)
    {
        this.keys = keys ?? UpdateSignature.ReleaseKeys;
        // Redirects to GitHub's file host are followed (never https → http); every call has its own deadline.
        http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = Timeout.InfiniteTimeSpan;
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("WyvernCenter", currentVersion));
    }

    /// <summary>The latest published release. Throws when GitHub can't be reached or answers with something unusable.</summary>
    public async Task<ReleaseInfo> LatestAsync(CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, UpdateRelease.LatestApi);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        var text = await SmallTextAsync(req, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return UpdateRelease.Parse(text) ?? throw new InvalidDataException("No update ready yet: the newest release isn't signed yet (or is incomplete).");
    }

    /// <summary>
    /// Downloads and checks <paramref name="release"/> and unpacks it into a new folder inside <paramref name="stagingDir"/>
    /// (which must be admin-only for the elevated app); returns that folder. Used only if: the zip matches its published
    /// checksum; its file list (WyvernCenter.manifest) carries the maintainer's signature for this tag; the zip holds exactly
    /// the listed files, each matching its listed SHA-256, at safe paths; and the exe carries the release's version.
    /// Throws on any mismatch and leaves nothing behind.
    /// </summary>
    public async Task<string> DownloadAsync(ReleaseInfo release, string stagingDir, IProgress<int>? progress, CancellationToken ct)
    {
        var zipSha = UpdateRelease.ParseSha256(await SmallTextAsync(Get(release.ZipShaUrl), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false), release.ZipName)
            ?? throw new InvalidDataException("The release's zip checksum file is unreadable.");
        var signature = await SmallTextAsync(Get(release.SigUrl), TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);

        Directory.CreateDirectory(stagingDir);
        var zipPath = Path.Combine(stagingDir, release.ZipName);
        var folder = Path.Combine(stagingDir, UpdateInstaller.FolderName(release.Version));
        if (File.Exists(zipPath)) File.Delete(zipPath);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        try
        {
            string zipHash;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TimeSpan.FromMinutes(15));
                using var resp = await http.SendAsync(Get(release.ZipUrl), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                var length = resp.Content.Headers.ContentLength;
                if (length > MaxBytes) throw new InvalidDataException("The download is far bigger than a Wyvern Center release.");
                await using var source = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                await using var target = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                zipHash = await CopyHashedAsync(source, target, length, progress, cts.Token).ConfigureAwait(false);
            }
            if (zipHash != zipSha) throw new InvalidDataException("The downloaded zip doesn't match the release's checksum.");

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                // The file list first: it must be signed for this tag before anything else in the zip is looked at.
                var manifestEntry = zip.GetEntry(AppManifest.FileName) ?? throw new InvalidDataException("The zip has no file list.");
                if (manifestEntry.Length > MaxSmallBytes) throw new InvalidDataException("The file list is unexpectedly large.");
                byte[] manifestBytes;
                await using (var ms = manifestEntry.Open())
                {
                    // The size the zip claims isn't trusted: stop reading at the limit.
                    var buffer = new MemoryStream();
                    var chunk = new byte[16384];
                    int n;
                    while ((n = await ms.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + n > MaxSmallBytes) throw new InvalidDataException("The file list is unexpectedly large.");
                        buffer.Write(chunk, 0, n);
                    }
                    manifestBytes = buffer.ToArray();
                }
                if (!UpdateSignature.VerifyFolder(release.Tag, AppManifest.TextSha(manifestBytes), signature, keys))
                    throw new InvalidDataException("The release isn't signed by Wyvern Center's maintainer; not installing it.");
                var entries = AppManifest.Parse(System.Text.Encoding.UTF8.GetString(manifestBytes));
                var listed = entries.ToDictionary(e => e.Path, StringComparer.Ordinal);

                // Exactly the listed files: each once (names compared ignoring case, as Windows does), one file list,
                // nothing extra, nothing missing. Counting alone isn't enough: a duplicate could stand in for a missing file.
                var files = zip.Entries.Where(e => !(e.FullName.EndsWith('/') && e.Length == 0)).ToList();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in files)
                    if (!names.Add(e.FullName)) throw new InvalidDataException($"The zip holds {e.FullName} twice.");
                if (files.Count != entries.Count + 1) throw new InvalidDataException("The zip doesn't hold exactly the files its list names.");
                var written = new HashSet<string>(StringComparer.Ordinal);
                long total = 0;
                Directory.CreateDirectory(folder);
                foreach (var entry in files)
                {
                    if (entry.FullName == AppManifest.FileName) continue;
                    if (!listed.TryGetValue(entry.FullName, out var expected))
                        throw new InvalidDataException($"The zip holds a file its list doesn't name: {entry.FullName}");
                    written.Add(entry.FullName);
                    total += entry.Length;
                    if (entry.Length > MaxBytes || total > MaxBytes) throw new InvalidDataException("The release unpacks far bigger than expected.");
                    var dest = AppManifest.Under(folder, entry.FullName);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    await using var source = entry.Open();
                    await using var target = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    if (await CopyHashedAsync(source, target, null, null, ct).ConfigureAwait(false) != expected.Sha256)
                        throw new InvalidDataException($"{entry.FullName} doesn't match the release's file list.");
                }
                if (!written.SetEquals(listed.Keys)) throw new InvalidDataException("The zip is missing files its list names.");
                File.WriteAllBytes(Path.Combine(folder, AppManifest.FileName), manifestBytes);
            }

            var exePath = Path.Combine(folder, AppManifest.ExeName);
            var info = FileVersionInfo.GetVersionInfo(exePath);
            if (info.FileMajorPart != release.Version.Major || info.FileMinorPart != release.Version.Minor || info.FileBuildPart != release.Version.Build)
                throw new InvalidDataException($"The downloaded exe is version {info.FileVersion}, not {release.Version}.");
            return folder;
        }
        catch
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch { }
            throw;
        }
        finally
        {
            try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
        }
    }

    private static HttpRequestMessage Get(string url) => new(HttpMethod.Get, url);

    private async Task<string> SmallTextAsync(HttpRequestMessage req, TimeSpan timeout, CancellationToken ct)
    {
        using (req)
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(timeout);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var s = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int n;
            while ((n = await s.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + n > MaxSmallBytes) throw new InvalidDataException("GitHub's answer was unexpectedly large.");
                buffer.Write(chunk, 0, n);
            }
            return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
    }

    /// <summary>Copies at most <see cref="MaxBytes"/>, returning the lower-case SHA-256 of what was copied.</summary>
    private static async Task<string> CopyHashedAsync(Stream source, Stream target, long? length, IProgress<int>? progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        var lastPercent = -1;
        int n;
        while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += n;
            if (total > MaxBytes) throw new InvalidDataException("The download is far bigger than a Wyvern Center release.");
            hash.AppendData(buffer, 0, n);
            await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            if (length is > 0 && progress is not null)
            {
                var percent = (int)(total * 100 / length.Value);
                if (percent != lastPercent) progress.Report(lastPercent = percent);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public void Dispose() => http.Dispose();
}

/// <summary>
/// Puts verified versions in place. Each version gets its own folder, %ProgramFiles%\Wyvern Center\app-x.y.z: Windows
/// won't let a running app's DLLs be replaced, so a new version goes next to the running one, and the older folders
/// (and the pre-0.6 single exe) are removed by the next start.
/// </summary>
public static partial class UpdateInstaller
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^app-[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}\z")]
    private static partial System.Text.RegularExpressions.Regex FolderPattern();

    public static string FolderName(Version v) => $"app-{v.Major}.{v.Minor}.{v.Build}";

    public static bool IsVersionFolder(string name) => FolderPattern().IsMatch(name);

    /// <summary>The version in a folder name of the form app-x.y.z, or null.</summary>
    public static Version? FolderVersion(string name)
    {
        if (!IsVersionFolder(name)) return null;
        var p = name[4..].Split('.');
        return new Version(int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]));
    }

    /// <summary>
    /// True when a whole copy of a higher version than <paramref name="runningDir"/>'s sits in <paramref name="installDir"/>.
    /// An older copy that gets started (by hand, from a leftover folder) must then leave the launcher and the newer
    /// folder alone: only the newest version tidies up.
    /// </summary>
    public static bool NewerVersionInstalled(string installDir, string runningDir)
    {
        if (FolderVersion(Path.GetFileName(runningDir.TrimEnd(Path.DirectorySeparatorChar))) is not { } mine) return false;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(installDir))
            {
                var info = new DirectoryInfo(dir);
                if (FolderVersion(info.Name) is not { } v || v <= mine || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (File.Exists(Path.Combine(dir, AppManifest.ExeName)) && File.Exists(Path.Combine(dir, AppManifest.FileName))) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>
    /// Removes the user's .NET runtime settings (profiler DLLs, start-up hooks and the like: COR_*, CORECLR_*, DOTNET_*,
    /// COMPlus_*) from a process this elevated app is about to start, so the copy it starts can't be made to load a DLL a
    /// non-admin program chose. The launcher does the same for the copy started at logon.
    /// </summary>
    public static void ScrubRuntimeSettings(System.Diagnostics.ProcessStartInfo psi)
    {
        foreach (var key in psi.Environment.Keys.ToList())
            if (key.StartsWith("COR_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase))
                psi.Environment.Remove(key);
    }

    /// <summary>The runtime DLLs the single-exe versions (before 0.6) kept next to their exe, and a replaced exe.</summary>
    public static readonly string[] LegacyFiles =
    {
        OldName, "D3DCompiler_47_cor3.dll", "PenImc_cor3.dll", "PresentationNative_cor3.dll", "vcruntime140_cor3.dll", "wpfgfx_cor3.dll",
    };

    public const string OldName = "WyvernCenter.old.exe";

    /// <summary>Where a version folder carries the launcher (listed in its file list, so it is signed like the rest).</summary>
    public static string LauncherIn(string versionDir) => Path.Combine(versionDir, "launcher", AppManifest.ExeName);

    /// <summary>The launcher's fixed place: the install folder's own WyvernCenter.exe.</summary>
    public static string LauncherPath(string installDir) => Path.Combine(installDir, AppManifest.ExeName);

    /// <summary>
    /// Puts this version's launcher at <paramref name="installDir"/>\WyvernCenter.exe, the one path that never changes
    /// (the startup task, pins and shortcuts point at it; it starts the newest version folder). Whatever is there (the
    /// pre-0.6 single exe, perhaps still running, or an older launcher) is renamed aside, which Windows allows even for
    /// a running exe, and removed by <see cref="CleanUp"/>. Returns the launcher's path, or null when this version has none.
    /// </summary>
    public static string? InstallLauncher(string installDir, string versionDir)
    {
        var source = LauncherIn(versionDir);
        if (!File.Exists(source)) return null;
        var target = LauncherPath(installDir);
        if (File.Exists(target))
        {
            if (AppManifest.FileSha(target) == AppManifest.FileSha(source)) return target;
            var old = Path.Combine(installDir, OldName);
            if (File.Exists(old)) File.Delete(old);
            File.Move(target, old);
            try { File.Copy(source, target); }
            catch { if (!File.Exists(target)) File.Move(old, target); throw; }
            return target;
        }
        File.Copy(source, target);
        return target;
    }

    /// <summary>
    /// Moves the verified folder <paramref name="staged"/> to <paramref name="installDir"/>\app-x.y.z and returns the exe
    /// there. A leftover folder of that version from a failed attempt is replaced, unless it's the one running.
    /// </summary>
    public static string Place(string staged, string installDir, Version version, string? runningDir)
    {
        var target = Path.Combine(installDir, FolderName(version));
        if (Directory.Exists(target))
        {
            if (runningDir is not null && SameDir(target, runningDir)) throw new IOException("That version is the one running.");
            Directory.Delete(target, recursive: true);
        }
        Directory.Move(staged, target);
        return Path.Combine(target, AppManifest.ExeName);
    }

    /// <summary>Removes a placed version again (its new exe couldn't be started).</summary>
    public static void Remove(string exePath)
    {
        var dir = Path.GetDirectoryName(exePath)!;
        if (IsVersionFolder(Path.GetFileName(dir)) && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    /// <summary>
    /// Removes what earlier versions and updates left behind: the download folder and, when this copy runs from a
    /// version folder, the OLDER version folders and the old single exe with its DLLs. Never touches anything else (the
    /// data folder stays), and never a newer version's folder. Never throws.
    /// </summary>
    /// <param name="launcherInPlace">True when the install folder's WyvernCenter.exe is the launcher (kept); false when
    /// it is still the pre-0.6 single exe (removed, so an old version can't be started by mistake).</param>
    public static void CleanUp(string installDir, string stagingDir, string? runningDir, bool launcherInPlace = true)
    {
        try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
        if (runningDir is null || FolderVersion(Path.GetFileName(runningDir.TrimEnd(Path.DirectorySeparatorChar))) is not { } mine) return;
        if (NewerVersionInstalled(installDir, runningDir)) return; // an older copy was started: it tidies nothing
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(installDir))
            {
                var info = new DirectoryInfo(dir);
                if (FolderVersion(info.Name) is not { } v || v >= mine || SameDir(dir, runningDir) || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                try { info.Delete(recursive: true); } catch { }
            }
        }
        catch { }
        foreach (var name in launcherInPlace ? LegacyFiles : LegacyFiles.Append(AppManifest.ExeName))
            try { var f = Path.Combine(installDir, name); if (File.Exists(f)) File.Delete(f); } catch { }
    }

    private static bool SameDir(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
}
