namespace WyvernCenter.Core.Features;

/// <summary>Who runs the fans, and how.</summary>
public enum FanUse
{
    /// <summary>The user's curve, through this model's usual custom-curve mode.</summary>
    Custom,
    /// <summary>The user's curve, through the other custom-curve mode MSI's software uses (WMI v2 laptops only).</summary>
    Alternative,
    /// <summary>The laptop's own fan control.</summary>
    Automatic,
}

/// <summary>
/// What is known about custom fan curves on this laptop, kept per EC firmware: filled in by the calibration at set-up
/// and by <see cref="FanRemedy"/> in normal use. Not thread-safe: use it under the app's failsafe lock.
/// </summary>
public sealed class FanMemory
{
    public string Firmware { get; set; } = "";
    /// <summary>The curve mode the fans were seen to follow; null = not seen yet.</summary>
    public FanUse? Works { get; set; }
    /// <summary>MSI level bytes (e.g. 0xC1) at which neither mode is followed: automatic fans there.</summary>
    public HashSet<int> Ignored { get; set; } = new();
    /// <summary>Levels at which the curve isn't quite followed, but the laptop's own control is slower still: the curve stays.</summary>
    public HashSet<int> Slower { get; set; } = new();
    /// <summary>The fan stood still with a curve and turned on automatic: automatic fans at every level.</summary>
    public bool CurveStopsFan { get; set; }
    /// <summary>The fan reads 0 RPM on a hot laptop whoever controls it.</summary>
    public bool FanSilent { get; set; }

    /// <summary>The fans were seen to follow a curve in this mode; it is used at every level from now on.</summary>
    public void Followed(int level, FanUse mode)
    {
        if (mode == FanUse.Automatic) return;
        Works = mode;
        Ignored.Remove(level);
        Slower.Remove(level);
        CurveStopsFan = FanSilent = false;
    }

    /// <summary>No curve mode is followed at this level.</summary>
    public void NotFollowed(int level)
    {
        Ignored.Add(level);
        Slower.Remove(level);
    }

    /// <summary>What to use at a level (null = unknown right now).</summary>
    public FanUse Use(int? level) =>
        CurveStopsFan || level is int l && Ignored.Contains(l) ? FanUse.Automatic : Works ?? FanUse.Custom;

    /// <summary>The user wants to try again: nothing is known any more.</summary>
    public void Forget()
    {
        Works = null;
        Ignored.Clear();
        Slower.Clear();
        CurveStopsFan = FanSilent = false;
    }

    public FanMemory Copy() => new()
    {
        Firmware = Firmware, Works = Works, Ignored = new(Ignored ?? new()), Slower = new(Slower ?? new()),
        CurveStopsFan = CurveStopsFan, FanSilent = FanSilent,
    };
}
