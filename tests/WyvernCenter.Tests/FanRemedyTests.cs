using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>
/// Laptops that take a fan curve without following it, or whose fan stands still with one: simulated, through the real
/// write path, 5 s per tick as in the app.
/// </summary>
public class FanRemedyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-fanr-" + Guid.NewGuid().ToString("N"));
    public FanRemedyTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private const int Level = 0xC1;
    private static readonly int[] Steps = { 50, 56, 62, 70, 75, 80 };
    private static readonly int[] Factory = { 0, 40, 48, 56, 64, 74, 84 };

    /// <summary>A pretend laptop; <see cref="Fan"/> gives its live fan value and RPM for the mode byte and the curve's value now.</summary>
    private sealed class Laptop
    {
        public readonly EcController Ec;
        public readonly CoolingHold Hold;
        public readonly FanCurveWatch Watch;
        public readonly FanObserver Observer = new(new FanLearning());
        public readonly Profile InUse = Presets.Create(Presets.Balanced);
        public readonly FakeWmi2 Fw = new();
        public readonly FakeScm Scm = new();
        public DateTime Now = new(2026, 1, 1);
        public int Temp = 78;
        public bool Boost;
        public Func<int, int, (int Duty, int Rpm)> Fan = (_, asked) => (asked, asked * 40);
        private readonly bool _wmi2;

        public Laptop(string dir, bool wmi2, FanMemory? memory = null)
        {
            _wmi2 = wmi2;
            for (var i = 0; i < 6; i++) Fw.Ram[0x6A + i] = (byte)(Scm[ScmClass.Cpu, 5 + i] = Steps[i]);
            for (var i = 0; i < 7; i++)
            {
                Fw.FanBlocks[1][i + 1] = Fw.FanBlocks[2][i + 1] = (byte)Factory[i];
                Scm[ScmClass.Cpu, 11 + i] = Scm[ScmClass.Vga, 11 + i] = Factory[i];
            }
            (Fw.Ram[0xD2], Fw.Ram[0xD3], Fw.Ram[0xD4], Fw.Ram[0xD7]) = (Level, 0x83, 0x0D, 0x80);
            (Scm[ScmClass.System, 7], Scm[ScmClass.System, 9]) = (Level, 0x0D);
            var ec2 = Wmi2Ec.Detect(Fw)!;
            ec2.WritesEnabled = true;
            var profile = wmi2 ? ProfileCatalog.GenericFor(FirmwareInterface.Wmi2) : ProfileCatalog.Generic;
            Ec = new EcController(profile, new EcAccess(Scm, ec2), new SnapshotStore(Path.Combine(dir, "s.json")),
                new WriteLog(Path.Combine(dir, "l.txt")), canWrite: true, canTest: true);
            var remedy = new FanRemedy(memory ?? new FanMemory(), FanControl.ModeValue(profile, FanUse.Alternative) is not null);
            var cooling = new FailsafeCooling(Ec) { FanUse = () => remedy.Use(Level) };
            Hold = new CoolingHold(cooling);
            Watch = new FanCurveWatch(Ec, Hold, remedy);
            Apply();
        }

        public FanMemory Memory => Watch.Remedy.Memory;
        public int Mode => _wmi2 ? Fw.Ram[0xD4] : Scm[ScmClass.System, 9];
        public int[] Curve => Enumerable.Range(0, 7).Select(i => Ec.Get($"cpuCurveSpeed{i}")).ToArray();

        public void Apply()
        {
            Watch.Remedy.Restart(Now);
            FanControl.ApplyCurves(Ec, InUse.CpuCurve, InUse.GpuCurve, Watch.Remedy.Use(Level));
        }

        public void Run(int seconds, Action? each = null)
        {
            for (var s = 0; s < seconds; s += 5)
            {
                Now += TimeSpan.FromSeconds(5);
                each?.Invoke();
                if (Hold.Active) Hold.Enforce(); // as the failsafe's own tick does
                var (duty, rpm) = Fan(Mode, Curve[Steps.Count(t => Temp >= t)]);
                Watch.Tick(Now, InUse, Level, Temp, duty, rpm < 0 ? null : rpm, Boost, Observer);
            }
        }
    }

    private static readonly Func<int, int, (int, int)> OnlyIn8D = (mode, asked) => mode == 0x8D ? (asked, asked * 40) : (48, 1900);
    private static readonly Func<int, int, (int, int)> Never = (_, _) => (48, 1900);
    private static readonly Func<int, int, (int, int)> StopsWithACurve = (mode, asked) => (mode & 0xC0) != 0 ? (asked, 0) : (60, 2500);

    [Fact]
    public void FollowedCurve_NothingHappens()
    {
        var l = new Laptop(_dir, wmi2: true);
        l.Run(1200);
        Assert.Equal(0x4D, l.Mode);
        Assert.False(l.Watch.Remedy.Dirty);
        Assert.Equal(FanCurveState.None, l.Watch.Remedy.State(Level));
    }

    [Fact]
    public void OnlyTheOtherModeIsFollowed_ItIsFoundAndKept()
    {
        var l = new Laptop(_dir, wmi2: true) { Fan = OnlyIn8D };
        l.Run(600);
        Assert.Equal(0x8D, l.Mode);
        Assert.Equal(FanUse.Alternative, l.Memory.Works);
        Assert.False(l.Watch.Remedy.State(Level).Problem);
        l.Apply(); // next profile change or start
        Assert.Equal(0x8D, l.Mode);
        Assert.All(l.Ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.Equal(0x0D, l.Mode);
        Assert.Equal(Factory, l.Curve);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NeverFollowed_TheLaptopRunsItsOwnFansAndCurve_AndTheUserIsToldOnce(bool wmi2)
    {
        var l = new Laptop(_dir, wmi2) { Fan = Never };
        var modes = new HashSet<int>();
        l.Run(600, () => modes.Add(l.Mode));
        Assert.Equal(wmi2, modes.Contains(0x8D) && modes.Contains(0x4D));
        Assert.Equal(0x0D, l.Mode);
        Assert.Equal(Factory, l.Curve); // some laptops go on following the last curve on automatic
        Assert.Equal(FanRemedy.IgnoredText, l.Watch.Remedy.News);
        Assert.Equal(new FanCurveState(FanRemedy.IgnoredText, true), l.Watch.Remedy.State(Level));
        Assert.False(l.Watch.Remedy.State(0xC4).Problem); // another level gets its own chance
        l.Watch.Remedy.News = null;
        l.Apply();
        l.Run(600);
        Assert.Equal(0x0D, l.Mode);
        Assert.Null(l.Watch.Remedy.News);

        l.Watch.Remedy.Retry(l.Now); // "try again", on a laptop that works now
        l.Fan = (_, asked) => (asked, asked * 40);
        l.Apply();
        l.Run(600);
        Assert.Equal(wmi2 ? 0x4D : 0x8D, l.Mode);
        Assert.Equal(FanCurveState.None, l.Watch.Remedy.State(Level));
    }

    [Fact]
    public void OtherModeRefusedByTheFirmware_AutomaticStillWorks()
    {
        var l = new Laptop(_dir, wmi2: true) { Fan = Never };
        l.Fw.Refuse = (0xD4, 0x8D);
        l.Run(600);
        Assert.Equal(0x0D, l.Mode);
        Assert.True(l.Ec.IsAvailable("fanMode"));
        Assert.Equal(FanRemedy.IgnoredText, l.Watch.Remedy.State(Level).Text);
    }

    [Fact]
    public void AutomaticIsSlowerStill_TheCurveStays()
    {
        var l = new Laptop(_dir, wmi2: false) { Fan = (mode, _) => mode == 0x8D ? (70, 2800) : (30, 1200) };
        l.Run(900);
        Assert.Equal(0x8D, l.Mode);
        Assert.Equal(150, l.Curve[6]);
        Assert.Equal(FanRemedy.SlowerText, l.Watch.Remedy.State(Level).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FanStandsStillWithACurve_GoesToAutomatic_AtEveryLevel(bool wmi2)
    {
        var l = new Laptop(_dir, wmi2) { Fan = StopsWithACurve };
        l.Run(120);
        Assert.Equal(0x0D, l.Mode);
        Assert.True(l.Memory.CurveStopsFan);
        Assert.Equal(FanUse.Automatic, l.Watch.Remedy.Use(0xC4));
        Assert.Equal(FanRemedy.StopsText, l.Watch.Remedy.News);
    }

    [Fact]
    public void FanStandsStillWhileTheFailsafeHoldsTheCurve_TheHoldChangesMode_AndStaysThereAfterwards()
    {
        var l = new Laptop(_dir, wmi2: false) { Fan = StopsWithACurve, Temp = 97 };
        l.Hold.SetThermal(true);
        Assert.Equal(0x8D, l.Mode);
        l.Run(120);
        Assert.True(l.Hold.Active);
        Assert.Equal(0x0D, l.Mode);
        Assert.All(l.Curve, v => Assert.Equal(150, v)); // full speed for a firmware that follows it on automatic
        l.Temp = 70;
        Assert.True(l.Hold.SetThermal(false).Released!.UserFanPending);
        l.Watch.Set(l.Now, l.InUse, Level);
        Assert.Equal(0x0D, l.Mode);
        l.Hold.SetThermal(true); // next time: straight in the mode where the fan turns
        Assert.Equal(0x0D, l.Mode);
    }

    [Fact]
    public void FanReadsZeroOnAutomaticToo_SaysHaveItChecked_AndPutsTheCurveBack_Once()
    {
        var l = new Laptop(_dir, wmi2: false) { Fan = (_, asked) => (asked, 0) };
        var changes = 0;
        var mode = l.Mode;
        l.Run(1800, () => { if (l.Mode != mode) { changes++; mode = l.Mode; } });
        Assert.Equal(0x8D, l.Mode);
        Assert.Equal(2, changes);
        Assert.Equal(FanRemedy.SilentText, l.Watch.Remedy.State(Level).Text);
        l.Fan = (_, asked) => (asked, asked * 40); // repaired
        l.Run(900);
        Assert.False(l.Watch.Remedy.State(Level).Problem);
    }

    [Fact]
    public void ThingsThatProveNothing_ChangeNothing()
    {
        void Untouched(string why, Laptop l, Action<Laptop, int>? each = null)
        {
            var mode = l.Mode;
            var n = 0;
            l.Run(900, () => { each?.Invoke(l, n++); Assert.True(l.Mode == mode, why); });
            Assert.True(l.Watch.Remedy.State(Level) == FanCurveState.None, why);
            File.Delete(Path.Combine(_dir, "s.json"));
        }
        Untouched("a cool laptop with a fan that is off", new Laptop(_dir, false) { Temp = 48, Fan = (_, _) => (0, 0) });
        Untouched("fan off below 70 °C", new Laptop(_dir, false) { Temp = 66, Fan = (_, asked) => (asked, 0) });
        Untouched("dead live value: 0 while the fan turns", new Laptop(_dir, false) { Fan = (_, _) => (0, 3000) });
        Untouched("fans near full speed", new Laptop(_dir, false) { Fan = (_, _) => (40, 5200) });
        Untouched("no fan speed readable", new Laptop(_dir, true) { Fan = (_, _) => (40, -1) });
        Untouched("one odd look at a time", new Laptop(_dir, true), (l, n) => l.Fan = (_, asked) => n % 5 == 0 ? (30, 0) : (asked, 3000));
        Untouched("Cooler Boost on", new Laptop(_dir, true) { Fan = Never, Boost = true });
        Untouched("profile applied again and again", new Laptop(_dir, true) { Fan = Never }, (l, n) => { if (n % 7 == 0) l.Apply(); });
        var set = new Laptop(_dir, true) { Fan = Never };
        Assert.True(set.Ec.BeginTest());
        Untouched("set-up running", set);
    }

    [Fact]
    public void DeadLiveValueFoundOutOnTheWay_TheCurveComesBack_WithoutAMessage()
    {
        // The live value always reads 48; the fan really follows the curve.
        var l = new Laptop(_dir, wmi2: false) { Fan = (mode, asked) => (48, mode == 0x8D ? asked * 30 : 1500) };
        l.Run(900);
        Assert.Equal(0x8D, l.Mode);
        Assert.Equal(FanCurveState.None, l.Watch.Remedy.State(Level));
    }

    [Fact]
    public void CalibrationResult_IsUsed()
    {
        var m = new FanMemory();
        m.Followed(Level, FanUse.Alternative);
        Assert.Equal(0x8D, new Laptop(_dir, true, m).Mode);
        m.NotFollowed(Level);
        Assert.Equal(0x0D, new Laptop(_dir, true, m.Copy()).Mode);
    }

    [Fact]
    public void FailsafeOverAnAlternativeMode_LeavesItAndPutsItBack()
    {
        var m = new FanMemory();
        m.Followed(Level, FanUse.Alternative);
        var l = new Laptop(_dir, wmi2: true, m);
        var curve = l.Curve;
        l.Fw.FailWritesAt = 0x98; // no Cooler Boost: through the curves
        l.Hold.SetThermal(true);
        Assert.Equal(0x8D, l.Mode);
        Assert.Empty(l.Hold.Enforce());
        l.Hold.SetThermal(false);
        Assert.Equal(0x8D, l.Mode);
        Assert.Equal(curve, l.Curve);
    }

    [Fact]
    public void ARecordedCurveThatNeverCools_IsNotPutBack()
    {
        var l = new Laptop(_dir, wmi2: false);
        File.WriteAllText(Path.Combine(_dir, "s.json"), System.Text.RegularExpressions.Regex.Replace(
            File.ReadAllText(Path.Combine(_dir, "s.json")), "(CurveSpeed\\d\": )\\d+", "${1}0"));
        FanControl.ToAutomatic(l.Ec);
        Assert.Equal(0x0D, l.Mode);
        Assert.Equal(150, l.Curve[6]);
    }
}
