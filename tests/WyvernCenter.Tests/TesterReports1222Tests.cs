using WyvernCenter.Core.Monitoring;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;

namespace WyvernCenter.Tests;

/// <summary>What three support reports of 2026-12-22 showed (GF63 Thin 10SCXR, GS65 board MS-16Q4, GF65 Thin 9SD).</summary>
public class TesterReports1222Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-1222-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime T0 = new(2026, 12, 22, 12, 0, 0);

    public TesterReports1222Tests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private (EcController Ec, FakeScm Scm) Laptop(int shift, int kbd)
    {
        var scm = new FakeScm();
        scm[ScmClass.System, 7] = shift;
        scm[ScmClass.System, 8] = kbd;
        scm[ScmClass.System, 9] = 0x0D;
        return (new EcController(ProfileCatalog.Generic, new EcAccess(scm), new SnapshotStore(Path.Combine(_dir, "s.json")),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true), scm);
    }

    // ---- MSI level byte: 0x80 + level while no level is active (MSI's own encoding) ----

    [Theory]
    [InlineData(0x80)] // GF63 Thin 10SCXR
    [InlineData(0x82)] // GS65
    public void LevelNotActiveYet_CanBeSetAndRestored(int shift)
    {
        var (ec, scm) = Laptop(shift, 0x80);
        Assert.True(ec.Set("shiftMode", 0xC2).Ok);
        Assert.Equal(0xC2, scm[ScmClass.System, 7]);
        Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(shift, scm[ScmClass.System, 7]);
    }

    [Fact]
    public void EveryProfileThatChecksTheLevelByte_KnowsBothForms_AndNothingElse()
    {
        var all = ProfileCatalog.Models.Append(ProfileCatalog.Generic).Append(ProfileCatalog.GenericFor(FirmwareInterface.Wmi2));
        foreach (var s in all.Select(p => p.Settings["shiftMode"]).Where(s => s.ExpectValues is { Count: > 0 }))
        {
            for (var level = 0; level <= 4; level++)
            {
                Assert.True(s.LooksRight(0x80 + level));
                Assert.True(s.LooksRight(0xC0 + level));
            }
            Assert.All(new[] { 0x00, 0x05, 0x40, 0x7F, 0x90, 0xFF }, raw => Assert.False(s.LooksRight(raw)));
        }
    }

    // ---- Keyboard light: bit 7 may be set or clear; no steps where the byte can't be a light level ----

    [Fact]
    public void KeyboardLight_WorksWithBit7SetOrClear_AndIsHiddenForAnythingElse()
    {
        var (ms16q4, scm) = Laptop(0x82, 0x03);
        Assert.Single(VerifyPlan.For(ms16q4, true, ms16q4.Fits), s => s.Setting == "kbdBacklight");
        Assert.True(ms16q4.Set("kbdBacklight", 0).Ok);
        Assert.Equal(0x00, scm[ScmClass.System, 8]);
        Assert.True(ms16q4.Set("kbdBacklight", 3).Ok);      // and on again: off isn't a dead end
        Assert.Equal(0x03, scm[ScmClass.System, 8]);         // bit 7 stays as found

        var (other, _) = Laptop(0xC1, 0x47);
        Assert.False(other.Fits("kbdBacklight"));
        Assert.DoesNotContain(VerifyPlan.For(other, true, other.Fits), s => s.Setting == "kbdBacklight");

        var (gf65, _) = Laptop(0xC0, 0x83);
        Assert.True(gf65.Fits("kbdBacklight"));
        Assert.Single(VerifyPlan.For(gf65, true, gf65.Fits), s => s.Setting == "kbdBacklight");
    }

    // ---- MSI level step on a laptop that reaches 95 °C at full load ----

    private static MonitorSample S(double w, int? temp) =>
        new(T0, temp, 100, null, null, w, null, null, null, 3000, 100, null, null, null, null, null, null, null);

    [Theory]
    [InlineData(96, false)]
    [InlineData(70, true)]
    public void TooHotInTheCurrentLevel_CoolsDown_ThenMeasuresBothLevelsWithHalfTheLoad(int temp, bool failsafe)
    {
        var m = new ModeMeasurement(T0);
        Assert.Equal(1, m.LoadShare);
        Assert.Equal(MeasureEvent.CoolDown, m.Sample(S(45, temp), T0.AddSeconds(2), failsafe));
        Assert.Equal(0.5, m.LoadShare);
        Assert.Equal(MeasureEvent.None, m.Sample(S(10, 90), T0.AddSeconds(3), failsafe));   // still warm
        Assert.Equal(MeasureEvent.None, m.Sample(S(10, null), T0.AddSeconds(4), false));    // unknown is not cool
        Assert.Equal(MeasureEvent.None, m.Sample(S(10, 70), T0.AddSeconds(5), true));       // failsafe still holds
        Assert.Equal(MeasureEvent.Resume, m.Sample(S(10, 70), T0.AddSeconds(6), false));

        var e = MeasureEvent.None;
        var t = 7;
        for (; e == MeasureEvent.None && t < 100; t++) e = m.Sample(S(25, 85), T0.AddSeconds(t), false);
        Assert.Equal(MeasureEvent.SwitchNow, e);
        Assert.Equal(25, m.Before!.Watts);              // nothing from the hot full-load try
        Assert.True(t >= 6 + ModeMeasurement.CurrentPhaseSeconds);
        m.Switched(T0.AddSeconds(t));
        Assert.Equal(0.5, m.LoadShare);                 // the same load in the other level
        Assert.StartsWith("a 25 ", m.Trace("a", "b"));
    }

    [Fact]
    public void TooHotEvenWithTheLightestLoad_Stops()
    {
        var m = new ModeMeasurement(T0);
        Assert.Equal(MeasureEvent.CoolDown, m.Sample(S(45, 95), T0.AddSeconds(1), false));
        Assert.Equal(MeasureEvent.Resume, m.Sample(S(5, 60), T0.AddSeconds(2), false));
        Assert.Equal(MeasureEvent.CoolDown, m.Sample(S(30, 95), T0.AddSeconds(3), false));
        Assert.Equal(MeasureEvent.Resume, m.Sample(S(5, 60), T0.AddSeconds(4), false));
        Assert.Equal(0.25, m.LoadShare);
        Assert.Equal(MeasureEvent.Stopped, m.Sample(S(20, 95), T0.AddSeconds(5), false));
        Assert.Contains("95 °C", m.StopReason);
        Assert.Contains("lightest", m.StopReason);
    }

    [Fact]
    public void NeverCoolsDown_Stops()
    {
        var m = new ModeMeasurement(T0);
        m.Sample(S(45, 95), T0, false);
        for (var t = 1; t < ModeMeasurement.CoolDownSeconds; t++) Assert.Equal(MeasureEvent.None, m.Sample(S(5, 90), T0.AddSeconds(t), false));
        Assert.Equal(MeasureEvent.Stopped, m.Sample(S(5, 90), T0.AddSeconds(ModeMeasurement.CoolDownSeconds), false));
    }

    [Fact]
    public void TooHotInTheTestLevel_StillStopsAtOnce()
    {
        var m = new ModeMeasurement(T0);
        for (var t = 0; t <= ModeMeasurement.CurrentPhaseSeconds; t++) m.Sample(S(30, 80), T0.AddSeconds(t), false);
        m.Switched(T0.AddSeconds(65));
        Assert.Equal(MeasureEvent.Stopped, m.Sample(S(30, 95), T0.AddSeconds(66), false));
    }

    [Fact]
    public void NoDifferenceWithALighterLoad_ProvesNothing()
    {
        LoadReading a = new(15, 3000, 80), b = new(15, 3000, 80);
        Assert.Equal(StepAnswer.Skipped, ModeMeasurement.Verdict(a, b, "a", "b").Answer);
        Assert.Equal(StepAnswer.Skipped, ModeMeasurement.Verdict(a, b, "a", "b", loadShare: 0.5).Answer);
        Assert.Equal(StepAnswer.Yes, ModeMeasurement.Verdict(a, new(7, 1700, 60), "a", "b", loadShare: 0.5).Answer);
    }

    // ---- A fan told to run that reads 0 RPM ----

    [Theory]
    [InlineData(0, 128, "0 RPM (set to 128)")] // GF63 Thin 10SCXR
    [InlineData(0, 0, "0 RPM")]                        // a GPU fan that is simply off (GS65)
    [InlineData(0, null, "0 RPM")]
    [InlineData(7272, 48, "7272 RPM")]
    [InlineData(null, 48, "–")]
    public void FanText_SaysWhenAFanShouldBeTurning(int? rpm, int? duty, string expected) =>
        Assert.Equal(expected, FanRpm.Describe(rpm, duty));

    [Fact]
    public void StoppedFan_TheOwnersAnswerIsClearInTheReport()
    {
        Assert.True(FanRpm.ShouldBeTurning(0, 128));
        Assert.False(FanRpm.ShouldBeTurning(0, 0));
        Assert.False(FanRpm.ShouldBeTurning(null, 128));
        Assert.False(FanRpm.ShouldBeTurning(3000, 128));
        Assert.Equal("CPU 80", VerifyPlan.ReadingsNote("CPU 80", false, StepAnswer.No));
        Assert.Contains("hears it or feels air: No", VerifyPlan.ReadingsNote("CPU 80", true, StepAnswer.No));
        Assert.Contains("not answered", VerifyPlan.ReadingsNote("CPU 80", true, StepAnswer.Skipped));
    }

    // ---- A BIOS without a model name ----

    [Theory]
    [InlineData("Please change product name", "MS-16Q4", "MSI laptop (MS-16Q4)")]
    [InlineData("To be filled by O.E.M.", "", null)]
    [InlineData("System Product Name", "MS-16Q4", "MSI laptop (MS-16Q4)")]
    [InlineData("  ", null, null)]
    [InlineData("GF65 Thin 9SD", "MS-16W1", "GF65 Thin 9SD")]
    public void PlaceholderModelNames_AreNotShown(string? model, string? board, string? expected) =>
        Assert.Equal(expected, LaptopName.Of(model, board));
}
