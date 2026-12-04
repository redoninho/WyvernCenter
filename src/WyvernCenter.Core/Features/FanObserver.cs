using System.Globalization;
using System.Text;

namespace WyvernCenter.Core.Features;

/// <summary>What the firmware did with the fan curve at one check.</summary>
public enum FanFollow
{
    /// <summary>The fan ran a point of the curve that fits the temperature.</summary>
    Following,
    /// <summary>Slower than the curve says (e.g. a firmware level holding the fans back).</summary>
    Below,
    /// <summary>Faster than the curve says, at a value that isn't on it (the firmware runs something else).</summary>
    Other,
}

/// <summary>What Wyvern learned about this laptop's fans in normal use; kept per EC firmware.</summary>
public sealed class FanLearning
{
    public string Firmware { get; set; } = "";
    /// <summary>MSI level byte (e.g. 0xC1) → fan curve value → CPU fan RPM seen with it (smoothed).</summary>
    public Dictionary<int, Dictionary<int, int>> Rpm { get; set; } = new();
    /// <summary>MSI level byte → checks counted as Following, Below, Other (see <see cref="FanFollow"/>).</summary>
    public Dictionary<int, int[]> Follow { get; set; } = new();
}

/// <summary>
/// Learns, without any test, how the firmware treats Wyvern's fan curves. The firmware's live fan value (EC 0x71,
/// SCM0 MSI_CPU[2], Get_Fan(1) byte 0) is always the curve point it is using now (checked on a GF63 Thin 10SC, a
/// Thin 15 B12UCX and a GP66 Leopard 11UH), and the curve point it should use follows from the temperature and the
/// firmware's six thresholds. So in normal use Wyvern can see (1) whether the firmware follows the curve, per MSI
/// level (some levels may hold the fans back), and (2) how fast each value spins the fan. Both go into the support
/// report; the RPM is shown in the curve editor. Nothing is ever written from here. Thread-safe.
/// </summary>
public sealed class FanObserver
{
    /// <summary>A value must have been in use this long before its RPM counts (the fan is still changing speed).</summary>
    public const int SettleSeconds = 8;
    /// <summary>How much a new RPM reading moves the learned one (smoothing).</summary>
    private const double NewShare = 0.2;
    /// <summary>The widest gap between two learned values the editor interpolates over (fan speed is close to linear
    /// in the value between two seen points; beyond what was seen nothing is guessed).</summary>
    public const int MaxGap = 60;

    /// <summary>The firmware's own last threshold (EC 0x70 reads 100 °C on every laptop seen); classification stops below it.</summary>
    public const int HotLimit = 100;

    private readonly object _lock = new();
    private readonly FanLearning _data;
    private (int Level, int Value)? _held;
    private DateTime _heldSince;

    public FanObserver(FanLearning data) => _data = Copy(data);

    public string Firmware => _data.Firmware;

    /// <summary>Something was learned since the last <see cref="Snapshot"/> with markSaved.</summary>
    public bool Dirty { get; private set; }

    /// <summary>
    /// One reading (every few seconds): the MSI level byte, the live fan value, the CPU fan RPM. Counted once the
    /// same level and value have held for <see cref="SettleSeconds"/>; Cooler Boost or a missing reading starts over.
    /// </summary>
    public void ObserveRpm(DateTime now, int? level, int? value, int? rpm, bool boost)
    {
        lock (_lock)
        {
            if (level is not int l || value is not int v || rpm is not int r || r <= 0 || boost || v < 0 || v > FanCurveRules.MaxValue)
            {
                _held = null;
                return;
            }
            if (_held != (l, v))
            {
                _held = (l, v);
                _heldSince = now;
                return;
            }
            if ((now - _heldSince).TotalSeconds < SettleSeconds) return;
            var map = _data.Rpm.TryGetValue(l, out var m) ? m : _data.Rpm[l] = new Dictionary<int, int>();
            map[v] = map.TryGetValue(v, out var old) ? (int)Math.Round(old * (1 - NewShare) + r * NewShare) : r;
            Dirty = true;
        }
    }

    /// <summary>
    /// Which point the firmware should be using at <paramref name="temp"/>, compared with the one it uses
    /// (<paramref name="live"/>). Null when the inputs don't look like a curve (unreadable, or mid-write).
    /// </summary>
    /// <param name="thresholds">The firmware's six up thresholds (EC 0x6A-0x6F / 0x82-0x87), ascending.</param>
    /// <param name="curve">Its seven speed points (EC 0x72-0x78 / 0x8A-0x90); point n is used from threshold n on.</param>
    public static FanFollow? Classify(int temp, int live, IReadOnlyList<int> thresholds, IReadOnlyList<int> curve)
    {
        if (thresholds.Count != FanCurveRules.Points || curve.Count != FanCurveRules.Points + 1) return null;
        // From 100 °C the firmware has one more threshold (EC 0x70) with a byte of its own (0x79) that neither MSI's
        // software nor Wyvern sets: what it runs there isn't known, so nothing is said about it.
        if (temp >= HotLimit) return null;
        // Points 0-5 always rise (Wyvern writes them so even mid-change); the firmware's own 7th point may not (the
        // GF63's factory value is below its 6th point), so it isn't part of the check.
        if (thresholds.Any(t => t is <= 0 or > 120) || !Rising(thresholds) || !Rising(curve.Take(FanCurveRules.Points).ToList())) return null;
        var band = thresholds.Count(t => temp >= t);
        var expected = curve[band];
        if (live == expected) return FanFollow.Following;
        // Cooling down: the firmware steps down only some degrees below each threshold, so a hotter point of this
        // curve is still the curve. Heating up: it reads the temperature on its own clock, so one point behind is too.
        if (live > expected && curve.Skip(band).Contains(live)) return FanFollow.Following;
        if (band > 0 && live == curve[band - 1]) return FanFollow.Following;
        return live < expected ? FanFollow.Below : FanFollow.Other;
    }

    private static bool Rising(IReadOnlyList<int> values) => values.Zip(values.Skip(1)).All(p => p.Second >= p.First);

    public void Record(int level, FanFollow result)
    {
        lock (_lock)
        {
            var counts = _data.Follow.TryGetValue(level, out var c) && c.Length == 3 ? c : _data.Follow[level] = new int[3];
            counts[(int)result]++;
            Dirty = true;
        }
    }

    /// <summary>
    /// The CPU fan RPM this curve value gives, from what was seen: the fastest MSI level's reading, interpolated between
    /// two learned values at most <see cref="MaxGap"/> apart; null where nothing was seen (never extrapolated).
    /// </summary>
    public int? RpmAt(int value)
    {
        lock (_lock)
        {
            int? best = null;
            foreach (var map in _data.Rpm.Values)
                if (Estimate(map, value) is int rpm && (best is null || rpm > best)) best = rpm;
            return best;
        }
    }

    private static int? Estimate(Dictionary<int, int> map, int value)
    {
        if (map.TryGetValue(value, out var exact)) return exact;
        var below = map.Keys.Where(k => k < value).DefaultIfEmpty(-1).Max();
        var above = map.Keys.Where(k => k > value).DefaultIfEmpty(-1).Min();
        if (below < 0 || above < 0 || above - below > MaxGap) return null;
        var share = (value - below) / (double)(above - below);
        return (int)Math.Round(map[below] + (map[above] - map[below]) * share);
    }

    /// <summary>A copy of what was learned (for saving and the report).</summary>
    /// <param name="markSaved">It is being saved: <see cref="Dirty"/> clears.</param>
    public FanLearning Snapshot(bool markSaved = false)
    {
        lock (_lock)
        {
            if (markSaved) Dirty = false;
            return Copy(_data);
        }
    }

    /// <summary>The copy taken with markSaved couldn't be saved: keep it due for the next save.</summary>
    public void MarkUnsaved()
    {
        lock (_lock) Dirty = true;
    }

    private static FanLearning Copy(FanLearning d) => new()
    {
        Firmware = d.Firmware,
        Rpm = (d.Rpm ?? new()).ToDictionary(kv => kv.Key, kv => new Dictionary<int, int>(kv.Value ?? new())),
        Follow = (d.Follow ?? new()).ToDictionary(kv => kv.Key, kv => kv.Value is { Length: 3 } c ? (int[])c.Clone() : new int[3]),
    };

    /// <summary>The report's section: per MSI level, how the firmware treated the curve, and the RPM per value.</summary>
    /// <param name="levelName">The name of an MSI level byte (e.g. 0xC1 → "Normal").</param>
    public string ToMarkdown(Func<int, string> levelName)
    {
        var d = Snapshot();
        var sb = new StringBuilder();
        sb.AppendLine("### Fans in normal use").AppendLine();
        if (d.Follow.Count == 0 && d.Rpm.Count == 0)
            return sb.AppendLine("Nothing learned yet (Wyvern watches while custom fan curves are in use).").ToString();
        string Name(int level) => $"{levelName(level)} (0x{level:X2})";
        foreach (var (level, c) in d.Follow.OrderBy(kv => kv.Key))
            sb.AppendLine($"- {Name(level)}: {c.Sum()} checks: {c[0]} followed the curve, {c[1]} below it, {c[2]} other");
        foreach (var (level, map) in d.Rpm.OrderBy(kv => kv.Key))
            sb.AppendLine($"- Fan speed at {Name(level)} (curve value → CPU fan RPM): " +
                          string.Join(" · ", map.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key} → {kv.Value.ToString(CultureInfo.InvariantCulture)}")));
        return sb.ToString();
    }
}
