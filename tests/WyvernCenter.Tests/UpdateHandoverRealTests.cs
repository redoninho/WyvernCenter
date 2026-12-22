using System.Diagnostics;
using WyvernCenter.Core.Update;
using WyvernCenter.Launcher;

namespace WyvernCenter.Tests;

/// <summary>An update with real processes: a copy of cmd.exe stands in for Wyvern, everything in a temp folder.</summary>
public sealed class UpdateHandoverRealTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "wyvern-handover-" + Guid.NewGuid().ToString("N"));
    private readonly List<Process> started = new();
    private string Install => Path.Combine(dir, "install");
    private string Launcher => Path.Combine(Install, "WyvernCenter.exe");

    public UpdateHandoverRealTests() => Directory.CreateDirectory(Install);

    public void Dispose()
    {
        foreach (var p in started) { try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } catch { } p.Dispose(); }
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private static void Stub(string exe)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), exe);
    }

    private string Version(string version, string root)
    {
        var d = Path.Combine(root, "app-" + version);
        Stub(Path.Combine(d, "WyvernCenter.exe"));
        Stub(Path.Combine(d, "launcher", "WyvernCenter.exe"));
        File.AppendAllText(Path.Combine(d, "launcher", "WyvernCenter.exe"), version); // each version's launcher differs
        File.WriteAllText(Path.Combine(d, "WyvernCenter.manifest"), version);
        return d;
    }

    private Process Run(string exe, string command)
    {
        var p = Process.Start(new ProcessStartInfo(exe, "/d /c " + command) { UseShellExecute = false, CreateNoWindow = true })!;
        started.Add(p);
        return p;
    }

    private const string StayUp = "ping -n 120 127.0.0.1 >nul";
    private static string Signal(string name) =>
        $"powershell -NoProfile -Command \"[void][Threading.EventWaitHandle]::OpenExisting('{name}').Set()\" & {StayUp}";

    [Fact]
    public void The_new_copy_takes_over_once_it_signals_and_the_running_launcher_is_replaced()
    {
        var old = Version("0.6.2", Install);
        Assert.Equal(Launcher, UpdateInstaller.InstallLauncher(Install, old));
        Run(Launcher, StayUp); // in use: Windows won't overwrite it
        Run(Path.Combine(old, "WyvernCenter.exe"), StayUp);

        var exe = UpdateInstaller.Place(Version("0.6.3", Path.Combine(dir, "staging")), Install, new Version(0, 6, 3), old);
        var fresh = Path.GetDirectoryName(exe)!;
        var name = UpdateHandover.NewName();
        using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        Assert.Equal(UpdateHandover.Outcome.Started, UpdateHandover.Wait(signal, Run(exe, Signal(name)), TimeSpan.FromSeconds(60)));
        Assert.Equal(Path.Combine(old, "WyvernCenter.exe"), LauncherPick.NewestExe(Install)); // not up and running yet

        UpdateInstaller.MarkStarted(fresh);
        Assert.Equal(Launcher, UpdateInstaller.InstallLauncher(Install, fresh));
        Assert.Equal(AppManifest.FileSha(UpdateInstaller.LauncherIn(fresh)), AppManifest.FileSha(Launcher));
        started[1].Kill(entireProcessTree: true); // the old copy quits
        started[1].WaitForExit();
        UpdateInstaller.CleanUp(Install, Path.Combine(dir, "staging"), fresh);
        Assert.False(File.Exists(Path.Combine(old, "WyvernCenter.manifest")));
        Assert.Equal(exe, LauncherPick.NewestExe(Install));
    }

    [Fact]
    public void A_new_copy_that_falls_over_or_stays_silent_is_removed_and_the_old_one_stays()
    {
        var old = Version("0.6.2", Install);
        foreach (var (command, expected) in new[] { ("exit 3", UpdateHandover.Outcome.Exited), (StayUp, UpdateHandover.Outcome.TimedOut) })
        {
            var exe = UpdateInstaller.Place(Version("0.6.3", Path.Combine(dir, "staging")), Install, new Version(0, 6, 3), old);
            using var signal = new EventWaitHandle(false, EventResetMode.ManualReset, UpdateHandover.NewName());
            var p = Run(exe, command);
            Assert.Equal(expected, UpdateHandover.Wait(signal, p, TimeSpan.FromSeconds(3)));
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            p.WaitForExit();
            UpdateInstaller.Remove(exe);
            Assert.False(Directory.Exists(Path.GetDirectoryName(exe)));
            Assert.Equal(Path.Combine(old, "WyvernCenter.exe"), LauncherPick.NewestExe(Install));
        }
    }

    [Fact]
    public void An_older_launcher_stays_when_the_new_one_cannot_take_its_place()
    {
        UpdateInstaller.InstallLauncher(Install, Version("0.6.1", Install));
        var fresh = Version("0.6.2", Install);
        using (new FileStream(UpdateInstaller.LauncherIn(fresh), FileMode.Open, FileAccess.Read, FileShare.None)) // an antivirus holds it
            Assert.ThrowsAny<IOException>(() => UpdateInstaller.InstallLauncher(Install, fresh));
        UpdateInstaller.CleanUp(Install, Path.Combine(dir, "staging"), fresh, launcherInPlace: false);
        Assert.True(File.Exists(Launcher)); // the startup task and the Start menu start this
    }

    [Fact]
    public void A_version_started_by_an_older_updater_can_go_back_too()
    {
        var old = Version("0.6.1", Install);
        var fresh = Version("0.6.2", Install); // placed by 0.6.1: no mark
        UpdateInstaller.MarkIfFromOlderUpdater(fresh, new[] { "--tray" });
        UpdateInstaller.MarkIfFromOlderUpdater(fresh, new[] { "--after-update", UpdateHandover.ArgPrefix + UpdateHandover.NewName() });
        UpdateInstaller.MarkIfFromOlderUpdater(Install, new[] { "--after-update" }); // the old single exe's place
        Assert.False(UpdateInstaller.IsNotStarted(fresh) || UpdateInstaller.IsNotStarted(Install));

        UpdateInstaller.MarkIfFromOlderUpdater(fresh, new[] { "--after-update" });
        Assert.True(UpdateInstaller.IsNotStarted(fresh));
        Assert.Equal(Path.Combine(old, "WyvernCenter.exe"), UpdateInstaller.OtherExe(Install, fresh));
        Assert.Equal(Path.Combine(old, "WyvernCenter.exe"), LauncherPick.NewestExe(Install));
    }
}
