using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Features;

/// <summary>
/// Six fan-speed points (0–150) at the EC's own temperature thresholds, as MSI's advanced mode uses. The firmware has
/// a seventh speed point, used above its last threshold (EC 0x6F / 0x87): Wyvern keeps it at the curve's hottest point
/// (see <see cref="TopPoint"/>), so the curve the user sees is also what runs when the laptop is hottest.
/// </summary>
public static class FanCurveRules
{
    public const int Points = 6;

    /// <summary>
    /// Index of the firmware's 7th speed point (CurveSpeed6): not edited; set to the curve's hottest point, to maximum
    /// by the thermal failsafe, and back to the firmware's own value by Restore.
    /// </summary>
    public const int TopPoint = 6;

    /// <summary>The highest value a fan curve point holds in MSI's software (and the most Wyvern ever writes).</summary>
    public const int MaxValue = 150;

    /// <summary>The model profile lets every curve point be written (not so on unconfirmed models).</summary>
    public static bool Writable(ModelProfile? p) => p is not null && new[] { "cpu", "gpu" }.All(side => Enumerable.Range(0, Points)
        .All(i => p.Settings.TryGetValue($"{side}CurveSpeed{i}", out var s) && !s.ReadOnly && s.Verified));

    /// <summary>The profile names the firmware's 7th speed point for this fan ("cpu" or "gpu") as writable.</summary>
    public static bool HasTopPoint(ModelProfile? p, string side) =>
        p is not null && p.Settings.TryGetValue($"{side}CurveSpeed{TopPoint}", out var s) && !s.ReadOnly && s.Verified;

    /// <summary>
    /// Whether the 7th point can be used now: the profile names it, it can be written (control on, and it hasn't
    /// failed this session: MSI's own software never writes it on WMI v1, so a model may refuse it), and the byte
    /// there looks like a curve point (0-150). A byte that doesn't is left alone (on an unknown model it might be
    /// something else).
    /// </summary>
    public static bool TopPointUsable(EcController ec, string side) =>
        HasTopPoint(ec.Profile, side) && ec.IsAvailable($"{side}CurveSpeed{TopPoint}")
        && ec.TryGet($"{side}CurveSpeed{TopPoint}") is int v and >= 0 and <= MaxValue;

    /// <summary>A byte Wyvern may treat as a curve point: 0-150 (MSI's range).</summary>
    public static bool LooksLikeCurveValue(int value) => value is >= 0 and <= MaxValue;

    /// <summary>The six user points, plus the 7th point (= the hottest) when it is used.</summary>
    public static int[] WithTop(IReadOnlyList<int> curve, bool top) => top ? curve.Append(curve[^1]).ToArray() : curve.ToArray();

    public static IReadOnlyList<string> Validate(IReadOnlyList<int> speeds, CurveRules rules)
    {
        var errors = new List<string>();
        if (speeds.Count != Points)
        {
            errors.Add($"A curve has {Points} points, not {speeds.Count}.");
            return errors;
        }
        for (var i = 0; i < Points; i++)
        {
            if (speeds[i] < rules.MinSpeed || speeds[i] > rules.MaxSpeed)
                errors.Add($"Point {i + 1} must be between {rules.MinSpeed} and {rules.MaxSpeed}.");
            if (i > 0 && speeds[i] < speeds[i - 1])
                errors.Add($"Point {i + 1} must not be lower than point {i}: fans must rise with temperature.");
        }
        if (speeds[rules.FloorAtIndex] < rules.FloorSpeed)
            errors.Add($"Point {rules.FloorAtIndex + 1} (hottest) must be at least {rules.FloorSpeed}.");
        return errors;
    }

    public static int[] Max(CurveRules rules) => Enumerable.Repeat(rules.MaxSpeed, Points).ToArray();
}
