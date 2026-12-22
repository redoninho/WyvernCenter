namespace WyvernCenter.Core.Verify;

/// <summary>One look at the sensors during a check.</summary>
/// <param name="Text">The readings in words (two lines: CPU, GPU).</param>
/// <param name="FanStopped">The CPU fan should be turning but reads 0 RPM.</param>
/// <param name="CanTryAuto">The fans aren't in Auto and Wyvern may switch them there.</param>
public sealed record SensorReading(string Text, int? CpuTemp, int? CpuRpm, bool FanStopped, bool CanTryAuto);

public enum ReadingsVerdict { Checking, Right, NoTemperature, OddTemperature, FanStopped }

/// <summary>
/// The readings step, judged by Wyvern: a few looks at the sensors, then a verdict. The owner is only asked about a fan
/// that keeps reading 0 RPM while it should be turning.
/// </summary>
public sealed class ReadingsCheck
{
    public const int Looks = 3;
    private int _looks, _stopped;

    public ReadingsVerdict Verdict { get; private set; }

    public ReadingsVerdict Look(SensorReading r)
    {
        if (Verdict != ReadingsVerdict.Checking) return Verdict;
        _looks++;
        _stopped = r.FanStopped ? _stopped + 1 : 0;
        if (_stopped >= VerifyPlan.FanStoppedReadings) return Verdict = ReadingsVerdict.FanStopped;
        if (_looks < Looks || _stopped > 0) return Verdict;
        return Verdict = r.CpuTemp is not > 0 ? ReadingsVerdict.NoTemperature
            : r.CpuTemp is < 10 or > 110 ? ReadingsVerdict.OddTemperature : ReadingsVerdict.Right;
    }

    public static (StepAnswer Answer, string Shown) Describe(ReadingsVerdict v) => v switch
    {
        ReadingsVerdict.Right => (StepAnswer.Yes, "The readings look right."),
        ReadingsVerdict.NoTemperature => (StepAnswer.Skipped, "This laptop doesn't report its CPU temperature to Wyvern."),
        ReadingsVerdict.OddTemperature => (StepAnswer.No, "The CPU temperature doesn't look right. Please send the report at the end."),
        ReadingsVerdict.FanStopped => (StepAnswer.Skipped, "A fan reads 0 RPM although it should be turning."),
        _ => (StepAnswer.Skipped, "Not checked."),
    };
}

public enum FanVerdict { Watching, Faster, NoChange, CantTell }

/// <summary>Did a fan speed up after a change? Watches its RPM for up to <see cref="WatchSeconds"/>.</summary>
public sealed class FanReaction
{
    public const int WatchSeconds = 10;
    private readonly int? _before;
    private readonly DateTime _start;

    public FanReaction(int? before, DateTime start) => (_before, _start) = (before, start);

    public int? Peak { get; private set; }

    /// <summary>Clearly faster: 15 % and 300 RPM more than before. No RPM at all (or 0 throughout) can't tell.</summary>
    public FanVerdict Sample(int? rpm, DateTime now)
    {
        if (rpm is int r && (Peak is null || r > Peak)) Peak = r;
        if (_before is int b && Peak is int p && p >= b + 300 && p >= b * 1.15) return FanVerdict.Faster;
        if ((now - _start).TotalSeconds < WatchSeconds) return FanVerdict.Watching;
        return _before is null || Peak is not > 0 ? FanVerdict.CantTell : FanVerdict.NoChange;
    }

    public string Note => $"fan {Show(_before)} → {Show(Peak)}";
    private static string Show(int? rpm) => rpm is int r ? $"{r} RPM" : "not reported";
}
