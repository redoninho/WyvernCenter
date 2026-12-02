using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>The fan-scale measurement ("is full speed 100 or 150 here?") and what it unlocks on a laptop without a profile.</summary>
public class FanCalibrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-fancal-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 2, 12, 0, 0);

    public FanCalibrationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData(6233, 6000, 100)]   // value 100 is (about) full speed
    [InlineData(6233, 5500, 100)]
    [InlineData(6150, 4100, 150)]   // value 100 is two thirds
    [InlineData(6150, 4700, 150)]
    public void ScaleFor_ReadsTheScaleFromTheTwoSpeeds(int max, int flat, int scale) =>
        Assert.Equal(scale, FanCalibration.ScaleFor(max, flat));

    [Theory]
    [InlineData(6000, 3000)]    // fits neither
    [InlineData(6000, 5100)]    // between the two
    [InlineData(1000, 950)]     // that wasn't full speed
    [InlineData(6000, 0)]
    public void ScaleFor_RefusesToGuess(int max, int flat) => Assert.Null(FanCalibration.ScaleFor(max, flat));

    /// <summary>Feeds one reading every 600 ms, as the wizard does, until the measurement asks for something.</summary>
    private static (FanScaleEvent Event, DateTime Now) Feed(FanCalibration c, DateTime now, Func<double, int> rpmAfterSeconds, int cpuTemp = 50, int? duty = null)
    {
        var start = now;
        for (var i = 0; i < 200; i++)
        {
            now = now.AddMilliseconds(600);
            var e = c.Sample(rpmAfterSeconds((now - start).TotalSeconds), cpuTemp, now, duty);
            if (e != FanScaleEvent.None) return (e, now);
        }
        return (FanScaleEvent.None, now);
    }

    [Fact]
    public void Measures_ALaptopThatCountsTo150()
    {
        var c = new FanCalibration(T0, referenceIsBoost: true);
        Assert.Equal(FanScaleEvent.ApplyReference, c.Sample(2400, 50, T0));
        c.Applied(T0, ok: true);
        var (e, now) = Feed(c, T0, s => (int)Math.Min(6150, 2400 + s * 900), duty: 150);   // spins up over ~4 s
        Assert.Equal(FanScaleEvent.ApplyFlat, e);
        Assert.InRange(c.MaxRpm!.Value, 6100, 6150);
        c.Applied(now, ok: true);
        (e, _) = Feed(c, now, s => (int)Math.Max(4100, 6150 - s * 500), duty: 100);        // slows to two thirds
        Assert.Equal(FanScaleEvent.Finished, e);
        Assert.Equal(150, c.ReferenceDuty);                                                // only the full-speed reading counts
        Assert.Equal(150, c.Scale);
        Assert.Equal(StepAnswer.Yes, c.Verdict().Answer);
        Assert.Contains("0-150", c.Verdict().Summary);
    }

    [Fact]
    public void Measures_ALaptopThatCountsTo100()
    {
        var c = new FanCalibration(T0, referenceIsBoost: true);
        c.Sample(2400, 50, T0);
        c.Applied(T0, ok: true);
        var (_, now) = Feed(c, T0, _ => 6233);
        c.Applied(now, ok: true);
        var (e, _) = Feed(c, now, _ => 6010);
        Assert.Equal(FanScaleEvent.Finished, e);
        Assert.Equal(100, c.Scale);
    }

    [Fact]
    public void AFanThatNeverSettles_IsNotAResult()
    {
        var c = new FanCalibration(T0, referenceIsBoost: true);
        c.Sample(2400, 50, T0);
        c.Applied(T0, ok: true);
        // Still climbing 3 % a reading when the time limit comes: an average of that would be a guess.
        var (e, now) = Feed(c, T0, s => (int)(3000 * Math.Pow(1.03, s / 0.6)));
        Assert.Equal(FanScaleEvent.Finished, e);
        Assert.True((now - T0).TotalSeconds >= FanCalibration.MaxSeconds);
        Assert.Equal("the fan speed didn't settle", c.StopReason);
        Assert.Null(c.MaxRpm);
        Assert.Equal(StepAnswer.Skipped, c.Verdict().Answer);
    }

    /// <summary>Runs a whole measurement: full speed <paramref name="max"/> RPM, value 100 gives <paramref name="flat"/> RPM.</summary>
    private static FanCalibration Run(bool boost, int max, int flat, int? dutyAtFullSpeed)
    {
        var c = new FanCalibration(T0, boost);
        c.Sample(2400, 50, T0);
        c.Applied(T0, ok: true);
        var (_, now) = Feed(c, T0, _ => max, duty: dutyAtFullSpeed);
        c.Applied(now, ok: true);
        Feed(c, now, _ => flat, duty: 100);
        return c;
    }

    [Fact]
    public void Scale150_FromCoolerBoost_NeedsTheFirmwaresOwnReadingToAgree()
    {
        // Cooler Boost may simply spin faster than the top of a 0-100 curve: two thirds alone doesn't prove 0-150,
        // and acting on "150" would mean writing values a 0-100 firmware was never given.
        foreach (var duty in new int?[] { null, 100, 104 })
        {
            var unsure = Run(boost: true, max: 6200, flat: 4300, dutyAtFullSpeed: duty);
            Assert.Equal(150, unsure.ScaleFromSpeeds);
            Assert.Null(unsure.Scale);
            Assert.Equal(StepAnswer.No, unsure.Verdict().Answer);
            Assert.Contains("not confirmed", unsure.Verdict().Summary);
        }
        Assert.Equal(150, Run(boost: true, max: 6200, flat: 4300, dutyAtFullSpeed: 150).Scale);
        // "100" never needs it: no value above 100 is written on the strength of it.
        Assert.Equal(100, Run(boost: true, max: 6200, flat: 6000, dutyAtFullSpeed: null).Scale);
        // Full speed from the top of a checked profile's own curve: the profile already says 150.
        Assert.Equal(150, Run(boost: false, max: 6150, flat: 4100, dutyAtFullSpeed: null).Scale);
    }

    [Fact]
    public void Stops_WhenHot_WhenTheFanNeverSpeedsUp_AndWhenAWriteFails()
    {
        var hot = new FanCalibration(T0, true);
        Assert.Equal(FanScaleEvent.Finished, hot.Sample(3000, 85, T0));
        Assert.Equal(StepAnswer.Skipped, hot.Verdict().Answer);

        var slow = new FanCalibration(T0, true);
        slow.Sample(900, 50, T0);
        slow.Applied(T0, true);
        Assert.Equal(FanScaleEvent.Finished, Feed(slow, T0, _ => 900).Event);
        Assert.Null(slow.Scale);
        Assert.Contains("900 RPM", slow.StopReason);

        var refused = new FanCalibration(T0, true);
        refused.Sample(2400, 50, T0);
        Assert.Equal(FanScaleEvent.Finished, refused.Applied(T0, ok: false, "coolerBoost refused"));
        Assert.Equal("coolerBoost refused", refused.StopReason);

        var silent = new FanCalibration(T0, true);
        silent.Sample(null, 50, T0);
        silent.Applied(T0, true);
        Assert.Equal(FanScaleEvent.Finished, Feed(silent, T0, _ => 0).Event);
        Assert.Equal("no fan speed readings", silent.StopReason);
    }

    // ---- What a measurement unlocks ------------------------------------------------------------------

    [Fact]
    public void WithFanCalibration_SwitchesCurvesOnWithTheLaptopsOwnValues()
    {
        var generic = ProfileCatalog.GenericFor(FirmwareInterface.Wmi2);
        Assert.False(FanCurveRules.Writable(generic));

        var p = ProfileCatalog.WithFanCalibration(generic, 0x4D, 100);
        Assert.True(FanCurveRules.Writable(p));
        Assert.Equal(0x4D, p.Settings["fanMode"].Values!["advanced"]);
        Assert.Equal(new[] { "advanced", "auto", "silent" }, p.Settings["fanMode"].Values!.Keys.OrderBy(k => k));
        Assert.Equal(new[] { 0x0D }, p.Settings["fanMode"].ExpectValues);     // the layout check stays
        Assert.All(p.Settings.Values.Where(s => s.Name.Contains("CurveSpeed")), s => Assert.Equal(100, s.Max));
        Assert.Equal(new CurveRules(0, 100, 5, 67), p.Curve);
        Assert.True(p.Settings["cpuTemp"].ReadOnly);

        var p150 = ProfileCatalog.WithFanCalibration(generic, 0x8D, 150);
        Assert.Equal(0x8D, p150.Settings["fanMode"].Values!["advanced"]);
        Assert.Equal(new CurveRules(0, 150, 5, 100), p150.Curve);
        Assert.False(FanCurveRules.Writable(generic));                         // the shared generic profile is untouched
    }

    [Fact]
    public void WithFanCalibration_IgnoresAnythingElse()
    {
        var generic = ProfileCatalog.GenericFor(FirmwareInterface.Wmi2);
        Assert.Same(generic, ProfileCatalog.WithFanCalibration(generic, 0x1D, 100));   // not a custom-curve value
        Assert.Same(generic, ProfileCatalog.WithFanCalibration(generic, 0x4D, 120));   // not a scale
        var gf63 = ProfileCatalog.Match("16R5EMS1.102")!;
        Assert.Same(gf63, ProfileCatalog.WithFanCalibration(gf63, 0x4D, 100));         // checked models keep their profile
        Assert.Same(ProfileCatalog.Generic, ProfileCatalog.WithFanCalibration(ProfileCatalog.Generic, 0x4D, 100));

        Assert.True(new FanCalibrationData("x", 0x4D, 100, 6000, T0).UnlocksCurves);
        Assert.False(new FanCalibrationData("x", null, 100, 6000, T0).UnlocksCurves);
        Assert.False(new FanCalibrationData("x", 0x4D, null, 6000, T0).UnlocksCurves);
    }

    [Fact]
    public void AMeasuredLaptop_AppliesAProfilesCurvesOnItsOwnScale()
    {
        var fw = new FakeWmi2();
        fw.Ram[0xD4] = 0x0D;
        new byte[] { 0x28, 0, 40, 50, 60, 70, 80, 85 }.CopyTo(fw.FanBlocks[1], 0);
        new byte[] { 0x00, 0, 40, 50, 60, 70, 80, 85 }.CopyTo(fw.FanBlocks[2], 0);
        var wmi2 = Wmi2Ec.Detect(fw)!;
        var profile = ProfileCatalog.WithFanCalibration(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), 0x4D, 100);
        var ec = new EcController(profile, new EcAccess(new FakeScm(), wmi2), new SnapshotStore(Path.Combine(_dir, "s.json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true);
        wmi2.WritesEnabled = true;

        var curve = Presets.Curve(25, 40, 55, 70, 85, 100);
        Assert.All(FanControl.ApplyCurves(ec, curve, curve), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(new byte[] { 25, 40, 55, 70, 85, 100 }, fw.FanBlocks[1][1..7]);
        Assert.Equal(0x4D, fw.Ram[0xD4]);
    }

    // ---- The wizard's writes ----------------------------------------------------------------------------

    private (EcController Ec, FakeWmi2 Fw, VerifySession Session) Wizard(ModelProfile profile, bool canWrite)
    {
        var fw = new FakeWmi2();
        fw.Ram[0xD4] = 0x0D;
        fw.Ram[0x98] = 0x06;
        new byte[] { 0x28, 0, 40, 50, 60, 70, 80, 85 }.CopyTo(fw.FanBlocks[1], 0);
        new byte[] { 0x00, 0, 40, 50, 60, 70, 80, 85 }.CopyTo(fw.FanBlocks[2], 0);
        var wmi2 = Wmi2Ec.Detect(fw)!;
        var ec = new EcController(profile, new EcAccess(new FakeScm(), wmi2), new SnapshotStore(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite, canTest: true);
        var session = new VerifySession(ec);
        Assert.True(session.Begin());
        wmi2.WritesEnabled = true;
        return (ec, fw, session);
    }

    [Fact]
    public void Session_OnALaptopWithoutAProfile_UsesCoolerBoostThenAFlatCurve_AndPutsEverythingBack()
    {
        var (_, fw, s) = Wizard(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), canWrite: false);
        Assert.True(s.ScaleReferenceIsBoost);
        Assert.False(s.ScaleCanRun(null));          // the fan-curve check has to say which byte first
        Assert.True(s.ScaleCanRun(0x4D));

        Assert.True(s.ApplyScaleReference(0x4D).Ok);
        Assert.Equal(0x86, fw.Ram[0x98]);
        Assert.Equal(0x0D, fw.Ram[0xD4]);           // nothing else touched yet
        Assert.Equal(40, fw.FanBlocks[1][2]);

        var flat = s.ApplyScaleFlat(0x4D, FanCalibration.FlatValue);
        Assert.True(flat.Ok, flat.Note);
        Assert.Equal(0x06, fw.Ram[0x98]);
        Assert.All(fw.FanBlocks[1][1..7], v => Assert.Equal(100, v));
        Assert.All(fw.FanBlocks[2][1..7], v => Assert.Equal(100, v));
        Assert.Equal(85, fw.FanBlocks[1][7]);       // the firmware's own 7th point is never written
        Assert.Equal(0x4D, fw.Ram[0xD4]);

        Assert.True(s.PutFansBack().Ok);
        Assert.Equal(new byte[] { 0, 40, 50, 60, 70, 80 }, fw.FanBlocks[1][1..7]);
        Assert.Equal(new byte[] { 0, 40, 50, 60, 70, 80 }, fw.FanBlocks[2][1..7]);
        Assert.Equal(0x0D, fw.Ram[0xD4]);
        Assert.Equal(0x06, fw.Ram[0x98]);
        s.End();
    }

    [Fact]
    public void Session_CoolerBoostAlreadyOn_IsReallyOffForTheSecondReading_AndBackOnAfterwards()
    {
        var (_, fw, s) = Wizard(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), canWrite: false);
        fw.Ram[0x98] = 0x86;                        // the owner pressed the Cooler Boost key before this step
        Assert.True(s.ApplyScaleReference(0x4D).Ok);
        Assert.True(s.ApplyScaleFlat(0x4D, FanCalibration.FlatValue).Ok);
        Assert.Equal(0x06, fw.Ram[0x98]);           // off, or the second reading would just repeat the first
        Assert.True(s.PutFansBack().Ok);
        Assert.Equal(0x86, fw.Ram[0x98]);           // as the owner had it
        s.End();
    }

    [Fact]
    public void CoolingHold_StartedDuringTheWizard_DoesNotKeepTheTestStateAsWhatToGoBackTo()
    {
        var (ec, fw, s) = Wizard(ProfileCatalog.Match("16R8IMS2.116", FirmwareInterface.Wmi2)!, canWrite: true);
        Assert.True(s.ApplyScaleReference(null).Ok);    // the wizard has Cooler Boost on
        var hold = new FailsafeCooling(ec);
        hold.Engage();                                   // thermal failsafe (or Max Cooling) starts now
        Assert.True(s.PutFansBack().Ok);                 // the wizard stops and puts its own changes back
        s.End();
        hold.Enforce();
        Assert.Equal(0x86, fw.Ram[0x98]);                // the hold keeps full speed while it lasts
        var released = hold.Release();
        Assert.Equal(0x06, fw.Ram[0x98]);                // and ends with Cooler Boost off, not the wizard's test value
        Assert.True(released.UserFanPending);            // the caller puts the real fans back
    }

    [Fact]
    public void Session_ClosedHalfWay_StillPutsTheFansBack()
    {
        var (_, fw, s) = Wizard(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), canWrite: false);
        s.ApplyScaleReference(0x8D);
        s.ApplyScaleFlat(0x8D, 100);
        s.ApplyScaleReference(0x8D);                // boost on again, as if stopped mid-way
        s.End();
        Assert.Equal(0x06, fw.Ram[0x98]);
        Assert.Equal(0x0D, fw.Ram[0xD4]);
        Assert.Equal(new byte[] { 0, 40, 50, 60, 70, 80 }, fw.FanBlocks[1][1..7]);
    }

    [Fact]
    public void Plan_OffersTheMeasurementWhereItCanRun()
    {
        string[] Ids(EcController ec) => VerifyPlan.For(ec, maxCoolingAvailable: true).Select(s => s.Id).ToArray();

        // No profile yet: find the fan mode first, then the scale.
        var generic = Ids(Wizard(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), canWrite: false).Ec);
        Assert.True(Array.IndexOf(generic, "fanCurveCheck") >= 0);
        Assert.True(Array.IndexOf(generic, "fanScale") > Array.IndexOf(generic, "fanCurveCheck"));

        // A checked WMI v2 model: the fan mode is known, the scale can still be measured (and compared with the profile).
        var thin = Ids(Wizard(ProfileCatalog.Match("16R8IMS2.116", FirmwareInterface.Wmi2)!, canWrite: true).Ec);
        Assert.DoesNotContain("fanCurveCheck", thin);
        Assert.Contains("fanScale", thin);

        // The same model read-only (not elevated): nothing to measure with.
        Assert.DoesNotContain("fanScale", Ids(Wizard(ProfileCatalog.Match("16R8IMS2.116", FirmwareInterface.Wmi2)!, canWrite: false).Ec));
    }

    [Fact]
    public void Session_OnACheckedOlderModel_UsesTheTopOfItsOwnCurveAsFullSpeed()
    {
        var scm = new FakeScm();
        var gf63 = ProfileCatalog.Match("16R5EMS1.102")!;
        var ec = new EcController(gf63, new EcAccess(scm), new SnapshotStore(Path.Combine(_dir, "gf.json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true);
        scm[WyvernCenter.Core.Scm.ScmClass.System, 9] = 0x0D;
        for (var i = 0; i < 6; i++) { scm[WyvernCenter.Core.Scm.ScmClass.Cpu, 11 + i] = 40 + i * 20; scm[WyvernCenter.Core.Scm.ScmClass.Vga, 11 + i] = 40 + i * 20; }
        Assert.Contains("fanScale", VerifyPlan.For(ec, true).Select(s => s.Id));

        var s = new VerifySession(ec);
        s.Begin();
        Assert.False(s.ScaleReferenceIsBoost);
        Assert.True(s.ApplyScaleReference(null).Ok);
        Assert.All(Enumerable.Range(11, 6), i => Assert.Equal(150, scm[WyvernCenter.Core.Scm.ScmClass.Cpu, i]));
        Assert.Equal(0x8D, scm[WyvernCenter.Core.Scm.ScmClass.System, 9]);
        Assert.True(s.ApplyScaleFlat(null, 100).Ok);
        Assert.All(Enumerable.Range(11, 6), i => Assert.Equal(100, scm[WyvernCenter.Core.Scm.ScmClass.Vga, i]));
        Assert.True(s.PutFansBack().Ok);
        Assert.Equal(0x0D, scm[WyvernCenter.Core.Scm.ScmClass.System, 9]);
        Assert.Equal(new[] { 40, 60, 80, 100, 120, 140 }, Enumerable.Range(11, 6).Select(i => scm[WyvernCenter.Core.Scm.ScmClass.Cpu, i]));
        s.End();
    }
}
