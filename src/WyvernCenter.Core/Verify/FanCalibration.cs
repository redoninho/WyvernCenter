namespace WyvernCenter.Core.Verify;

public enum FanScaleEvent { None, ApplyReference, ApplyFlat, Finished }

/// <summary>
/// What a laptop proved about its own fans: the fan-mode byte that turns custom curves on, the value that means
/// full speed in a curve (100 or 150), and the fan's top speed. Kept with the firmware it was measured on.
/// </summary>
/// <param name="FanMode">Null when the model's profile already says which value to use.</param>
/// <param name="Scale">Null when the measurement was inconclusive.</param>
public sealed record FanCalibrationData(string Firmware, int? FanMode, int? Scale, int MaxRpm, DateTime When)
{
    /// <summary>Complete enough to switch custom fan curves on for a laptop without a profile.</summary>
    public bool UnlocksCurves => FanMode is FanCurveCheck.MsiValue or FanCurveCheck.MsiEcValue && Scale is 100 or 150;
}

/// <summary>
/// Finds out which curve value means full fan speed. MSI's firmwares count fan speed either 0-100 or 0-150, and
/// nothing in the firmware says which. So Wyvern measures it: first the fan's real top speed (Cooler Boost, or on a
/// model with a checked profile a flat curve at that profile's maximum), then a flat curve at 100, which is safe on
/// either scale. If 100 gives about the top speed the laptop counts to 100; if it gives about two thirds, to 150.
/// Fed with fan readings on one thread; the caller makes the writes it is told to and reports back.
/// </summary>
public sealed class FanCalibration
{
    /// <summary>The curve value tried: valid, and never above full speed, on both scales.</summary>
    public const int FlatValue = 100;
    public const int MinSeconds = 8, MaxSeconds = 30, StableReadings = 5, MinReadings = 3;
    /// <summary>Settled: the last readings within 4 % of each other.</summary>
    public const double StableShare = 0.04;
    /// <summary>Above this the firmware may be on a hotter step of its own table (and the fans are needed elsewhere).</summary>
    public const int HotCelsius = 80;
    /// <summary>A "top speed" below this isn't one (fan didn't react, or no tachometer).</summary>
    public const int MinMaxRpm = 1500;

    public enum Stage { Starting, Reference, Flat, Done }

    private readonly List<int> _window = new();
    private DateTime _since;
    private bool _waiting;

    public FanCalibration(DateTime start, bool referenceIsBoost)
    {
        _since = start;
        ReferenceIsBoost = referenceIsBoost;
    }

    public bool ReferenceIsBoost { get; }
    public Stage Now { get; private set; } = Stage.Starting;
    public int? MaxRpm { get; private set; }
    public int? FlatRpm { get; private set; }
    public int? LastRpm { get; private set; }
    public string? StopReason { get; private set; }
    /// <summary>The firmware's own fan-speed reading (on its own scale) while the fans ran at full speed; null if it couldn't be read.</summary>
    public int? ReferenceDuty { get; private set; }

    /// <summary>What the two speeds say on their own (before <see cref="Scale"/>'s cross-check).</summary>
    public int? ScaleFromSpeeds => MaxRpm is int max && FlatRpm is int flat ? ScaleFor(max, flat) : null;

    /// <summary>
    /// "100" is always safe to act on (no curve value above 100 is ever written). "150" means writing values up to
    /// 150, so when full speed came from Cooler Boost (which may simply spin faster than the top of the curve) it
    /// also needs the firmware's own reading at full speed to be up there. Where full speed came from the top of a
    /// checked profile's curve, the profile already says so.
    /// </summary>
    public int? Scale => ScaleFromSpeeds switch
    {
        150 when ReferenceIsBoost && !(ReferenceDuty >= DutyFor150) => null,
        var scale => scale,
    };

    /// <summary>A firmware fan reading at full speed that can only come from a 0-150 scale.</summary>
    public const int DutyFor150 = 130;

    /// <summary>100 when value 100 reaches (about) top speed, 150 when it reaches about two thirds; null in between or below.</summary>
    public static int? ScaleFor(int maxRpm, int flatRpm)
    {
        if (maxRpm < MinMaxRpm || flatRpm <= 0) return null;
        var share = flatRpm / (double)maxRpm;
        return share >= 0.88 ? 100 : share is >= 0.55 and <= 0.80 ? 150 : null;
    }

    /// <param name="duty">The firmware's own fan-speed reading right now (its scale, not RPM), if it can be read.</param>
    public FanScaleEvent Sample(int? rpm, int? cpuTemp, DateTime now, int? duty = null)
    {
        if (Now == Stage.Done || _waiting) return FanScaleEvent.None;
        if (Now == Stage.Reference && duty is int d and > 0) ReferenceDuty = Math.Max(ReferenceDuty ?? 0, d);
        if (cpuTemp >= HotCelsius) return Stop($"the CPU is at {cpuTemp} °C; try again when the laptop is cool");
        if (Now == Stage.Starting)
        {
            _waiting = true;
            return FanScaleEvent.ApplyReference;
        }
        if (rpm is int r and > 0)
        {
            _window.Add(r);
            LastRpm = r;
        }
        var elapsed = (now - _since).TotalSeconds;
        if (elapsed < MinSeconds) return FanScaleEvent.None;
        var settled = _window.Count >= StableReadings && Stable(_window.TakeLast(StableReadings).ToList());
        if (!settled && elapsed < MaxSeconds) return FanScaleEvent.None;
        if (_window.Count < MinReadings) return Stop("no fan speed readings");
        // Still speeding up or slowing down after the time limit: an average of that would be a guess.
        if (!settled) return Stop("the fan speed didn't settle");
        var value = (int)Math.Round(_window.TakeLast(Math.Min(StableReadings, _window.Count)).Average());
        if (Now == Stage.Reference)
        {
            MaxRpm = value;
            if (value < MinMaxRpm) return Stop($"the fan only reached {value} RPM at full speed");
            _waiting = true;
            return FanScaleEvent.ApplyFlat;
        }
        FlatRpm = value;
        Now = Stage.Done;
        return FanScaleEvent.Finished;
    }

    private static bool Stable(IReadOnlyList<int> readings) => readings.Max() - readings.Min() <= readings.Average() * StableShare;

    /// <summary>The caller made the writes it was asked for (reference, then the flat curve).</summary>
    public FanScaleEvent Applied(DateTime now, bool ok, string? why = null)
    {
        _waiting = false;
        if (Now == Stage.Done) return FanScaleEvent.None;
        if (!ok) return Stop(why ?? "a fan setting couldn't be written");
        Now = Now == Stage.Starting ? Stage.Reference : Stage.Flat;
        _window.Clear();
        _since = now;
        return FanScaleEvent.None;
    }

    public FanScaleEvent Stop(string reason)
    {
        if (Now == Stage.Done) return FanScaleEvent.None;
        StopReason = reason;
        Now = Stage.Done;
        return FanScaleEvent.Finished;
    }

    public string Progress(DateTime now)
    {
        var elapsed = Math.Min((now - _since).TotalSeconds, MaxSeconds);
        var rpm = LastRpm is int r ? $" · fan {r} RPM" : "";
        return Now switch
        {
            Stage.Starting => "Starting…",
            Stage.Reference => $"Full speed ({(ReferenceIsBoost ? "Cooler Boost" : "top of the curve")}): {elapsed:F0} s{rpm}",
            Stage.Flat => $"Curve value {FlatValue}: {elapsed:F0} s{rpm}",
            _ => "Putting your fans back…",
        };
    }

    /// <summary>Yes = the scale is known; No = it ran but the two speeds fit neither scale; Skipped = couldn't run.</summary>
    public (StepAnswer Answer, string Summary) Verdict()
    {
        var speeds = MaxRpm is int max
            ? $"full speed {max} RPM ({(ReferenceIsBoost ? "Cooler Boost" : "top of the curve")})" +
              (FlatRpm is int flat ? $", curve value {FlatValue} gives {flat} RPM ({flat * 100.0 / max:F0} %)" : "")
            : "";
        if (StopReason is not null) return (StepAnswer.Skipped, "not finished: " + StopReason + (speeds == "" ? "" : "; " + speeds));
        var duty = ReferenceDuty is int d ? $"; firmware's own reading at full speed {d}" : "";
        if (Scale is int scale) return (StepAnswer.Yes, $"fan scale 0-{scale}: {speeds}{duty}");
        return ScaleFromSpeeds == 150
            ? (StepAnswer.No, $"looks like 0-150 but not confirmed by the firmware's own reading, so fan curves stay off: {speeds}{duty}")
            : (StepAnswer.No, $"couldn't tell the fan scale: {speeds}{duty}");
    }
}
