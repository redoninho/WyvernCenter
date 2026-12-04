using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>
/// Control (not just readings) on WMI v2 laptops, with the EC state from the first tester's report: a Thin 15 B12UCX,
/// firmware 16R8IMS2.116.
/// </summary>
public class Wmi2ControlTests : IDisposable
{
    private const string ThinFirmware = "16R8IMS2.116";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-wmi2c-" + Guid.NewGuid().ToString("N"));
    private readonly FakeWmi2 _fw = new();

    public Wmi2ControlTests()
    {
        Directory.CreateDirectory(_dir);
        // The report's values.
        _fw.Ram[0xD2] = 0xC1;   // MSI level: normal
        _fw.Ram[0xD3] = 0x83;   // keyboard light 3
        _fw.Ram[0xD4] = 0x0D;   // fans: auto
        _fw.Ram[0xD7] = 0x80;   // charge limit never set
        _fw.Ram[0x98] = 0x06;   // Cooler Boost off (other bits in use)
        new byte[] { 0x28, 0, 40, 50, 60, 70, 80, 85 }.CopyTo(_fw.FanBlocks[1], 0);
        new byte[] { 0x00, 0, 40, 50, 60, 70, 80, 85 }.CopyTo(_fw.FanBlocks[2], 0);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private EcController Controller(ModelProfile profile, bool canWrite = true)
    {
        var wmi2 = Wmi2Ec.Detect(_fw)!;
        var ec = new EcController(profile, new EcAccess(new FakeScm(), wmi2), new SnapshotStore(Path.Combine(_dir, "s.json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite);
        wmi2.WritesEnabled = !ec.ReadOnlyMode; // as AppController does
        return ec;
    }

    private static ModelProfile Thin => ProfileCatalog.Match(ThinFirmware, FirmwareInterface.Wmi2)!;

    [Fact]
    public void Thin15_IsSupportedByExactFirmware_OtherVersionsOfTheBoardAreUnconfirmed()
    {
        var exact = ProfileCatalog.Resolve(ThinFirmware, FirmwareInterface.Wmi2);
        Assert.Equal(ModelSupport.Supported, exact.Support);
        Assert.Equal("MSI Thin 15 B12UCX", exact.Profile!.Name);
        Assert.Equal(ModelSupport.SameBoard, ProfileCatalog.Resolve("16R8IMS2.117", FirmwareInterface.Wmi2).Support);
        Assert.Equal(ModelSupport.Generic, ProfileCatalog.Resolve("17L5IMS1.105", FirmwareInterface.Wmi2).Support);
        // A WMI v2 profile never matches a laptop that answered on the old interface.
        Assert.Equal(ModelSupport.Generic, ProfileCatalog.Resolve(ThinFirmware, FirmwareInterface.Scm).Support);
    }

    [Fact]
    public void Thin15_Profile_UsesMsiCentersCustomFanModeAndMsisRange()
    {
        var p = Thin;
        Assert.Equal(FirmwareInterface.Wmi2, p.Interface);
        Assert.Equal(0x4D, p.Settings["fanMode"].Values!["advanced"]);
        Assert.Equal(new CurveRules(0, 150, 5, 100), p.Curve);
        Assert.True(FanCurveRules.Writable(p));
        Assert.All(p.Settings.Values, s => Assert.True(s.Verified));
        Assert.All(p.Settings.Values.Where(s => s.Name.Contains("CurveSpeed")), s => Assert.Equal(150, s.Max));
        Assert.All(p.Settings.Values.Where(s => s.Name.Contains("Temp") || s.Name.Contains("Tach")), s => Assert.True(s.ReadOnly));
    }

    [Fact]
    public void ApplyCurves_WritesMsisOwnValues_IncludingTheSeventhPoint_AndSwitchesToMsiCentersMode()
    {
        var ec = Controller(Thin);
        var app = Presets.Curve(25, 40, 55, 70, 85, 100); // per cent of 150
        var results = FanControl.ApplyCurves(ec, app, app);
        Assert.All(results, r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        var want = app.Select(v => (byte)v).Append((byte)app[^1]).ToArray();
        Assert.Equal(want, _fw.FanBlocks[1][1..8]);   // byte 7 = the hottest point: the curve also holds above 80 °C
        Assert.Equal(want, _fw.FanBlocks[2][1..8]);
        Assert.Equal(150, _fw.FanBlocks[1][7]);
        Assert.Equal(0x4D, _fw.Ram[0xD4]);
    }

    [Fact]
    public void ApplyCurves_RefusesACurveThatDoesNotReachTheFloor()
    {
        var ec = Controller(Thin);
        var weak = Presets.Curve(10, 20, 30, 40, 50, 60);
        var results = FanControl.ApplyCurves(ec, weak, weak);
        Assert.Contains(results, r => r.Outcome == SetOutcome.Rejected);
        Assert.Equal(0x0D, _fw.Ram[0xD4]);
        Assert.Equal(40, _fw.FanBlocks[1][2]);
    }

    [Fact]
    public void EveryPreset_PassesOnThisModel_WithNoConversion()
    {
        Assert.Same(Thin.Curve, FanPercent.AppRules(Thin.Curve)); // 0-150 like every model: written as it is
        foreach (var id in Presets.Ids)
            Assert.Empty(FanCurveRules.Validate(Presets.Create(id).CpuCurve, Thin.Curve));
        // The conversion itself still works for a model that ever needs another range.
        Assert.Equal(60, FanPercent.ToApp(40, 100));
        Assert.Equal(92, FanPercent.ToApp(92, 150));
    }

    [Fact]
    public void Settings_WriteStraightToTheFirmware_AndRestorePutsThemBack()
    {
        var ec = Controller(Thin);
        Assert.True(ec.Set("shiftMode", 0xC2).Ok);
        Assert.True(ec.Set("kbdBacklight", 1).Ok);
        Assert.True(ec.Set("chargeLimit", 80).Ok);
        Assert.Equal(0xC2, _fw.Ram[0xD2]);
        Assert.Equal(0x81, _fw.Ram[0xD3]);
        Assert.Equal(0x80 | 80, _fw.Ram[0xD7]);
        Assert.False(ec.Set("chargeLimit", 30).Ok); // below the allowed range

        Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(0xC1, _fw.Ram[0xD2]);
        Assert.Equal(0x83, _fw.Ram[0xD3]);
        Assert.Equal(0x80, _fw.Ram[0xD7]);
    }

    [Fact]
    public void MaxCooling_UsesTheFirmwaresCoolerBoost_AndLeavesTheCurvesAlone()
    {
        var ec = Controller(Thin);
        var f = new FailsafeCooling(ec);
        Assert.True(f.CanMaxFans);
        Assert.All(f.Engage(), r => Assert.True(r.Ok, r.Message));
        Assert.Equal(0x86, _fw.Ram[0x98]);
        Assert.Equal(0x0D, _fw.Ram[0xD4]);
        Assert.Equal(40, _fw.FanBlocks[1][2]);

        _fw.Ram[0x98] = 0x06; // something switched it off
        f.Enforce();
        Assert.Equal(0x86, _fw.Ram[0x98]);

        var released = f.Release();
        Assert.False(released.UserFanPending);
        Assert.Equal(0x06, _fw.Ram[0x98]);
        Assert.False(f.Active);
    }

    [Fact]
    public void MaxCooling_ReleasedAfterAProfileChange_AsksForTheFansToBeApplied()
    {
        var f = new FailsafeCooling(Controller(Thin));
        f.Engage();
        f.UserChangedFans();
        Assert.True(f.Release().UserFanPending);
    }

    [Fact]
    public void GenericWmi2_ControlOn_SetsFanCurvesTheWayMsiCenterDoes()
    {
        // GP66 Leopard 11UH (report 2026-12-03): no profile, control switched on in set-up.
        var generic = ProfileCatalog.GenericFor(FirmwareInterface.Wmi2);
        new byte[] { 0x40, 0, 40, 48, 56, 64, 74, 84 }.CopyTo(_fw.FanBlocks[1], 0);
        var ec = Controller(generic);
        Assert.True(ec.Set("shiftMode", 0xC2).Ok);
        Assert.True(ec.Set("coolerBoost", 1).Ok);
        Assert.True(ec.Set("chargeLimit", 80).Ok);
        Assert.True(FanCurveRules.Writable(generic));
        var curve = Presets.Curve(25, 40, 55, 70, 85, 100);
        Assert.All(FanControl.ApplyCurves(ec, curve, curve), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(0x4D, _fw.Ram[0xD4]);
        Assert.Equal(curve.Select(v => (byte)v).Append((byte)curve[^1]).ToArray(), _fw.FanBlocks[1][1..8]);
    }

    [Fact]
    public void GenericWmi2_ControlOff_TheFansAreLeftAlone()
    {
        var ec = Controller(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), canWrite: false);
        var curve = Presets.Curve(25, 40, 55, 70, 85, 100);
        Assert.All(FanControl.ApplyCurves(ec, curve, curve), r => Assert.False(r.Ok));
        Assert.Equal(0x0D, _fw.Ram[0xD4]);
        Assert.Equal(40, _fw.FanBlocks[1][2]);
    }

    [Fact]
    public void GenericWmi2_RefusesARegisterThatDoesNotLookRight()
    {
        _fw.Ram[0xD2] = 0x00;   // not a shift-mode byte on this laptop
        _fw.Ram[0xD7] = 0x00;   // no charge-limit flag
        _fw.Ram[0xD3] = 0x00;   // no single-colour keyboard light
        var ec = Controller(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2));
        Assert.Equal(SetOutcome.Rejected, ec.Set("shiftMode", 0xC2).Outcome);
        Assert.Equal(SetOutcome.Rejected, ec.Set("chargeLimit", 80).Outcome);
        Assert.Equal(SetOutcome.Rejected, ec.Set("kbdBacklight", 1).Outcome);
        Assert.Equal(0x00, _fw.Ram[0xD2]);
        Assert.Equal(0x00, _fw.Ram[0xD7]);
    }

    [Fact]
    public void FailsafeStartedDuringTheWizard_DoesNotKeepTheWizardsTestValueAsWhatToGoBackTo()
    {
        var wmi2 = Wmi2Ec.Detect(_fw)!;
        var ec = new EcController(Thin, new EcAccess(new FakeScm(), wmi2), new SnapshotStore(Path.Combine(_dir, "s.json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true);
        wmi2.WritesEnabled = true;
        var session = new WyvernCenter.Core.Verify.VerifySession(ec);
        Assert.True(session.Begin());
        var boostStep = WyvernCenter.Core.Verify.VerifyPlan.For(ec, maxCoolingAvailable: true).Single(s => s.Id == "boostChange");
        Assert.True(session.Apply(boostStep).Ok);         // the wizard has Cooler Boost on
        var hold = new FailsafeCooling(ec);
        hold.Engage();                                     // the thermal failsafe starts now
        session.End();                                     // the wizard stops and puts its own change back
        hold.Enforce();
        Assert.Equal(0x86, _fw.Ram[0x98]);                 // the hold keeps full speed while it lasts
        var released = hold.Release();
        Assert.Equal(0x06, _fw.Ram[0x98]);                 // and ends with Cooler Boost off, not the wizard's test value
        Assert.True(released.UserFanPending);              // the caller puts the real fans back
    }

    [Fact]
    public void ReadOnly_NothingIsWritten()
    {
        var ec = Controller(Thin, canWrite: false);
        Assert.False(ec.Set("shiftMode", 0xC2).Ok);
        Assert.False(ec.IsAvailable("coolerBoost"));
        Assert.All(new FailsafeCooling(ec).Engage(), r => Assert.False(r.Ok));
        Assert.Equal(0xC1, _fw.Ram[0xD2]);
        Assert.Equal(0x06, _fw.Ram[0x98]);
        Assert.Equal(40, _fw.FanBlocks[1][2]);
    }
}
