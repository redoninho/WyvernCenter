using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Features;

/// <summary>What the main window and the report say about the fan curve. Empty text = nothing to say.</summary>
/// <param name="Problem">Something the user should know; false for a check in progress.</param>
public sealed record FanCurveState(string Text, bool Problem)
{
    public static readonly FanCurveState None = new("", false);
}

/// <summary>One look at the CPU fan while a profile is in use (values as the firmware counts them).</summary>
/// <param name="Duty">The firmware's live fan value.</param>
/// <param name="Running">The fan mode set now; null = one Wyvern doesn't use.</param>
/// <param name="Held">Full speed is held through the curves (thermal failsafe or Max Cooling).</param>
/// <param name="Thresholds">The six up thresholds.</param>
/// <param name="Curve">The seven speed points.</param>
public sealed record FanCheck(DateTime Now, int Level, int Temp, int? Duty, int? Rpm, FanUse? Running, bool Held,
    IReadOnlyList<int> Thresholds, IReadOnlyList<int> Curve);

/// <summary>
/// Acts when a laptop takes Wyvern's fan curve but its fans don't: tries the other curve mode if there is one, then
/// goes back to the laptop's own fan control. A fan that stands still on a hot laptop goes there directly, and what it
/// does then tells a curve that doesn't work from a fan (or speed sensor) that doesn't. Only decides; whoever calls it
/// sets the fans to <see cref="Use"/> when told to. Callers serialise access (AppController's failsafe lock).
/// </summary>
public sealed class FanRemedy
{
    /// <summary>After any change: the fans need time to get there, and so does the temperature.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(20);
    /// <summary>Longer without a look than this: the laptop slept, or was busy with something else.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(75);
    /// <summary>Looks in a row (5 s apart once something is odd) before "doesn't follow" counts; a still fan needs fewer.</summary>
    public const int Looks = 6, FewLooks = 4;
    /// <summary>Below WarmC nothing is said about a curve; from HotC on a fan told to turn must turn.</summary>
    public const int WarmC = 60, HotC = 70;
    /// <summary>How far below the curve the live value must be, and the curve value from which a fan always turns.</summary>
    private const int ClearlyBelow = 10, MustTurn = 40;
    /// <summary>At this speed the fans cool well, whatever the live value says (Cooler Boost can't be seen on WMI v1).</summary>
    private const int FastRpm = 4500;

    private readonly bool _hasAlternative;
    private readonly List<FanCheck> _window = new();
    private FanUse? _trial;          // being tried now, not yet known to be right
    private bool _stopped;           // on trial because the fan stood still (else: the curve wasn't followed)
    private (double Rpm, double Temp) _before;
    private int? _level;
    private DateTime? _last;
    private DateTime _quietUntil;
    private int _turning;
    private string? _told;
    // The live value may be dead on a board (always the same while the speed changes): then it proves nothing.
    private int? _duty;
    private int _rpmMin, _rpmMax;
    private bool _dutyMoves;

    public FanRemedy(FanMemory memory, bool hasAlternative)
    {
        Memory = memory;
        _hasAlternative = hasAlternative;
    }

    public FanMemory Memory { get; }
    /// <summary>Something new was learned: save it (the caller clears this).</summary>
    public bool Dirty { get; set; }
    /// <summary>To tell the user once (the caller clears it).</summary>
    public string? News { get; set; }
    /// <summary>Something looks odd or is being tried: look again soon.</summary>
    public bool Alert => _trial is not null || _window.Count > 0 && Odd(_window[^1]);

    /// <summary>How the fans should be run at this level now.</summary>
    public FanUse Use(int? level)
    {
        var use = _trial ?? Memory.Use(level);
        return use == FanUse.Alternative && !_hasAlternative ? FanUse.Custom : use;
    }

    /// <summary>A profile is being applied (also after sleep): start over; the caller sets the fans to <see cref="Use"/>.</summary>
    public void Restart(DateTime now)
    {
        _trial = null;
        _level = null;
        Pause(now);
    }

    /// <summary>The fans are busy with something else (set-up, Cooler Boost): what they do now says nothing.</summary>
    public void Pause(DateTime now)
    {
        _window.Clear();
        _last = now;
        _quietUntil = now + Settle;
    }

    /// <summary>The user wants the curve tried again.</summary>
    public void Retry(DateTime now)
    {
        Memory.Forget();
        (_duty, _dutyMoves, _told, News) = (null, false, null, null);
        Dirty = true;
        Restart(now);
    }

    public FanCurveState State(int? level) =>
        _trial == FanUse.Automatic ? new("Checking the fans: the laptop controls them itself for a moment.", false)
        : Memory.CurveStopsFan ? new(StopsText, true)
        : Memory.FanSilent ? new(SilentText, true)
        : level is int l && Memory.Ignored.Contains(l) ? new(IgnoredText, true)
        : level is int s && Memory.Slower.Contains(s) ? new(SlowerText, true)
        : FanCurveState.None;

    public const string StopsText = "The fan stops when Wyvern's fan curve runs on this laptop, so the laptop controls its fans itself.";
    public const string SilentText = "The laptop gets hot but its fan reads 0 RPM, even when the laptop controls it itself. The fan may have " +
        "stopped, or its speed sensor may not work. If you can't hear it or feel air, have it checked.";
    public const string IgnoredText = "The fans don't follow Wyvern's fan curve at this performance level, so the laptop controls them itself.";
    public const string SlowerText = "The fans run slower than your fan curve asks at this performance level. The laptop's own control is " +
        "slower still, so your curve stays on.";

    /// <summary>One look.</summary>
    /// <returns>True: set the fans to <see cref="Use"/> now (then <see cref="WriteFailed"/> if that didn't work).</returns>
    public bool Observe(FanCheck c)
    {
        if (_last is { } last && c.Now - last > Gap) Pause(c.Now);
        _last = c.Now;
        if (_level is int was && was != c.Level)
        {
            // Another level (a key, MSI's software): what is known differs per level.
            var before = Use(was);
            _trial = null;
            _level = c.Level;
            Pause(c.Now);
            return Use(c.Level) != before;
        }
        _level = c.Level;
        if (c.Held && _trial == FanUse.Automatic && !_stopped) return End(c.Now); // no experiments when it's too hot
        if (c.Now < _quietUntil) return false;
        if (c.Running != Use(c.Level)) { _window.Clear(); return false; } // someone else set the fans
        if (_window.Count > 0 && (_window[^1].Held != c.Held || !_window[^1].Curve.SequenceEqual(c.Curve))) _window.Clear();
        WatchDuty(c);
        ForgetSilence(c);
        _window.Add(c);
        if (_window.Count > Looks) _window.RemoveAt(0);
        var few = _window.TakeLast(FewLooks).ToList();

        if (_trial == FanUse.Automatic) return few.Count == FewLooks && (_stopped ? JudgeStopped(few) : JudgeIgnored(few));
        if (Use(c.Level) == FanUse.Automatic) return false;
        if (few.Count == FewLooks && !Memory.FanSilent && Stopped(few)) return Try(FanUse.Automatic, c.Now, stopped: true);
        if (c.Held || _window.Count < Looks) return false;
        if (DutyDead) return _trial is not null && End(c.Now);
        if (_trial == FanUse.Alternative && Followed())
        {
            Memory.Followed(c.Level, FanUse.Alternative);
            Dirty = true;
            _trial = null;
            return false;
        }
        if (Memory.Slower.Contains(c.Level) || !NotFollowed(_window)) return false;
        _before = (_window.Average(x => x.Rpm!.Value), _window.Average(x => x.Temp));
        return Try(_hasAlternative && _trial is null && Memory.Works is null ? FanUse.Alternative : FanUse.Automatic, c.Now, stopped: false);
    }

    /// <summary>The fans couldn't be set to <see cref="Use"/>.</summary>
    /// <returns>True: try what <see cref="Use"/> says now.</returns>
    public bool WriteFailed(DateTime now)
    {
        if (_trial == FanUse.Alternative) return Try(FanUse.Automatic, now, stopped: false);
        _trial = null;
        Pause(now);
        return false;
    }

    private bool Try(FanUse use, DateTime now, bool stopped)
    {
        (_trial, _stopped) = (use, stopped);
        Pause(now);
        return true;
    }

    /// <summary>Back to what is known to be right.</summary>
    private bool End(DateTime now)
    {
        _trial = null;
        Pause(now);
        return true;
    }

    private void Learned(string text)
    {
        if (text != _told) News = _told = text;
        Dirty = true;
        _trial = null;
    }

    private bool JudgeStopped(List<FanCheck> looks)
    {
        if (looks.All(x => x.Rpm > 0))
        {
            Memory.CurveStopsFan = true;
            Learned(StopsText);
            return false;
        }
        // Still 0. On a laptop that cooled down meanwhile that is normal: wait and see.
        if (!looks.All(x => x.Rpm == 0 && x.Temp >= HotC)) return false;
        Memory.FanSilent = true;
        Learned(SilentText);
        return End(looks[^1].Now); // the curve wasn't the reason
    }

    private bool JudgeIgnored(List<FanCheck> looks)
    {
        var now = looks[^1];
        if (DutyDead) return End(now.Now); // the live value that said "not followed" means nothing here
        if (looks.Any(x => x.Rpm is null)) return false;
        if (looks.Average(x => x.Rpm!.Value) >= _before.Rpm * 0.85)
        {
            Memory.NotFollowed(now.Level);
            Learned(IgnoredText);
            return false;
        }
        // Slower than with the curve. Never leave the laptop with less cooling: compare as hot as it was then.
        if (looks.Any(x => x.Temp < _before.Temp - 5)) return false;
        Memory.Slower.Add(now.Level);
        Learned(SlowerText);
        return End(now.Now);
    }

    /// <summary>The least the curve asks during these looks (one point behind is still the curve); null = not a curve.</summary>
    private static int? Asked(IReadOnlyList<FanCheck> looks)
    {
        var (t, curve, temp) = (looks[^1].Thresholds, looks[^1].Curve, Math.Min(looks.Min(x => x.Temp), FanObserver.HotLimit - 1));
        if (FanObserver.Classify(temp, 0, t, curve) is null) return null;
        return curve[Math.Max(0, t.Count(x => temp >= x) - 1)];
    }

    private static bool Stopped(IReadOnlyList<FanCheck> looks) => looks.All(x => x.Rpm == 0 && x.Temp >= HotC) && Asked(looks) >= MustTurn;

    // A live value of 0 while the fan turns is a board that doesn't report it.
    private static bool NotFollowed(IReadOnlyList<FanCheck> looks) =>
        looks.All(x => x.Temp >= WarmC && x.Duty is > 0 && x.Rpm is > 0 and < FastRpm) && looks.Max(x => x.Duty) + ClearlyBelow <= Asked(looks);

    private bool Followed() => _window.All(x => x.Temp >= WarmC && x.Duty > 0 && x.Rpm is null or > 0) && _window.Min(x => x.Duty) >= Asked(_window);

    private bool Odd(FanCheck c) => Use(c.Level) != FanUse.Automatic
        && (Stopped(new[] { c }) || !DutyDead && !Memory.Slower.Contains(c.Level) && NotFollowed(new[] { c }));

    private bool DutyDead => !_dutyMoves && _rpmMin > 0 && _rpmMax - _rpmMin > 800 && _rpmMax > _rpmMin * 1.5;

    private void WatchDuty(FanCheck c)
    {
        if (_dutyMoves || c.Held || c.Duty is not int d) return;
        if (_duty is int seen && seen != d) { _dutyMoves = true; return; }
        if (_duty is null) (_duty, _rpmMin, _rpmMax) = (d, 0, 0);
        if (c.Rpm is not (int r and > 0)) return;
        (_rpmMin, _rpmMax) = (_rpmMin == 0 ? r : Math.Min(_rpmMin, r), Math.Max(_rpmMax, r));
    }

    /// <summary>A fan that read 0 and has turned for a good while again (repaired, or it woke up): no warning any more.</summary>
    private void ForgetSilence(FanCheck c)
    {
        _turning = c.Rpm > 0 ? _turning + 1 : 0;
        if (!Memory.FanSilent || _turning < 2 * Looks) return;
        Memory.FanSilent = false;
        Dirty = true;
    }
}

/// <summary>
/// The hardware side of <see cref="FanRemedy"/>: reads what the fans do every few seconds, and sets them when it says
/// so. Under the caller's lock (AppController's failsafe lock), right after the thermal failsafe's own tick.
/// </summary>
public sealed class FanCurveWatch
{
    private readonly EcController _ec;
    private readonly CoolingHold _hold;
    private int _tick;

    public FanCurveWatch(EcController ec, CoolingHold hold, FanRemedy remedy) => (_ec, _hold, Remedy) = (ec, hold, remedy);

    public FanRemedy Remedy { get; }

    /// <summary>
    /// One tick (5 s). Every sixth, and every one while something is odd, it reads the curve the firmware holds.
    /// </summary>
    /// <param name="inUse">The profile in use; null = none, and nothing is ever set.</param>
    /// <param name="boost">Cooler Boost is on (where the firmware shows it).</param>
    /// <returns>True when it set the fans.</returns>
    public bool Tick(DateTime now, Profile? inUse, int level, int temp, int? duty, int? rpm, bool boost, FanObserver observer)
    {
        var record = ++_tick % 6 == 0;
        if (_ec.Testing || boost || _hold.Active && !_hold.ByCurves) { Remedy.Pause(now); return false; }
        if (!record && !Remedy.Alert && !(rpm == 0 && temp >= FanRemedy.HotC)) return false;
        var running = FanControl.Running(_ec.Profile, _ec.TryGet("fanMode"));
        var thresholds = Read(Enumerable.Range(1, FanCurveRules.Points).Select(i => $"cpuCurveTemp{i}"));
        var curve = Read(Enumerable.Range(0, FanCurveRules.Points + 1).Select(i => $"cpuCurveSpeed{i}"));
        if (thresholds is null || curve is null) return false;
        // Max Cooling or the failsafe hold every point at maximum: that says nothing about the user's curve.
        if (record && !_hold.Active && duty is int v && running is FanUse.Custom or FanUse.Alternative
            && FanObserver.Classify(temp, v, thresholds, curve) is { } result) observer.Record(level, result);
        if (inUse is null || !FanCurveRules.Writable(_ec.Profile)) return false;
        if (!Remedy.Observe(new FanCheck(now, level, temp, duty, rpm, running, _hold.Active, thresholds, curve))) return false;
        Set(now, inUse, level);
        return true;
    }

    /// <summary>Sets the fans to what <see cref="FanRemedy.Use"/> says; while they are held at maximum only the mode changes.</summary>
    /// <returns>What was set in the end (nothing listed while the fans are held).</returns>
    public IReadOnlyList<SetResult> Set(DateTime now, Profile inUse, int? level)
    {
        IReadOnlyList<SetResult> results = Array.Empty<SetResult>();
        do
        {
            if (_hold.Active)
            {
                _hold.UserChangedFans(); // what was set before the hold no longer counts
                _hold.Enforce();
            }
            else results = FanControl.ApplyCurves(_ec, inUse.CpuCurve, inUse.GpuCurve, Remedy.Use(level));
        }
        while (FanControl.Running(_ec.Profile, _ec.TryGet("fanMode")) != Remedy.Use(level) && Remedy.WriteFailed(now));
        return results;
    }

    private List<int>? Read(IEnumerable<string> names)
    {
        var values = names.Select(_ec.TryGet).ToList();
        return values.All(v => v is not null) ? values.Select(v => v!.Value).ToList() : null;
    }
}
