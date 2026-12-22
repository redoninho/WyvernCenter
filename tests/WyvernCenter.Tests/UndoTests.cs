using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>
/// Whatever stops Wyvern, and wherever, the laptop goes back to how it was. A <see cref="Laptop"/> is simulated firmware
/// plus Wyvern's data folder; a "crash image" copies both right after a hardware write, as if the power went then.
/// </summary>
public class UndoTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wc-undo-" + Guid.NewGuid().ToString("N"));
    public UndoTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private const string Firmware = "17L5IMS1.105 09122024 10:11:12";

    private sealed class Laptop : IScmTransport, IWmi2Transport
    {
        private readonly bool _wmi2;
        private readonly FakeScm _scm = new();
        private readonly FakeWmi2 _fw = new();
        public string Dir { get; }
        public List<Laptop>? CrashImages;
        /// <summary>From this write on, every write errors; with <see cref="LandsAnyway"/> it reaches the firmware all the same.</summary>
        public int FailFrom = int.MaxValue;
        public bool LandsAnyway;
        public int Writes;
        private readonly string _root;

        public Laptop(bool wmi2, string root)
        {
            _wmi2 = wmi2;
            _root = root;
            Dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            (_fw.Ram[0xD2], _fw.Ram[0xD3], _fw.Ram[0xD4], _fw.Ram[0xD7], _fw.Ram[0x98]) = (0x82, 0x81, 0x1D, 0xE4, 0x06);
            (_fw.FanBlocks[1][7], _fw.FanBlocks[2][7]) = (88, 77);
            (_scm[ScmClass.System, 7], _scm[ScmClass.System, 8], _scm[ScmClass.System, 9]) = (0x82, 0x81, 0x1C);
            for (var i = 0; i < 7; i++) (_scm[ScmClass.Cpu, 11 + i], _scm[ScmClass.Vga, 11 + i]) = (30 + 10 * i, 20 + 12 * i);
        }

        public Laptop Copy()
        {
            var copy = new Laptop(_wmi2, _root);
            _fw.Ram.CopyTo(copy._fw.Ram, 0);
            foreach (var i in new[] { 1, 2 }) _fw.FanBlocks[i].CopyTo(copy._fw.FanBlocks[i], 0);
            foreach (var c in Enum.GetValues<ScmClass>())
                for (var i = 0; i < _scm.ReadAll(c).Count; i++) copy._scm[c, i] = _scm[c, i];
            foreach (var f in Directory.GetFiles(Dir)) File.Copy(f, Path.Combine(copy.Dir, Path.GetFileName(f)));
            return copy;
        }

        public int[] State => _wmi2
            ? _fw.Ram.Concat(_fw.FanBlocks[1]).Concat(_fw.FanBlocks[2]).Select(b => (int)b).ToArray()
            : Enum.GetValues<ScmClass>().SelectMany(c => _scm.ReadAll(c)).ToArray();

        public int Level { get => _wmi2 ? _fw.Ram[0xD2] : _scm[ScmClass.System, 7]; set { if (_wmi2) _fw.Ram[0xD2] = (byte)value; else _scm[ScmClass.System, 7] = value; } }
        public int Keyboard { get => _wmi2 ? _fw.Ram[0xD3] : _scm[ScmClass.System, 8]; set { if (_wmi2) _fw.Ram[0xD3] = (byte)value; else _scm[ScmClass.System, 8] = value; } }

        /// <summary>Wyvern starting on this laptop (not calling the start-up put-back).</summary>
        public EcController Start(bool canWrite = true, string firmware = Firmware, bool legacyIsOurs = true)
        {
            Wmi2Ec? wmi2 = null;
            if (_wmi2) (wmi2 = Wmi2Ec.Detect(this)!).WritesEnabled = true;
            var kind = _wmi2 ? FirmwareInterface.Wmi2 : FirmwareInterface.Scm;
            return new EcController(ProfileCatalog.GenericFor(kind), new EcAccess(this, wmi2),
                new SnapshotStore(Path.Combine(Dir, "snapshot.json"), new LaptopId(firmware, kind.ToString()), legacyIsOurs, flushToDisk: false), // a crash image is a copy of the files: the disk itself adds only minutes
                new WriteLog(Path.Combine(Dir, "no-log", "l.txt")), canWrite, canTest: true) { Pause = () => { } };
        }

        private T Write<T>(Func<T> write)
        {
            if (Writes++ >= FailFrom)
            {
                if (LandsAnyway) write();
                throw new InvalidOperationException("interface error");
            }
            var r = write();
            CrashImages?.Add(Copy());
            return r;
        }

        public int Read(ScmClass c, int index) => _scm.Read(c, index);
        public IReadOnlyList<int> ReadAll(ScmClass c) => _scm.ReadAll(c);
        public void Write(ScmClass c, int index, int value) => Write(() => { _scm.Write(c, index, value); return 0; });
        public byte[] Call(Wmi2Method method, byte[] input) =>
            method is Wmi2Method.SetData or Wmi2Method.SetFan ? Write(() => _fw.Call(method, input)) : _fw.Call(method, input);
    }

    private static void ApplyProfile(EcController ec)
    {
        var p = Presets.Create(Presets.Extreme);
        ec.Set("shiftMode", 0xC4);
        FanControl.ApplyCurves(ec, p.CpuCurve, p.GpuCurve);
        ec.Set("kbdBacklight", 3);
        if (ec.IsAvailable("chargeLimit")) ec.Set("chargeLimit", 70);
    }

    private static void HoldFans(EcController ec)
    {
        var hold = new CoolingHold(new FailsafeCooling(ec));
        hold.SetUser(true);
        hold.Enforce();
        hold.SetUser(false);
    }

    private static void RunWizard(EcController ec)
    {
        var session = new VerifySession(ec);
        Assert.True(session.Begin());
        foreach (var step in VerifyPlan.For(ec, false).Where(s => s.Kind is StepKind.Change or StepKind.Measure))
        {
            session.Apply(step);
            session.Revert(step);
        }
        session.End();
    }

    private static void RunCalibration(EcController ec)
    {
        var (session, now) = (new VerifySession(ec), DateTime.UtcNow);
        Assert.True(session.Begin());
        var modes = ec.Profile!.Settings["fanMode"].Values!;
        new Calibration(session, ec, new[] { modes["advanced"] }, job => { job(); return Task.CompletedTask; },
            t => { now += t; return Task.CompletedTask; }, () => now).Run(default).GetAwaiter().GetResult();
        session.End();
    }

    /// <summary>Runs it with a crash after every write, then with the interface failing for good from some writes on.</summary>
    private void Everywhere(Laptop laptop, bool canWrite, Action<EcController> scenario, Action<Laptop> check)
    {
        var good = laptop.Copy();
        good.CrashImages = new();
        scenario(good.Start(canWrite));
        Assert.NotEmpty(good.CrashImages);
        foreach (var image in good.CrashImages.Append(good)) check(image);
        var n = good.Writes;
        foreach (var from in new[] { 0, n / 2, n - 1 }.Distinct())
            foreach (var lands in new[] { false, true })
            {
                var bad = laptop.Copy();
                (bad.FailFrom, bad.LandsAnyway) = (from, lands);
                scenario(bad.Start(canWrite));
                bad.FailFrom = int.MaxValue;
                check(bad);
            }
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Profile_StoppedAnywhere_RestoreBringsEveryByteBack(bool wmi2)
    {
        var laptop = new Laptop(wmi2, _root);
        var original = laptop.State;
        Everywhere(laptop, true, ApplyProfile, after =>
        {
            var ec = after.Start(canWrite: false); // "Allow changes" switched off since: Restore still works
            ec.PutBackLeftovers();
            Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
            Assert.Equal(original, after.State);
            Assert.False(ec.CanRestore);
        });
    }

    [Theory, InlineData(false), InlineData(true)]
    public void MaxCooling_StoppedAnywhere_TheNextStartPutsTheUsersFansBack(bool wmi2)
    {
        var laptop = new Laptop(wmi2, _root);
        var original = laptop.State;
        ApplyProfile(laptop.Start());
        var users = laptop.State;
        Everywhere(laptop, true, HoldFans, after =>
        {
            after.Start(canWrite: false).PutBackLeftovers();
            Assert.Equal(users, after.State);
            Assert.False(after.Start().HasLeftovers);
            after.Start().RestoreSnapshot();
            Assert.Equal(original, after.State);
        });
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Wizard_OnALaptopNotSetUp_StoppedAnywhere_TheNextStartPutsEverythingBack(bool wmi2)
    {
        var laptop = new Laptop(wmi2, _root);
        var original = laptop.State;
        Everywhere(laptop, false, RunWizard, after =>
        {
            var ec = after.Start(canWrite: false);
            ec.PutBackLeftovers();
            Assert.Equal(original, after.State);
            Assert.False(ec.HasLeftovers);
            Assert.False(ec.CanRestore);
        });
    }

    [Theory, InlineData(false), InlineData(true)]
    public void FirstStartCalibration_StoppedAnywhere_TheNextStartPutsEverythingBack(bool wmi2)
    {
        var laptop = new Laptop(wmi2, _root);
        var original = laptop.State;
        Everywhere(laptop, true, RunCalibration, after =>
        {
            var ec = after.Start();
            ec.PutBackLeftovers();
            Assert.Equal(original, after.State);
            Assert.False(ec.HasLeftovers);
            Assert.False(ec.CanRestore);
        });
    }

    [Fact]
    public void ChargeTopUp_StoppedAnywhere_TheUsersLimitComesBack()
    {
        var laptop = new Laptop(true, _root);
        laptop.Start().Set("chargeLimit", 70);
        var users = laptop.State;
        Everywhere(laptop, true, ec =>
        {
            ec.SetTemporary("charge", "chargeLimit", 79);
            ec.Set("chargeLimit", 70);
        }, after =>
        {
            after.Start().PutBackLeftovers();
            Assert.Equal(users, after.State);
        });
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Restore_StoppedAnywhere_CanBeFinished(bool wmi2)
    {
        var laptop = new Laptop(wmi2, _root);
        var original = laptop.State;
        ApplyProfile(laptop.Start());
        Everywhere(laptop, true, ec => ec.RestoreSnapshot(), after =>
        {
            after.Start().RestoreSnapshot();
            Assert.Equal(original, after.State);
        });
    }

    [Fact]
    public void LeftOverTestValue_IsNotTakenForTheOriginalByASecondWizard()
    {
        var laptop = new Laptop(true, _root);
        var original = laptop.State;
        var first = laptop.Start(false);
        first.BeginTest();
        Assert.True(first.TestSet("shiftMode", 0xC2).Ok); // killed here
        RunWizard(laptop.Start(false));                    // nobody called the start-up put-back
        Assert.Equal(original, laptop.State);
    }

    [Fact]
    public void Restore_TouchesOnlyWhatWyvernChanged_AndNeverAByteThatIsSomethingElseNow()
    {
        var laptop = new Laptop(true, _root);
        var ec = laptop.Start();
        Assert.True(ec.Set("shiftMode", 0xC4).Ok);
        laptop.Keyboard = 0x83;                             // the user's own key press
        ec.RestoreSnapshot();
        Assert.Equal((0x82, 0x83), (laptop.Level, laptop.Keyboard));

        Assert.True(ec.Set("kbdBacklight", 0).Ok);
        laptop.Keyboard = 0x44;
        Assert.Contains(ec.RestoreSnapshot(), r => !r.Ok);
        Assert.Equal(0x44, laptop.Keyboard);
        Assert.True(ec.CanRestore);                         // still noted, for when it reads right again
    }

    [Fact]
    public void LastingValueThatATemporaryChangeAlreadySet_IsWyvernsToo()
    {
        var laptop = new Laptop(false, _root);
        var ec = laptop.Start();
        var custom = ec.Profile!.Settings["fanMode"].Values!["advanced"];
        Assert.True(ec.SetTemporary(EcController.CoolingScope, "fanMode", custom).Ok);
        Assert.True(ec.Set("fanMode", custom).Ok);            // a profile that asks for the same
        ec.EndTemporary(EcController.CoolingScope, _ => true);
        laptop.Start().RestoreSnapshot();
        Assert.Equal(0x1C, laptop.Read(ScmClass.System, 9));
    }

    [Fact]
    public void AnotherFirmwaresValues_AreKept_NotUsed()
    {
        var laptop = new Laptop(true, _root);
        laptop.Start().Set("shiftMode", 0xC4);
        laptop.Start().SetTemporary(EcController.CoolingScope, "coolerBoost", 1);
        laptop.Level = 0xC1;                                // the update, or another laptop with this SSD
        var other = laptop.Start(firmware: "OTHERIMS.201 01012027 10:00:00");
        other.PutBackLeftovers();
        Assert.False(other.CanRestore);
        Assert.Empty(other.RestoreSnapshot());
        Assert.Equal(0xC1, laptop.Level);
        Assert.Equal(1, other.TryGet("coolerBoost"));
        other.Set("shiftMode", 0xC2);
        other.RestoreSnapshot();
        Assert.Equal(0xC1, laptop.Level);                   // its own original
        laptop.Start().PutBackLeftovers();
        laptop.Start().RestoreSnapshot();
        Assert.Equal((0x82, 0), (laptop.Level, laptop.Start().TryGet("coolerBoost")));
    }

    private static string Snapshot(Laptop l) => Path.Combine(l.Dir, "snapshot.json");

    [Fact]
    public void OldSnapshotFile_IsTakenOver_OrLeftAloneWhenItIsAnotherFirmwares()
    {
        const string v1 = "{ \"shiftMode\": 193, \"kbdBacklight\": 71, \"gone\": 5 }"; // 71: an RGB keyboard's byte
        foreach (var ours in new[] { true, false })
        {
            var laptop = new Laptop(true, _root);
            File.WriteAllText(Snapshot(laptop), v1);
            var ec = laptop.Start(legacyIsOurs: ours);
            Assert.Equal(ours, ec.CanRestore);
            Assert.All(ec.RestoreSnapshot(), r => Assert.True(r.Ok));
            Assert.Equal(ours ? 0xC1 : 0x82, laptop.Level);
            Assert.Equal(0x81, laptop.Keyboard);
            ec.Set("shiftMode", 0xC4);
            Assert.Equal(v1, File.ReadAllText(Snapshot(laptop) + ".v1"));
            laptop.Start(legacyIsOurs: true).RestoreSnapshot(); // decided once, not again later
            Assert.Equal(ours ? 0xC1 : 0x82, laptop.Level);
        }
        Assert.True(LaptopId.LegacyIsOurs(Firmware, null, ""));
        Assert.True(LaptopId.LegacyIsOurs(Firmware, Firmware, null));
        Assert.False(LaptopId.LegacyIsOurs(Firmware, "17L5IMS1.104 01012024 10:00:00", Firmware));
    }

    [Theory, InlineData("{ not json"), InlineData(""), InlineData("\0\0\0\0")]
    public void DamagedSnapshot_TheBackupIsUsed(string junk)
    {
        var laptop = new Laptop(true, _root);
        laptop.Start().Set("shiftMode", 0xC4);
        File.WriteAllText(Snapshot(laptop), junk);
        var ec = laptop.Start();
        Assert.False(ec.OriginalsLost);
        ec.Set("kbdBacklight", 0);
        ec.RestoreSnapshot();
        Assert.Equal((0x82, 0x81), (laptop.Level, laptop.Keyboard));
        Assert.Equal(junk, File.ReadAllText(Snapshot(laptop) + ".damaged"));
    }

    [Fact]
    public void SnapshotAndBackupDamaged_ControlGoesOn_AndRestoreGoesToMsisNormalSettings()
    {
        var laptop = new Laptop(true, _root);
        ApplyProfile(laptop.Start());
        File.WriteAllText(Snapshot(laptop), "{");
        File.WriteAllText(Snapshot(laptop) + ".bak", "{");
        var ec = laptop.Start();
        Assert.False(ec.CanRestore);
        ApplyProfile(ec);
        Assert.True(ec.OriginalsLost);
        Assert.All(laptop.Start().RestoreSnapshot(), r => Assert.True(r.Ok));
        Assert.Equal(0xC1, laptop.Level);                          // normal, not the profile's own 0xC4
        Assert.Equal(0x0D, ec.TryGet("fanMode"));
    }

    [Fact]
    public void OriginalsThatCannotBeSaved_NothingIsWritten()
    {
        var laptop = new Laptop(true, _root);
        Directory.CreateDirectory(Snapshot(laptop) + ".tmp");      // every save fails
        var ec = laptop.Start();
        var r = ec.Set("shiftMode", 0xC4);
        Assert.Equal(SetOutcome.Rejected, r.Outcome);
        Assert.Contains("saved", r.Message);
        Assert.Equal(0, laptop.Writes);
        Directory.Delete(Snapshot(laptop) + ".tmp");
        Assert.True(ec.Set("shiftMode", 0xC4).Ok);                 // and it isn't locked out

        Directory.CreateDirectory(Path.Combine(laptop.Dir, "snapshot.temporary.json.tmp")); // only the journal's
        var writes = laptop.Writes;
        Assert.False(ec.SetTemporary("charge", "chargeLimit", 80).Ok);
        Assert.Equal(writes, laptop.Writes);
        Assert.True(ec.SetTemporary(EcController.CoolingScope, "coolerBoost", 1).Ok); // cooling still works
        ec.EndTemporary(EcController.CoolingScope, _ => false);
        ec.PutBackLeftovers();
        Assert.Equal(0, ec.TryGet("coolerBoost"));
    }

    [Fact]
    public void FirstStart_WritesNothing()
    {
        var laptop = new Laptop(true, _root);
        var ec = laptop.Start();
        Assert.Empty(ec.PutBackLeftovers());
        Assert.False(ec.CanRestore);
        Assert.Equal(0, laptop.Writes);
        Assert.Empty(Directory.GetFiles(laptop.Dir));
    }

    // ---- Another app changing things ----------------------------------------------------------------

    [Fact]
    public void Watch_SetsItAgainOnce_ThenStops_UntilTheUserPicksSomething()
    {
        var t = new DateTime(2026, 12, 22, 12, 0, 0);
        var w = new SettingsWatch();
        WatchAdvice Check(int? level, int? fan, bool msi = true) => w.Check(level, fan, v => v is 0xC1 or 0xC2 or 0xC4, () => msi, t);
        w.Applied(0xC4, 0x4D);
        Assert.Equal(WatchAdvice.Fine, Check(0xC4, 0x4D));
        Assert.Equal(WatchAdvice.Fine, Check(null, null));          // no answer is no change
        Assert.Equal(WatchAdvice.Reapply, Check(0xC1, 0x4D));
        w.Applied(0xC4, 0x4D);
        t += TimeSpan.FromMinutes(1);
        Assert.Equal(WatchAdvice.GiveUp, Check(0xC1, 0x4D));
        Assert.Equal(WatchAdvice.Fine, Check(0xC1, 0x4D));
        w.NewChoice();
        Assert.Equal(WatchAdvice.Reapply, Check(0xC1, 0x4D));
        t += SettingsWatch.Calm;
        Assert.Equal(WatchAdvice.Reapply, Check(0xC1, 0x4D));       // long ago: not a fight
    }

    [Fact]
    public void Watch_LeavesTheUsersKeyPressAlone_ButNotAFallbackOrTheFans()
    {
        var w = new SettingsWatch();
        WatchAdvice Check(int level, int fan) => w.Check(level, fan, v => v is 0xC1 or 0xC2 or 0xC4, () => false, DateTime.UtcNow);
        w.Applied(0xC4, 0x4D);
        Assert.Equal(WatchAdvice.LevelChosen, Check(0xC2, 0x4D));
        Assert.Equal(WatchAdvice.Fine, Check(0xC2, 0x4D));
        Assert.False(w.NeedsApplying(0xC2, 0x4D));
        Assert.Equal(WatchAdvice.Reapply, Check(0x81, 0x4D));       // no level active: the firmware dropped it
        w.NewChoice();
        w.Applied(0xC4, 0x4D);
        Assert.Equal(WatchAdvice.Reapply, Check(0xC4, 0x0D));
    }

    [Fact]
    public void WaitIdle_NeverMissesAJobQueuedAsTheLastOneEnds()
    {
        using var q = new HardwareQueue();
        for (var i = 0; i < 30_000; i++)
        {
            var done = false;
            _ = q.TryEnqueueOnce("a" + i, () => { });
            if (i % 3 != 0) Thread.SpinWait(i % 60);
            _ = q.TryEnqueueOnce("b" + i, () => { Thread.SpinWait(50); Volatile.Write(ref done, true); });
            Assert.True(q.WaitIdle(TimeSpan.FromSeconds(5)));
            Assert.True(Volatile.Read(ref done), "called idle with a job waiting, round " + i);
        }
    }
}
