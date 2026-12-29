using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;

namespace WyvernCenter;

/// <summary>
/// Undoing and keeping what Wyvern set: the saved originals, putting back what a crash left behind, and the profile
/// after sleep, a charger change or another app's interference.
/// </summary>
public sealed partial class AppController
{
    private static string CpuOriginalsFile => Path.Combine(AppSettings.Dir, "cpu-originals.json");

    /// <summary>
    /// There is something of Wyvern's to undo. Also where changes are switched off or the laptop isn't set up: Restore
    /// works there too.
    /// </summary>
    public bool CanRestore => undoWaiting || Settings.KeyboardLight is not null || (IsAdmin && SecureStorage.Ready && (Settings.PowerModeOriginals?.For(OnCharger) ?? Settings.OriginalPowerMode) is not null);
    private volatile bool undoWaiting;

    private void RefreshCanRestore() =>
        undoWaiting = IsAdmin && SecureStorage.Ready && (Ec.CanRestore || File.Exists(CpuOriginalsFile));

    private SnapshotStore OpenSnapshot()
    {
        // A laptop that doesn't report its firmware is told apart by its model name instead.
        var laptop = new LaptopId(wmi2 is { Firmware: "" } ? $"{FirmwareId} {systemModel}" : FirmwareId, Interface.ToString());
        var store = new SnapshotStore(Path.Combine(AppSettings.Dir, "snapshot.json"), laptop,
            LaptopId.LegacyIsOurs(FirmwareId, Settings.ExperimentalFirmware, Settings.FanLearning?.Firmware));
        if (IsAdmin && SecureStorage.Ready && FirmwareId != "")
        {
            store.MigrateLegacy();
            Settings.ExperimentalFirmware = null; // it told whose file that was; saved with the profiles
        }
        return store;
    }

    /// <summary>WMI v2 writes are off where Wyvern may not change the laptop; undoing its own changes is always allowed.</summary>
    private T WithUndoWrites<T>(Func<T> work)
    {
        if (wmi2 is not null) wmi2.WritesEnabled = true;
        try { return work(); }
        finally { if (wmi2 is not null) wmi2.WritesEnabled = !Ec.ReadOnlyMode || verify is not null; }
    }

    /// <summary>
    /// Start-up, before anything else is queued: the first hardware job puts back what a crash or power loss left
    /// behind, so no profile or test ever starts from one of Wyvern's temporary values.
    /// </summary>
    private void StartUndo()
    {
        hw.Enqueue(PutBackLeftovers);
        watchTimer.Tick += (_, _) => hw.TryEnqueueOnce("watch", WatchTick);
        watchTimer.Start();
        reapplyTimer.Tick += (_, _) => LookAgain();
    }

    /// <summary>Hardware queue.</summary>
    private void PutBackLeftovers()
    {
        if (!Ec.HasLeftovers) return;
        WithUndoWrites(() =>
        {
            lock (failsafeLock) Ec.PutBackLeftovers(IsFanSetting);
            return Ec.PutBackLeftovers(n => !IsFanSetting(n)); // the rest: maybe through MSI's slow service, so not under the failsafe's lock
        });
    }

    // ---- Keeping the profile in force ---------------------------------------------------------------

    private readonly SettingsWatch watch = new();
    private readonly System.Windows.Forms.Timer watchTimer = new() { Interval = 30_000 };
    private DateTime lastWatchUtc = DateTime.UtcNow;
    private bool gaveUpTold;

    // After waking up or a charger change: a few looks, spaced out. The fields belong to the UI thread, except:
    private readonly System.Windows.Forms.Timer reapplyTimer = new();
    private int lookStep;
    private volatile bool lookingAgain;
    private volatile bool applyWanted;   // apply whatever the readings say (the curves aren't checked, and sleep can drop them)
    private volatile bool chargeWanted;

    /// <summary>Hardware queue, after a profile was applied.</summary>
    private void ProfileApplied(IReadOnlyList<SetResult> results, bool fansHeld)
    {
        bool Ok(string name) => results.Any(r => r.Setting == name && r.Ok);
        var fans = results.Where(r => IsFanSetting(r.Setting)).ToList();
        // The fans now have a lasting value: nothing left over from an earlier hold may be put back over it.
        if (!fansHeld && Ok("fanMode") && fans.All(r => r.Ok)) Ec.EndTemporary("", IsCurveSetting);
        if (!fansHeld) fansOwed = 0; // the profile set them itself
        watch.Applied(Ok("shiftMode") ? Ec.TryGet("shiftMode") : null, !fansHeld && Ok("fanMode") ? Ec.TryGet("fanMode") : null,
            results.Any(r => r.Outcome == SetOutcome.Failed && (r.Setting == "shiftMode" || IsFanSetting(r.Setting))));
        if (!Settings.LostOriginalsTold && Ec.OriginalsLost)
            Post(() =>
            {
                Settings.LostOriginalsTold = true;
                Settings.Save();
                tray.ShowBalloonTip(10000, "Original settings damaged", "The file with this laptop's original settings was damaged. " +
                    "Restore original settings now goes back to MSI's normal level and automatic fans.", ToolTipIcon.Warning);
            });
    }

    // Cooler Boost isn't part of a profile: a hold that couldn't switch it off yet still has to.
    private static bool IsCurveSetting(string name) => name != "coolerBoost" && IsFanSetting(name);

    private const int FansOwedTicks = 180; // 15 minutes of failsafe ticks: past the pause after an ignored write
    private int fansOwed;                  // ticks left in which the fans are still tried; under the failsafe lock

    /// <summary>
    /// After a hold that couldn't simply undo itself: the original fans after a Restore (or with no profile picked),
    /// else the profile's own. Under the failsafe lock; what fails is tried again by <see cref="RetryFansBack"/>.
    /// </summary>
    private IReadOnlyList<SetResult> PutFansBack(bool retry = false)
    {
        IReadOnlyList<SetResult> results;
        if (applied is null) results = Ec.RestoreSnapshot(IsFanSetting);
        // Not a fan mode Wyvern knows: profiles leave the fans alone here, so only the hold's own changes go back.
        else if (!Ec.Fits("fanMode")) results = Ec.PutBackLeftovers(IsFanSetting);
        else
        {
            results = fanWatch.Set(DateTime.Now, applied, Ec.TryGet("shiftMode"));
            if (results.Count > 0 && results.All(r => r.Ok))
            {
                Ec.EndTemporary("", IsCurveSetting);
                watch.FanModeApplied(Ec.TryGet("fanMode"));
            }
        }
        if (results.All(r => r.Ok)) fansOwed = 0;
        else if (!retry) fansOwed = FansOwedTicks;
        return results;
    }

    /// <summary>Failsafe tick with nothing holding the fans: every 30 s, what couldn't be put back earlier.</summary>
    private void RetryFansBack()
    {
        if (fansOwed == 0 || Ec.Testing || --fansOwed % 6 != 0 || PutFansBack(retry: true).Any(r => !r.Ok)) return;
        Status = FansBackText;
        RefreshCache();
    }

    private const string FansBackText = "Your fan settings are back.";
    private const string FansNotBackText = "Some fan settings couldn't be put back yet; Wyvern keeps trying.";

    /// <summary>UI thread.</summary>
    /// <param name="wokeUp">Sleep can drop everything: apply the profile whatever the readings say.</param>
    private void StartLookingAgain(bool wokeUp)
    {
        if (quitting) return;
        if (wokeUp) applyWanted = lightWanted = true;
        chargeWanted |= wokeUp || !ChargeThroughMsi;
        lookingAgain = true;
        lookStep = 0;
        reapplyTimer.Stop();
        reapplyTimer.Interval = SettingsWatch.LookAgainSeconds[0] * 1000;
        reapplyTimer.Start();
    }

    private bool ChargeThroughMsi => Ec.Profile?.Settings.GetValueOrDefault("chargeLimit")?.Route == Route.Bridge;

    private void LookAgain()
    {
        reapplyTimer.Stop();
        var last = ++lookStep >= SettingsWatch.LookAgainSeconds.Count;
        hw.Enqueue(() => LookAgainNow(last));
        if (last) return;
        reapplyTimer.Interval = SettingsWatch.LookAgainSeconds[lookStep] * 1000;
        reapplyTimer.Start();
    }

    /// <summary>Hardware queue: once the laptop answers, puts the profile and charge limit back in force if needed.</summary>
    private void LookAgainNow(bool last)
    {
        try
        {
            if (quitting || verify is not null || Ec.Testing || Ec.ReadOnlyMode) return;
            var (level, fanMode, held) = ReadWatched();
            if (level is null && !last) return; // not awake yet
            if (chargeWanted)
            {
                chargeWanted = false;
                ReapplyChargeLimit();
            }
            if (applied is null || !(applyWanted || watch.NeedsApplying(level, held ? null : fanMode))) return;
            applyWanted = false;
            log.Append("setting the profile again after waking up or a charger change");
            ApplyAgain();
        }
        finally
        {
            if (last) lookingAgain = applyWanted = false;
            if (lightWanted) QueueKeyboardLight(); // after everything that matters
            if (last) lightWanted = false;
        }
    }

    private void ApplyAgain() => Post(() =>
    {
        if (Store.ActiveId is not { } id) return;
        if (checkRunning) applyAfterCheck = id; else ApplyProfile(id, again: true);
    });

    private (int? Level, int? FanMode, bool Held) ReadWatched()
    {
        lock (failsafeLock) return (Ec.TryGet("shiftMode"), Ec.TryGet("fanMode"), coolingHold.Active);
    }

    /// <summary>Hardware queue, every 30 s: two reads, unless something needs doing.</summary>
    private void WatchTick()
    {
        try
        {
            var asleep = DateTime.UtcNow - lastWatchUtc > TimeSpan.FromMinutes(3);
            lastWatchUtc = DateTime.UtcNow;
            if (quitting || verify is not null || Ec.Testing) return;
            PutBackLeftovers();
            if (lookingAgain) return;
            if (asleep) { Post(() => StartLookingAgain(wokeUp: true)); return; } // Windows doesn't always announce a wake-up
            if (Ec.ReadOnlyMode || applied is null || Busy) return;
            var (level, fanMode, held) = ReadWatched();
            if (held) return;
            var levels = Ec.Profile!.Settings.GetValueOrDefault("shiftMode")?.Values;
            string? app = null;
            var advice = watch.Check(level, fanMode, v => levels?.Values.Contains(v) == true,
                () => (app = MsiServices.RunningApp(MsiServices.Installed(serviceControl, MsiServices.Known), Settings.UseMsiService)) is not null, DateTime.UtcNow);
            if (advice == WatchAdvice.Fine) return;
            log.Append($"watch: level {level:X2}, fan mode {fanMode:X2}: {advice}{(app is null ? "" : ", " + app + " is running")}");
            switch (advice)
            {
                case WatchAdvice.Reapply:
                    ApplyAgain();
                    break;
                case WatchAdvice.LevelChosen:
                    Status = "The performance level was changed on the laptop itself; Wyvern leaves it. Pick a profile to set it again.";
                    Notify();
                    break;
                case WatchAdvice.GiveUp:
                    app ??= MsiServices.RunningApp(MsiServices.Installed(serviceControl, MsiServices.Known), Settings.UseMsiService);
                    Status = $"{app ?? "Another app"} is changing this laptop's level or fans, so Wyvern stopped setting them back. " +
                             (app is null ? "Pick the profile again to retry." : $"Close {app}, then pick the profile again.");
                    Notify();
                    if (app is null || gaveUpTold) break;
                    gaveUpTold = true;
                    Post(() =>
                    {
                        tray.ShowBalloonTip(8000, "Wyvern Center", Status, ToolTipIcon.Info);
                    });
                    break;
            }
        }
        catch (Exception ex)
        {
            LogOnce("watch: " + ex.Message);
        }
    }
}
