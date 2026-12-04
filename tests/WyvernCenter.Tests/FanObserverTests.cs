using WyvernCenter.Core.Features;

namespace WyvernCenter.Tests;

/// <summary>
/// What Wyvern learns about the fans in normal use: which curve point the firmware is using (EC 0x71 = one of the
/// curve's own values) and how fast that spins the fan. Readings are from real support reports.
/// </summary>
public class FanObserverTests
{
    private static readonly DateTime T0 = new(2026, 12, 4, 12, 0, 0);

    // ---- Which point the firmware uses ------------------------------------------------------------------

    [Fact]
    public void Classify_TheThreeLaptopsInTheReports_FollowTheirCurve()
    {
        // GF63 Thin 10SC: CPU 63 °C, thresholds 0x6A-0x6F, points 0x72-0x78; the firmware used 39 (EC 0x71).
        Assert.Equal(FanFollow.Following, FanObserver.Classify(63, 39, new[] { 55, 64, 73, 76, 82, 88 }, new[] { 30, 39, 45, 58, 68, 100, 85 }));
        // Thin 15 B12UCX: CPU 50 °C, firmware used 40.
        Assert.Equal(FanFollow.Following, FanObserver.Classify(50, 40, new[] { 50, 60, 65, 70, 75, 80 }, new[] { 0, 40, 50, 60, 70, 80, 85 }));
        // GP66 Leopard 11UH: CPU 73 °C, firmware used 64.
        Assert.Equal(FanFollow.Following, FanObserver.Classify(73, 64, new[] { 50, 56, 62, 70, 75, 80 }, new[] { 0, 40, 48, 56, 64, 74, 84 }));
    }

    [Fact]
    public void Classify_TheHottestBand_IsTheSeventhPoint()
    {
        int[] t = { 50, 56, 62, 70, 75, 80 }, curve = { 0, 40, 48, 56, 64, 74, 120 };
        Assert.Equal(FanFollow.Following, FanObserver.Classify(85, 120, t, curve));
        Assert.Equal(FanFollow.Below, FanObserver.Classify(85, 74 - 10, t, curve));
    }

    [Fact]
    public void Classify_CoolingDown_AHotterPointOfTheCurveIsStillTheCurve()
    {
        // The firmware steps down only some degrees below each threshold: at 73 °C it may still run the 75 °C point.
        Assert.Equal(FanFollow.Following, FanObserver.Classify(73, 74, new[] { 50, 56, 62, 70, 75, 80 }, new[] { 0, 40, 48, 56, 64, 74, 84 }));
    }

    [Fact]
    public void Classify_HeatingUp_OnePointBehindIsStillTheCurve()
    {
        // The firmware reads the temperature on its own clock: just past a threshold it may not have moved up yet.
        Assert.Equal(FanFollow.Following, FanObserver.Classify(71, 56, new[] { 50, 56, 62, 70, 75, 80 }, new[] { 0, 40, 48, 56, 64, 74, 84 }));
        // Two points behind is not that.
        Assert.Equal(FanFollow.Below, FanObserver.Classify(71, 48, new[] { 50, 56, 62, 70, 75, 80 }, new[] { 0, 40, 48, 56, 64, 74, 84 }));
    }

    [Fact]
    public void Classify_SlowerThanTheCurve_IsBelow_FasterAndNotOnIt_IsOther()
    {
        int[] t = { 50, 56, 62, 70, 75, 80 }, curve = { 0, 60, 80, 100, 120, 140, 150 };
        Assert.Equal(FanFollow.Below, FanObserver.Classify(77, 90, t, curve));   // e.g. a firmware level holding the fans back
        Assert.Equal(FanFollow.Other, FanObserver.Classify(52, 70, t, curve));   // not a value of this curve, and faster
    }

    [Theory]
    [InlineData(new[] { 55, 64, 73, 76, 82 }, new[] { 30, 39, 45, 58, 68, 100, 85 })]          // six thresholds needed
    [InlineData(new[] { 55, 64, 73, 76, 82, 88 }, new[] { 30, 39, 45, 58, 68, 100 })]         // seven points needed
    [InlineData(new[] { 0, 0, 0, 0, 0, 0 }, new[] { 30, 39, 45, 58, 68, 100, 100 })]          // unreadable thresholds
    [InlineData(new[] { 88, 82, 76, 73, 64, 55 }, new[] { 30, 39, 45, 58, 68, 100, 100 })]    // not ascending
    public void Classify_RefusesWhatIsntACurve(int[] thresholds, int[] curve) =>
        Assert.Null(FanObserver.Classify(70, 50, thresholds, curve));

    [Fact]
    public void Classify_At100DegreesOrMore_SaysNothing()
    {
        // The firmware keeps another threshold at 100 °C (EC 0x70) with a byte of its own (0x79) nobody sets: unknown band.
        Assert.Null(FanObserver.Classify(100, 150, new[] { 50, 56, 62, 70, 75, 80 }, new[] { 0, 40, 48, 56, 64, 74, 150 }));
    }

    [Fact]
    public void MarkUnsaved_KeepsItDirty()
    {
        var o = new FanObserver(new FanLearning { Firmware = "x" });
        o.Record(0xC1, FanFollow.Following);
        o.Snapshot(markSaved: true);
        Assert.False(o.Dirty);
        o.MarkUnsaved();                       // the settings file couldn't be written: try again later
        Assert.True(o.Dirty);
    }

    [Fact]
    public void Classify_EqualThresholds_AreFine()
    {
        // GP66 GPU: the last two thresholds are both 75 °C.
        Assert.Equal(FanFollow.Following, FanObserver.Classify(76, 85, new[] { 55, 60, 65, 70, 75, 75 }, new[] { 0, 49, 58, 67, 76, 85, 85 }));
    }

    // ---- How fast each value spins the fan ------------------------------------------------------------------

    [Fact]
    public void Rpm_CountsOnlyAValueHeldLongEnough()
    {
        var o = new FanObserver(new FanLearning { Firmware = "x" });
        o.ObserveRpm(T0, 0xC1, 64, 3300, boost: false);
        o.ObserveRpm(T0.AddSeconds(5), 0xC1, 64, 3350, boost: false);
        Assert.Null(o.RpmAt(64));                                   // 5 s: the fan may still be changing speed
        o.ObserveRpm(T0.AddSeconds(10), 0xC1, 64, 3380, boost: false);
        Assert.Equal(3380, o.RpmAt(64));
        Assert.True(o.Dirty);
    }

    [Fact]
    public void Rpm_IgnoresCoolerBoostAndMissingReadings()
    {
        var o = new FanObserver(new FanLearning { Firmware = "x" });
        foreach (var s in new[] { 0, 5, 10, 15 })
            o.ObserveRpm(T0.AddSeconds(s), 0xC1, 74, 7272, boost: true);   // Cooler Boost: the value says nothing
        o.ObserveRpm(T0.AddSeconds(20), 0xC1, 74, null, boost: false);
        o.ObserveRpm(T0.AddSeconds(25), null, 74, 3000, boost: false);
        o.ObserveRpm(T0.AddSeconds(30), 0xC1, 74, 0, boost: false);         // no tachometer reading
        Assert.Null(o.RpmAt(74));
        Assert.False(o.Dirty);
    }

    [Fact]
    public void Rpm_AChangedValueStartsTheWaitAgain()
    {
        var o = new FanObserver(new FanLearning { Firmware = "x" });
        o.ObserveRpm(T0, 0xC1, 64, 3300, boost: false);
        o.ObserveRpm(T0.AddSeconds(5), 0xC1, 74, 3500, boost: false);
        o.ObserveRpm(T0.AddSeconds(10), 0xC1, 74, 3600, boost: false);
        Assert.Null(o.RpmAt(74));
        Assert.Null(o.RpmAt(64));
    }

    [Fact]
    public void RpmAt_InterpolatesBetweenLearnedValues_NeverBeyondThem()
    {
        var data = new FanLearning { Firmware = "x" };
        data.Rpm[0xC1] = new Dictionary<int, int> { [40] = 2400, [100] = 4000 };
        var o = new FanObserver(data);
        Assert.Equal(2400, o.RpmAt(40));
        Assert.Equal(3200, o.RpmAt(70));
        Assert.Null(o.RpmAt(150));      // never seen above 100: no guess
        Assert.Null(o.RpmAt(20));
    }

    [Fact]
    public void RpmAt_UsesTheFastestLevel()
    {
        // A level that holds the fans back (seen on some models) must not hide what the fan can do.
        var data = new FanLearning { Firmware = "x" };
        data.Rpm[0xC1] = new Dictionary<int, int> { [100] = 3500 };
        data.Rpm[0xC4] = new Dictionary<int, int> { [100] = 5200 };
        Assert.Equal(5200, new FanObserver(data).RpmAt(100));
    }

    // ---- What goes into the report ------------------------------------------------------------------------

    [Fact]
    public void Markdown_SaysPerLevelWhatHappened()
    {
        var o = new FanObserver(new FanLearning { Firmware = "x" });
        for (var i = 0; i < 3; i++) o.Record(0xC1, FanFollow.Following);
        o.Record(0xC1, FanFollow.Below);
        o.ObserveRpm(T0, 0xC1, 64, 3300, false);
        o.ObserveRpm(T0.AddSeconds(10), 0xC1, 64, 3300, false);
        var md = o.ToMarkdown(level => level == 0xC1 ? "Normal" : "?");
        Assert.Contains("Normal (0xC1): 4 checks: 3 followed the curve, 1 below it, 0 other", md);
        Assert.Contains("64 → 3300", md);
    }

    [Fact]
    public void Snapshot_IsACopy()
    {
        var o = new FanObserver(new FanLearning { Firmware = "x" });
        o.Record(0xC1, FanFollow.Following);
        var snap = o.Snapshot();
        o.Record(0xC1, FanFollow.Following);
        Assert.Equal(1, snap.Follow[0xC1][0]);
        Assert.Equal(2, o.Snapshot().Follow[0xC1][0]);
    }

    [Fact]
    public void Snapshot_ClearsDirty_OnlyWhenAsked()
    {
        var o = new FanObserver(new FanLearning { Firmware = "x" });
        o.Record(0xC1, FanFollow.Following);
        o.Snapshot();
        Assert.True(o.Dirty);
        o.Snapshot(markSaved: true);
        Assert.False(o.Dirty);
    }
}
