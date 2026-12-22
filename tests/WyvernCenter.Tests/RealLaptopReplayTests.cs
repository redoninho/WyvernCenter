using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;

namespace WyvernCenter.Tests;

/// <summary>
/// Every WMI v1 laptop a report came from, with the bytes it reported, plus every starting state MSI's code and the Linux
/// msi-ec tables allow: each built-in profile must go on without one refused write, survive the thermal failsafe, and
/// Restore must put back every byte. Add each new report here.
/// </summary>
public class RealLaptopReplayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-replay-" + Guid.NewGuid().ToString("N"));
    public RealLaptopReplayTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    public static TheoryData<string, string, string, string> Reports => new()
    {
        { "16V1EMS1.111", "00 02 00 00 00 00 00 80 80 0D 00 05 00 00 00 00 00 00 00 E2 3B", "0D 29 23 64 00 37 3C 41 46 5A 5F 23 32 3C 48 50 55 64 00", "0D 00 00 64 00 32 3C 46 52 5A 5D 00 32 3C 48 50 55 64" },
        { "16R4EMS1.102", "00 02 00 00 00 00 00 80 80 8D 00 05 00 00 00 00 00 00 00 E2 0C", "05 4D 80 64 00 37 40 49 4C 52 58 26 3C 53 69 80 96 96 00", "05 00 26 63 00 37 3D 43 49 4F 55 26 3C 53 69 80 96 96" },
        { "16Q4EMS1.110", "00 02 00 00 00 00 00 82 03 0D 80 05 00 00 00 32 00 00 00 E2 25", "0D 32 2D 64 00 37 40 46 4C 52 58 2D 32 3C 46 4B 50 50 00", "0D 30 00 5E 00 37 3D 41 47 4D 56 00 32 3C 46 50 5A 5A" },
        { "16W1EMS1.102", "00 02 00 00 00 00 00 C0 83 0D 00 05 00 00 00 00 00 00 00 E2 F7", "0D 36 30 64 00 37 40 49 4C 52 58 26 2B 30 36 3C 46 55 00", "0D 2C 00 61 00 37 3D 43 49 4F 54 00 2B 30 36 3C 46 55" },
    };

    private static int[] Bytes(string s) => s.Split(' ').Select(x => Convert.ToInt32(x, 16)).ToArray();

    private (EcController Ec, FakeScm Scm, Dictionary<(ScmClass, int), int> Before) Laptop(ModelProfile profile, int[] system, int[] cpu, int[] vga)
    {
        var scm = new FakeScm();
        var before = new Dictionary<(ScmClass, int), int>();
        foreach (var (c, values) in new[] { (ScmClass.System, system), (ScmClass.Cpu, cpu), (ScmClass.Vga, vga) })
            for (var i = 0; i < values.Length; i++) before[(c, i)] = scm[c, i] = values[i];
        return (new EcController(profile, new EcAccess(scm), new SnapshotStore(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true), scm, before);
    }

    private static void AllProfilesFailsafeAndRestore(EcController ec, FakeScm scm, Dictionary<(ScmClass, int), int> before)
    {
        // The failsafe before any profile was picked: whatever mode the laptop was in comes back (or the caller restores it).
        var failsafe = new FailsafeCooling(ec);
        Assert.All(failsafe.Engage(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(0x80, scm[ScmClass.System, 9] & 0xC0);
        if (failsafe.Release().UserFanPending) ec.RestoreSnapshot(n => n == "fanMode" || n.Contains("CurveSpeed"));
        foreach (var (k, v) in before) Assert.Equal(v, scm[k.Item1, k.Item2]);

        foreach (var id in new[] { Presets.Battery, Presets.Quiet, Presets.Balanced, Presets.Performance, Presets.Extreme })
        {
            var results = new ProfileApplier(ec, new FakeCpuPower(), new FakeOverlay()).Apply(Presets.Create(id));
            Assert.All(results, r => Assert.True(r.Ok, $"{id} {r.Setting}: {r.Message}"));
            Assert.Equal(0x80, scm[ScmClass.System, 9] & 0xC0);                            // custom curves on
            Assert.Equal(before[(ScmClass.System, 9)] & 0x0F, scm[ScmClass.System, 9] & 0x0F); // the model's own low bits kept
        }
        Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        foreach (var (k, v) in before) Assert.Equal(v, scm[k.Item1, k.Item2]);
    }

    [Theory]
    [MemberData(nameof(Reports))]
    public void EveryReportedLaptop_TakesEveryProfile_AndGoesBackExactly(string firmware, string system, string cpu, string vga)
    {
        foreach (var profile in new[] { ProfileCatalog.Resolve(firmware).Profile!, ProfileCatalog.Generic })
        {
            var (ec, scm, before) = Laptop(profile, Bytes(system), Bytes(cpu), Bytes(vga));
            AllProfilesFailsafeAndRestore(ec, scm, before);
        }
    }

    [Fact]
    public void EveryStartingStateMsiLaptopsCanBeIn_Works()
    {
        foreach (var shift in Enumerable.Range(0x80, 5).Concat(Enumerable.Range(0xC0, 5)))
            foreach (var fan in new[] { 0x0D, 0x1D, 0x4D, 0x8D, 0x0C, 0x4C, 0x8C, 0x8B, 0x1A, 0x98 })   // 0x.C: GE63 8RE, GP72 7REX; 0x.B: GF63 9RCX; 0x.A/8: GP75 9SD
            {
                var kbd = shift % 2 == 0 ? 0x03 : 0x83;
                var system = Bytes("00 02 00 00 00 00 00 C0 83 0D 00 05 00 00 00 00 00 00 00 E2 F7");
                (system[7], system[8], system[9]) = (shift, kbd, fan);
                var (ec, scm, before) = Laptop(ProfileCatalog.Generic, system,
                    Bytes("0D 36 30 64 00 37 40 49 4C 52 58 26 2B 30 36 3C 46 55 00"), Bytes("0D 2C 00 61 00 37 3D 43 49 4F 54 00 2B 30 36 3C 46 55"));
                AllProfilesFailsafeAndRestore(ec, scm, before);
                foreach (var level in new[] { 0, 3, 1, 2, 0, 3 }) Assert.True(ec.Set("kbdBacklight", level).Ok);
            }
    }

    [Fact]
    public void EveryStartingStateOfAnEleventhGenOrNewerLaptop_Works()
    {
        foreach (var shift in Enumerable.Range(0x80, 5).Concat(Enumerable.Range(0xC0, 6)))
            foreach (var fan in new[] { 0x0D, 0x1D, 0x4D, 0x8D })
            {
                var kbd = new[] { 0x03, 0x83, 0xC3, 0xE3 }[shift % 4];
                var fw = new FakeWmi2();
                (fw.Ram[0xD2], fw.Ram[0xD3], fw.Ram[0xD4], fw.Ram[0xD7]) = ((byte)shift, (byte)kbd, (byte)fan, 0x80);
                var wmi2 = WyvernCenter.Core.Wmi2.Wmi2Ec.Detect(fw)!;
                wmi2.WritesEnabled = true;
                var ec = new EcController(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), new EcAccess(new FakeScm(), wmi2),
                    new SnapshotStore(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json")), new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true);
                foreach (var id in new[] { Presets.Battery, Presets.Balanced, Presets.Extreme })
                    Assert.All(new ProfileApplier(ec, new FakeCpuPower(), new FakeOverlay()).Apply(Presets.Create(id)),
                        r => Assert.True(r.Ok, $"{shift:X2} {fan:X2} {id} {r.Setting}: {r.Message}"));
                Assert.True(ec.Set("kbdBacklight", 0).Ok);
                Assert.True(ec.Set("kbdBacklight", 2).Ok);
                Assert.True(ec.Set("chargeLimit", 80).Ok);
                Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
                Assert.Equal(new[] { shift, kbd, fan, 0x80 }, new int[] { fw.Ram[0xD2], fw.Ram[0xD3], fw.Ram[0xD4], fw.Ram[0xD7] });
            }
    }

    // Bytes that hold something else on these laptops, so Wyvern must go on refusing them (firmware, setting).
    private static readonly HashSet<(string, string)> NotThatSetting = new()
    {
        ("16J9EMS1.112", "chargeLimit"), ("1799EMS1.112", "chargeLimit"),
        ("1T91EMS1.101", "fanMode"),
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryPubliclyDumpedLaptop_CanBeControlled(bool wmi2)
    {
        var generic = ProfileCatalog.GenericFor(wmi2 ? FirmwareInterface.Wmi2 : FirmwareInterface.Scm);
        var refused = new List<string>();
        foreach (var line in (wmi2 ? PublicEcDumps.Wmi2 : PublicEcDumps.Wmi1).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ');
            var names = new[] { "shiftMode", "kbdBacklight", "fanMode", "chargeLimit" };
            for (var i = 0; i < names.Length; i++)
                foreach (var profile in new[] { generic, ProfileCatalog.Resolve(parts[0], generic.Interface).Profile! }.Distinct())
                    if (parts[i + 1] != "--" && profile.Settings.TryGetValue(names[i], out var s)
                        && s.LooksRight(Convert.ToInt32(parts[i + 1], 16)) == NotThatSetting.Contains((parts[0], names[i])))
                        refused.Add($"{line}: {names[i]} ({profile.Name})");
        }
        Assert.True(refused.Count == 0, string.Join(Environment.NewLine, refused));
    }

    [Fact]
    public void TooHotToMeasure_ControlCanStillBeSwitchedOn_WhenTheLevelWasAccepted()
    {
        var (ec, _, _) = Laptop(ProfileCatalog.Generic, Bytes("00 02 00 00 00 00 00 82 03 0D 80"), Bytes("0D 32"), Bytes("0D 30"));
        var steps = VerifyPlan.For(ec, false);
        VerifyResult Level(StepAnswer a, bool accepted) => new("modeMeasure", "", a, "", accepted);
        Assert.True(VerifyPlan.ProvesControl(steps, new[] { Level(StepAnswer.Skipped, true) }));
        Assert.False(VerifyPlan.ProvesControl(steps, new[] { Level(StepAnswer.Skipped, false) }));
        Assert.True(VerifyPlan.ProvesControl(steps, new[] { Level(StepAnswer.Yes, false) }));
        Assert.False(VerifyPlan.ProvesControl(steps, new[] { new VerifyResult("sensors", "", StepAnswer.Yes, "") })); // readings prove nothing
    }
}
