namespace WyvernCenter.Core.Features;

public enum WatchAdvice
{
    Fine,
    /// <summary>Something changed what the profile set: set it again.</summary>
    Reapply,
    /// <summary>It was changed again soon after: stop, and say so.</summary>
    GiveUp,
    /// <summary>The level now has another ordinary value and none of MSI's apps run: the user's own key press. Leave it.</summary>
    LevelChosen,
}

/// <summary>
/// Notices when something else changes the level or fan mode of the profile in use. Wyvern sets them again once; if they
/// change again within <see cref="Calm"/> it stops until the user picks something, rather than fight.
/// Thread-safe.
/// </summary>
public sealed class SettingsWatch
{
    public static readonly TimeSpan Calm = TimeSpan.FromMinutes(30);

    /// <summary>When to look again after waking up or a charger change: the laptop may answer late, or change things late.</summary>
    public static readonly IReadOnlyList<int> LookAgainSeconds = new[] { 2, 4, 10, 25 };

    private readonly object _lock = new();
    private int? _level, _fanMode;
    private DateTime? _reappliedAt;
    private bool _gaveUp, _failed;

    /// <summary>A profile was applied: what the laptop holds now. Null = not set by the profile (or refused), so not watched.</summary>
    /// <param name="failed">Something didn't get through and is worth another try.</param>
    public void Applied(int? level, int? fanMode, bool failed = false)
    {
        lock (_lock) (_level, _fanMode, _failed) = (level, fanMode, failed);
    }

    public void FanModeApplied(int? fanMode)
    {
        lock (_lock) _fanMode = fanMode;
    }

    /// <summary>The user picked something: start afresh.</summary>
    public void NewChoice()
    {
        lock (_lock) (_reappliedAt, _gaveUp) = (null, false);
    }

    /// <summary>Whether the last apply is incomplete or no longer holds (readings that failed say nothing).</summary>
    public bool NeedsApplying(int? level, int? fanMode)
    {
        lock (_lock) return _failed || LevelChanged(level) || FanChanged(fanMode);
    }

    /// <summary>The periodic check.</summary>
    /// <param name="offered">The level now is one the user can pick (not something the firmware fell back to).</param>
    /// <param name="msiAppRunning">Asked only when something changed.</param>
    public WatchAdvice Check(int? level, int? fanMode, Func<int, bool> offered, Func<bool> msiAppRunning, DateTime now)
    {
        lock (_lock)
        {
            if (_gaveUp) return WatchAdvice.Fine;
            bool levelChanged = LevelChanged(level), fanChanged = FanChanged(fanMode);
            if (!levelChanged && !fanChanged) return WatchAdvice.Fine;
            // The firmware's own shortcut and an app look the same in the byte. Without one of MSI's apps running, the
            // shortcut is far more likely, and undoing the user's key press is the worst answer.
            if (levelChanged && !fanChanged && offered(level!.Value) && !msiAppRunning())
            {
                _level = level;
                return WatchAdvice.LevelChosen;
            }
            if (_reappliedAt is DateTime at && now - at < Calm)
            {
                _gaveUp = true;
                return WatchAdvice.GiveUp;
            }
            _reappliedAt = now;
            return WatchAdvice.Reapply;
        }
    }

    private bool LevelChanged(int? now) => _level is int want && now is int v && v != want;
    private bool FanChanged(int? now) => _fanMode is int want && now is int v && v != want;
}
