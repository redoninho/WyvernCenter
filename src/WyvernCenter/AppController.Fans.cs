using WyvernCenter.Core.Features;

namespace WyvernCenter;

/// <summary>Whether the fans do what Wyvern's curve asks, and what happens when they don't (Core: FanRemedy).</summary>
public sealed partial class AppController
{
    private FanCurveWatch fanWatch = null!; // only under failsafeLock

    /// <summary>What to tell the user about the fan curve (empty text = nothing); refreshed every few seconds.</summary>
    public FanCurveState FanCurveState { get => fanCurveState; private set => fanCurveState = value; }
    private volatile FanCurveState fanCurveState = FanCurveState.None;

    private void SetUpFanWatch()
    {
        var memory = Settings.FanMemory is { } known && known.Firmware == FirmwareId ? known.Copy() : new FanMemory { Firmware = FirmwareId };
        var remedy = new FanRemedy(memory, FanControl.ModeValue(Ec.Profile, FanUse.Alternative) is not null);
        fanWatch = new FanCurveWatch(Ec, coolingHold, remedy);
        applier.FanUse = remedy.Use;
        failsafeCooling.FanUse = () => remedy.Use(Ec.TryGet("shiftMode"));
    }

    /// <summary>Failsafe timer thread, after its own tick.</summary>
    private void WatchFans(int level, int temp, int? duty, int? rpm, bool boost)
    {
        lock (failsafeLock)
        {
            var p = applied;
            // Wyvern's own change: not another app's (see WatchTick).
            if (fanWatch.Tick(DateTime.Now, p, level, temp, duty, rpm, boost, fanObserver) && !coolingHold.Active) watch.FanModeApplied(Ec.TryGet("fanMode"));
            if (fanWatch.Remedy.News is { } news)
            {
                fanWatch.Remedy.News = null;
                log.Append($"fans at level 0x{level:X2}: {news}");
                Post(() =>
                {
                    tray.ShowBalloonTip(10000, "Your fans", news, ToolTipIcon.Warning);
                });
            }
            SaveFanMemory();
            var state = p is null ? FanCurveState.None : fanWatch.Remedy.State(level);
            if (state == FanCurveState) return;
            FanCurveState = state;
        }
        Notify();
    }

    /// <summary>Under failsafeLock: keeps what was learned, if anything new (the settings file is written on the UI thread).</summary>
    private void SaveFanMemory()
    {
        if (!fanWatch.Remedy.Dirty) return;
        fanWatch.Remedy.Dirty = false;
        var copy = fanWatch.Remedy.Memory.Copy();
        Post(() => { Settings.FanMemory = copy; Settings.Save(); });
    }

    /// <summary>Forgets what was learned about the fan curve and runs it again; Wyvern goes on watching whether it works.</summary>
    public void RetryFanCurve()
    {
        if (Ec.ReadOnlyMode) return;
        lock (failsafeLock)
        {
            fanWatch.Remedy.Retry(DateTime.Now);
            SaveFanMemory();
        }
        FanCurveState = FanCurveState.None;
        if (Store.ActiveId is { } id) ApplyProfile(id); else Notify();
    }

    /// <summary>
    /// The set-up calibration's result at an MSI level (any thread): the mode the fans followed, or null when they
    /// followed none. The mode is remembered; nothing is written to the fans here.
    /// </summary>
    public void FanCalibrated(int level, FanUse? followed)
    {
        // One short test without a reaction is no reason to give up the user's curve: normal use decides that (FanRemedy).
        if (followed is not { } mode) return;
        lock (failsafeLock)
        {
            fanWatch.Remedy.Memory.Followed(level, mode);
            fanWatch.Remedy.Restart(DateTime.Now);
            fanWatch.Remedy.Dirty = true;
            SaveFanMemory();
        }
    }
}
