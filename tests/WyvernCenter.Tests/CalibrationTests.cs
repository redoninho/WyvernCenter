using WyvernCenter.Core.Features;
using WyvernCenter.Core.Monitoring;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>
/// Control is on for every known MSI interface, the first-start calibration finds out what works, and no way through it
/// or the full check locks anything, calls a working setting broken, or leaves something changed.
/// </summary>
public class CalibrationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-cal-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 22, 12, 0, 0);
    public CalibrationTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private EcController Make(ModelProfile p, FakeScm scm, Wmi2Ec? wmi2, FakeBridge? bridge = null) => new(p, new EcAccess(scm, wmi2, bridge),
        new SnapshotStore(Path.Combine(_dir, "s.json")), new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true);

    private (EcController Ec, FakeWmi2 Fw) Newer()
    {
        var fw = new FakeWmi2();
        (fw.Ram[0x68], fw.Ram[0x71], fw.Ram[0x98], fw.Ram[0xD2], fw.Ram[0xD3], fw.Ram[0xD4], fw.Ram[0xD7]) = (50, 40, 0x02, 0xC1, 0x82, 0x0D, 0x80 | 60);
        SetRpm(fw, 2400);
        var wmi2 = Wmi2Ec.Detect(fw)!;
        wmi2.WritesEnabled = true;
        return (Make(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2), new FakeScm(), wmi2), fw);
    }

    private (EcController Ec, FakeScm Scm) Older(FakeBridge? bridge = null)
    {
        var scm = new FakeScm();
        (scm[ScmClass.System, 7], scm[ScmClass.System, 8], scm[ScmClass.System, 9]) = (0x82, 0x83, 0x0D);
        int[] temps = { 0, 55, 64, 73, 76, 82, 88 };
        for (var i = 0; i < 7; i++)
            foreach (var c in new[] { ScmClass.Cpu, ScmClass.Vga }) (scm[c, 4 + i], scm[c, 11 + i]) = (temps[i], 20 + 10 * i);
        return (Make(ProfileCatalog.Generic, scm, null, bridge), scm);
    }

    private static void SetRpm(FakeWmi2 fw, int rpm)
    {
        var raw = rpm == 0 ? 0 : 480000 / rpm;
        fw.Tach = new byte[] { (byte)(raw >> 8), (byte)raw, 0, 0 };
    }

    /// <summary>Runs it on a simulated clock; <paramref name="tick"/> plays the laptop at every wait.</summary>
    private CalibrationResult Run(EcController ec, Action? tick = null, IReadOnlyList<int>? modes = null, CancellationTokenSource? stop = null)
    {
        var session = new VerifySession(ec);
        Assert.True(session.Begin());
        modes ??= new[] { ec.Profile!.Settings["fanMode"].Values!["advanced"] };
        var c = new Calibration(session, ec, modes, job => { job(); return Task.CompletedTask; },
            t => { _now += t; tick?.Invoke(); return Task.CompletedTask; }, () => _now);
        var result = c.Run(stop?.Token ?? default).GetAwaiter().GetResult();
        session.End();
        Assert.Empty(session.NotBack);
        return result;
    }

    private static CalibrationState State(CalibrationResult r, string id) => r.Lines.Single(l => l.Id == id).State;

    [Fact]
    public void EverythingWorks_IsMeasured_AndPutBack()
    {
        var (ec, fw) = Newer();
        var (ram, curve) = (fw.Ram.ToArray(), fw.FanBlocks[1].ToArray());
        var r = Run(ec, () => SetRpm(fw, fw.Ram[0xD4] == 0x4D && fw.FanBlocks[1][1] == 150 ? 5200 : 2400));
        Assert.All(r.Lines, l => Assert.True(l.State == CalibrationState.Works, $"{l.Title}: {l.Detail} {l.Note}"));
        Assert.Equal(new FanFinding(0xC1, 0x4D), r.Fan);
        Assert.Equal("Ready. Everything works on your laptop.", r.Headline);
        Assert.Equal(ram, fw.Ram);
        Assert.Equal(curve, fw.FanBlocks[1]);
    }

    [Fact]
    public void FirstCustomModeIgnored_TheOtherIsTried_AndRemembered()
    {
        var (ec, fw) = Newer();
        var ram = fw.Ram.ToArray();
        var r = Run(ec, () => SetRpm(fw, fw.Ram[0xD4] == 0x8D ? 5200 : 2400), new[] { 0x4D, 0x8D });
        Assert.Equal(CalibrationState.Works, State(r, "fanControl"));
        Assert.Equal(new FanFinding(0xC1, 0x8D), r.Fan);
        Assert.Equal(ram, fw.Ram);
    }

    [Fact]
    public void ALaptopWithNothingButRefusals_StillEndsReady_AndKeepsControl()
    {
        var (ec, scm) = Older();
        scm.WritesDontStick = true;
        var r = Run(ec);
        Assert.True(r.Finished);
        Assert.Equal(new[] { "shiftMode", "fanControl", "kbdBacklight", "maxCooling" }, r.NotAvailable);
        Assert.StartsWith("Ready. Not available on this laptop:", r.Headline);
        Assert.False(ec.ReadOnlyMode);
        scm.WritesDontStick = false;                       // and it can be tried again
        Assert.Equal(CalibrationState.Works, State(Run(ec), "shiftMode"));
    }

    [Fact]
    public void AChargeLimitAlreadyOnThroughMsisService_CountsAsWorking_AndIsOnlyRead()
    {
        var bridge = new FakeBridge();
        bridge.Ec[0xEF] = 0xD0;
        var (ec, _) = Older(bridge);
        var r = Run(ec);
        Assert.Equal(CalibrationState.Works, State(r, "chargeLimit"));
        Assert.DoesNotContain("optional", r.Headline);
        Assert.Empty(bridge.Writes);
    }

    [Fact]
    public void AChargeLimitThatNeedsMsisService_IsntPromisedAsUsable()
    {
        var (ec, _) = Older();                             // no MSI service: only Settings can switch it on
        var r = Run(ec);
        Assert.Equal(CalibrationState.Unsure, State(r, "chargeLimit"));
        Assert.DoesNotContain("Charge limit", r.Headline);  // not in the list of what can be used
        Assert.EndsWith("The charge limit is optional: see Settings → This laptop.", r.Headline);
    }

    [Fact]
    public void PassingErrors_NoFanSpeed_AndNoReaction_AreNeverCalledBroken()
    {
        var (ec, scm) = Older();
        scm.ThrowOnWrite = true;
        var errors = Run(ec);
        Assert.Empty(errors.NotAvailable);
        Assert.Null(errors.Fan);
        scm.ThrowOnWrite = false;

        var (ec2, fw) = Newer();
        SetRpm(fw, 0);
        var silent = Run(ec2);
        Assert.Equal(CalibrationState.Unsure, State(silent, "fanControl"));
        Assert.Null(silent.Fan);                           // 0 RPM throughout says nothing about the curve

        SetRpm(fw, 2400);
        var ignored = Run(ec2);
        Assert.Equal(CalibrationState.Unsure, State(ignored, "fanControl"));
        Assert.Equal(new FanFinding(0xC1, null), ignored.Fan); // the runtime check may use this one
        Assert.Empty(ignored.NotAvailable);

        fw.Ram[0x71] = 120;                                // already near full speed: no reaction proves nothing
        Assert.Null(Run(ec2).Fan);
    }

    [Fact]
    public void Skipping_MidFanTest_StopsAndPutsBack()
    {
        var (ec, fw) = Newer();
        var ram = fw.Ram.ToArray();
        using var stop = new CancellationTokenSource();
        var r = Run(ec, () => { if (fw.Ram[0xD4] == 0x4D) stop.Cancel(); }, stop: stop);
        Assert.False(r.Finished);
        Assert.Empty(r.NotAvailable);
        Assert.StartsWith("Stopped. Wyvern works without this", r.Headline);
        Assert.Equal(CalibrationState.Waiting, State(r, "fanControl"));
        Assert.Equal(ram, fw.Ram);
    }

    // ---- When it runs --------------------------------------------------------------------------------

    [Fact]
    public void RunsByItself_OnlyOnce_OnlyForANewUser()
    {
        const string fw = "17L5IMS1.10509122024", newer = "17L5IMS1.10601012027";
        CalibrationRecord done = new() { Firmware = fw };
        CalibrationOffer Decide(string firmware = fw, bool on = true, CalibrationRecord? record = null, string? started = null, string? hidden = null, bool chosen = false, int? temp = 50) =>
            CalibrationPolicy.Decide(on, firmware, record, started, hidden, chosen, temp);
        Assert.Equal(CalibrationOffer.RunNow, Decide());
        Assert.Equal(CalibrationOffer.RunNow, Decide(temp: null));
        Assert.Equal(CalibrationOffer.Line, Decide(temp: 85));            // hot: next time
        Assert.Equal(CalibrationOffer.Line, Decide(chosen: true));        // an existing user
        Assert.Equal(CalibrationOffer.Line, Decide(started: fw));         // skipped, or the laptop went down during it
        Assert.Equal(CalibrationOffer.None, Decide(started: fw, hidden: fw));
        Assert.Equal(CalibrationOffer.None, Decide(on: false));
        Assert.Equal(CalibrationOffer.None, Decide(record: done, started: fw));
        Assert.Equal(CalibrationOffer.LineAfterUpdate, Decide(newer, record: done, started: fw, chosen: true));
        Assert.Equal(CalibrationOffer.Line, Decide("16R5EMS1.102", record: done)); // another laptop's settings
    }

    [Theory]
    [InlineData(ModelSupport.Supported)]
    [InlineData(ModelSupport.SameBoard)]
    [InlineData(ModelSupport.Generic)]
    public void ControlIsOnForEveryKnownInterface_OtherwiseItSaysWhy(ModelSupport support)
    {
        Assert.Null(ControlPolicy.WhyNot(support, admin: true, storage: true, writable: true, switchedOff: false));
        var reasons = new[]
        {
            ControlPolicy.WhyNot(ModelSupport.None, true, true, true, false), ControlPolicy.WhyNot(support, false, true, true, false),
            ControlPolicy.WhyNot(support, true, false, true, false), ControlPolicy.WhyNot(support, true, true, false, false),
            ControlPolicy.WhyNot(support, true, true, true, true),
        };
        Assert.All(reasons, r => Assert.False(string.IsNullOrEmpty(r)));
        Assert.Equal(reasons.Length, reasons.Distinct().Count());
        // The fans of a laptop nobody confirmed are its own until a profile is in use.
        Assert.Equal(support == ModelSupport.Supported, ControlPolicy.FailsafeMayAct(support, profileInUse: false, holding: false));
        Assert.True(ControlPolicy.FailsafeMayAct(support, profileInUse: true, holding: false));
        Assert.True(ControlPolicy.FailsafeMayAct(support, profileInUse: false, holding: true));
    }

    // ---- The full check ------------------------------------------------------------------------------

    [Fact]
    public void ReadOnlyInterface_GetsReadingsOnly()
    {
        var (ec, _) = Newer();
        var step = Assert.Single(VerifyPlan.For(ec, true, writable: false));
        Assert.Equal("sensors", step.Id);
        Assert.Equal((true, ""), new VerifySession(ec).Revert(step)); // every step ends the same way, this one too
    }

    [Fact]
    public void Readings_EndByThemselves_WhateverTheSensorsSay()
    {
        static ReadingsVerdict After(int looks, SensorReading r)
        {
            var c = new ReadingsCheck();
            var v = ReadingsVerdict.Checking;
            for (var i = 0; i < looks; i++) v = c.Look(r);
            return v;
        }
        Assert.Equal(ReadingsVerdict.Right, After(3, new("", 50, 2400, false, false)));
        Assert.Equal(ReadingsVerdict.NoTemperature, After(3, new("", null, null, false, false)));
        Assert.Equal(ReadingsVerdict.OddTemperature, After(3, new("", 200, 2400, false, false)));
        Assert.Equal(ReadingsVerdict.Checking, After(VerifyPlan.FanStoppedReadings - 1, new("", 50, 0, true, false)));
        Assert.Equal(ReadingsVerdict.FanStopped, After(VerifyPlan.FanStoppedReadings, new("", 50, 0, true, false)));
    }

    [Fact]
    public void StoppedFan_IsTriedInAuto_AndTheOldFanSettingComesBack()
    {
        var (ec, fw) = Newer();
        fw.Ram[0xD4] = 0x4D;
        var session = new VerifySession(ec);
        session.Begin();
        Assert.True(session.Apply(VerifyPlan.FanAuto).Ok);
        Assert.Equal(0x0D, fw.Ram[0xD4]);
        session.End();
        Assert.Equal(0x4D, fw.Ram[0xD4]);
    }

    private static MonitorSample S(DateTime at, double w) => new(at, 70, 100, null, null, w, null, null, null, 3000, 100, null, null, null, null, null, null, null);

    [Fact]
    public void Level_TurboDecayAlone_IsNotADifference()
    {
        // A CPU that slows down by itself 40 s into the load, on a laptop whose level changes nothing.
        var m = new ModeMeasurement(_now);
        double Watts(int t) => t < 40 ? 90 : 45;
        var t = 0;
        var e = MeasureEvent.None;
        for (; e == MeasureEvent.None; t++) e = m.Sample(S(_now, Watts(t)), _now.AddSeconds(t), false);
        Assert.Equal(MeasureEvent.SwitchNow, e);
        m.Switched(_now.AddSeconds(t));
        for (e = MeasureEvent.None; e == MeasureEvent.None; t++) e = m.Sample(S(_now, Watts(t)), _now.AddSeconds(t), false);
        Assert.Equal(MeasureEvent.Finished, e);
        var (answer, shown, _) = m.Result(accepted: true, held: true, powerChanged: false, stopped: null, "a", "b");
        Assert.Equal(StepAnswer.Skipped, answer);
        Assert.Contains("can be set", shown);
    }

    [Fact]
    public void Level_SleepOrSilentSensors_EndTheMeasurement()
    {
        var m = new ModeMeasurement(_now);
        m.Sample(S(_now, 40), _now.AddSeconds(1), false);
        Assert.False(m.Stalled(_now.AddSeconds(5)));
        Assert.True(m.Stalled(_now.AddSeconds(600)));
        Assert.Equal(MeasureEvent.Stopped, m.Sample(S(_now, 40), _now.AddSeconds(600), false));
        Assert.Equal(ModeMeasurement.StalledReason, m.StopReason);
    }

    [Fact]
    public void Level_AcceptedIsNeverNotWorking_AndEveryWayOutSaysWhy()
    {
        var m = new ModeMeasurement(_now); // no readings at all
        foreach (var held in new[] { true, false })
            foreach (var power in new[] { true, false })
                foreach (var stopped in new[] { null, "stopped by you", "the CPU reached 95 °C" })
                {
                    var (answer, shown, _) = m.Result(true, held, power, stopped, "a", "b");
                    Assert.NotEqual(StepAnswer.No, answer);
                    Assert.False(string.IsNullOrEmpty(shown));
                }
        Assert.False(string.IsNullOrEmpty(m.Result(false, true, false, null, "a", "b").Shown));
    }

    [Fact]
    public void Level_ChangedBackByAnotherProgram_IsSeen()
    {
        var (ec, fw) = Newer();
        var session = new VerifySession(ec);
        session.Begin();
        var step = VerifyPlan.For(ec, false).Single(s => s.Id == "modeMeasure");
        Assert.True(session.Apply(step).Ok);
        Assert.True(session.StillSet(step));
        fw.Ram[0xD2] = 0xC1;
        Assert.False(session.StillSet(step));
    }

    [Fact]
    public void FullCheck_IsNotOverwrittenByLess()
    {
        const string fw = "17L5IMS1.105";
        string Saved(CheckKind k) => VerifyPlan.ToMarkdown(Array.Empty<VerifyResult>(), fw, _now, k);
        Assert.True(VerifyPlan.Replaces(CheckKind.StoppedEarly, null, fw));
        Assert.False(VerifyPlan.Replaces(CheckKind.StoppedEarly, Saved(CheckKind.Full), fw));
        Assert.False(VerifyPlan.Replaces(CheckKind.Calibration, Saved(CheckKind.Full), fw));
        Assert.False(VerifyPlan.Replaces(CheckKind.StoppedEarly, Saved(CheckKind.Calibration), fw));
        Assert.True(VerifyPlan.Replaces(CheckKind.Full, Saved(CheckKind.Full), fw));
        Assert.True(VerifyPlan.Replaces(CheckKind.StoppedEarly, Saved(CheckKind.Full), "17L5IMS1.106"));
    }

    [Fact]
    public void Ending_SaysWhatDidntGoBack()
    {
        var results = new[] { new VerifyResult("a", "Performance level", StepAnswer.Skipped, "", true), new VerifyResult("b", "Keyboard light", StepAnswer.No, "", true) };
        Assert.Contains("performance level", VerifyPlan.NotBackText(new[] { "shiftMode" }), StringComparison.OrdinalIgnoreCase);
        Assert.Null(VerifyPlan.NotBackText(Array.Empty<string>()));
        Assert.NotEqual(VerifyPlan.Ending(results, Array.Empty<string>()), VerifyPlan.Ending(results, new[] { "shiftMode" }));
    }
}
