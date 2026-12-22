using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>Full cooling on a hot laptop goes before everything else: a full disk, an earlier refusal, a running check.</summary>
public class CoolingFirstTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-cool-" + Guid.NewGuid().ToString("N"));
    private readonly FakeScm _scm = new();
    private readonly FakeWmi2 _fw = new();
    private static readonly int[] Users = { 20, 30, 40, 50, 60, 70, 80 };

    public CoolingFirstTests()
    {
        Directory.CreateDirectory(_dir);
        (_scm[ScmClass.System, 7], _scm[ScmClass.System, 8], _scm[ScmClass.System, 9]) = (0xC1, 0x81, 0x0D);
        for (var i = 0; i < 7; i++) _scm[ScmClass.Cpu, 11 + i] = _scm[ScmClass.Vga, 11 + i] = Users[i];
        (_fw.Ram[0xD2], _fw.Ram[0xD3], _fw.Ram[0xD4], _fw.Ram[0xD7], _fw.Ram[0x98]) = (0xC1, 0x81, 0x0D, 0xE4, 0x02);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private EcController Start(bool wmi2 = false)
    {
        Wmi2Ec? newer = null;
        if (wmi2) (newer = Wmi2Ec.Detect(_fw)!).WritesEnabled = true;
        return new(ProfileCatalog.GenericFor(wmi2 ? FirmwareInterface.Wmi2 : FirmwareInterface.Scm), new EcAccess(_scm, newer),
            new SnapshotStore(Path.Combine(_dir, "snapshot.json"), flushToDisk: false), new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true);
    }

    private int[] CpuCurve => Enumerable.Range(11, 7).Select(i => _scm[ScmClass.Cpu, i]).ToArray();
    private bool Full => CpuCurve.All(v => v == 150) && _scm[ScmClass.System, 9] == 0x8D;

    /// <summary>What AppController does when a hold ends with no profile in use.</summary>
    private static void Release(EcController ec, CoolingHold hold)
    {
        if (hold.SetThermal(false).Released is { UserFanPending: true }) ec.RestoreSnapshot(n => n == "fanMode" || n.Contains("CurveSpeed"));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void NothingCanBeSaved_TheFansStillGoToFullSpeed_AndBack(bool unreadable)
    {
        if (unreadable) Directory.CreateDirectory(Path.Combine(_dir, "snapshot.temporary.json")); // reading it fails, not just saving
        foreach (var f in new[] { "snapshot.json.tmp", "snapshot.temporary.json.tmp" }) Directory.CreateDirectory(Path.Combine(_dir, f));
        var ec = Start();
        var hold = new CoolingHold(new FailsafeCooling(ec));
        Assert.All(hold.SetThermal(true).Results, r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
        Assert.True(Full);
        Release(ec, hold);
        Assert.Equal(Users, CpuCurve);
        Assert.Equal(0x0D, _scm[ScmClass.System, 9]);
        Assert.Equal(SetOutcome.Rejected, ec.Set("shiftMode", 0xC4).Outcome); // anything else still waits for the disk
    }

    [Fact]
    public void NothingCanBeSaved_CoolerBoostStillComesOn()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "snapshot.json.tmp"));
        var hold = new CoolingHold(new FailsafeCooling(Start(wmi2: true)));
        hold.SetThermal(true);
        Assert.Equal(0x82, _fw.Ram[0x98]);
        hold.SetThermal(false);
        Assert.Equal(0x02, _fw.Ram[0x98]);
    }

    [Fact]
    public void FansRefusedAMomentAgo_AreTriedAgainWhenItGetsHot()
    {
        var ec = Start();
        _scm.WritesDontStick = true;
        Assert.False(ec.Set("fanMode", 8).Ok);
        Assert.False(ec.Set("cpuCurveSpeed5", 120).Ok);
        _scm.WritesDontStick = false;
        new CoolingHold(new FailsafeCooling(ec)).SetThermal(true);
        Assert.True(Full);
    }

    [Fact]
    public void FanTestPutBack_DuringTheFailsafe_LeavesTheCoolingOn_AndTheUsersFansComeBackAfterIt()
    {
        var ec = Start();
        var hold = new CoolingHold(new FailsafeCooling(ec));
        var session = new VerifySession(ec);
        Assert.True(session.Begin());
        Assert.True(session.RaiseFan(8).Ok);
        hold.SetThermal(true);
        session.PutBack();
        Assert.True(Full);
        session.End();
        Assert.True(Full);
        Release(ec, hold);
        Assert.Equal(Users, CpuCurve);
        Assert.Equal(0x0D, _scm[ScmClass.System, 9]);
        Assert.False(ec.HasLeftovers);
    }

    [Fact]
    public void FanTestStartedDuringTheFailsafe_NeverTakesFullSpeedForTheUsersFans()
    {
        var ec = Start();
        var hold = new CoolingHold(new FailsafeCooling(ec));
        hold.SetThermal(true);
        var session = new VerifySession(ec);
        Assert.True(session.Begin());
        session.RaiseFan(8);
        Release(ec, hold);                                   // it cools down while the fan is watched
        session.End();
        Assert.Equal(Users, CpuCurve);
        Assert.Equal(0x0D, _scm[ScmClass.System, 9]);
    }

    [Fact]
    public void CoolerBoostTest_DuringTheFailsafe_DoesNotSwitchItOff()
    {
        var ec = Start(wmi2: true);
        new CoolingHold(new FailsafeCooling(ec)).SetThermal(true);
        var session = new VerifySession(ec);
        Assert.True(session.Begin());
        Assert.False(session.Try("coolerBoost").Ok);
        Assert.Equal(0x82, _fw.Ram[0x98]);
    }

    /// <summary>The value was taken; one failed read afterwards doesn't make it "not on this laptop" (which hides it).</summary>
    [Fact]
    public void OneFailedReadAfterATestWrite_IsUnsure_NotMissing()
    {
        var access = new FailingAfterWrites(new EcAccess(_scm));
        var ec = new EcController(ProfileCatalog.Generic, access, new SnapshotStore(Path.Combine(_dir, "snapshot.json"), flushToDisk: false),
            new WriteLog(Path.Combine(_dir, "l.txt")), canWrite: true, canTest: true);
        var session = new VerifySession(ec);
        Assert.True(session.Begin());
        var r = session.Try("kbdBacklight");
        Assert.True(!r.Ok && r.Error, $"{r.Outcome} {r.Message}");
    }

    /// <summary>The read-back right after a write works, the read after that one doesn't.</summary>
    private sealed class FailingAfterWrites : IEcAccess
    {
        private readonly IEcAccess _real;
        private int _readsSinceWrite = -1;
        public FailingAfterWrites(IEcAccess real) => _real = real;
        public bool IsAvailable(SettingDef s) => _real.IsAvailable(s);
        public int ReadRaw(SettingDef s)
        {
            if (_readsSinceWrite >= 0 && ++_readsSinceWrite == 2) throw new InvalidOperationException("read error");
            return _real.ReadRaw(s);
        }
        public void WriteRaw(SettingDef s, int raw) { _real.WriteRaw(s, raw); _readsSinceWrite = 0; }
    }
}
