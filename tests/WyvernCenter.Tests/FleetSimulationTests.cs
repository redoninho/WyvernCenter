using System.Collections.Concurrent;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Verify;
using Xunit.Abstractions;

namespace WyvernCenter.Tests;

/// <summary>
/// The real control code against ~400 firmware versions people dumped (<see cref="FleetDumps"/>), with writing switched on
/// from the start as on a laptop Wyvern has never seen, and against laptops that misbehave. Everything is in
/// memory (what the disk can do wrong is UndoTests').
/// </summary>
public class FleetSimulationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-fleet-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _out;
    private readonly ConcurrentDictionary<string, ConcurrentBag<string>> _problems = new();

    public FleetSimulationTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>One laptop with Wyvern running on it; the methods do what AppController does around the Core calls.</summary>
    private sealed class Session
    {
        public readonly DumpedLaptop Laptop;
        public readonly EcController Ec;
        public readonly CoolingHold Hold;
        public DateTime Now = new(2026, 1, 1);
        private Profile? _applied;
        private bool _restoreFansLater;

        public Session(SimState state, string dir, Fault fault = default, bool canWrite = true)
        {
            var profile = ProfileCatalog.Resolve(state.Firmware, state.Wmi2 ? FirmwareInterface.Wmi2 : FirmwareInterface.Scm).Profile!;
            Laptop = new DumpedLaptop(state, profile, fault);
            Ec = new EcController(profile, Laptop.Access(), new SnapshotStore(Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json"), memory: new()),
                new WriteLog(Path.Combine(dir, "no-log", "l.txt")), canWrite, canTest: true) { Clock = () => Now, Pause = () => { } };
            Hold = new CoolingHold(new FailsafeCooling(Ec));
        }

        public IReadOnlyList<SetResult> Pick(string preset)
        {
            var p = Presets.Create(preset);
            if (Hold.Active) Hold.UserChangedFans();
            var results = new ProfileApplier(Ec, new FakeCpuPower(), new FakeOverlay()).Apply(p, skipFans: Hold.Active);
            _applied = p;
            return results;
        }

        public IReadOnlyList<SetResult> Thermal(bool on) => After(Hold.SetThermal(on));
        public IReadOnlyList<SetResult> MaxCooling(bool on) => After(Hold.SetUser(on));

        private IReadOnlyList<SetResult> After((IReadOnlyList<SetResult> Results, FailsafeRelease? Released) r) =>
            r.Released is { UserFanPending: true } ? r.Results.Concat(PutFansBack()).ToList() : r.Results;

        private IReadOnlyList<SetResult> PutFansBack()
        {
            var results = _restoreFansLater || _applied is null ? Ec.RestoreSnapshot(IsFan) : FanControl.ApplyCurves(Ec, _applied.CpuCurve, _applied.GpuCurve);
            _restoreFansLater = false;
            return results;
        }

        /// <summary>The failsafe timer, every 5 s.</summary>
        public IReadOnlyList<SetResult> Tick()
        {
            Now += TimeSpan.FromSeconds(5);
            if (Hold.Active) return Hold.Enforce();
            Hold.Settle();
            return Array.Empty<SetResult>();
        }

        public IReadOnlyList<SetResult> Restore()
        {
            _applied = null;
            var results = new List<SetResult>(MaxCooling(false));
            if (!Hold.Active) return results.Concat(Ec.RestoreSnapshot()).ToList();
            results.AddRange(Ec.RestoreSnapshot(n => !IsFan(n)));
            Hold.UserChangedFans();
            _restoreFansLater = true;
            return results;
        }

        // As AppController.IsFanSetting. Without Cooler Boost here, a Restore during the thermal failsafe ends its cooling.
        private static bool IsFan(string n) => n is "fanMode" or "coolerBoost" || n.Contains("CurveSpeed");

        public Dictionary<int, byte> State() => Laptop.Owned.ToDictionary(a => a, a => Laptop[a]);

        /// <summary>The settings whose byte isn't what it was, or null when all are.</summary>
        public string? Changed(Dictionary<int, byte> before) =>
            before.Where(kv => Laptop[kv.Key] != kv.Value).Select(kv => $"{Laptop.Setting(kv.Key).Name} 0x{kv.Value:X2} -> 0x{Laptop[kv.Key]:X2}").ToList() is { Count: > 0 } l
                ? string.Join(", ", l) : null;

        /// <summary>Both fans at full speed when hottest, whichever way the firmware gets there.</summary>
        public bool FullCooling()
        {
            var wmi2 = Laptop.Start.Wmi2;
            if (wmi2 && (Laptop[DumpedLaptop.Boost] & 0x80) != 0) return true;
            return CustomCurves() && new[] { DumpedLaptop.CpuBlock, DumpedLaptop.GpuBlock }.All(b => Laptop.Curve(b).Where(v => v <= 150).All(v => v == 150));
        }

        public bool CustomCurves() => (Laptop[DumpedLaptop.FanMode(Laptop.Start.Wmi2)] & 0xF0) == (Laptop.Start.Wmi2 ? 0x40 : 0x80);

        /// <summary>The laptop holds everything this preset asks for.</summary>
        public string? Missing(string preset)
        {
            var (p, wmi2) = (Presets.Create(preset), Laptop.Start.Wmi2);
            if (Laptop[DumpedLaptop.Level(wmi2)] != Ec.Profile!.Settings["shiftMode"].Values![Profile.ShiftFor(p.Firmware)]) return "level";
            return MissingFans(preset);
        }

        public string? MissingFans(string preset)
        {
            var p = Presets.Create(preset);
            if (!CustomCurves()) return "fanMode";
            if (!Laptop.Curve(DumpedLaptop.CpuBlock).Take(6).SequenceEqual(p.CpuCurve)) return "cpu curve";
            return Laptop.Curve(DumpedLaptop.GpuBlock).Take(6).SequenceEqual(p.GpuCurve) ? null : "gpu curve";
        }
    }

    private void Problem(string what, string where) => _problems.GetOrAdd(what, _ => new()).Add(where);

    private void AssertNoProblems()
    {
        var text = string.Join(Environment.NewLine, _problems.OrderByDescending(p => p.Value.Count)
            .Select(p => $"{p.Value.Count,5} x {p.Key}   e.g. {string.Join(" | ", p.Value.Order(StringComparer.Ordinal).Take(3))}"));
        Assert.True(_problems.IsEmpty, text);
    }

    private static string Failures(IEnumerable<SetResult> results) => string.Join("; ", results.Where(r => !r.Ok).Select(r => r.Setting).Distinct());

    private static void ForAll<T>(IEnumerable<T> items, Action<T> run) =>
        Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = 8 }, run);

    /// <summary>A curve point (not the 7th) outside 0-150. One dump of 1593 has one (17E2EMS1.109: 0xFD).</summary>
    private static bool OddCurve(SimState s) =>
        new[] { DumpedLaptop.CpuBlock, DumpedLaptop.GpuBlock }.Any(b => Enumerable.Range(1, 6).Any(i => s.Bytes[b + i] > 150));

    /// <summary>One laptop for each combination of profile and starting mode bytes that could matter.</summary>
    private static IReadOnlyList<SimState> Distinct(bool wmi2) => DumpedLaptop.Fleet.Where(s => s.Wmi2 == wmi2 && !OddCurve(s))
        .GroupBy(s => (ProfileCatalog.Resolve(s.Firmware, wmi2 ? FirmwareInterface.Wmi2 : FirmwareInterface.Scm).Profile!.Name,
            s.Bytes[DumpedLaptop.Level(wmi2)] & 0xC0, s.Bytes[DumpedLaptop.FanMode(wmi2)], s.Bytes[DumpedLaptop.Charge(wmi2)] & 0x80,
            wmi2 ? s.Bytes[DumpedLaptop.Boost] & 0x80 : 0))
        .Select(g => g.First()).ToList();

    // ---- Laptops that behave ------------------------------------------------------------------

    // Every dump whose byte isn't taken for that setting (firmware, setting). A laptop leaving this list is good news;
    // one joining it lost a feature.
    private static readonly HashSet<(string, string)> KnownRefusals = new()
    {
        ("16P7EMS1.108", "fans"),                                       // 0x00 on WMI v1: only 0x80 could be written, which nobody has seen
        ("16S3EMS1.103", "fans"),                                       // 0x31, in Super Battery; 0x0D, 0x1D, 0x8C, 0x8D otherwise
        ("14K2EMS1.109", "level"), ("14K2EMS1.109", "keyboard light"),  // 0x00 and 0xFF
        ("1799EMS1.112", "charge limit"),                               // 0x07
    };

    [Fact]
    public void EveryDumpedLaptop_GetsEverySetting_WithNoCheckFirst()
    {
        var got = new ConcurrentDictionary<string, ConcurrentDictionary<string, bool>>();
        ForAll(DumpedLaptop.Fleet, s =>
        {
            var run = new Session(s, _dir);
            var p = Presets.Create(Presets.Balanced);
            Try("level", new[] { run.Ec.Set("shiftMode", 0xC4) });
            Try("fans", FanControl.ApplyCurves(run.Ec, p.CpuCurve, p.GpuCurve));
            if (run.Ec.Has("kbdBacklight")) Try("keyboard light", new[] { run.Ec.Set("kbdBacklight", 1) });
            Try("charge limit", new[] { run.Ec.Set("chargeLimit", 80) });
            if (s.Wmi2) Try("Cooler Boost", new[] { run.Ec.Set("coolerBoost", 1) });

            void Try(string what, IReadOnlyList<SetResult> r)
            {
                var ok = r.Count > 0 && r.All(x => x.Ok);
                if (ok) got.GetOrAdd($"{(s.Wmi2 ? "v2" : "v1")} {what}", _ => new()).TryAdd(s.Firmware, true);
                else if (!KnownRefusals.Contains((s.Firmware, what))) Problem($"{what} refused: {string.Join("; ", r.Where(x => !x.Ok).Select(x => x.Message))}", s.ToString());
            }
        });
        foreach (var (what, l) in got.OrderBy(g => g.Key)) _out.WriteLine($"{what}: {l.Count} firmware versions");
        AssertNoProblems();
    }

    [Fact]
    public void FirstProfileEverPicked_IsSetExactly_AndRestoreUndoesIt()
    {
        ForAll(DumpedLaptop.Fleet.Where(s => !OddCurve(s)).Select((s, i) => (s, Presets.Ids[i % Presets.Ids.Count])), x => FirstPick(x.s, x.Item2, x.s.ToString()));
        AssertNoProblems();
    }

    private void FirstPick(SimState s, string preset, string where)
    {
        var run = new Session(s, _dir);
        var original = run.State();
        CheckPick(run, preset, where);
        Finish(run, original, "first pick, Restore", where);
    }

    /// <summary>Only what doesn't look right here may be refused, and what is said to be set is set.</summary>
    private void CheckPick(Session run, string preset, string where)
    {
        var fits = new[] { "shiftMode", "fanMode" }.ToDictionary(n => n, run.Ec.Fits);
        var results = run.Pick(preset);
        foreach (var r in results.Where(r => !r.Ok && fits.GetValueOrDefault(r.Setting, true))) Problem($"pick: {r.Setting} refused though it looks right", where);
        if (results.All(r => r.Ok) && run.Missing(preset) is { } m) Problem($"pick said ok, but not set: {m}", where);
    }

    [Fact]
    public void EverythingAUserCanDo_OnEveryKindOfLaptop()
    {
        ForAll(Distinct(false).Concat(Distinct(true)), s => UseEverything(s, s.ToString()));
        AssertNoProblems();
    }

    private void UseEverything(SimState s, string where)
    {
        var run = new Session(s, _dir);
        var original = run.State();
        var canCool = s.Wmi2 || run.Ec.Fits("fanMode");
        HoldOnAndOff("nothing picked");
        foreach (var id in Presets.Ids)
        {
            CheckPick(run, id, where);
            HoldOnAndOff(id);
        }
        // A profile picked while the fans are held.
        var wasOk = run.Missing(Presets.Extreme) is null;
        run.MaxCooling(true);
        run.Pick(Presets.Quiet);
        if (canCool && !run.FullCooling()) Problem("a profile picked during Max Cooling lowered the fans", where);
        run.Thermal(true);
        run.MaxCooling(false);
        if (canCool && !run.FullCooling()) Problem("Max Cooling off ended the thermal failsafe's cooling", where);
        run.Thermal(false);
        if (wasOk && run.Missing(Presets.Quiet) is { } q) Problem("a profile picked during Max Cooling isn't on after it: " + q, where);
        // Restore during the failsafe, then the release.
        run.Thermal(true);
        run.Restore();
        if (canCool && !run.FullCooling()) Problem("Restore ended the thermal failsafe's cooling", where);
        run.Thermal(false);
        run.Tick();
        if (run.Changed(original) is { } c) Problem("Restore during the failsafe: not back: " + Names(c), where + " " + c);
        // Keyboard light, charge limit and its top-up.
        if (run.Ec.Has("kbdBacklight")) foreach (var v in new[] { 0, 3, 1 }) run.Ec.Set("kbdBacklight", v);
        if (run.Ec.Set("chargeLimit", 70).Ok)
        {
            var top = new ChargeTopUp();
            if (TopUp(run, top, 65) != 76) Problem("top-up at 65% isn't 76%", where);
            if (TopUp(run, top, 70) != 70) Problem("the limit isn't back after a top-up", where);
        }
        Finish(run, original, "everything, Restore", where);

        void HoldOnAndOff(string when)
        {
            var state = run.State();
            foreach (var (name, set) in new (string, Func<bool, IReadOnlyList<SetResult>>)[] { ("failsafe", run.Thermal), ("Max Cooling", run.MaxCooling) })
            {
                var on = set(true);
                if (!run.FullCooling() && (canCool || on.All(r => r.Ok))) Problem($"{name} ({when}): no full cooling{(on.All(r => r.Ok) ? ", not reported" : "")}", where);
                if (run.Tick().Count > 0 && canCool) Problem($"{name} ({when}): written again though nothing changed", where);
                set(false);
                if (run.Changed(state) is { } c) Problem($"{name} ({when}): not as before: {Names(c)}", where + " " + c);
            }
        }
    }

    private static int? TopUp(Session run, ChargeTopUp top, int battery)
    {
        if (run.Ec.IsAvailable("chargeLimit") && top.Next(70, battery, onAc: true, charging: false) is int v && !run.Ec.Set("chargeLimit", v).Ok) top.WriteFailed(v, 70);
        return run.Ec.TryGet("chargeLimit");
    }

    private void Finish(Session run, Dictionary<int, byte> original, string what, string where)
    {
        var results = run.Restore();
        if (run.Changed(original) is { } c) Problem($"{what}: not back: {Names(c)}{(results.All(r => r.Ok) ? ", not reported" : "")}", where + " " + c);
        else if (results.FirstOrDefault(r => !r.Ok) is { } f) Problem($"{what}: {f.Setting} reported as failed though it is back", where);
        foreach (var v in run.Laptop.Violations.Distinct()) Problem(v, where);
    }

    /// <summary>The settings in a change list, so the same problem on many laptops counts as one.</summary>
    private static string Names(string changed) => string.Join(", ", changed.Split(", ").Select(x => x.Split(' ')[0].TrimEnd('0', '1', '2', '3', '4', '5')).Distinct());

    [Fact]
    public void SetUpCheck_PutsEverythingBack_AlsoWhenClosedHalfWay()
    {
        ForAll(from s in Distinct(false).Concat(Distinct(true)) from canWrite in new[] { false, true } from closed in new[] { false, true } select (s, canWrite, closed), x =>
        {
            var run = new Session(x.s, _dir, canWrite: x.canWrite);
            var original = run.State();
            var session = new VerifySession(run.Ec, x.canWrite ? run.MaxCooling : null);
            Assert.True(session.Begin());
            foreach (var step in VerifyPlan.For(run.Ec, x.canWrite, run.Ec.Fits).Where(p => p.Kind is StepKind.Change or StepKind.Measure))
            {
                var expected = step.Setting == VerifyPlan.MaxCooling ? run.Ec.Fits("fanMode") : run.Ec.Fits(step.Setting!);
                var (ok, note) = session.Apply(step);
                if (ok != expected) Problem($"check step {step.Id}: {(ok ? "said ok" : "refused")}", x.s.ToString());
                if (!ok && note == "") Problem($"check step {step.Id} refused without a reason", x.s.ToString());
                if (!x.closed && (!session.Revert(step).Ok || run.Changed(original) is not null)) Problem($"check step {step.Id} not put back", x.s.ToString());
            }
            session.End();
            if (run.Changed(original) is { } c) Problem("check: not back: " + Names(c), x.s + " " + c);
            foreach (var v in run.Laptop.Violations.Distinct()) Problem(v, x.s.ToString());
        });
        AssertNoProblems();
    }

    [Fact]
    public void FirmwareThatFollowsTheCurve_IsSeenToFollowIt()
    {
        var judged = 0;
        foreach (var s in DumpedLaptop.Fleet.Where((_, i) => i % 4 == 0))
        {
            var run = new Session(s, _dir);
            if (run.Pick(Presets.Balanced).Any(r => !r.Ok)) continue;
            var thresholds = Enumerable.Range(1, 6).Select(i => run.Ec.TryGet($"cpuCurveTemp{i}") ?? 0).ToArray();
            var curve = run.Laptop.Curve(DumpedLaptop.CpuBlock);
            for (var temp = 30; temp < FanObserver.HotLimit; temp += 3)
            {
                var follow = FanObserver.Classify(temp, curve[thresholds.Count(t => temp >= t)], thresholds, curve);
                if (follow is not null) judged++;
                if (follow is FanFollow.Below or FanFollow.Other) Problem($"judged {follow}", $"{s} at {temp} °C");
            }
        }
        Assert.True(judged > 2_000, $"only {judged} readings judged");
        AssertNoProblems();
    }

    // ---- Laptops that make no sense -----------------------------------------------------------

    private static List<(string What, SimState State)> Nonsense(bool oddCurves)
    {
        var random = new Random(1222);
        var states = new List<(string, SimState)>();
        foreach (var wmi2 in new[] { false, true })
        {
            var addresses = DumpedLaptop.Fleet.First(s => s.Wmi2 == wmi2).Bytes.Keys.ToList();
            foreach (var v in new byte[] { 0x00, 0xFF, 0x80, 0x55 }) Add($"all {v:X2}", _ => v);
            foreach (var s in DumpedLaptop.Fleet.Where(s => s.Wmi2 == wmi2).Where((_, i) => i % 16 == 0))
            {
                var v = s.Bytes.Values.OrderBy(_ => random.Next()).ToList();
                Add("shuffled", i => v[i]);
            }
            for (var n = 0; n < 25; n++) Add("random", _ => (byte)random.Next(256));

            void Add(string what, Func<int, byte> value)
            {
                var bytes = addresses.Select((a, i) => (a, i)).ToDictionary(x => x.a, x => value(x.i));
                if (!oddCurves) foreach (var b in new[] { DumpedLaptop.CpuBlock, DumpedLaptop.GpuBlock }) for (var i = 1; i <= 6; i++) bytes[b + i] = Math.Min(bytes[b + i], (byte)150);
                states.Add((what, new SimState(wmi2 ? "1ZZZIMS1.100" : "1ZZZEMS1.100", wmi2, bytes)));
            }
        }
        return states;
    }

    [Fact]
    public void NonsenseBytes_AreRefusedOrPutBackExactly()
    {
        ForAll(Nonsense(oddCurves: false), x => UseEverything(x.State, $"{x.What} {x.State}"));
        AssertNoProblems();
    }

    // ---- Laptops that misbehave ---------------------------------------------------------------

    /// <summary>One thing goes wrong once, at each write of a normal session in turn (each kind of laptop takes its share).</summary>
    [Fact]
    public void OneThingGoingWrong_AtAnyWrite_CostsNothing()
    {
        var jobs = new List<(SimState, Fault)>();
        foreach (var wmi2 in new[] { false, true })
        {
            var laptops = Distinct(wmi2);
            var writes = laptops.Max(s => { var run = new Session(s, _dir); Script(run, (_, _) => { }); return run.Laptop.Writes; });
            for (var n = 1; n <= writes; n++)
                for (var k = FaultKind.ReadError; k <= FaultKind.OtherAppSetsLevelBack; k++) jobs.Add((laptops[(n * 3 + (int)k * 5) % laptops.Count], new(k, n)));
        }
        ForAll(jobs, j => FaultRun(j.Item1, j.Item2));
        AssertNoProblems();
    }

    /// <summary>A read that fails, or an interface that isn't ready for the first few, during the first profile ever picked.</summary>
    [Fact]
    public void ReadsThatFail_AtAnyMoment_CostNothing()
    {
        var jobs = new List<(SimState, Fault)>();
        foreach (var wmi2 in new[] { false, true })
        {
            var laptops = Distinct(wmi2).Where(s => new Session(s, _dir).Ec.Fits("fanMode")).ToList();
            for (var n = 1; n <= 60; n++) jobs.Add((laptops[n % laptops.Count], new(FaultKind.OneReadFails, n)));
            for (var n = 1; n <= 60; n += 3) jobs.Add((laptops[n % laptops.Count], new(FaultKind.ReadsFailUntil, n)));
        }
        ForAll(jobs, j => FaultRun(j.Item1, j.Item2));
        AssertNoProblems();
    }

    /// <summary>One byte that never takes a write: everything else works, it is reported, and all goes back once it does.</summary>
    [Fact]
    public void OneByteThatCantBeWritten_IsReported_AndNothingIsLeftBehind()
    {
        var jobs = from wmi2 in new[] { false, true }
                   let laptops = Distinct(wmi2)
                   from x in new Session(laptops[0], _dir).Laptop.Owned.Select((a, i) => (Address: a, Laptop: laptops[i % laptops.Count]))
                   where new Session(x.Laptop, _dir).Laptop.Owned.Contains(x.Address)
                   from k in new[] { FaultKind.ByteAlwaysErrors, FaultKind.ByteAlwaysIgnored }
                   select (x.Laptop, new Fault(k, x.Address));
        ForAll(jobs.ToList(), j => FaultRun(j.Laptop, j.Item2));
        AssertNoProblems();
    }

    private static void Script(Session run, Action<string, IReadOnlyList<SetResult>> did)
    {
        did("pick", run.Pick(Presets.Balanced));
        did("on", run.Thermal(true));
        did("tick", run.Tick());
        did("off", run.Thermal(false));
        did("charge", new[] { run.Ec.Set("chargeLimit", 80) });
        did("restore", run.Restore());
    }

    private void FaultRun(SimState s, Fault f)
    {
        var where = $"{s} at {(f.Always ? "0x" + f.At.ToString("X2") : f.At)}";
        var clean = new Session(s, _dir);
        var refusedAnyway = Failures(clean.Pick(Presets.Extreme));
        var canCool = s.Wmi2 || !refusedAnyway.Contains("fanMode");
        var run = new Session(s, _dir, f);
        var original = run.State();
        var beforeHold = original;
        Script(run, (step, r) =>
        {
            var failed = Failures(r);
            if (r.Any(x => !x.Ok && x.Message == "")) Problem($"{f.Kind}: {step} failed without a reason", where);
            switch (step)
            {
                case "pick":
                    if (failed == "" && !f.Outsider && run.Missing(Presets.Balanced) is { } m) Problem($"{f.Kind}: pick said ok, but not set: {m}", where);
                    if (!f.Always && !f.Outsider && f.Kind != FaultKind.ReadsFailUntil && failed != refusedAnyway) Problem($"{f.Kind}: once was enough to make a pick fail: {failed}", where);
                    // Whatever failed, the curve in use still reaches the top and never falls as it gets hotter.
                    foreach (var b in new[] { DumpedLaptop.CpuBlock, DumpedLaptop.GpuBlock })
                        if (!f.Outsider && run.CustomCurves() && run.Laptop.Curve(b).Take(6).ToArray() is var c
                            && (c[5] < Math.Min(100, (int)original[b + 6]) || (Rises(c) is false && Rises(Enumerable.Range(1, 6).Select(i => (int)original[b + i])))))
                            Problem($"{f.Kind}: pick left a curve that falls or stays low", where + " " + string.Join(",", c));
                    beforeHold = run.State();
                    break;
                case "on" when canCool && !f.Outsider && failed == "" && !run.FullCooling() && !IsTopPoint(f):
                    Problem($"{f.Kind}: failsafe on, no full cooling, not reported", where);
                    break;
                case "tick" when canCool && !f.Always && !run.FullCooling():
                    Problem($"{f.Kind}: failsafe on, still no full cooling 5 s later", where);
                    break;
                // As before, or (when that couldn't be read) the fans of the profile that was picked, or Cooler Boost off.
                case "off" when !f.Outsider && (!f.Always || failed == "") && run.Changed(beforeHold) is { } c && run.MissingFans(Presets.Balanced) is not null
                    && !(f.Kind == FaultKind.ReadsFailUntil && Names(c) == "coolerBoost"):
                    Problem($"{f.Kind}: failsafe off, not as before: {Names(c)}{(failed == "" ? ", not reported" : "")}", where + " " + c);
                    break;
                case "restore" when !f.Outsider && run.Changed(original) is { } c:
                    Problem($"{f.Kind}: Restore, not back: {Names(c)}{(failed == "" ? ", not reported" : "")}", where + " " + c);
                    break;
            }
        });
        // The trouble is over: a minute later everything goes back, and everything can be set again.
        run.Laptop.Healthy = true;
        run.Now += TimeSpan.FromSeconds(61);
        run.Tick();
        run.Restore();
        // Restore undoes only what Wyvern changed: a neighbour another program changed is left as that program wants it.
        if (f.Kind == FaultKind.NeighbourChanged) foreach (var a in run.Laptop.ChangedOutside) original.Remove(a);
        if (run.Changed(original) is { } still) Problem($"{f.Kind}: a second Restore doesn't put back {Names(still)}", where + " " + still);
        // A value the firmware kept refusing isn't tried again for ten minutes (EcController's rule, and it says so).
        if (f.Kind is not (FaultKind.ByteAlwaysIgnored or FaultKind.NeighbourChanged) && Failures(run.Pick(Presets.Extreme)) is var now && now != refusedAnyway)
            Problem($"{f.Kind}: a minute later still refused: {now}", where);
        foreach (var v in run.Laptop.Violations.Distinct()) Problem($"{f.Kind}: {v}", where);
    }

    private static bool IsTopPoint(Fault f) => f.Always && f.At is DumpedLaptop.CpuBlock + 7 or DumpedLaptop.GpuBlock + 7;

    private static bool Rises(IEnumerable<int> curve) => curve.Zip(curve.Skip(1)).All(p => p.First <= p.Second);

    // ---- Product bugs found here --------------------------------------------------------------

    [Fact]
    public void CurvePointAbove150_ComesBackToo()
    {
        ForAll(DumpedLaptop.Fleet.Where(OddCurve), s =>
        {
            foreach (var id in Presets.Ids) FirstPick(s, id, s.ToString());
            UseEverything(s, s.ToString());
        });
        ForAll(Nonsense(oddCurves: true), x =>
        {
            FirstPick(x.State, Presets.Extreme, $"{x.What} {x.State}");
            if (new Session(x.State, _dir).Ec.Fits("fanMode")) UseEverything(x.State, $"{x.What} {x.State}");
        });
        AssertNoProblems();
    }

    [Theory]
    [InlineData(DumpedLaptop.CpuBlock + 7)]
    [InlineData(DumpedLaptop.GpuBlock + 7)]
    public void FailsafeWithoutTheHottestPoint_SaysSo(int point)
    {
        var run = new Session(Distinct(false)[0], _dir, new Fault(FaultKind.ByteAlwaysErrors, point));
        run.Pick(Presets.Quiet);
        var on = run.Thermal(true);
        Assert.True(run.FullCooling() || on.Any(r => !r.Ok));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstPick_SurvivesOneFailedRead(bool wmi2)
    {
        var run = new Session(Distinct(wmi2)[0], _dir, new Fault(FaultKind.OneReadFails, 1));
        Assert.All(run.Pick(Presets.Extreme), r => Assert.True(r.Ok, r.Setting + ": " + r.Message));
    }

    /// <summary>Extreme wants the hottest points at 150, and an unreadable point is taken to be 150 already.</summary>
    [Fact]
    public void UnreadHottestPoint_IsStillWritten()
    {
        ForAll(from wmi2 in new[] { false, true } from n in Enumerable.Range(1, 70) select (wmi2, n), x =>
        {
            var (wmi2, n) = x;
            var run = new Session(Distinct(wmi2)[0], _dir, new Fault(FaultKind.OneReadFails, n));
            if (run.Pick(Presets.Extreme).All(r => r.Ok) && run.Missing(Presets.Extreme) is { } m)
                Problem("pick said ok, but not set: " + m, $"{run.Laptop.Start} at read {n}: {string.Join(",", run.Laptop.Curve(DumpedLaptop.CpuBlock))}");
        });
        AssertNoProblems();
    }

    [Fact]
    public void FailsafeGoesBackToCoolerBoost_OnceItWorksAgain()
    {
        var laptop = DumpedLaptop.Fleet.First(s => s.Wmi2 && s.Bytes[DumpedLaptop.FanMode(true)] == 0x00);
        var run = new Session(laptop, _dir, new Fault(FaultKind.ByteAlwaysErrors, DumpedLaptop.Boost));
        run.Thermal(true);
        run.Laptop.Healthy = true;
        for (var i = 0; i < 15; i++) run.Tick(); // 75 s: past the pause after an error
        Assert.True(run.FullCooling());
        run.Thermal(false);
        Assert.Equal(0, run.Laptop[DumpedLaptop.Boost] & 0x80);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RaisedChargeLimit_ComesDownOnceTheLaptopListensAgain(bool wmi2)
    {
        var run = new Session(Distinct(wmi2)[0], _dir, new Fault(FaultKind.ByteAlwaysIgnored, DumpedLaptop.Charge(wmi2)));
        var top = new ChargeTopUp();
        run.Laptop.Healthy = true;
        Assert.True(run.Ec.Set("chargeLimit", 70).Ok);
        Assert.Equal(76, TopUp(run, top, 65));
        run.Laptop.Healthy = false;
        Assert.Equal(76, TopUp(run, top, 70));
        run.Laptop.Healthy = true;
        run.Now += TimeSpan.FromHours(1);
        Assert.Equal(70, TopUp(run, top, 71));
    }
}
