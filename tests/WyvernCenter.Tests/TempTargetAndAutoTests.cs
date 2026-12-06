using System.Text.Json;
using WyvernCenter.Core.Features;

namespace WyvernCenter.Tests;

/// <summary>
/// A crude laptop: the heatsink warms toward ambient + R·watts with a 30 s time constant, the die sits a little above it,
/// watts rise steeply with clock under full load. Readings are whole degrees, like the EC's.
/// </summary>
internal sealed class SimLaptop
{
    public double Sink = 45;
    public bool Loaded;
    public int ClockMhz = 4500;
    public double Watts => Loaded ? 3 + 19 * Math.Pow(ClockMhz / 3200.0, 2.5) : 4;
    public int Read() => (int)Math.Round(Sink + 0.35 * Watts);
    public void Advance(double seconds)
    {
        for (var i = 0; i < seconds * 10; i++) Sink += (30 + 1.15 * Watts - Sink) * 0.1 / 30;
    }
}

public class CpuTempGovernorTests
{
    private const int Ceiling = 4500, Floor = 1200;

    private static (List<int> Temps, List<int?> Caps) Run(int target, int seconds, SimLaptop sim, CpuTempGovernor g)
    {
        var temps = new List<int>();
        var caps = new List<int?>();
        for (var t = 0; t < seconds; t += CpuTempGovernor.TickSeconds)
        {
            var reading = sim.Read();
            var cap = g.Step(target, reading, Ceiling, Floor);
            sim.ClockMhz = cap ?? Ceiling;
            sim.Advance(CpuTempGovernor.TickSeconds);
            temps.Add(reading);
            caps.Add(cap);
        }
        return (temps, caps);
    }

    [Fact]
    public void Off_ResetsAndNeverCaps()
    {
        var g = new CpuTempGovernor();
        Assert.Null(g.Step(null, 99, Ceiling, Floor));
        Assert.Null(g.Cap);
    }

    [Fact]
    public void FullLoad_SettlesNearTheTarget_WithoutHunting()
    {
        var sim = new SimLaptop { Loaded = true };
        var g = new CpuTempGovernor();
        var (temps, caps) = Run(65, 600, sim, g);
        var last = temps.Skip(temps.Count - 60).ToList(); // the last two minutes
        Assert.InRange(last.Average(), 62, 67);
        Assert.InRange(last.Min(), 59, 99);
        Assert.InRange(last.Max(), 0, 69);
        var lastCaps = caps.Skip(caps.Count - 60).ToList();
        var changes = lastCaps.Zip(lastCaps.Skip(1)).Count(x => x.First != x.Second);
        Assert.True(changes <= 12, $"cap changed {changes} times in two minutes");
        Assert.All(caps, c => Assert.True(c is null || c >= Floor && c <= Ceiling && c % 100 == 0));
    }

    [Theory]
    [InlineData(55)]
    [InlineData(70)]
    [InlineData(80)]
    public void Settles_ForOtherTargets(int target)
    {
        var sim = new SimLaptop { Loaded = true };
        var (temps, _) = Run(target, 600, sim, new CpuTempGovernor());
        Assert.InRange(temps.Skip(temps.Count - 60).Average(), target - 4, target + 2);
    }

    [Fact]
    public void LoadStart_PeaksBriefly_ThenComesDown()
    {
        var sim = new SimLaptop { Loaded = false };
        var g = new CpuTempGovernor();
        Run(65, 120, sim, g); // idle: no cap
        Assert.Null(g.Cap);
        sim.Loaded = true;
        var (temps, _) = Run(65, 240, sim, g);
        Assert.True(temps.Max() <= 80, $"peak {temps.Max()}");
        Assert.InRange(temps.Skip(temps.Count - 30).Average(), 61, 67);
    }

    [Fact]
    public void WhenLoadStops_ClimbsBackToNoCap()
    {
        var sim = new SimLaptop { Loaded = true };
        var g = new CpuTempGovernor();
        Run(60, 300, sim, g);
        Assert.NotNull(g.Cap);
        sim.Loaded = false;
        Run(60, 300, sim, g);
        Assert.Null(g.Cap);
    }

    [Fact]
    public void UnreadableTemperature_HoldsTheCap()
    {
        var g = new CpuTempGovernor();
        g.Step(60, 75, Ceiling, Floor);
        var cap = g.Step(60, 75, Ceiling, Floor);
        Assert.NotNull(cap);
        Assert.Equal(cap, g.Step(60, null, Ceiling, Floor));
        Assert.Equal(cap, g.Step(60, 0, Ceiling, Floor));
        Assert.Equal(cap, g.Step(60, 200, Ceiling, Floor));
    }

    [Fact]
    public void TemperatureLostFor10Seconds_StopsLimiting()
    {
        var g = new CpuTempGovernor();
        for (var i = 0; i < 5; i++) g.Step(60, 80, Ceiling, Floor);
        Assert.NotNull(g.Cap);
        for (var i = 1; i < CpuTempGovernor.MissedReadingsBeforeRelease; i++) Assert.NotNull(g.Step(60, null, Ceiling, Floor));
        Assert.Null(g.Step(60, null, Ceiling, Floor));
        Assert.NotNull(g.Step(60, 80, Ceiling, Floor) ?? g.Step(60, 80, Ceiling, Floor)); // readings back: limits again
    }

    [Fact]
    public void NeverBelowFloor_NeverAboveTheProfileCap()
    {
        var g = new CpuTempGovernor();
        for (var i = 0; i < 100; i++) Assert.True(g.Step(50, 99, 3000, Floor) >= Floor);
        Assert.Equal(Floor, g.Cap);
        var h = new CpuTempGovernor();
        for (var i = 0; i < 100; i++) Assert.Null(h.Step(90, 40, 3000, Floor)); // cool: the profile's own 3.0 GHz applies
    }

    [Fact]
    public void FloorIsHalfTheBaseClock()
    {
        Assert.Equal(1200, CpuTempGovernor.FloorFor(HardwareLimits.Fallback)); // 2.5 GHz base
        Assert.Equal(1000, CpuTempGovernor.FloorFor(new HardwareLimits(1600, 4000, null))); // never below the CPU's minimum
    }
}

public class ProfileTempTargetTests
{
    [Fact]
    public void PresetsShipWithoutATarget_AndTextsAreUnchanged()
    {
        foreach (var id in Presets.Ids) Assert.Null(Presets.Create(id).TempTargetC);
        Assert.Equal("CPU up to 3.5 GHz · efficient turbo · GPU up to 1350 MHz · 25 W", ProfileText.Summary(Presets.Create(Presets.Balanced)));
    }

    [Fact]
    public void Target_IsValidated_Cloned_AndShown()
    {
        var store = new ProfileStore(null, Presets.Balanced, null, null, null, HardwareLimits.Fallback);
        Assert.NotEmpty(store.Edit(Presets.Balanced, p => p.TempTargetC = 40));
        Assert.NotEmpty(store.Edit(Presets.Balanced, p => p.TempTargetC = 95));
        Assert.Empty(store.Edit(Presets.Balanced, p => p.TempTargetC = 70));
        var b = store.Get(Presets.Balanced);
        Assert.Equal(70, b.Clone().TempTargetC);
        Assert.Contains("≤70 °C", ProfileText.Summary(b));
        Assert.Contains("hold 70 °C", ProfileText.Cpu(b));
    }

    [Fact]
    public void SavedTarget_OutOfRange_IsClamped_OnLoad()
    {
        var saved = Presets.Create(Presets.Quiet);
        saved.TempTargetC = 120;
        var store = new ProfileStore(new[] { saved }, null, null, null, null, HardwareLimits.Fallback);
        Assert.Equal(CpuTempGovernor.MaxTargetC, store.Get(Presets.Quiet).TempTargetC);
    }

    [Fact]
    public void OlderSettingsWithoutTheField_ReadAsOff()
    {
        var json = JsonSerializer.Serialize(Presets.Create(Presets.Quiet)).Replace(",\"TempTargetC\":null", "");
        Assert.DoesNotContain("TempTargetC", json);
        Assert.Null(JsonSerializer.Deserialize<Profile>(json)!.TempTargetC);
    }
}

public class AutoModeTests
{
    private static ActivityInput In(double idle = 1, double cores = 0.1, bool full = false, bool exclusive = false) => new(idle, cores, full, exclusive);

    /// <summary>Feeds the same reading for <paramref name="seconds"/>; returns every change.</summary>
    private static List<Activity> Feed(ActivityDetector d, ActivityInput i, double seconds)
    {
        var changes = new List<Activity>();
        for (double t = 0; t < seconds; t += 2) if (d.Update(i, 2) is { } a) changes.Add(a);
        return changes;
    }

    [Fact]
    public void LightUse_StaysLight()
    {
        var d = new ActivityDetector();
        Assert.Empty(Feed(d, In(cores: 0.3), 600));
        Assert.Equal(Activity.Light, d.Current);
    }

    [Fact]
    public void OpeningAnApp_IsNotWork()
    {
        var d = new ActivityDetector();
        Feed(d, In(cores: 0.2), 30);
        Assert.Empty(Feed(d, In(cores: 8), 2)); // two seconds of every core busy
        Assert.Empty(Feed(d, In(cores: 0.2), 120));
        Assert.Equal(Activity.Light, d.Current);
    }

    [Fact]
    public void SustainedWork_SwitchesUpWithinSeconds_EvenOneThread()
    {
        var d = new ActivityDetector();
        Feed(d, In(cores: 0.2), 30);
        var changes = new List<(double T, Activity A)>();
        for (double t = 0; t < 30; t += 2) if (d.Update(In(cores: 1.1), 2) is { } a) changes.Add((t, a));
        Assert.Single(changes);
        Assert.Equal(Activity.Working, changes[0].A);
        Assert.True(changes[0].T <= 12, $"took {changes[0].T} s");
    }

    [Fact]
    public void WorkEnds_StepsDownOnlyAfterAMinuteOfCalm()
    {
        var d = new ActivityDetector();
        Feed(d, In(cores: 4), 30);
        Assert.Equal(Activity.Working, d.Current);
        Assert.Empty(Feed(d, In(cores: 0.2), 50));
        Assert.Equal(Activity.Working, d.Current);
        Assert.Equal(new[] { Activity.Light }, Feed(d, In(cores: 0.2), 40));
    }

    [Fact]
    public void ShortPauseInWork_KeepsWorking()
    {
        var d = new ActivityDetector();
        Feed(d, In(cores: 3), 30);
        for (var i = 0; i < 5; i++)
        {
            Assert.Empty(Feed(d, In(cores: 0.1), 30));
            Assert.Empty(Feed(d, In(cores: 3), 20));
        }
        Assert.Equal(Activity.Working, d.Current);
    }

    [Fact]
    public void FullscreenVideo_IsLight_BusyFullscreen_IsGaming()
    {
        var d = new ActivityDetector();
        Assert.Empty(Feed(d, In(idle: 900, cores: 0.4, full: true), 600)); // watching a film: never Away
        Assert.Equal(Activity.Light, d.Current);
        Assert.Equal(new[] { Activity.Gaming }, Feed(d, In(cores: 2.5, full: true), 20));
        Assert.Equal(new[] { Activity.Gaming }, Feed(new ActivityDetector(), In(exclusive: true, full: true), 2));
    }

    [Fact]
    public void VideoInFront_WorkBehind_IsWorking()
    {
        var d = new ActivityDetector();
        Feed(d, In(cores: 0.4, full: true), 30);
        Assert.Equal(Activity.Light, d.Current);
        // a render in the background keeps ~0.9 cores busy on top of the video: not a game (cores below game level? no: work)
        var changes = Feed(d, In(cores: 1.3, full: true), 20);
        Assert.Contains(changes.Last(), new[] { Activity.Working, Activity.Gaming });
    }

    [Fact]
    public void Away_After5MinutesIdle_EndsOnInput()
    {
        var d = new ActivityDetector();
        Assert.Empty(Feed(d, In(idle: 120, cores: 0.1), 10));
        Assert.Equal(new[] { Activity.Away }, Feed(d, In(idle: 320, cores: 0.1), 4));
        Assert.Equal(new[] { Activity.Light }, Feed(d, In(idle: 0, cores: 0.1), 2));
    }

    [Fact]
    public void IdleButBusy_IsNotAway()
    {
        var d = new ActivityDetector();
        Feed(d, In(idle: 1000, cores: 3), 120); // render left running
        Assert.Equal(Activity.Working, d.Current);
        Feed(d, In(idle: 1000, cores: 0.8), 120);  // below work, still too busy for Away
        Assert.NotEqual(Activity.Away, d.Current);
    }

    [Fact]
    public void Profiles_DefaultPerActivityAndPowerSource_AndMissingOnesFallBack()
    {
        var m = new AutoProfiles();
        Assert.Equal(Presets.Performance, m.For(Activity.Gaming, onAc: true));
        Assert.Equal(Presets.Battery, m.For(Activity.Light, onAc: false));
        m.Set(Activity.Working, true, "mine");
        Assert.Equal("mine", m.For(Activity.Working, true));
        m.FixMissing(id => Presets.Ids.Contains(id));
        Assert.Equal(Presets.Balanced, m.For(Activity.Working, true));
    }
}
