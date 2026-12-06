namespace WyvernCenter.Core.Features;

/// <summary>
/// Temperature target: holds the CPU near a chosen temperature by moving its clock cap (Windows' maximum processor
/// frequency), like <see cref="GpuPowerLimiter"/> does for GPU watts. The fans keep following the profile's own curve
/// (the firmware's fast loop); this is the slow loop on top, so the two don't chase each other.
/// Steps down quickly when too hot, up slowly when cool; holds inside a band so the clock doesn't hunt.
/// Hardware thread only.
/// </summary>
public sealed class CpuTempGovernor
{
    public const int TickSeconds = 2;
    public const int StepMhz = 100, BigStepMhz = 300, HotStepMhz = 500;
    /// <summary>Band around the target where nothing changes: target − 3 … target + 1 °C.</summary>
    public const int BandBelow = 3, BandAbove = 1;
    /// <summary>Smoothed reading this far over the target: bigger steps.</summary>
    public const int BigAbove = 4;
    /// <summary>Raw reading this far over the target on two readings in a row: biggest step (load just started).</summary>
    public const int HotAbove = 8;
    /// <summary>Smoothed reading this far under the target: climb in big steps.</summary>
    public const int FarBelow = 8;
    /// <summary>How long it must stay under the band before the clock climbs.</summary>
    public const double UpAfterSeconds = 6;
    /// <summary>Time constant of the smoothing: the EC's reading jumps around by a few degrees.</summary>
    public const double SmoothSeconds = 4;
    /// <summary>Smoothed °C per second already falling this fast: wait instead of stepping down again (stops overshoot).</summary>
    public const double FallingPerSecond = 0.25;

    public const int MinTargetC = 50, MaxTargetC = 90, DefaultTargetC = 75;

    private double? _smooth;
    private double _belowFor;
    private int _hotReadings;
    private int _missedReadings;

    /// <summary>After this many unreadable temperatures in a row (10 s), stop limiting: never hold the CPU slow blind.</summary>
    public const int MissedReadingsBeforeRelease = 5;

    /// <summary>The governor's own cap (MHz); null when it isn't holding the clock below the profile's own.</summary>
    public int? Cap { get; private set; }

    /// <summary>The smoothed CPU temperature it's working from; null before the first reading.</summary>
    public double? Smoothed => _smooth;

    public void Reset()
    {
        Cap = null;
        _smooth = null;
        _belowFor = 0;
        _hotReadings = 0;
        _missedReadings = 0;
    }

    /// <summary>The lowest cap the governor ever sets: half the base clock (never below the CPU's minimum), in 100 MHz steps.</summary>
    public static int FloorFor(HardwareLimits hw) => Math.Max(hw.CpuMinMhz, (int)Math.Round(hw.CpuBaseMhz * 0.5 / 100.0) * 100);

    /// <param name="targetC">The profile's temperature target; null = off (resets).</param>
    /// <param name="tempC">CPU °C now; null or out of range = hold.</param>
    /// <param name="ceilingMhz">The profile's own clock cap (or the CPU's top speed when it has none).</param>
    /// <param name="floorMhz">Never below this.</param>
    /// <returns>The governor's cap; null = not limiting (the profile's own cap applies).</returns>
    public int? Step(int? targetC, int? tempC, int ceilingMhz, int floorMhz, double dt = TickSeconds)
    {
        if (targetC is not int target) { Reset(); return null; }
        if (tempC is not (int t and > 0 and <= 125))
        {
            if (++_missedReadings < MissedReadingsBeforeRelease) return Cap;
            Reset();
            return null;
        }
        _missedReadings = 0;
        floorMhz = Math.Min(floorMhz, ceilingMhz);

        var previous = _smooth;
        var smooth = previous is double p ? p + (t - p) * (1 - Math.Exp(-dt / SmoothSeconds)) : t;
        _smooth = smooth;
        var falling = previous is double before && (before - smooth) / dt >= FallingPerSecond;
        _hotReadings = t >= target + HotAbove ? _hotReadings + 1 : 0;

        var cap = Cap ?? ceilingMhz;
        if (_hotReadings >= 2 && !falling)
        {
            cap -= HotStepMhz;
            _belowFor = 0;
        }
        else if (smooth > target + BandAbove)
        {
            if (!falling) cap -= smooth >= target + BigAbove ? BigStepMhz : StepMhz;
            _belowFor = 0;
        }
        else if (smooth < target - BandBelow)
        {
            _belowFor += dt;
            if (_belowFor >= UpAfterSeconds) cap += smooth < target - FarBelow ? BigStepMhz : StepMhz;
        }
        else _belowFor = 0;

        cap = Math.Clamp(cap, floorMhz, ceilingMhz);
        cap = cap / StepMhz * StepMhz;
        Cap = cap >= ceilingMhz ? null : Math.Max(cap, floorMhz);
        return Cap;
    }
}
