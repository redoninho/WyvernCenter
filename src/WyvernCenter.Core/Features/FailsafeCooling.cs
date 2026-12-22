using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Features;

public sealed record FailsafeRelease(IReadOnlyList<SetResult> Results, bool UserFanPending);

/// <summary>
/// What the thermal failsafe does to the fans. Where the firmware exposes Cooler Boost (WMI v2 laptops) Engage just
/// switches that on and Release puts it back. Elsewhere: Engage puts both fan curves at maximum through the firmware (local and
/// fast; never through MSI's service: Cooler Boost on top is FailsafeBoost's job, on the hardware queue). Enforce
/// re-asserts that every tick (something else may have overwritten it). Release undoes only what Engage changed, unless the user changed
/// things meanwhile or the state before couldn't be read (then the caller re-applies the profile).
/// Callers serialise access (AppController's failsafe lock).
/// </summary>
public sealed class FailsafeCooling
{
    private readonly EcController _ec;
    private int? _fanModeBefore;
    private int[]? _cpuBefore, _gpuBefore;

    public FailsafeCooling(EcController ec) => _ec = ec;

    /// <summary>
    /// The fan mode that works on this laptop (see <see cref="FanRemedy"/>): where Wyvern's curves stop the fan or aren't
    /// followed, the maximum curve is held in the laptop's own mode instead. Null = the curve mode.
    /// </summary>
    public Func<FanUse>? FanUse { get; set; }
    /// <summary>Held by the firmware's Cooler Boost, not through the curves.</summary>
    public bool ViaBoost => _viaBoost;
    private FanUse Use => FanUse?.Invoke() ?? Features.FanUse.Custom;

    public bool Active { get; private set; }
    /// <summary>This model's fan curves can be written, so the failsafe can force full speed (false on unconfirmed models).</summary>
    public bool CanMaxFans => CurvesWritable || BoostWritable;
    // Cooler Boost held by this class (models whose firmware exposes it: WMI v2 laptops).
    private bool _viaBoost;
    private int? _boostBefore;
    private const string Boost = "coolerBoost";
    // Every write here is temporary: noted first, so it goes back even if Wyvern is stopped while the fans are held.
    private const string Scope = EcController.CoolingScope;
    private bool BoostWritable => _ec.IsAvailable(Boost);
    private bool _movedToAuto;
    public bool UserFanChanged { get; private set; }

    /// <summary>
    /// Full cooling now, remembering what was set: both fan curves to maximum. Where the curves aren't writable
    /// (unconfirmed models) only Silent is moved to the firmware's Auto mode; Auto and the user's own Advanced curve
    /// are left alone, since forcing Auto could cool less than an aggressive custom curve.
    /// </summary>
    public IReadOnlyList<SetResult> Engage()
    {
        Active = true;
        UserFanChanged = false;
        // The firmware's own Cooler Boost where it can be set: real full speed whatever the curves say, and nothing
        // else about the fans has to change (or be put back).
        // Engaged while "Verify my laptop" is changing the fans: what is set right now is a test value, not the user's.
        // So don't keep it as the state to return to; the caller puts the real fans back when the hold ends.
        var testing = _ec.Testing;
        if (BoostWritable)
        {
            if (!_viaBoost) _boostBefore = testing ? 0 : _ec.TryGet(Boost);
            _viaBoost = true;
            if (testing) UserFanChanged = true;
            var boost = _ec.SetTemporary(Scope, Boost, 1);
            // Couldn't be read just before, but it could while switching it on: nothing noted there means it was on already.
            if (boost.Ok) _boostBefore ??= _ec.ValueBefore(Boost) ?? 1;
            return boost.Ok ? new[] { boost } : BoostFailed(boost);
        }
        var results = Fallback();
        if (testing) UserFanChanged = true;
        return results;
    }

    public IReadOnlyList<SetResult> Enforce()
    {
        if (!Active) return Array.Empty<SetResult>();
        var results = new List<SetResult>();
        if (_viaBoost)
        {
            if (_ec.TryGet(Boost) != 1)
            {
                var boost = _ec.SetTemporary(Scope, Boost, 1);
                if (!boost.Ok) return BoostFailed(boost);
                results.Add(boost);
            }
            return results;
        }
        // Cooler Boost failed earlier: tried again once that may help (Settle puts it back afterwards).
        if (BoostWritable && _ec.TryGet(Boost) != 1)
        {
            results.Add(_ec.SetTemporary(Scope, Boost, 1));
            _boostOwed ??= _ec.ValueBefore(Boost);
        }
        if (!CurvesWritable)
        {
            if (_movedToAuto && FanValue("auto") is int auto && _ec.TryGet("fanMode") != auto) results.Add(_ec.SetTemporary(Scope, "fanMode", auto));
            return results;
        }
        // Any custom mode will do, unless this laptop is known to need a certain one.
        var running = FanControl.Running(_ec.Profile, _ec.TryGet("fanMode"));
        var use = Use;
        var modeRight = running == use || use == Features.FanUse.Custom && running == Features.FanUse.Alternative;
        // Only what is off and can be set now: what this laptop doesn't take isn't tried (and logged) every tick.
        foreach (var point in Sides.SelectMany(side => Points(side).Reverse()))
            if (_ec.IsAvailable(point) && _ec.TryGet(point) != Max) results.Add(_ec.SetTemporary(Scope, point, Max));
        if (!modeRight && MaxMode is int mode && _ec.IsAvailable("fanMode") && _ec.Fits("fanMode")) results.Add(_ec.SetTemporary(Scope, "fanMode", mode));
        return results;
    }

    // Cooler Boost to put back once the firmware takes it: a failed write may have reached it all the same.
    private int? _boostOwed;

    /// <summary>Cooler Boost couldn't be switched on: full speed through the fan curves instead, never nothing.</summary>
    private IReadOnlyList<SetResult> BoostFailed(SetResult boost)
    {
        _viaBoost = false;
        _boostOwed = _boostBefore ?? _ec.ValueBefore(Boost); // null: it wasn't even readable, so nothing was written
        _boostBefore = null;
        return Fallback().Prepend(boost).ToList();
    }

    /// <summary>After a release: puts Cooler Boost back if that failed at the time. Call now and then while not active.</summary>
    public void Settle()
    {
        if (Active || _boostOwed is not int owed || !_ec.IsAvailable(Boost)) return;
        if (_ec.TryGet(Boost) == owed || _ec.SetTemporary(Scope, Boost, owed).Ok)
        {
            _boostOwed = null;
            _ec.EndTemporary(Scope, n => n == Boost);
        }
    }

    public void UserChangedFans() => UserFanChanged = true;

    public FailsafeRelease Release()
    {
        var results = new List<SetResult>();
        if (_viaBoost)
        {
            // The curves and fan mode were never touched. Fan writes are held back while a hold is active, so a
            // profile picked meanwhile still has to be applied by the caller.
            var off = _ec.SetTemporary(Scope, Boost, _boostBefore ?? 0);
            results.Add(off);
            _ec.EndTemporary(Scope, n => n == Boost && off.Ok);
            if (!off.Ok) _boostOwed = _boostBefore ?? 0;
            var changed = UserFanChanged;
            Active = UserFanChanged = _viaBoost = false;
            _boostBefore = null;
            return new FailsafeRelease(results, changed);
        }
        // If any "before" value couldn't be read at engage, don't guess: the caller re-applies the profile.
        var curves = CurvesWritable;
        if (!curves)
        {
            // Profiles don't touch the fans here, so what was set before is still what should run.
            if (_movedToAuto && _fanModeBefore is int before) results.Add(_ec.SetTemporary(Scope, "fanMode", before));
            _ec.EndTemporary(Scope, Back);
            Active = UserFanChanged = _movedToAuto = false;
            _fanModeBefore = null;
            return new FailsafeRelease(results, false);
        }
        var complete = _fanModeBefore is not null && _cpuBefore is not null && _gpuBefore is not null;
        var modeBack = true;
        if (complete && !UserFanChanged)
        {
            if (curves)
            {
                results.AddRange(RestoreCurve("cpu", _cpuBefore));
                results.AddRange(RestoreCurve("gpu", _gpuBefore));
            }
            var mode = _ec.SetTemporary(Scope, "fanMode", _fanModeBefore!.Value); // curve first, then the mode that uses it
            results.Add(mode);
            // A mode Wyvern doesn't offer (MSI's "basic", say) can't be set here: the caller restores the original.
            modeBack = results.All(r => r.Ok);
        }
        var pending = UserFanChanged || !complete || !modeBack;
        // With the fans still pending they stay noted until the caller has put them back.
        _ec.EndTemporary(Scope, n => !pending && Back(n));
        Active = UserFanChanged = false;
        _fanModeBefore = null;
        _cpuBefore = _gpuBefore = null;
        Settle();
        return new FailsafeRelease(results, pending);

        bool Back(string name) => name != Boost && results.All(r => r.Ok || r.Setting != name);
    }

    private static readonly string[] Sides = { "cpu", "gpu" };

    private int? FanValue(string mode) =>
        _ec.Profile?.Settings.GetValueOrDefault("fanMode")?.Values is { } v && v.TryGetValue(mode, out var value) ? value : null;

    /// <summary>Full speed on this model's fan scale.</summary>
    private int Max => _ec.Profile?.Curve.MaxSpeed ?? FanPercent.Max;

    private bool CurvesWritable => FanCurveRules.Writable(_ec.Profile);

    private IReadOnlyList<SetResult> Fallback()
    {
        if (_fanModeBefore is null)
        {
            _fanModeBefore = _ec.TryGet("fanMode");
            _cpuBefore = ReadCurve("cpu");
            _gpuBefore = ReadCurve("gpu");
        }
        if (CurvesWritable)
        {
            _ec.BeginTemporary(Scope, Sides.SelectMany(Points).Append("fanMode"));
            return MaxCurve();
        }
        if (FanValue("silent") is int silent && _fanModeBefore == silent && FanValue("auto") is int auto)
        {
            _movedToAuto = true;
            return new[] { _ec.SetTemporary(Scope, "fanMode", auto) };
        }
        return Array.Empty<SetResult>();
    }

    /// <summary>
    /// Every point to max (continuing past failures), hottest first, then the mode that uses it (see <see cref="FanUse"/>). The
    /// firmware's 7th point too where it can be set: it is the one in use above the firmware's last threshold (80-88 °C
    /// on the laptops seen), so also where the failsafe engages (95 °C). From 100 °C the firmware has one more byte of
    /// its own (EC 0x79) that neither MSI's software nor Wyvern sets; there the CPU's own protection limits it.
    /// </summary>
    private IReadOnlyList<SetResult> MaxCurve()
    {
        var results = new List<SetResult>();
        foreach (var side in Sides)
            foreach (var point in Points(side).Reverse()) results.Add(_ec.SetTemporary(Scope, point, Max));
        if (MaxMode is int mode) results.Add(_ec.SetTemporary(Scope, "fanMode", mode));
        return results;
    }

    private int? MaxMode => FanControl.ModeValue(_ec.Profile, Use) ?? FanValue("advanced");

    /// <summary>
    /// Six points, or seven where the firmware's 7th is a curve point: also when it failed a moment ago, so that it is
    /// reported, not left out in silence.
    /// </summary>
    private string[] Points(string side)
    {
        var top = FanCurveRules.HasTopPoint(_ec.Profile, side)
            && _ec.TryGet($"{side}CurveSpeed{FanCurveRules.TopPoint}") is int v && FanCurveRules.LooksLikeCurveValue(v);
        return Enumerable.Range(0, top ? FanCurveRules.Points + 1 : FanCurveRules.Points).Select(i => $"{side}CurveSpeed{i}").ToArray();
    }

    private int[]? ReadCurve(string side)
    {
        var values = Points(side).Select(_ec.TryGet).ToArray();
        return values.All(v => v is not null) ? values.Select(v => v!.Value).ToArray() : null;
    }

    private IEnumerable<SetResult> RestoreCurve(string side, int[]? curve)
    {
        if (curve is null) yield break;
        for (var i = 0; i < curve.Length; i++)
        {
            var point = $"{side}CurveSpeed{i}";
            if (i == FanCurveRules.TopPoint && _ec.TryGet(point) == curve[i]) continue; // it never took the maximum
            yield return _ec.SetTemporary(Scope, point, curve[i]);
        }
    }
}
