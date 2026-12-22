using System.Diagnostics;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Monitoring;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Update;
using WyvernCenter.Core.Wmi2;
using WyvernCenter.Launcher;

namespace WyvernCenter.Tests;

/// <summary>Which version starts, and when the old one may step aside. Everything in a temp folder.</summary>
public sealed class VersionHandoverTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "wyvern-pcs-" + Guid.NewGuid().ToString("N"));
    private string Install => Path.Combine(dir, "install");

    public VersionHandoverTests() => Directory.CreateDirectory(Install);
    public void Dispose() { try { Directory.Delete(dir, recursive: true); } catch { } }

    private string Version(string version, bool started = true, string? root = null)
    {
        var d = Path.Combine(root ?? Install, "app-" + version);
        Directory.CreateDirectory(Path.Combine(d, "launcher"));
        File.WriteAllText(Path.Combine(d, "WyvernCenter.exe"), version);
        File.WriteAllText(Path.Combine(d, "WyvernCenter.manifest"), version);
        File.WriteAllText(Path.Combine(d, "launcher", "WyvernCenter.exe"), "launcher " + version);
        if (!started) UpdateInstaller.MarkNotStarted(d);
        return d;
    }

    private static string Exe(string versionDir) => Path.Combine(versionDir, "WyvernCenter.exe");

    [Fact]
    public void An_old_download_starts_the_newer_installed_version()
    {
        Version("0.6.0");
        var newer = Version("0.6.3");
        Version("0.7.0", started: false); // never got going: not worth trusting
        Assert.Equal(Exe(newer), UpdateInstaller.NewerExe(Install, new Version(0, 6, 2)));
        Assert.Null(UpdateInstaller.NewerExe(Install, new Version(0, 6, 3))); // the same version is no newer one
        Assert.Null(UpdateInstaller.NewerExe(Path.Combine(dir, "nothing"), new Version(0, 6, 2)));
        File.Delete(Path.Combine(newer, "WyvernCenter.manifest")); // half-copied
        Assert.Null(UpdateInstaller.NewerExe(Install, new Version(0, 6, 2)));
    }

    [Fact]
    public void A_new_version_is_only_picked_once_it_has_run()
    {
        Assert.Equal(UpdateInstaller.NotStartedName, LauncherPick.NotStartedName);
        var old = Version("0.6.2");
        var staged = Version("0.6.3", root: Path.Combine(dir, "staging"));
        var exe = UpdateInstaller.Place(staged, Install, new Version(0, 6, 3), old);
        var fresh = Path.GetDirectoryName(exe)!;

        Assert.Equal(Exe(old), LauncherPick.NewestExe(Install));
        Assert.False(UpdateInstaller.NewerVersionInstalled(Install, old));
        Assert.Equal(Exe(old), UpdateInstaller.OtherExe(Install, fresh)); // what the new one falls back to
        Assert.Equal(new[] { Exe(old), exe }, LauncherPick.Candidates(Install));

        UpdateInstaller.MarkStarted(fresh);
        Assert.Equal(exe, LauncherPick.NewestExe(Install));
        Assert.True(UpdateInstaller.NewerVersionInstalled(Install, old));
    }

    [Fact]
    public void A_version_that_never_ran_still_starts_when_it_is_the_only_one()
    {
        var only = Version("0.6.2", started: false);
        Assert.Equal(Exe(only), LauncherPick.NewestExe(Install));
        Assert.Null(UpdateInstaller.OtherExe(Install, only));
    }

    [Fact]
    public void A_version_that_cannot_be_fully_removed_is_still_never_picked()
    {
        var bad = Version("0.6.3", started: false);
        using (new FileStream(Path.Combine(bad, "launcher", "WyvernCenter.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<Exception>(() => UpdateInstaller.Remove(Exe(bad)));
        Assert.Null(LauncherPick.NewestExe(Install));
    }

    [Fact]
    public void The_launcher_is_replaced_whole_and_a_failed_copy_keeps_the_old_one()
    {
        var version = Version("0.6.2");
        var target = Path.Combine(Install, "WyvernCenter.exe");
        File.WriteAllText(target, "old launcher");
        using (new FileStream(Path.Combine(version, "launcher", "WyvernCenter.exe"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() => UpdateInstaller.InstallLauncher(Install, version));
        Directory.CreateDirectory(Path.Combine(Install, UpdateInstaller.LauncherTempName)); // the copy can't be written
        Assert.ThrowsAny<Exception>(() => UpdateInstaller.InstallLauncher(Install, version));
        Assert.Equal("old launcher", File.ReadAllText(target));
        Directory.Delete(Path.Combine(Install, UpdateInstaller.LauncherTempName));

        // In use: it can't be overwritten, but it can be renamed aside, like a running exe.
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            Assert.Equal(target, UpdateInstaller.InstallLauncher(Install, version));
        Assert.Equal("launcher 0.6.2", File.ReadAllText(target));
        Assert.False(File.Exists(Path.Combine(Install, UpdateInstaller.LauncherTempName)));
    }

    [Fact]
    public void The_old_copy_only_steps_aside_for_one_that_signals_and_stays_up()
    {
        static Process Cmd(string command) => Process.Start(new ProcessStartInfo("cmd.exe", "/c " + command) { UseShellExecute = false, CreateNoWindow = true })!;
        using var signal = new ManualResetEvent(false);
        using (var crashed = Cmd("exit 1"))
            Assert.Equal(UpdateHandover.Outcome.Exited, UpdateHandover.Wait(signal, crashed, TimeSpan.FromSeconds(20)));
        using var alive = Cmd("ping -n 60 127.0.0.1 >nul");
        try
        {
            Assert.Equal(UpdateHandover.Outcome.TimedOut, UpdateHandover.Wait(signal, alive, TimeSpan.FromSeconds(1)));
            signal.Set();
            Assert.Equal(UpdateHandover.Outcome.Started, UpdateHandover.Wait(signal, alive, TimeSpan.FromSeconds(20)));
        }
        finally { alive.Kill(entireProcessTree: true); }
        alive.WaitForExit();
        Assert.Equal(UpdateHandover.Outcome.Exited, UpdateHandover.Wait(signal, alive, TimeSpan.FromSeconds(1))); // signalled, then fell over
    }

    [Fact]
    public void Only_our_own_signal_name_is_accepted()
    {
        var name = UpdateHandover.NewName();
        Assert.Equal(name, UpdateHandover.NameFrom(new[] { "--after-update", UpdateHandover.ArgPrefix + name }));
        Assert.Null(UpdateHandover.NameFrom(new[] { "--after-update" })); // started by 0.6.1 or older
        Assert.Null(UpdateHandover.NameFrom(new[] { UpdateHandover.ArgPrefix + @"Global\SomethingElse" }));
    }

    [Fact]
    public void The_start_menu_shortcut_points_at_the_launcher_and_leaves_an_existing_one_alone()
    {
        var launcher = Path.Combine(Install, "WyvernCenter.exe");
        File.WriteAllText(launcher, "x");
        var link = Path.Combine(dir, StartMenuShortcut.FileName);
        Assert.True(StartMenuShortcut.Create(dir, launcher));
        Assert.Equal(launcher, StartMenuShortcut.Target(link), ignoreCase: true);

        File.WriteAllText(link, "the user's own");
        Assert.False(StartMenuShortcut.Create(dir, launcher));
        Assert.Equal("the user's own", File.ReadAllText(link));
    }

    [Fact]
    public void A_second_start_says_why_the_running_copy_is_in_the_way()
    {
        Version mine = new(0, 6, 2), old = new(0, 5, 9);
        Assert.Equal(RunningCopy.Kind.Older, RunningCopy.Decide(new(old, 1), mine, 1));
        Assert.Equal(RunningCopy.Kind.OtherUser, RunningCopy.Decide(new(mine, 2), mine, 1));
        Assert.Equal(RunningCopy.Kind.Show, RunningCopy.Decide(new(mine, 1), mine, 1));
        Assert.Equal(RunningCopy.Kind.Show, RunningCopy.Decide(new(new Version(0, 7, 0), 1), mine, 1));
        Assert.Equal(RunningCopy.Kind.Show, RunningCopy.Decide(new(null, 1), mine, 1)); // unreadable: as before
        Assert.Equal(RunningCopy.Kind.Show, RunningCopy.Decide(null, mine, 1));
        Assert.Contains("0.5.9", RunningCopy.Message(RunningCopy.Kind.Older, old, mine));
    }
}

/// <summary>Windows' power mode, the screen, the CPU's range, the sleeping GPU.</summary>
public class WindowsDifferencesTests
{
    [Fact]
    public void Each_power_source_gets_its_own_original_power_mode_back()
    {
        var o = PowerModeOriginals.From(null, null);
        o.Remember(true, _ => PowerOverlay.Efficiency);
        o.Remember(true, _ => PowerOverlay.Performance); // Wyvern's own by now: not an original
        o.Remember(false, _ => PowerOverlay.Balanced);
        Assert.Equal((PowerOverlay.Efficiency, PowerOverlay.Balanced), (o.For(true), o.For(false)));

        Assert.Equal(PowerOverlay.Performance, o.AfterSwitch(false, PowerOverlay.Performance)); // a profile is in use
        o.Forget(true);                                                                       // restored on the charger...
        Assert.Null(o.AfterSwitch(true, null));
        Assert.Equal(PowerOverlay.Balanced, o.AfterSwitch(false, null));                       // ...battery still to come

        var older = PowerModeOriginals.From(null, PowerOverlay.Balanced);                      // settings from 0.6.1
        Assert.Equal((PowerOverlay.Balanced, PowerOverlay.Balanced), (older.For(true), older.For(false)));
        Assert.Same(o, PowerModeOriginals.From(o, PowerOverlay.Performance));
    }

    [Theory]
    [InlineData(new[] { 24, 30, 48, 60, 144 }, true, 48)]
    [InlineData(new[] { 40, 60, 165 }, true, 60)]
    [InlineData(new[] { 24, 30 }, true, 30)]
    [InlineData(new[] { 24, 60, 144 }, false, 144)]
    public void Auto_refresh_never_goes_under_48_Hz(int[] rates, bool onBattery, int expected) =>
        Assert.Equal(expected, DisplayRefresh.AutoRate(rates, onBattery));

    [Theory]
    [InlineData(0x80000000, true)] // "internal"
    [InlineData(11u, true)]        // eDP
    [InlineData(5u, false)]        // HDMI
    [InlineData(10u, false)]       // DisplayPort
    public void Only_a_panel_inside_the_laptop_counts(uint technology, bool inside) => Assert.Equal(inside, DisplayRefresh.IsInternal(technology));

    [Theory]
    [InlineData(3800, 5100)] // 7840HS: 5.1
    [InlineData(3200, 4500)] // 5800H: 4.4
    [InlineData(2500, 4500)]
    public void The_estimated_top_speed_is_one_a_laptop_reaches(int baseMhz, int top) =>
        Assert.Equal(top, HardwareDetect.Combine(null, baseMhz, null).CpuMaxMhz);

    [Fact]
    public void A_saved_clock_cap_survives_a_top_speed_detected_too_low()
    {
        var saved = Presets.Create(Presets.Balanced, HardwareLimits.Fallback);
        (saved.Turbo, saved.MaxClockMhz) = (Turbo.Aggressive, 4600);
        var hw = HardwareDetect.KeepSavedCaps(new HardwareLimits(2000, 3600, null), new int?[] { null, 4600, 3000 });
        var store = new ProfileStore(new List<Profile> { saved }, null, null, null, null, hw);
        Assert.Equal(4600, store.Get(Presets.Balanced).MaxClockMhz);

        var right = new HardwareLimits(2500, 4500, null);
        Assert.Same(right, HardwareDetect.KeepSavedCaps(right, new int?[] { 4400, null, 99999 }));
        Assert.Same(right, HardwareDetect.KeepSavedCaps(right, Array.Empty<int?>()));
    }

    [Fact]
    public void The_fast_cores_answer_counts() =>
        Assert.Equal((2600, 5000), HardwareDetect.Fastest(new (int, int)?[] { (1900, 3800), null, (2600, 5000), (1900, 3800) }));

    private sealed class Ec255 : IEcSensors { public EcReading Read() => new(50, 60, 255, 0); }
    private sealed class Gpu : IGpuSource { public int Asked; public GpuReading? Read() { Asked++; return new GpuReading(300, 0, 5); } }
    private sealed class None : ICpuCounters, IBatterySource, IMemorySource
    {
        CpuReading ICpuCounters.Read() => default;
        BatteryReading? IBatterySource.Read() => null;
        MemoryReading? IMemorySource.Read() => null;
    }

    [Fact]
    public void A_GPU_at_255_degrees_is_asleep_and_not_asked_anything()
    {
        var gpu = new Gpu();
        var none = new None();
        var s = new SystemMonitor(new Ec255(), none, gpu, none, none).Sample();
        Assert.Equal((0, 0), (s.GpuTemp, gpu.Asked));
        Assert.Equal(new int?[] { null, 0, 61 }, new[] { GpuTemp.FromEc(null), GpuTemp.FromEc(0), GpuTemp.FromEc(61) });
    }

    [Fact]
    public void Starting_with_Windows_is_refused_only_for_another_accounts_password()
    {
        Assert.False(SessionUser.CanStartAtSignIn("S-1-5-21-1-1001", "S-1-5-21-1-1002"));
        Assert.True(SessionUser.CanStartAtSignIn("S-1-5-21-1-1001", "S-1-5-21-1-1001"));
        Assert.True(SessionUser.CanStartAtSignIn("S-1-5-21-1-1001", null)); // unknown: never in the way
    }
}

/// <summary>Which firmware interface a laptop is driven through.</summary>
public class FirmwareDetectTests
{
    private sealed class V2 : IWmi2Transport
    {
        private readonly int major;
        private readonly string firmware;
        public V2(int major, string firmware) => (this.major, this.firmware) = (major, firmware);
        public byte[] Call(Wmi2Method method, byte[] input)
        {
            var reply = new byte[32];
            reply[0] = 1;
            if (method == Wmi2Method.GetWmi) reply[1] = (byte)major;
            else if (firmware == "") reply[0] = 0;
            else System.Text.Encoding.ASCII.GetBytes(firmware).CopyTo(reply, 2);
            return reply;
        }
    }

    private sealed class V1 : IScmTransport
    {
        private readonly string firmware;
        private readonly bool blocks;
        public V1(string firmware, bool blocks = true) => (this.firmware, this.blocks) = (firmware, blocks);
        public int Read(ScmClass c, int index) => blocks ? 0 : throw new InvalidOperationException("not present");
        public void Write(ScmClass c, int index, int value) => throw new InvalidOperationException("detection only reads");
        public IReadOnlyList<int> ReadAll(ScmClass c) => new int[6].Concat(firmware.PadRight(28, '\0').Select(ch => (int)ch)).ToArray();
    }

    private const string Name = "16R5EMS1.1020311202117:10:24";
    private static FirmwareFound Once(IWmi2Transport? v2, IScmTransport? v1, IScmTransport? guid = null) =>
        FirmwareDetect.Once(_ => v2, () => v1 ?? throw new InvalidOperationException("no classes"), () => guid, _ => { });

    [Fact]
    public void The_newer_interface_is_asked_before_the_older_one()
    {
        var both = Once(new V2(2, "17S1IMS1.114"), new V1(Name));
        Assert.Equal((FirmwareInterface.Wmi2, true), (both.Interface, both.Wmi2 is not null));
        var tooOld = Once(new V2(1, ""), new V1(Name)); // answers, but isn't v2
        Assert.Equal((FirmwareInterface.Scm, "16R5EMS1.102"), (tooOld.Interface, FirmwareId.Version(tooOld.Id)));
        var guid = new V1(Name);
        Assert.Same(guid, Once(null, null, guid).Scm); // MSI's classes missing
        Assert.Equal(ModelSupport.Supported, ProfileCatalog.Resolve(FirmwareId.Version(Once(null, new V1(Name)).Id)).Support);
    }

    [Fact]
    public void An_older_laptop_that_does_not_name_its_firmware_gets_the_generic_profile()
    {
        var found = Once(null, new V1(""));
        Assert.Equal((FirmwareDetect.ScmUnnamed, false), (found.Id, found.Reported));
        Assert.Equal(ModelSupport.Generic, ProfileCatalog.Resolve(FirmwareId.Version(found.Id), found.Interface).Support);
        Assert.Equal("", Once(null, new V1("", blocks: false)).Id);   // MSI's classes without anything behind them
        Assert.Equal("", Once(new V2(1, ""), new V1("")).Id);         // a v2 laptop that didn't answer properly
        Assert.Equal("no classes", Once(null, null).Problem);
    }

    [Fact]
    public void A_slow_start_looks_again_but_not_for_ever()
    {
        var delays = new[] { 1, 2, 3 }.Select(s => TimeSpan.FromSeconds(s)).ToList();
        (string Id, int Looks, double Waited) Run(params string[] answers)
        {
            var (looks, waited) = (0, 0.0);
            var r = FirmwareDetect.WithRetries(() => answers[Math.Min(looks++, answers.Length - 1)] switch
            {
                "nothing" => Once(null, null),
                "unnamed" => Once(null, new V1("")),
                _ => Once(null, new V1(Name)),
            }, delays, d => waited += d.TotalSeconds, _ => { });
            return (FirmwareId.Version(r.Id), looks, waited);
        }
        Assert.Equal(("16R5EMS1.102", 1, 0.0), Run("named"));
        Assert.Equal(("16R5EMS1.102", 3, 3.0), Run("nothing", "nothing", "named"));
        Assert.Equal(("", 4, 6.0), Run("nothing"));
        Assert.Equal(("16R5EMS1.102", 2, 1.0), Run("unnamed", "named"));
        Assert.Equal((FirmwareId.Version(FirmwareDetect.ScmUnnamed), 2, 1.0), Run("unnamed"));
        Assert.Equal((FirmwareId.Version(FirmwareDetect.ScmUnnamed), 2, 1.0), Run("unnamed", "nothing"));
    }
}
