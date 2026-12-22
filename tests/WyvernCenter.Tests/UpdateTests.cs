using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using WyvernCenter.Core.Update;

namespace WyvernCenter.Tests;

public class UpdateReleaseTests
{
    private const string Prefix = UpdateRelease.DownloadPrefix;

    /// <summary>A release as the workflow publishes it: the folder zip (what 0.6+ uses) and the old single-exe zip.</summary>
    internal static string ReleaseJson(string tag = "v0.5.4", bool draft = false, bool prerelease = false, string? zipUrl = null,
        bool withZipSha = true, bool withSig = true, bool withFolder = true)
    {
        var v = tag.TrimStart('v');
        var assets = new List<string>
        {
            Asset($"WyvernCenter-{v}.zip", $"{Prefix}{tag}/WyvernCenter-{v}.zip"),
            Asset($"WyvernCenter-{v}.zip.sha256", $"{Prefix}{tag}/WyvernCenter-{v}.zip.sha256"),
            Asset("WyvernCenter.exe.sha256", $"{Prefix}{tag}/WyvernCenter.exe.sha256"),
            Asset("WyvernCenter.exe.sig", $"{Prefix}{tag}/WyvernCenter.exe.sig"),
        };
        if (withFolder) assets.Add(Asset($"WyvernCenter-{v}-folder.zip", zipUrl ?? $"{Prefix}{tag}/WyvernCenter-{v}-folder.zip"));
        if (withZipSha) assets.Add(Asset($"WyvernCenter-{v}-folder.zip.sha256", $"{Prefix}{tag}/WyvernCenter-{v}-folder.zip.sha256"));
        if (withSig) assets.Add(Asset("WyvernCenter.manifest.sig", $"{Prefix}{tag}/WyvernCenter.manifest.sig"));
        return $$"""{"tag_name":"{{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},"assets":[{{string.Join(",", assets)}}]}""";

        static string Asset(string name, string url) => $$"""{"name":"{{name}}","browser_download_url":"{{url}}"}""";
    }

    [Fact]
    public void Parses_a_normal_release()
    {
        var r = UpdateRelease.Parse(ReleaseJson())!;
        Assert.Equal(new Version(0, 5, 4), r.Version);
        Assert.Equal("WyvernCenter-0.5.4-folder.zip", r.ZipName);
        Assert.Equal(Prefix + "v0.5.4/WyvernCenter-0.5.4-folder.zip", r.ZipUrl);
        Assert.Equal(Prefix + "v0.5.4/WyvernCenter.manifest.sig", r.SigUrl);
    }

    [Theory]
    [InlineData("0.5.4")]
    [InlineData("v0.5")]
    [InlineData("v0.5.4-beta")]
    [InlineData("v0.5.4/../x")]
    public void Ignores_unusual_tags(string tag) => Assert.Null(UpdateRelease.Parse(ReleaseJson(tag)));

    [Fact]
    public void Ignores_drafts_and_prereleases()
    {
        Assert.Null(UpdateRelease.Parse(ReleaseJson(draft: true)));
        Assert.Null(UpdateRelease.Parse(ReleaseJson(prerelease: true)));
    }

    [Fact]
    public void Ignores_downloads_from_anywhere_else() =>
        Assert.Null(UpdateRelease.Parse(ReleaseJson(zipUrl: "https://example.com/WyvernCenter-0.5.4-folder.zip")));

    [Fact]
    public void Needs_the_folder_zip_and_its_checksum()
    {
        Assert.Null(UpdateRelease.Parse(ReleaseJson(withZipSha: false)));
        Assert.Null(UpdateRelease.Parse(ReleaseJson(withFolder: false))); // a single-exe-only (pre-0.6) release isn't offered
    }

    [Fact]
    public void Unsigned_releases_arent_offered() => Assert.Null(UpdateRelease.Parse(ReleaseJson(withSig: false)));

    [Fact]
    public void The_built_in_release_key_is_a_valid_P256_key()
    {
        using var ecdsa = ECDsa.Create(Assert.Single(UpdateSignature.ReleaseKeys));
        Assert.Equal(256, ecdsa.KeySize);
    }

    [Fact]
    public void Signature_covers_the_tag_and_the_exe()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keys = new[] { key.ExportParameters(false) };
        var hash = new string('b', 64);
        var sig = Convert.ToBase64String(key.SignData(UpdateSignature.Message("v1.2.3", hash), HashAlgorithmName.SHA256));
        Assert.True(UpdateSignature.Verify("v1.2.3", hash, sig + "\r\n", keys));
        Assert.False(UpdateSignature.Verify("v1.2.4", hash, sig, keys));                        // moved to another version
        Assert.False(UpdateSignature.Verify("v1.2.3", new string('c', 64), sig, keys));         // moved to another exe
        Assert.False(UpdateSignature.Verify("v1.2.3", hash, sig, UpdateSignature.ReleaseKeys)); // someone else's key
        Assert.False(UpdateSignature.Verify("v1.2.3", hash, "not base64!", keys));
        // A single-exe signature never passes as a folder signature (different message), and the other way round.
        Assert.False(UpdateSignature.VerifyFolder("v1.2.3", hash, sig, keys));
        var folderSig = Convert.ToBase64String(key.SignData(AppManifest.SignedMessage("v1.2.3", hash), HashAlgorithmName.SHA256));
        Assert.True(UpdateSignature.VerifyFolder("v1.2.3", hash, folderSig, keys));
        Assert.False(UpdateSignature.Verify("v1.2.3", hash, folderSig, keys));
        Assert.False(UpdateSignature.VerifyFolder("v1.2.4", hash, folderSig, keys));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"message":"API rate limit exceeded"}""")]
    public void Ignores_junk(string json) => Assert.Null(UpdateRelease.Parse(json));

    [Theory]
    [InlineData("0.5.3", true)]
    [InlineData("0.5.4", false)]
    [InlineData("0.5.10", false)]
    [InlineData("0.6.0", false)]
    [InlineData("0.4.99", true)]
    public void Compares_versions(string current, bool newer) =>
        Assert.Equal(newer, UpdateRelease.IsNewer(UpdateRelease.Parse(ReleaseJson())!, current));

    [Fact]
    public void Reads_the_workflows_checksum_files()
    {
        var hash = new string('a', 64);
        Assert.Equal(hash, UpdateRelease.ParseSha256($"﻿{hash.ToUpperInvariant()}  WyvernCenter-0.5.4.zip\r\n", "WyvernCenter-0.5.4.zip"));
        Assert.Null(UpdateRelease.ParseSha256($"{hash}  other.zip", "WyvernCenter-0.5.4.zip"));
        Assert.Null(UpdateRelease.ParseSha256($"{hash}  a.zip\n{hash}  a.zip", "a.zip"));
        Assert.Null(UpdateRelease.ParseSha256("abc  a.zip", "a.zip"));
    }
}

public class UpdateDownloaderTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "wyvern-update-test-" + Guid.NewGuid().ToString("N"));

    // A real PE file with a version resource stands in for WyvernCenter.exe: this test assembly (version 1.0.0).
    private static readonly byte[] Exe = File.ReadAllBytes(typeof(UpdateDownloaderTests).Assembly.Location);

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static byte[] Zip(params (string Name, byte[] Data)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in entries)
                using (var s = zip.CreateEntry(name).Open()) s.Write(data);
        return ms.ToArray();
    }

    private sealed class FakeGitHub(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public List<string> UserAgents { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            UserAgents.Add(request.Headers.UserAgent.ToString());
            return Task.FromResult(files.TryGetValue(request.RequestUri!.ToString(), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static readonly ECDsa TestKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly ECParameters[] TestKeys = { TestKey.ExportParameters(false) };

    private static UpdateDownloader Downloader(FakeGitHub gh) => new("0.5.3", gh, TestKeys);

    /// <summary>The files of a small folder build: the exe and two runtime files, one in a subfolder.</summary>
    private static List<(string Name, byte[] Data)> Files() => new()
    {
        ("WyvernCenter.exe", Exe),
        ("coreclr.dll", new byte[] { 1, 2, 3 }),
        ("runtimes/win/native.dll", new byte[] { 4, 5 }),
    };

    private static byte[] Manifest(IEnumerable<(string Name, byte[] Data)> files) =>
        Encoding.UTF8.GetBytes(string.Concat(files.OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => $"{Sha(f.Data)}  {f.Name}\n")));

    private static byte[] SignFolder(string tag, byte[] manifest, ECDsa? key = null) =>
        Encoding.ASCII.GetBytes(Convert.ToBase64String((key ?? TestKey).SignData(AppManifest.SignedMessage(tag, Sha(manifest)), HashAlgorithmName.SHA256)));

    /// <summary>A zip of <paramref name="files"/> plus <paramref name="manifest"/> (default: the honest list of those files).</summary>
    private static byte[] FolderZip(List<(string Name, byte[] Data)> files, byte[]? manifest = null) =>
        Zip(files.Append((AppManifest.FileName, manifest ?? Manifest(files))).ToArray());

    private static (ReleaseInfo, FakeGitHub) Release(byte[] zip, byte[] sig, string tag = "v1.0.0", string? zipSha = null)
    {
        var json = UpdateReleaseTests.ReleaseJson(tag);
        var r = UpdateRelease.Parse(json)!;
        var files = new Dictionary<string, byte[]>
        {
            [UpdateRelease.LatestApi] = Encoding.UTF8.GetBytes(json),
            [r.ZipUrl] = zip,
            [r.ZipShaUrl] = Encoding.ASCII.GetBytes($"{zipSha ?? Sha(zip)}  {r.ZipName}\r\n"),
            [r.SigUrl] = sig,
        };
        return (r, new FakeGitHub(files));
    }

    /// <summary>The honest release of <see cref="Files"/>, signed for v1.0.0.</summary>
    private static (ReleaseInfo, FakeGitHub) Honest()
    {
        var files = Files();
        return Release(FolderZip(files), SignFolder("v1.0.0", Manifest(files)));
    }

    private async Task<InvalidDataException> Refused(ReleaseInfo r, FakeGitHub gh)
    {
        using var d = Downloader(gh);
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() => d.DownloadAsync(r, dir, null, default));
        Assert.Empty(Directory.GetFileSystemEntries(dir)); // nothing left behind
        return ex;
    }

    [Fact]
    public async Task Finds_the_latest_release_and_sends_only_the_version()
    {
        var (_, gh) = Honest();
        using var d = Downloader(gh);
        var r = await d.LatestAsync(default);
        Assert.Equal(new Version(1, 0, 0), r.Version);
        Assert.Equal("WyvernCenter/0.5.3", Assert.Single(gh.UserAgents));
    }

    [Fact]
    public async Task Downloads_and_verifies_every_file()
    {
        var (r, gh) = Honest();
        using var d = Downloader(gh);
        var percents = new List<int>();
        var folder = await d.DownloadAsync(r, dir, new SyncProgress(percents.Add), default);
        Assert.Equal("app-1.0.0", Path.GetFileName(folder));
        foreach (var (name, data) in Files()) Assert.Equal(data, File.ReadAllBytes(Path.Combine(folder, name.Replace('/', '\\'))));
        Assert.True(File.Exists(Path.Combine(folder, AppManifest.FileName)));
        Assert.False(File.Exists(Path.Combine(dir, r.ZipName))); // the zip is removed
        Assert.Equal(100, percents.Last());
    }

    [Fact]
    public async Task Refuses_a_zip_that_doesnt_match_its_checksum()
    {
        var files = Files();
        var (r, gh) = Release(FolderZip(files), SignFolder("v1.0.0", Manifest(files)), zipSha: new string('0', 64));
        await Refused(r, gh);
    }

    [Fact]
    public async Task Refuses_a_file_that_doesnt_match_the_signed_list()
    {
        var files = Files();
        var manifest = Manifest(files);
        files[1] = ("coreclr.dll", new byte[] { 9, 9, 9 }); // swapped after the list was signed
        var (r, gh) = Release(FolderZip(files, manifest), SignFolder("v1.0.0", manifest));
        Assert.Contains("coreclr.dll", (await Refused(r, gh)).Message);
    }

    [Fact]
    public async Task Refuses_a_release_without_the_maintainers_signature()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var files = Files();
        var (r, gh) = Release(FolderZip(files), SignFolder("v1.0.0", Manifest(files), other));
        Assert.Contains("signed", (await Refused(r, gh)).Message);
    }

    [Fact]
    public async Task Refuses_an_old_signed_list_passed_off_as_a_new_release()
    {
        var files = Files();
        var (r, gh) = Release(FolderZip(files), SignFolder("v0.9.0", Manifest(files)));
        await Refused(r, gh);
    }

    [Fact]
    public async Task Refuses_a_single_exe_signature_for_a_folder()
    {
        var files = Files();
        var exeStyle = Encoding.ASCII.GetBytes(Convert.ToBase64String(TestKey.SignData(UpdateSignature.Message("v1.0.0", Sha(Manifest(files))), HashAlgorithmName.SHA256)));
        var (r, gh) = Release(FolderZip(files), exeStyle);
        await Refused(r, gh);
    }

    [Fact]
    public async Task Refuses_a_zip_with_a_file_the_list_doesnt_name()
    {
        var files = Files();
        var manifest = Manifest(files);
        files.Add(("payload.dll", new byte[] { 1 }));
        var (r, gh) = Release(FolderZip(files, manifest), SignFolder("v1.0.0", manifest));
        await Refused(r, gh);
    }

    [Fact]
    public async Task Refuses_a_zip_missing_a_listed_file()
    {
        var files = Files();
        var manifest = Manifest(files);
        files.RemoveAt(2);
        var (r, gh) = Release(FolderZip(files, manifest), SignFolder("v1.0.0", manifest));
        await Refused(r, gh);
    }

    [Fact]
    public async Task Refuses_a_duplicate_standing_in_for_a_missing_file()
    {
        var files = Files();
        var manifest = Manifest(files);
        files[2] = files[1]; // native.dll missing, coreclr.dll twice: the count still matches
        var (r, gh) = Release(FolderZip(files, manifest), SignFolder("v1.0.0", manifest));
        Assert.Contains("twice", (await Refused(r, gh)).Message);
    }

    [Fact]
    public async Task Refuses_a_second_file_list_standing_in_for_a_missing_file()
    {
        var files = Files();
        var manifest = Manifest(files);
        var zip = Zip(files.Take(2).Append((AppManifest.FileName, manifest)).Append(("wyverncenter.manifest", manifest)).ToArray());
        var (r, gh) = Release(zip, SignFolder("v1.0.0", manifest));
        await Refused(r, gh);
    }

    [Fact]
    public async Task Refuses_a_signed_list_with_a_path_outside_the_folder()
    {
        var files = Files();
        files.Add(("../evil.dll", new byte[] { 1 }));
        var manifest = Manifest(files);
        var (r, gh) = Release(FolderZip(files, manifest), SignFolder("v1.0.0", manifest));
        Assert.Contains("unsafe", (await Refused(r, gh)).Message);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(dir)!, "evil.dll")));
    }

    [Fact]
    public async Task Refuses_an_exe_of_another_version()
    {
        // Same files, signed for 2.0.0, but the exe is 1.0.0.
        var files = Files();
        var (r, gh) = Release(FolderZip(files), SignFolder("v2.0.0", Manifest(files)), tag: "v2.0.0");
        Assert.Contains("not 2.0.0", (await Refused(r, gh)).Message);
    }

    [Fact]
    public void Places_a_version_next_to_the_running_one_and_cleans_up_the_rest()
    {
        var install = Path.Combine(dir, "install");
        var running = Path.Combine(install, "app-0.6.0");
        var older = Path.Combine(install, "app-0.5.9");
        var data = Path.Combine(install, "data");
        foreach (var d in new[] { running, older, data }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(data, "settings.json"), "{}");
        using (var single = File.Create(Path.Combine(install, "WyvernCenter.exe"))) single.SetLength(147L * 1024 * 1024); // the old single exe
        File.WriteAllText(Path.Combine(install, "wpfgfx_cor3.dll"), "old companion");
        var staged = Path.Combine(dir, "staging", "app-0.6.1");
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(staged, "WyvernCenter.exe"), "new");

        var exe = UpdateInstaller.Place(staged, install, new Version(0, 6, 1), running);
        Assert.Equal(Path.Combine(install, "app-0.6.1", "WyvernCenter.exe"), exe);
        Assert.Equal("new", File.ReadAllText(exe));
        Assert.Throws<IOException>(() => UpdateInstaller.Place(staged, install, new Version(0, 6, 0), running)); // never over the running one

        // The new copy starts (a build without a launcher): everything else of Wyvern's goes, the data stays.
        UpdateInstaller.CleanUp(install, Path.Combine(dir, "staging"), Path.GetDirectoryName(exe), launcherInPlace: false);
        Assert.True(File.Exists(exe));
        Assert.False(Directory.Exists(running));
        Assert.False(Directory.Exists(older));
        Assert.False(File.Exists(Path.Combine(install, "WyvernCenter.exe")));
        Assert.False(File.Exists(Path.Combine(install, "wpfgfx_cor3.dll")));
        Assert.True(File.Exists(Path.Combine(data, "settings.json")));
        Assert.False(Directory.Exists(Path.Combine(dir, "staging")));
    }

    [Fact]
    public void The_launcher_takes_the_fixed_place_and_survives_clean_up()
    {
        var install = Path.Combine(dir, "install");
        var version = Path.Combine(install, "app-0.6.0");
        Directory.CreateDirectory(Path.Combine(version, "launcher"));
        File.WriteAllText(Path.Combine(version, "WyvernCenter.exe"), "app");
        File.WriteAllText(UpdateInstaller.LauncherIn(version), "launcher");
        File.WriteAllText(Path.Combine(install, "WyvernCenter.exe"), "old single exe");
        File.WriteAllText(Path.Combine(install, "wpfgfx_cor3.dll"), "old companion");

        var launcher = UpdateInstaller.InstallLauncher(install, version);
        Assert.Equal(Path.Combine(install, "WyvernCenter.exe"), launcher);
        Assert.Equal("launcher", File.ReadAllText(launcher!));
        Assert.False(File.Exists(Path.Combine(install, UpdateInstaller.LauncherTempName)));               // swapped in, nothing left over
        Assert.Equal(launcher, UpdateInstaller.InstallLauncher(install, version));                          // already there: nothing to do

        UpdateInstaller.CleanUp(install, Path.Combine(dir, "staging"), version, launcherInPlace: true);
        Assert.Equal("launcher", File.ReadAllText(launcher!));
        Assert.False(File.Exists(Path.Combine(install, UpdateInstaller.OldName)));
        Assert.False(File.Exists(Path.Combine(install, "wpfgfx_cor3.dll")));
        Assert.True(File.Exists(Path.Combine(version, "WyvernCenter.exe")));

        // A version without a launcher leaves the fixed place alone.
        var bare = Path.Combine(install, "app-0.5.9");
        Directory.CreateDirectory(bare);
        Assert.Null(UpdateInstaller.InstallLauncher(install, bare));
    }

    [Fact]
    public void The_launcher_starts_the_newest_whole_version()
    {
        var install = Path.Combine(dir, "pick");
        void Version(string name, bool exe = true, bool manifest = true)
        {
            var d = Path.Combine(install, name);
            Directory.CreateDirectory(d);
            if (exe) File.WriteAllText(Path.Combine(d, "WyvernCenter.exe"), "x");
            if (manifest) File.WriteAllText(Path.Combine(d, "WyvernCenter.manifest"), "x");
        }
        Directory.CreateDirectory(install);
        Assert.Null(WyvernCenter.Launcher.LauncherPick.NewestExe(install));
        Version("app-0.6.0");
        Version("app-0.10.0");                 // 0.10 is newer than 0.9 (numbers, not text)
        Version("app-0.9.9");
        Version("app-1.0.0", manifest: false); // half-copied: skipped
        Version("app-2.0.0", exe: false);
        Version("app-9.9.9-beta");             // not a version folder
        Version("data");
        Assert.Equal(Path.Combine(install, "app-0.10.0", "WyvernCenter.exe"), WyvernCenter.Launcher.LauncherPick.NewestExe(install));
    }

    [Theory]
    [InlineData("--tray", "--tray")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("", "\"\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"C:\dir with space\", @"""C:\dir with space\\""")]
    public void The_launcher_passes_arguments_through_intact(string arg, string quoted) =>
        Assert.Equal(quoted, WyvernCenter.Launcher.LauncherPick.Quote(arg));

    [Fact]
    public void An_older_copy_started_by_hand_leaves_the_newer_one_alone()
    {
        var install = Path.Combine(dir, "older");
        string Version(string name, bool whole = true)
        {
            var d = Path.Combine(install, name);
            Directory.CreateDirectory(Path.Combine(d, "launcher"));
            File.WriteAllText(Path.Combine(d, "WyvernCenter.exe"), name);
            File.WriteAllText(UpdateInstaller.LauncherIn(d), "launcher of " + name);
            if (whole) File.WriteAllText(Path.Combine(d, AppManifest.FileName), "x");
            return d;
        }
        var old = Version("app-0.6.0");
        var newer = Version("app-0.6.2");
        Assert.True(UpdateInstaller.NewerVersionInstalled(install, old));
        Assert.False(UpdateInstaller.NewerVersionInstalled(install, newer));
        UpdateInstaller.CleanUp(install, Path.Combine(dir, "staging"), old);   // the old copy tidies nothing
        Assert.True(Directory.Exists(newer));
        UpdateInstaller.CleanUp(install, Path.Combine(dir, "staging"), newer); // the newest removes the older
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(newer));

        // A half-copied newer folder doesn't count as "newer installed".
        var half = Version("app-0.7.0", whole: false);
        Assert.False(UpdateInstaller.NewerVersionInstalled(install, newer));
        UpdateInstaller.CleanUp(install, Path.Combine(dir, "staging"), newer);
        Assert.True(Directory.Exists(half)); // never removes a higher version's folder
    }

    [Theory]
    [InlineData("COR_PROFILER", true)]
    [InlineData("cor_enable_profiling", true)]
    [InlineData("CORECLR_PROFILER_PATH", true)]
    [InlineData("DOTNET_STARTUP_HOOKS", true)]
    [InlineData("COMPlus_gcServer", true)]
    [InlineData("PATH", false)]
    [InlineData("CORSAIR_HOME", false)]
    [InlineData("USERPROFILE", false)]
    public void Runtime_settings_are_stripped_before_starting_the_app(string name, bool stripped)
    {
        Assert.Equal(stripped, WyvernCenter.Launcher.LauncherPick.IsRuntimeSetting(name));
        var env = new Dictionary<string, string> { [name] = "x", ["KEEP"] = "y" };
        WyvernCenter.Launcher.LauncherPick.Scrub(env);
        Assert.Equal(!stripped, env.ContainsKey(name));
        Assert.True(env.ContainsKey("KEEP"));
        // The app's own restarts strip the same names.
        var psi = new System.Diagnostics.ProcessStartInfo("x");
        psi.Environment[name] = "x";
        UpdateInstaller.ScrubRuntimeSettings(psi);
        Assert.Equal(!stripped, psi.Environment.ContainsKey(name));
    }

    [Theory]
    [InlineData("app-0.6.0", true)]
    [InlineData("app-12.345.6789", true)]
    [InlineData("app-0.6", false)]
    [InlineData("app-0.6.0.1", false)]
    [InlineData("app-0.6.00000", false)]
    [InlineData("app-0.6.x", false)]
    [InlineData("app-٠.٦.٠", false)] // other scripts' digits
    [InlineData("App-0.6.0", false)]
    [InlineData("app-0.6.0\n", false)]
    public void Version_folder_names_are_exact(string name, bool ok)
    {
        Assert.Equal(ok, UpdateInstaller.IsVersionFolder(name));
        Assert.Equal(ok, UpdateInstaller.FolderVersion(name) is not null);
        Assert.Equal(ok, WyvernCenter.Launcher.LauncherPick.ParseFolder(name) is not null);
    }

    [Fact]
    public void The_old_single_exe_copy_cleans_up_nothing_but_the_download()
    {
        var install = Path.Combine(dir, "legacy");
        Directory.CreateDirectory(Path.Combine(install, "app-0.6.1"));
        File.WriteAllText(Path.Combine(install, "WyvernCenter.exe"), "running");
        UpdateInstaller.CleanUp(install, Path.Combine(dir, "staging"), install);
        Assert.True(File.Exists(Path.Combine(install, "WyvernCenter.exe")));
        Assert.True(Directory.Exists(Path.Combine(install, "app-0.6.1")));
    }

    [Fact]
    public void Removes_a_placed_version_that_couldnt_start()
    {
        var folder = Path.Combine(dir, "install", "app-0.6.1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "WyvernCenter.exe"), "new");
        UpdateInstaller.Remove(Path.Combine(folder, "WyvernCenter.exe"));
        Assert.False(Directory.Exists(folder));
    }

    /// <summary>
    /// The real publish.ps1 output, zipped the way release.yml zips it, through the real checks: only when WYVERN_DIST
    /// names a published folder (e.g. dist\WyvernCenter). Proves the PowerShell file list and the workflow's zip both
    /// pass the app's verification.
    /// </summary>
    [Fact]
    public async Task Published_folder_zipped_like_the_workflow_verifies()
    {
        if (Environment.GetEnvironmentVariable("WYVERN_DIST") is not { Length: > 0 } dist) return;
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(dist, AppManifest.ExeName));
        var tag = $"v{version.FileMajorPart}.{version.FileMinorPart}.{version.FileBuildPart}";
        Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(dir, "release.zip");
        ZipFile.CreateFromDirectory(dist, zipPath, CompressionLevel.Optimal, includeBaseDirectory: false);
        var zip = File.ReadAllBytes(zipPath);
        File.Delete(zipPath);
        var manifest = File.ReadAllBytes(Path.Combine(dist, AppManifest.FileName));
        var (r, gh) = Release(zip, SignFolder(tag, manifest), tag);
        using var d = Downloader(gh);
        var folder = await d.DownloadAsync(r, dir, null, default);
        Assert.Equal(AppManifest.Parse(Encoding.UTF8.GetString(manifest)).Count + 1, Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Length);
    }

    /// <summary>Against the real GitHub release: only when WYVERN_NET_TESTS=1.</summary>
    [Fact]
    public async Task Real_github_release_downloads_and_verifies()
    {
        if (Environment.GetEnvironmentVariable("WYVERN_NET_TESTS") != "1") return;
        using var d = new UpdateDownloader("0.0.1"); // the real release key: the latest release must be signed
        var r = await d.LatestAsync(default);
        var folder = await d.DownloadAsync(r, dir, null, default);
        Assert.True(File.Exists(Path.Combine(folder, AppManifest.ExeName)));
    }

    /// <summary>Progress&lt;T&gt; posts to the thread pool; this one reports inline so the test can read it straight away.</summary>
    private sealed class SyncProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}

public class AppManifestTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "wyvern-manifest-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("WyvernCenter.exe", true)]
    [InlineData("runtimes/win-x64/native/a.dll", true)]
    [InlineData("Microsoft.Win32.SystemEvents.dll", true)]
    [InlineData("../evil.dll", false)]
    [InlineData("a/../../evil.dll", false)]
    [InlineData("/abs.dll", false)]
    [InlineData("C:/x.dll", false)]
    [InlineData("a\\b.dll", false)]
    [InlineData("a//b.dll", false)]
    [InlineData("./a.dll", false)]
    [InlineData("trailing.", false)]
    [InlineData("", false)]
    public void Only_paths_that_stay_in_the_folder_are_safe(string path, bool safe) => Assert.Equal(safe, AppManifest.SafePath(path));

    [Fact]
    public void Builds_and_reads_back_the_list_of_a_folder()
    {
        var app = Path.Combine(dir, "app");
        Directory.CreateDirectory(Path.Combine(app, "sub"));
        File.WriteAllText(Path.Combine(app, "WyvernCenter.exe"), "exe");
        File.WriteAllText(Path.Combine(app, "b.dll"), "b");
        File.WriteAllText(Path.Combine(app, "sub", "c.dll"), "c");
        File.WriteAllText(Path.Combine(app, AppManifest.FileName), "ignored");
        var text = AppManifest.Build(app);
        var entries = AppManifest.Parse(text);
        Assert.Equal(new[] { "WyvernCenter.exe", "b.dll", "sub/c.dll" }, entries.Select(e => e.Path));
        Assert.Equal(AppManifest.FileSha(Path.Combine(app, "b.dll")), entries[1].Sha256);
    }

    [Theory]
    [InlineData("not a line\n")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000  a.dll\n")] // no exe
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000  WyvernCenter.exe\n0000000000000000000000000000000000000000000000000000000000000000  WyvernCenter.exe\n")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000  WyvernCenter.exe\n0000000000000000000000000000000000000000000000000000000000000000  WyvernCenter.manifest\n")]
    public void Refuses_odd_lists(string text) => Assert.Throws<InvalidDataException>(() => AppManifest.Parse(text));

    [Fact]
    public void Install_copies_only_listed_files_and_checks_each()
    {
        var from = Path.Combine(dir, "from");
        Directory.CreateDirectory(from);
        File.WriteAllText(Path.Combine(from, "WyvernCenter.exe"), "exe");
        File.WriteAllText(Path.Combine(from, "a.dll"), "a");
        var manifest = AppManifest.Build(from);
        File.WriteAllText(Path.Combine(from, "planted.dll"), "not listed");
        var entries = AppManifest.Parse(manifest);
        var to = Path.Combine(dir, "to");
        AppManifest.CopyVerified(from, to, entries, Encoding.UTF8.GetBytes(manifest));
        Assert.True(File.Exists(Path.Combine(to, "a.dll")));
        Assert.True(File.Exists(Path.Combine(to, AppManifest.FileName)));
        Assert.False(File.Exists(Path.Combine(to, "planted.dll")));

        File.WriteAllText(Path.Combine(from, "a.dll"), "changed");
        Assert.Throws<InvalidDataException>(() => AppManifest.CopyVerified(from, Path.Combine(dir, "to2"), entries, Encoding.UTF8.GetBytes(manifest)));
    }
}
