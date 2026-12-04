using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Features;

/// <summary>Fan mode and curve writes. Curves are validated first and written before switching to advanced mode.</summary>
public static class FanControl
{
    public static int[] ReadCurve(EcController ec, string side) =>
        Enumerable.Range(0, FanCurveRules.Points).Select(i => ec.Get($"{side}CurveSpeed{i}")).ToArray();

    public static int[] ReadThresholds(EcController ec, string side) =>
        Enumerable.Range(0, FanCurveRules.Points).Select(i => ec.Get($"{side}CurveTemp{i}")).ToArray();

    /// <summary>
    /// Validates both curves, writes them, then switches to advanced mode (the firmware follows the curve registers).
    /// Curves are given on the app's 0-150 scale and converted to the model's.
    /// </summary>
    public static IReadOnlyList<SetResult> ApplyCurves(EcController ec, IReadOnlyList<int> cpuCurve, IReadOnlyList<int> gpuCurve)
    {
        var profile = ec.Profile;
        if (!FanCurveRules.Writable(profile)) return Array.Empty<SetResult>(); // unconfirmed model: fans are left alone
        var modes = profile?.Settings.GetValueOrDefault("fanMode")?.Values;
        if (profile is null || modes is null || !modes.TryGetValue("advanced", out var advanced))
            return new[] { new SetResult("fanMode", SetOutcome.Rejected, "no advanced fan mode for this model") };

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
            var old = Enumerable.Range(0, curve.Length).Select(i => ec.TryGet($"{side}CurveSpeed{i}") ?? profile.Curve.MaxSpeed).ToArray();
            var current = (int[])old.Clone();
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
