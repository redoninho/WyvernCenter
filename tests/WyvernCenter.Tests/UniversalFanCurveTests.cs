using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>
/// One fan-curve rule for every MSI laptop, as MSI's own software does it: points 0-150, custom-curve mode 0x8D on
/// WMI v1 (10th gen and older) and 0x4D on WMI v2; plus the firmware's 7th speed point (used above its last
/// temperature threshold), which Wyvern keeps at the hottest point so the curve holds when the laptop is hottest.
/// </summary>
public class UniversalFanCurveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-ufc-" + Guid.NewGuid().ToString("N"));

    public UniversalFanCurveTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private static IEnumerable<ModelProfile> AllProfiles =>
        ProfileCatalog.Models.Append(ProfileCatalog.Generic).Append(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2));

    // ---- The profiles -------------------------------------------------------------------------------------

    [Fact]
    public void EveryProfile_UsesMsisRange_AndMsisCustomCurveValue()
    {
        foreach (var p in AllProfiles)
        {
            Assert.Equal(new CurveRules(0, 150, 5, 100), p.Curve);
            Assert.True(FanCurveRules.Writable(p), p.Name);
            var fan = p.Settings["fanMode"];
            Assert.True(fan.Verified && !fan.ReadOnly, p.Name);
            Assert.Equal(p.Interface == FirmwareInterface.Wmi2 ? 0x40 : 0x80, (fan.Values!["advanced"] << fan.Shift) & 0xF0); // the mode bits
            if (p.Generic || p.Interface == FirmwareInterface.Wmi2)
                Assert.Equal(p.Interface == FirmwareInterface.Wmi2 ? new[] { 0x0D } : new[] { 0x08, 0x0A, 0x0B, 0x0C, 0x0D }, fan.ExpectValues);                   // still only written over auto-like bytes
            foreach (var side in new[] { "cpu", "gpu" })
            {
                Assert.True(FanCurveRules.HasTopPoint(p, side), p.Name + " " + side);
                for (var i = 0; i <= FanCurveRules.TopPoint; i++)
                {
                    var s = p.Settings[$"{side}CurveSpeed{i}"];
                    Assert.True(s.Verified && !s.ReadOnly && s.Min == 0 && s.Max == 150, $"{p.Name} {s.Name}");
                }
                Assert.True(p.Settings[$"{side}CurveTemp6"].ReadOnly, p.Name);
            }
        }
    }

    [Fact]
    public void TheSeventhPoint_IsTheFirmwaresOwnAddress()
    {
        var gf63 = ProfileCatalog.Match("16R5EMS1.102")!;
        Assert.Equal((ScmClass.Cpu, 17), (gf63.Settings["cpuCurveSpeed6"].Class!.Value, gf63.Settings["cpuCurveSpeed6"].Index!.Value)); // EC 0x78
        Assert.Equal((ScmClass.Vga, 17), (gf63.Settings["gpuCurveSpeed6"].Class!.Value, gf63.Settings["gpuCurveSpeed6"].Index!.Value)); // EC 0x90
        Assert.Equal(10, gf63.Settings["cpuCurveTemp6"].Index);                                                                         // EC 0x6F
        var wmi2 = ProfileCatalog.GenericFor(FirmwareInterface.Wmi2);
        Assert.Equal(new Wmi2Block(Wmi2Method.GetFan, 1, 7), wmi2.Settings["cpuCurveSpeed6"].Block);
        Assert.Equal(new Wmi2Block(Wmi2Method.GetFan, 2, 7), wmi2.Settings["gpuCurveSpeed6"].Block);
        Assert.Equal(0x6F, wmi2.Settings["cpuCurveTemp6"].EcOffset);
        Assert.Equal(0x87, wmi2.Settings["gpuCurveTemp6"].EcOffset);
    }

    [Theory]
    [InlineData(1, 7, true)]
    [InlineData(2, 7, true)]
    [InlineData(1, 1, true)]
    [InlineData(1, 0, false)]   // the live fan value
    [InlineData(1, 8, false)]
    [InlineData(0, 3, false)]   // tachometers
    public void Wmi2_OnlyCurvePointsOneToSevenAreWritable(int fan, int b, bool writable) =>
        Assert.Equal(writable, new Wmi2Block(Wmi2Method.GetFan, (byte)fan, b).Writable);

    [Fact]
    public void Wmi2_WritesTheSeventhPointWithSetFan()
    {
        var fw = new FakeWmi2();
        var wmi2 = Wmi2Ec.Detect(fw)!;
        wmi2.WritesEnabled = true;
        wmi2.WriteFanCurvePoint(1, 7, 140);
        Assert.Equal(140, fw.FanBlocks[1][7]);
        Assert.Throws<ArgumentOutOfRangeException>(() => wmi2.WriteFanCurvePoint(1, 8, 140));
    }

    [Fact]
    public void Wmi3Laptops_AreReadOnly_UntilOneIsChecked()
    {
        // MSI's newest WMI library also speaks a version 3, where the fan blocks and some calls change format.
        var fw = new FakeWmi2 { Major = 3 };
        var wmi = Wmi2Ec.Detect(fw)!;
        Assert.Equal(3, wmi.Major);
        Assert.False(wmi.WritesSupported);
        wmi.WritesEnabled = true;                                         // even when switched on
        Assert.Throws<NotSupportedException>(() => wmi.WriteByte(0xD2, 0xC2));
        Assert.Throws<NotSupportedException>(() => wmi.WriteFanCurvePoint(1, 1, 50));
        Assert.DoesNotContain(fw.Calls, c => c.Method.ToString().StartsWith("Set", StringComparison.Ordinal));
        Assert.True(Wmi2Ec.Detect(new FakeWmi2())!.WritesSupported);     // version 2: as before
    }

    [Fact]
    public void Wizard_HasNoFanMeasuringSteps()
    {
        foreach (var p in AllProfiles)
        {
            var ec = new EcController(p, new EcAccess(new FakeScm(), Wmi2Ec.Detect(new FakeWmi2())), new SnapshotStore(Path.Combine(_dir, Guid.NewGuid() + ".json")),
                new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true);
            var ids = VerifyPlan.For(ec, maxCoolingAvailable: true).Select(s => s.Id).ToList();
            Assert.DoesNotContain("fanCurveCheck", ids);
            Assert.DoesNotContain("fanScale", ids);
        }
    }

    // ---- Older laptops (SCM0) -----------------------------------------------------------------------------

    /// <summary>A WMI v1 laptop's fan registers: thresholds 4-10, speeds 11-17 (MSI_CPU / MSI_VGA).</summary>
    private (EcController Ec, FakeScm Scm) Older(ModelProfile profile, bool canWrite, int[] speeds, int fanMode = 0x0D)
    {
        var scm = new FakeScm();
        scm[ScmClass.System, 7] = 0xC1;
        scm[ScmClass.System, 9] = fanMode;
        int[] temps = { 0, 55, 64, 73, 76, 82, 88 };
        for (var i = 0; i < 7; i++)
        {
            scm[ScmClass.Cpu, 4 + i] = temps[i];
            scm[ScmClass.Vga, 4 + i] = temps[i];
            scm[ScmClass.Cpu, 11 + i] = speeds[i];
            scm[ScmClass.Vga, 11 + i] = speeds[i];
        }
        var ec = new EcController(profile, new EcAccess(scm), new SnapshotStore(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite);
        return (ec, scm);
    }

    private static int[] Cpu(FakeScm scm) => Enumerable.Range(11, 7).Select(i => scm[ScmClass.Cpu, i]).ToArray();
    private static int[] Vga(FakeScm scm) => Enumerable.Range(11, 7).Select(i => scm[ScmClass.Vga, i]).ToArray();

    private static readonly int[] Gf63Now = { 30, 39, 45, 58, 68, 100, 85 };    // the GF63's registers today (report 2026-12-02)
    private static readonly int[] Gs66Stock = { 35, 50, 60, 72, 80, 85, 100 };  // a GS66 Stealth 10SE tester's, never set by MSI software

    [Fact]
    public void Gf63_TheCurveNowAlsoHoldsAbove88Degrees()
    {
        // Before: the 7th point stayed at 85 while the user's hottest point was 100, so above 88 °C the fan slowed down.
        var (ec, scm) = Older(ProfileCatalog.Match("16R5EMS1.102")!, canWrite: true, Gf63Now, 0x8D);
        var curve = new[] { 30, 39, 45, 58, 68, 100 };
        Assert.All(FanControl.ApplyCurves(ec, curve, curve), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(new[] { 30, 39, 45, 58, 68, 100, 100 }, Cpu(scm));
        Assert.Equal(new[] { 30, 39, 45, 58, 68, 100, 100 }, Vga(scm));
        Assert.Equal(0x8D, scm[ScmClass.System, 9]);
    }

    [Fact]
    public void Gs66_TestersLaptop_FanCurvesWorkWithoutAnyTest()
    {
        var m = ProfileCatalog.Resolve("16V1EMS1.111");
        Assert.Equal(ModelSupport.Supported, m.Support);
        var (ec, scm) = Older(m.Profile!, canWrite: true, Gs66Stock);
        scm[ScmClass.System, 7] = 0x80;                                             // shift never set (no MSI apps)
        var curve = Presets.Curve(20, 40, 60, 80, 90, 100);                          // per cent of 150
        Assert.All(FanControl.ApplyCurves(ec, curve, curve), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(curve.Append(curve[^1]).ToArray(), Cpu(scm));
        Assert.Equal(150, scm[ScmClass.Cpu, 17]);
        Assert.Equal(0x8D, scm[ScmClass.System, 9]);
        Assert.True(new FailsafeCooling(ec).CanMaxFans);                            // the thermal failsafe can max them now
    }

    [Fact]
    public void AnyOtherOlderLaptop_FanCurvesOnlyOnceControlIsSwitchedOn()
    {
        var curve = Presets.Curve(20, 40, 60, 80, 90, 100);
        var (off, scmOff) = Older(ProfileCatalog.Generic, canWrite: false, Gs66Stock);
        Assert.All(FanControl.ApplyCurves(off, curve, curve), r => Assert.False(r.Ok));
        Assert.Equal(Gs66Stock, Cpu(scmOff));
        Assert.Equal(0x0D, scmOff[ScmClass.System, 9]);

        var (on, scmOn) = Older(ProfileCatalog.Generic, canWrite: true, Gs66Stock);   // set up: control switched on
        Assert.All(FanControl.ApplyCurves(on, curve, curve), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(curve.Append(curve[^1]).ToArray(), Cpu(scmOn));
        Assert.Equal(0x8D, scmOn[ScmClass.System, 9]);
    }

    [Fact]
    public void ASeventhByteThatIsntACurvePoint_IsLeftAlone()
    {
        // On a model nobody has checked, index 17 might hold something else: anything above 150 isn't a curve point.
        var speeds = (int[])Gs66Stock.Clone();
        speeds[6] = 0xC8;
        var (ec, scm) = Older(ProfileCatalog.Generic, canWrite: true, speeds);
        var curve = Presets.Curve(20, 40, 60, 80, 90, 100);
        Assert.All(FanControl.ApplyCurves(ec, curve, curve), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(curve, Cpu(scm)[..6]);
        Assert.Equal(0xC8, scm[ScmClass.Cpu, 17]);
        Assert.DoesNotContain(scm.Writes, w => w.Index == 17);
    }

    /// <summary>An SCM transport whose index 17 (the 7th point) refuses writes, as an untested model might.</summary>
    private sealed class RefusesTopPoint : WyvernCenter.Core.Scm.IScmTransport
    {
        public readonly FakeScm Inner = new();
        public int Read(ScmClass c, int index) => Inner.Read(c, index);
        public void Write(ScmClass c, int index, int value)
        {
            if (index == 17 && c is ScmClass.Cpu or ScmClass.Vga) return;   // accepted, but the byte doesn't change
            Inner.Write(c, index, value);
        }
        public IReadOnlyList<int> ReadAll(ScmClass c) => Inner.ReadAll(c);
    }

    [Fact]
    public void ASeventhPointThatWontChange_NeverStopsTheRestOfTheCurve()
    {
        var t = new RefusesTopPoint();
        t.Inner[ScmClass.System, 9] = 0x8D;
        for (var i = 0; i < 7; i++) { t.Inner[ScmClass.Cpu, 11 + i] = Gf63Now[i]; t.Inner[ScmClass.Vga, 11 + i] = Gf63Now[i]; }
        var ec = new EcController(ProfileCatalog.Match("16R5EMS1.102"), new EcAccess(t), new SnapshotStore(Path.Combine(_dir, "r.json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true);
        var curve = new[] { 20, 30, 40, 50, 60, 110 };
        var first = FanControl.ApplyCurves(ec, curve, curve);
        Assert.Contains(first, r => r.Setting == "cpuCurveSpeed6" && !r.Ok);                  // reported, not hidden
        Assert.Equal(curve, Enumerable.Range(11, 6).Select(i => t.Inner[ScmClass.Cpu, i]));     // the six points still written
        Assert.Equal(curve, Enumerable.Range(11, 6).Select(i => t.Inner[ScmClass.Vga, i]));     // and the GPU fan
        Assert.Equal(0x8D, t.Inner[ScmClass.System, 9]);

        // Later applies don't trip over it again, and the failsafe doesn't keep retrying it.
        var next = new[] { 25, 35, 45, 55, 65, 120 };
        Assert.All(FanControl.ApplyCurves(ec, next, next), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(next, Enumerable.Range(11, 6).Select(i => t.Inner[ScmClass.Cpu, i]));
        var f = new FailsafeCooling(ec);
        f.Engage();
        Assert.Empty(f.Enforce());
    }

    [Fact]
    public void Restore_NeverWritesASeventhByteThatIsntACurvePoint()
    {
        // Control on for an unknown older model whose index 17 holds something else (0xC8): Wyvern never wrote it,
        // and when it changes by itself, Restore must not put an old copy back.
        var speeds = (int[])Gs66Stock.Clone();
        speeds[6] = 0xC8;
        var (ec, scm) = Older(ProfileCatalog.Generic, canWrite: true, speeds);
        var curve = Presets.Curve(20, 40, 60, 80, 90, 100);
        FanControl.ApplyCurves(ec, curve, curve);
        scm[ScmClass.Cpu, 17] = 0xC9;
        Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(0xC9, scm[ScmClass.Cpu, 17]);
        Assert.Equal(Gs66Stock[..6], Cpu(scm)[..6]);                                            // the curve itself is back
    }

    [Fact]
    public void Curves_AreWrittenSoTheyNeverFallMidWay()
    {
        // From a falling stock top (100 then 85) to a new curve: every write keeps points 0-5 rising, and the 7th point
        // only ever moves up first (raise pass), never below the new hottest point.
        var (ec, scm) = Older(ProfileCatalog.Match("16R5EMS1.102")!, canWrite: true, Gf63Now, 0x8D);
        var state = (int[])Gf63Now.Clone();
        var curve = new[] { 20, 30, 40, 50, 60, 100 };
        Assert.All(FanControl.ApplyCurves(ec, curve, curve), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        var raiseDone = false;
        foreach (var (c, index, value) in scm.Writes.Where(w => w.Class == ScmClass.Cpu))
        {
            var before = state[index - 11];
            state[index - 11] = value;
            for (var i = 1; i < 6; i++) Assert.True(state[i] >= state[i - 1], $"points 0-5 fell after writing {value} to {index}: {string.Join(",", state)}");
            if (value < before) raiseDone = true;
            else if (raiseDone) Assert.Fail("a raise after the lowering pass started");
        }
        Assert.Equal(new[] { 20, 30, 40, 50, 60, 100, 100 }, state);
        Assert.Equal(17, scm.Writes.First(w => w.Class == ScmClass.Cpu).Index);   // the hottest (7th) point goes up first
    }

    [Fact]
    public void Failsafe_MaxesTheSeventhPointToo_AndPutsItBack()
    {
        var (ec, scm) = Older(ProfileCatalog.Match("16R5EMS1.102")!, canWrite: true, Gf63Now, 0x8D);
        var f = new FailsafeCooling(ec);
        Assert.All(f.Engage(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.All(Cpu(scm), v => Assert.Equal(150, v));                // above 88 °C included, where it engages
        Assert.All(Vga(scm), v => Assert.Equal(150, v));

        scm[ScmClass.Cpu, 17] = 85;                                       // something put the 7th point back
        f.Enforce();
        Assert.Equal(150, scm[ScmClass.Cpu, 17]);

        f.Release();
        Assert.Equal(Gf63Now, Cpu(scm));
        Assert.Equal(Gf63Now, Vga(scm));
    }

    [Fact]
    public void Restore_PutsTheFirmwaresOwnSeventhPointBack()
    {
        var (ec, scm) = Older(ProfileCatalog.Match("16V1EMS1.111")!, canWrite: true, Gs66Stock);
        var curve = Presets.Curve(20, 40, 60, 80, 90, 100);
        FanControl.ApplyCurves(ec, curve, curve);
        Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(Gs66Stock, Cpu(scm));
        Assert.Equal(Gs66Stock, Vga(scm));
        Assert.Equal(0x0D, scm[ScmClass.System, 9]);
    }
}
