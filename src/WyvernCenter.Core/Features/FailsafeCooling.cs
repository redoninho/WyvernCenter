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

    public bool Active { get; private set; }
    /// <summary>This model's fan curves can be written, so the failsafe can force full speed (false on unconfirmed models).</summary>
    public bool CanMaxFans => CurvesWritable || BoostWritable;
    // Cooler Boost held by this class (models whose firmware exposes it: WMI v2 laptops).
    private bool _viaBoost;
    private int? _boostBefore;
    private const string Boost = "coolerBoost";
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
            return new[] { _ec.Set(Boost, 1) };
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
            if (_ec.TryGet(Boost) != 1) results.Add(_ec.Set(Boost, 1));
            return results;
        }
        if (!CurvesWritable)
        {
            if (_movedToAuto && FanValue("auto") is int auto && _ec.TryGet("fanMode") != auto) results.Add(_ec.Set("fanMode", auto));
            return results;
        }
        var fanAdvanced = FanValue("advanced") is int adv && _ec.TryGet("fanMode") == adv;
        var allMax = Sides.All(side => Enumerable.Range(0, PointsOf(side)).All(i => _ec.TryGet($"{side}CurveSpeed{i}") == Max));
        if (!fanAdvanced || !allMax) results.AddRange(MaxCurve());
        return results;
    }

    public void UserChangedFans() => UserFanChanged = true;

    public FailsafeRelease Release()
    {
        var results = new List<SetResult>();
        if (_viaBoost)
        {
            // The curves and fan mode were never touched. Fan writes are held back while a hold is active, so a
            // profile picked meanwhile still has to be applied by the caller.
            results.Add(_ec.Set(Boost, _boostBefore ?? 0));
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
            if (_movedToAuto && _fanModeBefore is int before) results.Add(_ec.Set("fanMode", before));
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
            var mode = _ec.Set("fanMode", _fanModeBefore!.Value); // curve first, then the mode that uses it
            results.Add(mode);
            // A mode Wyvern doesn't offer (MSI's "basic", say) can't be set here: the caller restores the original.
            modeBack = mode.Ok;
        }
        var pending = UserFanChanged || !complete || !modeBack;
        Active = UserFanChanged = false;
        _fanModeBefore = null;
        _cpuBefore = _gpuBefore = null;
        return new FailsafeRelease(results, pending);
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
        if (CurvesWritable) return MaxCurve();
        if (FanValue("silent") is int silent && _fanModeBefore == silent && FanValue("auto") is int auto)
        {
            _movedToAuto = true;
            return new[] { _ec.Set("fanMode", auto) };
        }
        return Array.Empty<SetResult>();
    }

    /// <summary>
    /// Every point to max (continuing past failures), hottest first, then advanced mode so the EC uses it. The
    /// firmware's 7th point too where it can be set: it is the one in use above the firmware's last threshold (80-88 °C
    /// on the laptops seen), so also where the failsafe engages (95 °C). From 100 °C the firmware has one more byte of
    /// its own (EC 0x79) that neither MSI's software nor Wyvern sets; there the CPU's own protection limits it.
    /// </summary>
    private IReadOnlyList<SetResult> MaxCurve()
    {
        var results = new List<SetResult>();
        foreach (var side in Sides)
            for (var i = PointsOf(side) - 1; i >= 0; i--)
                results.Add(_ec.Set($"{side}CurveSpeed{i}", Max));
        if (FanValue("advanced") is int adv) results.Add(_ec.Set("fanMode", adv));
        return results;
    }

    /// <summary>Six points, or seven where the firmware's 7th point can be used.</summary>
    private int PointsOf(string side) => FanCurveRules.TopPointUsable(_ec, side) ? FanCurveRules.Points + 1 : FanCurveRules.Points;

    private int[]? ReadCurve(string side)
    {
        var values = Enumerable.Range(0, PointsOf(side)).Select(i => _ec.TryGet($"{side}CurveSpeed{i}")).ToArray();
        return values.All(v => v is not null) ? values.Select(v => v!.Value).ToArray() : null;
    }

    private IEnumerable<SetResult> RestoreCurve(string side, int[]? curve)
    {
        if (curve is null) yield break;
        for (var i = 0; i < curve.Length; i++) yield return _ec.Set($"{side}CurveSpeed{i}", curve[i]);
    }
}
