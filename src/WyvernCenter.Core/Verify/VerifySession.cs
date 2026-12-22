using WyvernCenter.Core.Features;
using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Verify;

/// <summary>
/// The hardware side of the first-start calibration and "Check my laptop": makes each test change through <see cref="EcController.TestSet"/>, remembering the value from before so it always goes back (also when
/// the wizard is closed half-way). Call from one thread (the hardware queue).
/// </summary>
public sealed class VerifySession
{
    private readonly EcController _ec;
    private readonly Func<bool, IReadOnlyList<SetResult>>? _maxCooling;
    private readonly Dictionary<string, int> _before = new();
    private readonly Dictionary<string, int> _wrote = new();
    private bool _maxCoolingOn;

    /// <param name="maxCooling">Turns the app's Max Cooling on/off (the Max Cooling step); null where it isn't available.</param>
    public VerifySession(EcController ec, Func<bool, IReadOnlyList<SetResult>>? maxCooling = null)
    {
        _ec = ec;
        _maxCooling = maxCooling;
    }

    public bool Begin() => _ec.BeginTest();

    /// <summary>Puts back anything still changed, then ends the test session.</summary>
    public IReadOnlyList<string> End()
    {
        var notes = new List<string>();
        notes.AddRange(PutBack());
        if (_maxCoolingOn) notes.Add(SetMaxCooling(false).Note);
        _ec.EndTest();
        return notes;
    }

    /// <summary>
    /// Puts every setting still changed back; the session goes on. Fan mode first: once it's back, a raised test curve
    /// is no longer followed. Then the curve points from the coolest up, so the curve never falls with temperature.
    /// </summary>
    public IReadOnlyList<string> PutBack() =>
        _before.Keys.OrderBy(n => n == "fanMode" ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal).ToList()
            .Select(n => RevertSetting(n).Note).ToList();

    /// <summary>Settings that don't hold their value from before the test (putting them back failed).</summary>
    public IReadOnlyList<string> NotBack => _before.Keys.ToList();

    // ---- Change -----------------------------------------------------------------------------

    public (bool Ok, string Note) Apply(VerifyStep step)
    {
        if (step.Setting == VerifyPlan.MaxCooling) return SetMaxCooling(true);
        var name = step.Setting!;
        var r = Try(name);
        return (r.Ok, r.Message);
    }

    /// <summary>
    /// One quick test write (the setting's test value unless given), still set afterwards: see <see cref="PutBack"/>.
    /// Ok only when it reads back.
    /// </summary>
    public SetResult Try(string name, int? value = null)
    {
        if (!_ec.CanTest(name)) return new(name, SetOutcome.Rejected, $"{name}: can't be tested right now");
        if (_ec.Profile?.Settings.GetValueOrDefault(name) is not { } def) return new(name, SetOutcome.Rejected, $"{name}: unknown");
        // What it holds now isn't the user's value, and a test would end the cooling.
        if (_ec.HeldForCooling(name)) return new(name, SetOutcome.Rejected, $"{name}: held at full cooling right now");
        int current;
        try { current = _ec.Get(name); }
        catch (Exception ex) { return new(name, SetOutcome.Rejected, $"{name}: couldn't read it first ({WriteBytes.Kind(ex)})"); }
        if ((value ?? VerifyPlan.TestValue(SettingDefView.Of(def), current)) is not int test)
            return new(name, SetOutcome.Rejected, $"{name}: no other value to try");
        return Write(name, current, test);
    }

    /// <summary>
    /// The calibration's fan test: the CPU fan's curve to the top of the scale (hottest point first, so it always
    /// rises), then the custom-curve mode <paramref name="mode"/>. Only ever faster than before.
    /// </summary>
    public SetResult RaiseFan(int mode)
    {
        var top = _ec.Profile?.Curve.MaxSpeed ?? FanCurveRules.MaxValue;
        for (var i = FanCurveRules.TopPointUsable(_ec, "cpu") ? FanCurveRules.TopPoint : FanCurveRules.Points - 1; i >= 0; i--)
        {
            var point = Try($"cpuCurveSpeed{i}", top);
            if (!point.Ok && i != FanCurveRules.TopPoint) return point;
        }
        return Try("fanMode", mode);
    }

    /// <summary>Whether the test value is still there: another program (MSI's own) may have changed it meanwhile.</summary>
    public bool StillSet(VerifyStep step) =>
        step.Setting is not { } name || !_wrote.TryGetValue(name, out var value) || _ec.TryGet(name) is not int now || now == value;

    /// <summary>One test write: the value from before is kept (first time only), so it always goes back.</summary>
    private SetResult Write(string name, int current, int value)
    {
        _before.TryAdd(name, current);
        var r = _ec.TestSet(name, value);
        var back = _ec.TryGet(name);
        _wrote[name] = value;
        return new(name, r.Ok && back != value ? SetOutcome.Failed : r.Outcome,
            $"{Show(name, current)} → {Show(name, value)}: {(r.Ok ? "accepted" : r.ReportText)}, read back {(back is int b ? Show(name, b) : "nothing")}",
            r.Error || r.Ok && back != value); // it did take the value: unreadable since, or changed by something else
    }

    public (bool Ok, string Note) Revert(VerifyStep step) =>
        step.Setting is null ? (true, "") // a step that only reads
        : step.Setting == VerifyPlan.MaxCooling ? SetMaxCooling(false) : RevertSetting(step.Setting);

    private (bool Ok, string Note) RevertSetting(string name)
    {
        if (!_before.TryGetValue(name, out var original)) return (true, "");
        if (_ec.HeldForCooling(name)) // it got too hot meanwhile: the original is noted, and goes back when the hold ends
        {
            _before.Remove(name);
            return (true, "held at full cooling now; goes back after it");
        }
        var r = _ec.TestSet(name, original, restoring: true);
        var back = _ec.TryGet(name);
        var ok = back == original; // what counts is what the laptop holds now, also after a failed test write
        if (ok) _before.Remove(name);
        return (ok, $"put back {Show(name, original)}: {(ok ? "done" : $"read back {(back is int b ? Show(name, b) : "nothing")} ({r.ReportText})")}");
    }

    private (bool Ok, string Note) SetMaxCooling(bool on)
    {
        if (_maxCooling is null) return (false, "Max Cooling isn't available here");
        var results = _maxCooling(on);
        _maxCoolingOn = on;
        var failed = results.Where(r => !r.Ok).ToList();
        return (failed.Count == 0,
            $"Max Cooling {(on ? "on" : "off")}: {(failed.Count == 0 ? "done" : string.Join("; ", failed.Select(f => $"{f.Setting} {f.ReportText}")))}");
    }

    /// <summary>Modes read better in hex (0xC1), levels and percentages in decimal.</summary>
    public static string Show(string setting, int value) => setting is "shiftMode" or "fanMode" ? $"0x{value:X2}" : value.ToString();
}
