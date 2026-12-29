using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;

namespace WyvernCenter.Tests;

/// <summary>The report has to tell the whole story by itself: nobody can ask the owner anything afterwards.</summary>
public class ReportConclusionsTests : IDisposable
{
    private const string Firmware = "16R8IMS2.116 08232024 10:37:57";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-concl-" + Guid.NewGuid().ToString("N"));
    public ReportConclusionsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private static SupportReport.Info Laptop(params VerifyResult[] results) =>
        ReceivedReportTests.Report(ReceivedReportTests.Laptop2()) with { Check = new SavedCheck("0.6.2", Firmware, new DateTime(2026, 12, 22), results) };

    private static string Conclusions(SupportReport.Info i) => string.Join("\n", ReportConclusions.For(i));

    [Fact]
    public void HealthyLaptop_HasNone()
    {
        Assert.Equal("", Conclusions(Laptop(new VerifyResult("modeMeasure", "Level", StepAnswer.Yes, "clear difference", true))));
    }

    [Fact]
    public void FanToldToSpin_ReadingZero_NowOrInTheCheck()
    {
        Assert.Contains("CPU fan is told to spin (set to 128 of 150) but reads 0 RPM",
            Conclusions(Laptop() with { Fans = new[] { new SupportReport.Fan("CPU", 128, 0, 82) } }));
        Assert.DoesNotContain("fan", Conclusions(Laptop() with { Fans = new[] { new SupportReport.Fan("CPU", 0, 0, 40) } }));

        var t = new DateTime(2026, 1, 1);
        var watch = new FanResponseWatch();
        watch.Sample("CPU", 0, 60, 70, t);
        watch.Begin("Max Cooling (test)", t);
        watch.Sample("CPU", 0, 150, 72, t.AddSeconds(4));
        var info = Laptop();
        info = info with { Check = info.Check! with { Fans = End(watch) } };
        Assert.Contains("CPU fan is told to spin (set to 150 of 150)", Conclusions(info));
        Assert.Contains("CPU fan in \"Max Cooling (test)\": 0 RPM before, 0 RPM at most (set to 150), never clearly faster, 72 °C", SupportReport.Build(info));
    }

    private static IReadOnlyList<FanResponse> End(FanResponseWatch w) { w.End(); return w.Results; }

    [Fact]
    public void FanResponse_KeepsThePeakAndTheTime_NotTheLastReading()
    {
        var t = new DateTime(2026, 1, 1);
        var watch = new FanResponseWatch();
        watch.Sample("CPU", 2400, 43, 50, t);
        watch.Begin("Cooler Boost (test)", t);
        watch.Sample("CPU", 2450, 43, 50, t.AddSeconds(1));
        watch.Sample("CPU", 6233, 150, 51, t.AddSeconds(3.5));
        watch.Sample("CPU", 5900, 150, 49, t.AddSeconds(5));
        Assert.Equal(new FanResponse("CPU", "Cooler Boost (test)", 2400, 6233, 150, 3.5, 51), Assert.Single(End(watch)));
    }

    [Fact]
    public void AcceptedLevelWithoutEffect_AndTooHot_AreToldApart()
    {
        var none = Conclusions(Laptop(new VerifyResult("modeMeasure", "Level", StepAnswer.Skipped, "no clear difference: 53 W, 50 W", true)));
        Assert.Contains("accepted, but the CPU's power didn't change", none);
        Assert.Contains(ReportConclusions.NeedsDeveloper, none);
        var hot = Conclusions(Laptop(new VerifyResult("any", "Level", StepAnswer.Skipped, "stopped: the CPU reached 95 °C even with the lightest load", true)));
        Assert.Contains("Too hot to compare the MSI levels; changing the level itself works.", hot);
        Assert.DoesNotContain(ReportConclusions.NeedsDeveloper, hot);
    }

    /// <summary>Katana 15 HX (2026-12-29): the owner's No about the keyboard light was reported as the MSI level's.</summary>
    [Fact]
    public void KeyboardLightThatDoesNothing_IsNotBlamedOnTheLevel()
    {
        var text = Conclusions(Laptop(new VerifyResult("kbdChange", "Keyboard light", StepAnswer.No, "owner's answer; 3 → 0: accepted, read back 0", true)));
        Assert.DoesNotContain("MSI level", text);
        Assert.Contains("keyboard light", text);
        Assert.Contains("RGB keyboard", text);
    }

    [Fact]
    public void LevelWithoutEffect_BlamesTheCpuLimitOnlyWhenItWasOnDuringTheTest()
    {
        var now = new SupportReport.State("WMI v2", true, "charger", 96, "Efficiency", 100, 1800, "battery", null, false, false);
        VerifyResult Level(string note) => new("modeMeasure", "Performance level", StepAnswer.Skipped, "no clear difference: 15 W, 15 W" + note, true);
        Assert.Contains("CPU limit in Windows' power plan", Conclusions(Laptop(Level("")) with { Now = now }));
        var lifted = Conclusions(Laptop(Level("; " + CpuLimitLift.Note)) with { Now = now });
        Assert.DoesNotContain("CPU limit in Windows' power plan", lifted);
        Assert.Contains(ReportConclusions.NeedsDeveloper, lifted);
    }

    [Fact]
    public void MsiSoftware_AndAMissingChargeLimit_AreSaid()
    {
        Assert.Contains("MSI's own software is running", Conclusions(Laptop() with { MsiServices = new[] { ("MSI_Central_Service", "running") } }));
        Assert.DoesNotContain("charge limit", Conclusions(Laptop()));
        var older = ReceivedReportTests.Report(new FakeScm(), "16V1EMS1.111");
        Assert.Contains("charge limit isn't available on this laptop", Conclusions(older));
        Assert.Contains("Not offered by this laptop's firmware interface: Cooler Boost, charge limit", SupportReport.Build(older));
    }

    [Fact]
    public void CheckFromAnotherFirmware_IsLeftOut_AndOneFromAnOlderVersionIsMarked()
    {
        var old = SavedCheck.FromMarkdown(VerifyPlan.ToMarkdown(new[] { new VerifyResult("a", "Cooler Boost (test)", StepAnswer.No, "old note") }, "16R8IMS2.110 01012023 10:00:00", new DateTime(2026, 11, 1, 9, 30, 0)));
        var text = SupportReport.Build(Laptop() with { Check = old });
        Assert.DoesNotContain("old note", text);
        Assert.Contains("made on another firmware version", text);

        text = SupportReport.Build(Laptop() with { Check = old! with { Firmware = Firmware } });
        Assert.Contains("- Cooler Boost (test): No. old note", text);
        Assert.Contains("made with an older version of Wyvern", text);
        Assert.Contains("made with Wyvern 0.6.1, not this one (0.6.2)", Conclusions(Laptop() with { Check = old with { App = "0.6.1", Firmware = Firmware } }));
    }

    [Fact]
    public void SavedCheck_ComesBackFromItsFile()
    {
        var c = new SavedCheck("0.6.2", Firmware, new DateTime(2026, 12, 22), new[] { new VerifyResult("a", "A", StepAnswer.Skipped, "n", true) },
            new[] { new FanResponse("CPU", "s", 1, 2, 3, 4.5, null) }, new[] { new WriteRecord("shiftMode", 1, 2, 1, SetOutcome.Failed, "didNotHold", 2, new DateTime(2026, 1, 1)) });
        var back = SavedCheck.FromJson(c.ToJson())!;
        Assert.Equal((c.App, c.Firmware, c.When), (back.App, back.Firmware, back.When));
        Assert.Equal(c.Results, back.Results);
        Assert.Equal(c.Fans, back.Fans);
        Assert.Equal(c.Failures, back.Failures);
        Assert.Null(SavedCheck.FromJson("{}"));
        Assert.Null(SavedCheck.FromJson("not json"));
    }

    // ---- What was written -----------------------------------------------------------------------------

    [Fact]
    public void EveryWriteAttempt_IsKeptWithItsBytes_ButNeverAnErrorsText()
    {
        var scm = new FakeScm();
        scm[ScmClass.System, 7] = 0xC1;
        var ec = new EcController(ProfileCatalog.Generic, new EcAccess(scm), new SnapshotStore(Path.Combine(_dir, "s.json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true);
        var history = new WriteHistory();
        ec.Attempted += history.Add;
        ec.Set("shiftMode", 0xC2);
        scm.WritesDontStick = true;
        ec.Set("shiftMode", 0xC4);
        ec.Set("kbdBacklight", 9);
        scm[ScmClass.System, 9] = 0x00;
        ec.Set("fanMode", 0);
        var w = history.Snapshot();
        Assert.Equal(new[]
        {
            ("shiftMode", 0xC1, 0xC2, 0xC2, ""), ("shiftMode", 0xC2, 0xC4, 0xC2, "didNotHold"),
            ("kbdBacklight", -1, -1, -1, "valueNotAllowed"), ("fanMode", 0x00, -1, -1, "notRecognised"),
        }, w.Select(x => (x.Setting, x.Before ?? -1, x.Wanted ?? -1, x.ReadBack ?? -1, x.Reason)));

        var failed = new SetResult("shiftMode", SetOutcome.Failed, @"error: C:\Users\Someone\x is gone; reverted") { Bytes = new(0xC1, 0xC2, Error: "IOException") };
        history.Add(failed);
        Assert.Equal("IOException", history.Snapshot()[^1].Reason);
        Assert.DoesNotContain("Someone", failed.ReportText);
    }

    [Fact]
    public void History_CountsRepeats_AndDropsSuccessesBeforeFailures()
    {
        var history = new WriteHistory();
        for (var i = 0; i < 3; i++) history.Add(new SetResult("fanMode", SetOutcome.Failed, "x") { Bytes = new(1, 2, 1) });
        for (var i = 0; i < 100; i++) history.Add(new SetResult("shiftMode", SetOutcome.Ok, "x") { Bytes = new(i, i + 1, i + 1) });
        var all = history.Snapshot();
        Assert.Equal(WriteHistory.Capacity, all.Count);
        Assert.Equal(3, Assert.Single(all, w => !w.Ok).Count);
        Assert.Equal(99, all[^1].Before);
    }

    // ---- Size and privacy -------------------------------------------------------------------------------

    [Fact]
    public void WorstCase_StaysShort_KeepsTheFailures_AndLeaksNothing()
    {
        var readings = string.Join(" → ", Enumerable.Range(0, 12).Select(n => $"CPU {47 + n} °C · fan {2300 + n} RPM / GPU 44 °C · fan 0 RPM"));
        var long1 = "error C:\\Users\\Jane Doe\\AppData\\x.dll; " + string.Join(", ", Enumerable.Range(0, 200).Select(n => $"EC 0x{n:X2} 0x00→0x01"));
        var results = Enumerable.Range(0, 10).Select(n => new VerifyResult($"step{n}", $"Step {n}", StepAnswer.Yes, n % 2 == 0 ? readings : long1)).ToArray();
        var history = new WriteHistory();
        history.Add(new SetResult("shiftMode", SetOutcome.Failed, "x") { Bytes = new(0xC1, 0xC2, 0xC1) });
        for (var i = 0; i < 60; i++) history.Add(new SetResult("cpuCurveSpeed" + i % 7, SetOutcome.Ok, "x") { Bytes = new(i, i + 1, i + 1) });
        var info = Laptop(results) with
        {
            Writes = history.Snapshot(), PowerTuning = new string('p', 500), Dsdt = new byte[60000],
            Fans = new[] { new SupportReport.Fan("CPU", 43, 2400, 50), new SupportReport.Fan("GPU", 0, 0, null) },
            Now = new SupportReport.State("WMI v2", true, "charger", 80, "Balanced", 100, 0, "custom", 80, false, false),
        };
        var text = SupportReport.Build(info);
        Assert.True(text.Length <= SupportReport.MaxLength, $"{text.Length} characters");
        Assert.DoesNotContain("Jane", text);
        Assert.Contains("- Step 0: Yes. CPU 47–58 °C · fan 2300–2311 RPM / GPU 44 °C · fan 0 RPM (12 readings)", text);
        Assert.Contains("- shiftMode@EC[0xD2] 0xC1:0xC2=0xC1 Failed didNotHold", text);
        Assert.All(text.Split('\n').Where(l => l.StartsWith("- Step")), l => Assert.True(l.Length < 260));
        var (data, problem) = ReportData.Decode(text);
        Assert.Null(problem);
        Assert.Contains(data!.Writes!, w => w.Contains("didNotHold"));
    }

    /// <summary>What a report's data may hold: adding a field here is a privacy decision.</summary>
    [Fact]
    public void DataBlock_HasOnlyTheAllowedFields()
    {
        Assert.Equal(new[]
        {
            "Access", "App", "Bios", "Blocks", "Board", "Check", "Control", "EcFlags", "EcRam", "Fans", "FanTests", "Firmware", "Format",
            "Interface", "InterfaceVersion", "Lights", "Model", "Profile", "Scm", "Support", "Unrecognised", "Writes",
        }, typeof(ReportData).GetProperties().Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase));
    }
}
