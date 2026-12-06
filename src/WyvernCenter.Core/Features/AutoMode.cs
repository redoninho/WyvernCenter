namespace WyvernCenter.Core.Features;

/// <summary>What the laptop is being used for, as Auto mode sees it (lowest to highest).</summary>
public enum Activity { Away, Light, Working, Gaming }

/// <summary>One reading for Auto mode, taken every couple of seconds; all cheap to get.</summary>
/// <param name="IdleSeconds">Since the last keyboard/mouse/touch input.</param>
/// <param name="CoresBusy">CPU use since the last reading, in whole cores (1.0 = one core fully busy).</param>
/// <param name="Fullscreen">A full-screen app is in front (game, video, presentation).</param>
/// <param name="ExclusiveFullscreen">A game in exclusive full-screen mode is running.</param>
public readonly record struct ActivityInput(double IdleSeconds, double CoresBusy, bool Fullscreen, bool ExclusiveFullscreen);

/// <summary>Which profile Auto mode uses for each activity, on the charger and on battery.</summary>
public sealed class AutoProfiles
{
    public string AcAway { get; set; } = Presets.Battery;
    public string AcLight { get; set; } = Presets.Quiet;
    public string AcWorking { get; set; } = Presets.Balanced;
    public string AcGaming { get; set; } = Presets.Performance;
    public string DcAway { get; set; } = Presets.Battery;
    public string DcLight { get; set; } = Presets.Battery;
    public string DcWorking { get; set; } = Presets.Quiet;
    public string DcGaming { get; set; } = Presets.Balanced;

    public string For(Activity a, bool onAc) => (a, onAc) switch
    {
        (Activity.Away, true) => AcAway, (Activity.Light, true) => AcLight, (Activity.Working, true) => AcWorking, (Activity.Gaming, true) => AcGaming,
        (Activity.Away, false) => DcAway, (Activity.Light, false) => DcLight, (Activity.Working, false) => DcWorking, _ => DcGaming,
    };

    public void Set(Activity a, bool onAc, string id)
    {
        switch (a, onAc)
        {
            case (Activity.Away, true): AcAway = id; break;
            case (Activity.Light, true): AcLight = id; break;
            case (Activity.Working, true): AcWorking = id; break;
            case (Activity.Gaming, true): AcGaming = id; break;
            case (Activity.Away, false): DcAway = id; break;
            case (Activity.Light, false): DcLight = id; break;
            case (Activity.Working, false): DcWorking = id; break;
            default: DcGaming = id; break;
        }
    }

    /// <summary>Entries naming a profile that no longer exists go back to their default.</summary>
    public void FixMissing(Func<string, bool> exists)
    {
        var fresh = new AutoProfiles();
        foreach (var a in Enum.GetValues<Activity>())
            foreach (var ac in new[] { true, false })
                if (For(a, ac) is not { Length: > 0 } id || !exists(id)) Set(a, ac, fresh.For(a, ac));
    }

    public AutoProfiles Clone() => (AutoProfiles)MemberwiseClone();
}

/// <summary>
/// Decides the activity from plain rules (no guessing from app names). Built not to be annoying: it moves up within
/// seconds when something needs more, but only moves down after a full minute of calm; Away needs 5 minutes without
/// input and almost no CPU use, and any input ends it at once. Everything is averaged, so a short burst changes nothing.
/// </summary>
public sealed class ActivityDetector
{
    public const double AwayAfterSeconds = 300;
    public const double AwayMaxCores = 0.5;
    /// <summary>Busy enough to count as work: one core's worth on average (a single-threaded job counts too).</summary>
    public const double WorkCores = 1.0, WorkStaysCores = 0.6;
    /// <summary>A full-screen app this busy is a game, not a video.</summary>
    public const double GameCores = 1.0, GameStaysCores = 0.6;
    /// <summary>Averaging windows for CPU use.</summary>
    public const double UpWindowSeconds = 10, DownWindowSeconds = 30;
    /// <summary>On the way up, one reading counts for at most this many cores (see <see cref="Update"/>).</summary>
    public const double BurstCapCores = 2.0;
    /// <summary>Calm needed before moving to a lower activity.</summary>
    public const double DownAfterSeconds = 60;

    private readonly Queue<(double Dt, double Cores)> _samples = new();
    private double _lowerFor;

    public Activity Current { get; private set; }
    /// <summary>Why it's in the current activity, in a few words (shown in the window).</summary>
    public string Reason { get; private set; } = "";

    public ActivityDetector(Activity start = Activity.Light) => Current = start;

    public void Reset(Activity start)
    {
        Current = start;
        _samples.Clear();
        _lowerFor = 0;
        Reason = "";
    }

    /// <returns>The new activity when it changed, else null.</returns>
    public Activity? Update(ActivityInput input, double dt)
    {
        _samples.Enqueue((dt, Math.Max(0, input.CoresBusy)));
        var total = _samples.Sum(s => s.Dt);
        while (_samples.Count > 1 && total - _samples.Peek().Dt >= DownWindowSeconds) total -= _samples.Dequeue().Dt;
        // Each reading counts for at most two cores on the way up: opening an app (a second or two of every core busy)
        // isn't work; one core busy for ten seconds is.
        var shortAvg = Average(UpWindowSeconds, BurstCapCores);
        var longAvg = Average(DownWindowSeconds, double.MaxValue);

        // What it would be now, with "stay" thresholds for the level it's already at (so it doesn't flicker at the edge).
        var gameAt = Current == Activity.Gaming ? GameStaysCores : GameCores;
        var workAt = Current >= Activity.Working ? WorkStaysCores : WorkCores;
        Activity now;
        string why;
        if (input.ExclusiveFullscreen) (now, why) = (Activity.Gaming, "full-screen game");
        else if (input.Fullscreen && shortAvg >= gameAt) (now, why) = (Activity.Gaming, $"full-screen app, {shortAvg:F1} cores busy");
        else if (shortAvg >= workAt) (now, why) = (Activity.Working, $"{shortAvg:F1} cores busy");
        else if (input.IdleSeconds >= AwayAfterSeconds && longAvg < AwayMaxCores && !input.Fullscreen)
            (now, why) = (Activity.Away, $"no input for {input.IdleSeconds / 60:F0} min");
        else (now, why) = (Activity.Light, input.Fullscreen ? "full-screen video or app, CPU quiet" : "light use");

        if (now > Current)
        {
            _lowerFor = 0;
            return Change(now, why);
        }
        if (now == Current)
        {
            _lowerFor = 0;
            Reason = why;
            return null;
        }
        // Lower: leaving Away (input) is an "up"; anything going down waits for a minute of calm. Coming back from
        // Gaming or Working, it steps to what the readings say now, not further.
        _lowerFor += dt;
        if (_lowerFor < DownAfterSeconds && now != Activity.Away) return null;
        if (now == Activity.Away && _lowerFor < DownAfterSeconds && Current > Activity.Light) return null;
        _lowerFor = 0;
        return Change(now, why);
    }

    private Activity? Change(Activity to, string why)
    {
        Current = to;
        Reason = why;
        return to;
    }

    /// <summary>Average cores busy over the newest samples covering about <paramref name="seconds"/>.</summary>
    private double Average(double seconds, double capCores)
    {
        double time = 0, work = 0;
        foreach (var (dt, cores) in _samples.Reverse())
        {
            time += dt;
            work += dt * Math.Min(cores, capCores);
            if (time >= seconds) break;
        }
        return time > 0 ? work / time : 0;
    }
}
