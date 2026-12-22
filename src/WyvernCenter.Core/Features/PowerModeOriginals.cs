namespace WyvernCenter.Core.Features;

/// <summary>
/// Windows' power mode as it was before Wyvern first changed it. Windows keeps one for the charger and one for battery,
/// and only the one in use can be set: each is remembered just before its first change, and put back when that power
/// source is in use (Restore leaves the other one waiting until the charger is plugged in or pulled out).
/// </summary>
public sealed class PowerModeOriginals
{
    public PowerOverlay? OnAc { get; set; }
    public PowerOverlay? OnBattery { get; set; }

    public PowerOverlay? For(bool onAc) => onAc ? OnAc : OnBattery;

    /// <summary>Notes the mode Windows holds for this source, unless it's already known.</summary>
    public void Remember(bool onAc, Func<bool, PowerOverlay?> read)
    {
        if (For(onAc) is null) Set(onAc, read(onAc));
    }

    public void Forget(bool onAc) => Set(onAc, null);

    private void Set(bool onAc, PowerOverlay? mode)
    {
        if (onAc) OnAc = mode; else OnBattery = mode;
    }

    /// <summary>Settings from before 0.6.2 hold one mode, without its source: it stands for both.</summary>
    public static PowerModeOriginals From(PowerModeOriginals? saved, PowerOverlay? single) =>
        saved ?? new PowerModeOriginals { OnAc = single, OnBattery = single };

    /// <summary>What to set after a change of power source: the profile's mode, else an original still waiting, else nothing.</summary>
    public PowerOverlay? AfterSwitch(bool onAc, PowerOverlay? profileMode) => profileMode ?? For(onAc);
}
