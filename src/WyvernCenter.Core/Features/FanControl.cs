using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Features;

/// <summary>Fan mode and curve writes. Curves are validated first and written before switching to advanced mode.</summary>
public static class FanControl
{
    public static int[] ReadCurve(EcController ec, string side) =>
        Enumerable.Range(0, FanCurveRules.Points).Select(i => ec.Get($"{side}CurveSpeed{i}")).ToArray();

    public static int[] ReadThresholds(EcController ec, string side) =>
        Enumerable.Range(0, FanCurveRules.Points).Select(i => ec.Get($"{side}CurveTemp{i}")).ToArray();

    /// <summary>The fan mode value that does this; null when this model has none.</summary>
    public static int? ModeValue(ModelProfile? profile, FanUse use) =>
        profile?.Settings.GetValueOrDefault("fanMode")?.Values is { } v
        && v.TryGetValue(use switch { FanUse.Custom => "advanced", FanUse.Alternative => "advancedAlt", _ => "auto" }, out var value) ? value : null;

    /// <summary>What a fan mode value means; null for anything else (e.g. MSI's Silent).</summary>
    public static FanUse? Running(ModelProfile? profile, int? fanMode)
    {
        foreach (var use in Enum.GetValues<FanUse>())
            if (fanMode is int mode && ModeValue(profile, use) == mode) return use;
        return null;
    }

    /// <summary>
    /// The laptop's own fan control. Some firmwares go on following the last curve there, so the curve from before
    /// Wyvern goes back too, where it was recorded and looks like one (else the last curve stays: a sound one).
    /// Mode first: Wyvern's curve is never lowered while it is still the one in use.
    /// </summary>
    public static IReadOnlyList<SetResult> ToAutomatic(EcController ec)
    {
        if (ModeValue(ec.Profile, FanUse.Automatic) is not int auto)
            return new[] { new SetResult("fanMode", SetOutcome.Rejected, "no automatic fan mode for this model") };
        var mode = ec.Set("fanMode", auto);
        if (mode.Ok)
            foreach (var side in new[] { "cpu", "gpu" })
            {
                var original = Enumerable.Range(0, FanCurveRules.Points).Select(i => ec.Original($"{side}CurveSpeed{i}") ?? -1).ToList();
                if (original[0] >= 0 && original[^1] is >= OriginalFloor and <= FanCurveRules.MaxValue && original.Zip(original.Skip(1)).All(p => p.Second >= p.First))
                    ec.RestoreSnapshot(n => n.StartsWith(side + "CurveSpeed", StringComparison.Ordinal)); // each write is in the log
            }
        return new[] { mode };
    }

    /// <summary>A recorded curve that never gets this fast isn't put back (factory curves seen end at 75-150).</summary>
    private const int OriginalFloor = 60;

    /// <summary>
    /// Validates both curves, writes them, then switches to advanced mode (the firmware follows the curve registers).
    /// Curves are given on the app's 0-150 scale and converted to the model's.
    /// </summary>
    public static IReadOnlyList<SetResult> ApplyCurves(EcController ec, IReadOnlyList<int> cpuCurve, IReadOnlyList<int> gpuCurve,
        FanUse use = FanUse.Custom)
    {
        var profile = ec.Profile;
        if (!FanCurveRules.Writable(profile)) return Array.Empty<SetResult>(); // unconfirmed model: fans are left alone
        if (use == FanUse.Automatic) return ToAutomatic(ec);
        if (profile is null || (ModeValue(profile, use) ?? ModeValue(profile, FanUse.Custom)) is not int advanced)
            return new[] { new SetResult("fanMode", SetOutcome.Rejected, "no advanced fan mode for this model") };
        // The curves are useless without the mode that follows them: check it first, so nothing is half-applied.
        if (!ec.Fits("fanMode"))
            return new[] { new SetResult("fanMode", SetOutcome.Rejected, "this laptop's fan mode isn't recognised; fans left alone") };

        // Profiles hold speeds on the app's 0-150 scale; from here on they are on this model's own scale.
        IReadOnlyList<int> Ec(IReadOnlyList<int> curve) => curve.Select(v => FanPercent.ToEc(v, profile.Curve.MaxSpeed)).ToArray();
        var curves = new[] { ("cpu", Ec(cpuCurve)), ("gpu", Ec(gpuCurve)) };
        foreach (var (side, curve) in curves)
        {
            var errors = FanCurveRules.Validate(curve, profile.Curve);
            if (errors.Count > 0) return new[] { new SetResult("fanCurve", SetOutcome.Rejected, $"{side}: {string.Join(" ", errors)}") };
        }
        // Advanced mode is normally already live (every profile uses it), so the firmware follows each register the
        // moment it is written. Write in two passes so the curve is valid after every single write: first raise
        // points to max(old, new) from the hottest down, then lower them to the new values from the coolest up.
        // A write that fails part-way leaves a curve that still rises and still reaches full cooling.
        // The firmware's 7th point (above its last threshold) takes the hottest point's value, so the curve holds there too.
        var results = new List<SetResult>();
        foreach (var (side, userCurve) in curves)
        {
            var curve = FanCurveRules.WithTop(userCurve, FanCurveRules.TopPointUsable(ec, side));
            // -1 = couldn't be read: written whatever it holds.
            var current = Enumerable.Range(0, curve.Length).Select(i => ec.TryGet($"{side}CurveSpeed{i}") ?? -1).ToArray();
            var old = current.Select(v => v < 0 ? profile.Curve.MaxSpeed : v).ToArray();
            for (var i = curve.Length - 1; i >= 0; i--)
                if (!Write(Math.Max(old[i], curve[i]), i)) return results;
            for (var i = 0; i < curve.Length; i++)
                if (!Write(curve[i], i)) return results;

            bool Write(int value, int i)
            {
                if (current[i] == value) return true;
                var r = ec.Set($"{side}CurveSpeed{i}", value);
                results.Add(r);
                if (r.Ok) current[i] = value;
                // The 7th point is extra (MSI's own software never sets it): if this model won't take it, it keeps its
                // own value and the six points still go on. A failed write was put back by the controller.
                return r.Ok || i == FanCurveRules.TopPoint;
            }
        }
        results.Add(ec.Set("fanMode", advanced));
        return results;
    }
}
