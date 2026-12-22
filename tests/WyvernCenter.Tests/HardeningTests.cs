using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>One bad moment (a failed or lost write) must never cost the user a feature, their originals or the cooling.</summary>
public class HardeningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-hard-" + Guid.NewGuid().ToString("N"));
    private readonly FakeScm _scm = new();
    public HardeningTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private EcController Make(ModelProfile p, Wmi2Ec? wmi2 = null) => new(p, new EcAccess(_scm, wmi2),
        new SnapshotStore(Path.Combine(_dir, "s.json")), new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true);

    private EcController Gf63()
    {
        _scm[ScmClass.System, 7] = 0xC1;
        _scm[ScmClass.System, 9] = 0x0D;
        return Make(ProfileCatalog.Match("16R5EMS1.102")!);
    }

    private static (FakeWmi2 Fw, Wmi2Ec Ec) Wmi2()
    {
        var fw = new FakeWmi2();
        (fw.Ram[0xD2], fw.Ram[0xD3], fw.Ram[0xD4], fw.Ram[0xD7]) = (0xC1, 0x83, 0x0D, 0x80);
        var ec = Wmi2Ec.Detect(fw)!;
        ec.WritesEnabled = true;
        return (fw, ec);
    }

    [Fact]
    public void OnePassingError_IsRetried()
    {
        var ec = Gf63();
        _scm.FailWrites = 1;
        Assert.True(ec.Set("shiftMode", 0xC2).Ok);
        Assert.Equal(0xC2, _scm[ScmClass.System, 7]);
    }

    [Fact]
    public void AfterErrors_TheSettingComesBack_AndRestoreIsNeverBlocked()
    {
        var ec = Gf63();
        var now = new DateTime(2026, 1, 1);
        ec.Clock = () => now;
        Assert.True(ec.Set("shiftMode", 0xC2).Ok);
        _scm.ThrowOnWrite = true;
        Assert.False(ec.Set("shiftMode", 0xC4).Ok);
        _scm.ThrowOnWrite = false;
        Assert.False(ec.IsAvailable("shiftMode"));
        Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(0xC1, _scm[ScmClass.System, 7]);
        ec.Set("kbdBacklight", 1);
        now += EcController.ErrorCooldown;
        Assert.True(ec.Set("shiftMode", 0xC2).Ok);
    }

    [Fact]
    public void CoolerBoostFailing_StillGivesFullSpeed_AndEverythingGoesBack()
    {
        var (fw, wmi2) = Wmi2();
        var ec = Make(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), wmi2);
        var curve = fw.FanBlocks[1].ToArray();
        var now = new DateTime(2026, 1, 1);
        ec.Clock = () => now;
        fw.FailWritesAt = 0x98;
        var f = new FailsafeCooling(ec);
        f.Engage();
        Assert.Equal(0x4D, fw.Ram[0xD4]);
        Assert.All(fw.FanBlocks[1].Skip(1).Take(6), v => Assert.Equal(150, v));
        fw.Ram[0x98] = 0x80; // the failed write reached the firmware after all
        f.Release();
        Assert.Equal(curve, fw.FanBlocks[1]);
        Assert.Equal(0x0D, fw.Ram[0xD4]);
        fw.FailWritesAt = null;
        now += EcController.ErrorCooldown;
        f.Settle();
        Assert.Equal(0x00, fw.Ram[0x98]);
    }

    [Fact]
    public void CoolerBoostNotGoingOff_IsTriedAgain()
    {
        var (fw, wmi2) = Wmi2();
        var ec = Make(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), wmi2);
        var now = new DateTime(2026, 1, 1);
        ec.Clock = () => now;
        var f = new FailsafeCooling(ec);
        f.Engage();
        fw.FailWritesAt = 0x98;
        f.Release();
        Assert.Equal(0x80, fw.Ram[0x98]);
        fw.FailWritesAt = null;
        now += EcController.ErrorCooldown;
        f.Settle();
        Assert.Equal(0x00, fw.Ram[0x98]);
    }

    [Fact]
    public void UnrecognisedFanMode_LeavesTheCurvesAlone()
    {
        var (fw, wmi2) = Wmi2();
        fw.Ram[0xD4] = 0x31; // as on 16S3EMS1.103
        var ec = Make(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), wmi2);
        var before = fw.FanBlocks[1].ToArray();
        var p = Presets.Create(Presets.Extreme);
        Assert.Contains(FanControl.ApplyCurves(ec, p.CpuCurve, p.GpuCurve), r => !r.Ok);
        Assert.Equal(before, fw.FanBlocks[1]);
    }

    [Fact]
    public void WizardTestWriteRefused_IsNotReportedAsNotPutBack()
    {
        var ec = Gf63();
        var session = new VerifySession(ec);
        Assert.True(session.Begin());
        var step = VerifyPlan.For(ec, false).Single(s => s.Id == "modeMeasure");
        _scm.WritesDontStick = true;
        Assert.False(session.Apply(step).Ok);
        Assert.True(session.Revert(step).Ok);
    }

    [Fact]
    public void EveryProfile_CanFinishSetUp()
    {
        foreach (var p in ProfileCatalog.Models.Append(ProfileCatalog.Generic).Append(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2)))
        {
            var ec = Make(p, p.Interface == FirmwareInterface.Wmi2 ? Wmi2().Ec : null);
            Assert.Contains(VerifyPlan.For(ec, false), s => s.Kind is StepKind.Change or StepKind.Measure);
        }
    }

    /// <summary>MSI's Shift.cs writes 0xC0 + 0-6 when a level is active and 0x80 + 0-6 when not, on every laptop.</summary>
    [Fact]
    public void EveryProfile_AcceptsEveryLevelMsiCanLeaveBehind()
    {
        foreach (var p in ProfileCatalog.Models.Append(ProfileCatalog.Generic).Append(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2)))
            foreach (var level in Enumerable.Range(0x80, 7).Concat(Enumerable.Range(0xC0, 7)))
                Assert.True(p.Settings["shiftMode"].LooksRight(level), $"{p.Name}: 0x{level:X2}");
    }

    [Fact]
    public void BoardWithItsOwnSuperBatteryValue_UsesIt_AndOthersDoNot()
    {
        int Eco(string fw) => ProfileCatalog.Resolve(fw, FirmwareInterface.Wmi2).Profile!.Settings["shiftMode"].Values!["eco"];
        Assert.Equal(0xC6, Eco("15M1IMS2.111"));
        Assert.Equal(0xC2, Eco("15M1IMS1.114"));
        Assert.Equal(0xC2, ProfileCatalog.GenericFor(FirmwareInterface.Wmi2).Settings["shiftMode"].Values!["eco"]);
    }
}
