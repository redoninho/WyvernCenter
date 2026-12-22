using WyvernCenter.Core.Monitoring;

namespace WyvernCenter.Core.Verify;

/// <summary>One phase's averages under load (null where the sensor gave nothing usable).</summary>
public sealed record LoadReading(double? Watts, double? Mhz, int? MaxTempC);

public enum MeasureEvent { None, SwitchNow, CoolDown, Resume, Finished, Stopped }

/// <summary>
/// The measured MSI-level step. A level only changes the firmware's power limits, so at idle nothing visible
/// happens; under full CPU load the limits show as power and clock. Phase 1 loads the CPU in the current level for
/// <see cref="CurrentPhaseSeconds"/>, phase 2 in the test level for <see cref="TestPhaseSeconds"/> (longer: on some
/// laptops a limit only bites once the CPU's turbo time window has passed); each averages CPU power and clock over its
/// last <see cref="MeasureSeconds"/>. Power is also kept every 5 s for the report (<see cref="Trace"/>). Fed with
/// monitor samples on one thread: the caller switches the level on <see cref="MeasureEvent.SwitchNow"/>, takes a
/// firmware snapshot when <see cref="SnapshotDue"/>, and stops the load on Finished/Stopped. It ends exactly once.
/// Many MSI laptops reach <see cref="StopAtC"/> within seconds of full load. In phase 1 that is a
/// <see cref="MeasureEvent.CoolDown"/> (the caller stops the load at once); once cool, <see cref="MeasureEvent.Resume"/>
/// starts phase 1 over with half the load (<see cref="LoadShare"/>), then a quarter. Both levels always get the same load.
/// </summary>
public sealed class ModeMeasurement
{
    public const int WarmupSeconds = 5, MeasureSeconds = 10, StopAtC = 95, MinSamples = 4;
    public const int CurrentPhaseSeconds = WarmupSeconds + MeasureSeconds;
    public const int TestPhaseSeconds = 30;
    /// <summary>When, in the test level, the firmware's bytes are read again (to see what the level changed).</summary>
    public const int SnapshotAtSeconds = 15;
    public const int TraceSeconds = 5;
    /// <summary>
    /// The app stops the load at this point no matter what, so it can't outlive stalled samples. The margin covers the
    /// level switch and the two firmware snapshots (256 firmware calls each on a WMI v2 laptop).
    /// </summary>
    public const int DeadlineSeconds = CurrentPhaseSeconds + TestPhaseSeconds + 40;

    /// <summary>The longest wait for the CPU to cool down before a lighter try.</summary>
    public const int CoolDownSeconds = 60;
    private const double LightestShare = 0.25;

    private readonly List<MonitorSample> _steady = new();
    /// <summary>Per phase: CPU watts seen in each 5 s bucket.</summary>
    private readonly List<List<double>>[] _trace = { new(), new() };
    private DateTime _phaseStart;
    private bool _waitingForSwitch, _snapshotTaken;
    private DateTime? _coolingSince;

    /// <summary>The share of the CPU's threads to load (1 = all).</summary>
    public double LoadShare { get; private set; } = 1;

    private int PhaseLength => Phase == 1 ? CurrentPhaseSeconds : TestPhaseSeconds;

    public ModeMeasurement(DateTime start) => _phaseStart = start;

    /// <summary>1 = current level, 2 = test level, 3 = ended.</summary>
    public int Phase { get; private set; } = 1;
    public LoadReading? Before { get; private set; }
    public LoadReading? After { get; private set; }
    public string? StopReason { get; private set; }

    public MeasureEvent Sample(MonitorSample s, DateTime now, bool failsafe)
    {
        if (Phase == 3 || _waitingForSwitch) return MeasureEvent.None;
        if (_coolingSince is { } since)
        {
            if (!failsafe && s.CpuTemp is > 0 and < Features.ThermalFailsafe.ReleaseBelow)
            {
                _coolingSince = null;
                _phaseStart = now;
                return MeasureEvent.Resume;
            }
            if ((now - since).TotalSeconds < CoolDownSeconds) return MeasureEvent.None;
            Stop("the CPU didn't cool down");
            return MeasureEvent.Stopped;
        }
        if (failsafe || s.CpuTemp is >= StopAtC and < 120)
        {
            if (Phase == 1 && LoadShare > LightestShare)
            {
                LoadShare /= 2;
                _coolingSince = now;
                _steady.Clear();
                _trace[0].Clear();
                return MeasureEvent.CoolDown;
            }
            Stop((failsafe ? "the thermal failsafe engaged" : $"the CPU reached {s.CpuTemp} °C") + (LoadShare <= LightestShare ? " even with the lightest load" : ""));
            return MeasureEvent.Stopped;
        }
        var elapsed = (now - _phaseStart).TotalSeconds;
        if (elapsed >= PhaseLength - MeasureSeconds) _steady.Add(s);
        if (elapsed < PhaseLength) { AddTrace(elapsed, s.CpuW); return MeasureEvent.None; }
        var reading = Average(_steady);
        _steady.Clear();
        if (Phase == 1)
        {
            Before = reading;
            _waitingForSwitch = true;
            return MeasureEvent.SwitchNow;
        }
        After = reading;
        Phase = 3;
        return MeasureEvent.Finished;
    }

    private void AddTrace(double elapsed, double? watts)
    {
        if (watts is not > 0) return;
        var buckets = _trace[Phase - 1];
        var bucket = (int)(elapsed / TraceSeconds);
        while (buckets.Count <= bucket) buckets.Add(new List<double>());
        buckets[bucket].Add(watts.Value);
    }

    /// <summary>CPU power every <see cref="TraceSeconds"/> s in both levels, for the report.</summary>
    public string Trace(string currentName, string testName)
    {
        static string Line(List<List<double>> buckets) =>
            string.Join(" · ", buckets.Select(b => b.Count == 0 ? "–" : $"{b.Average():F0}"));
        var parts = new List<string>();
        if (_trace[0].Count > 0) parts.Add($"{currentName} {Line(_trace[0])} W");
        if (_trace[1].Count > 0) parts.Add($"{testName} {Line(_trace[1])} W");
        return parts.Count == 0 ? "" : string.Join("; ", parts) + $" (every {TraceSeconds} s)";
    }
    /// <summary>True once, <see cref="SnapshotAtSeconds"/> into the test level: read the firmware's bytes now.</summary>
    public bool SnapshotDue(DateTime now)
    {
        if (Phase != 2 || _waitingForSwitch || _snapshotTaken || (now - _phaseStart).TotalSeconds < SnapshotAtSeconds) return false;
        _snapshotTaken = true;
        return true;
    }

    /// <summary>The test level is set: phase 2 starts now.</summary>
    public void Switched(DateTime now)
    {
        if (Phase == 3) return;
        _waitingForSwitch = false;
        Phase = 2;
        _phaseStart = now;
    }

    public void Stop(string reason)
    {
        if (Phase == 3) return;
        Phase = 3;
        StopReason = reason;
    }

    public string Progress(DateTime now, MonitorSample? last, string levelName)
    {
        if (_coolingSince is not null)
            return "Too hot at this load. Cooling down, then a lighter try" + (last?.CpuTemp is int c and > 0 ? $" · {c} °C" : "");
        var elapsed = Math.Min(PhaseLength, (now - _phaseStart).TotalSeconds);
        var parts = new List<string> { $"{levelName}: {(elapsed < PhaseLength - MeasureSeconds ? "warming up" : "measuring")} {elapsed:F0} / {PhaseLength} s" };
        if (last?.CpuW is double w) parts.Add($"{w:F0} W");
        if (last?.CpuMhz is double mhz) parts.Add($"{mhz / 1000:F1} GHz");
        if (last?.CpuTemp is int t and > 0) parts.Add($"{t} °C");
        return string.Join(" · ", parts);
    }

    public static LoadReading Average(IReadOnlyList<MonitorSample> samples)
    {
        double? Avg(IEnumerable<double?> xs)
        {
            var v = xs.Where(x => x is > 0).Select(x => x!.Value).ToList();
            return v.Count >= MinSamples ? v.Average() : null;
        }
        var temps = samples.Where(s => s.CpuTemp is > 0 and < 120).Select(s => s.CpuTemp!.Value).ToList();
        return new LoadReading(Avg(samples.Select(s => s.CpuW)), Avg(samples.Select(s => s.CpuMhz)), temps.Count > 0 ? temps.Max() : null);
    }

    /// <summary>
    /// Yes when CPU power (15 %) or clock (10 %) clearly differs between the two levels, No when they were measured
    /// and didn't, Skipped when there weren't enough readings to say, or when a lighter load (<paramref name="loadShare"/>
    /// below 1) showed no difference: it may simply not have reached either level's limits.
    /// </summary>
    public static (StepAnswer Answer, string Summary) Verdict(LoadReading? before, LoadReading? after, string fromName, string toName, double loadShare = 1)
    {
        if (before is null || after is null) return (StepAnswer.Skipped, "couldn't measure");
        var summary = $"{fromName} {Show(before)} → {toName} {Show(after)}";
        bool Both(double? a, double? b) => a is not null && b is not null;
        bool Differs(double? a, double? b, double share) => Both(a, b) && Math.Abs(b!.Value - a!.Value) / a.Value >= share;
        if (!Both(before.Watts, after.Watts) && !Both(before.Mhz, after.Mhz)) return (StepAnswer.Skipped, "not enough readings: " + summary);
        return Differs(before.Watts, after.Watts, 0.15) || Differs(before.Mhz, after.Mhz, 0.10)
            ? (StepAnswer.Yes, "clear difference: " + summary)
            : loadShare < 1 ? (StepAnswer.Skipped, "no clear difference, but only a lighter load was possible: " + summary)
            : (StepAnswer.No, "no clear difference: " + summary);
    }

    public static string Show(LoadReading r)
    {
        var parts = new List<string>();
        if (r.Watts is double w) parts.Add($"{w:F0} W");
        if (r.Mhz is double mhz) parts.Add($"{mhz / 1000:F1} GHz");
        if (r.MaxTempC is int t) parts.Add($"max {t} °C");
        return parts.Count == 0 ? "(no readings)" : string.Join(", ", parts);
    }
}
