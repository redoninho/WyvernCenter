using WyvernCenter.Core.Features;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Verify;

namespace WyvernCenter;

/// <summary>
/// The first-start calibration, and what both it and "Check my laptop" need from the app: one at a time, and anything
/// the user does meanwhile (or the laptop going to sleep) ends it with everything put back.
/// </summary>
public sealed partial class AppController
{
    private CalibrateForm? calibrateForm;
    /// <summary>UI thread: a check or the calibration has a test session open.</summary>
    private bool checkRunning;
    /// <summary>UI thread: counts the checks started; the last one is the current one.</summary>
    private int checkRun;
    /// <summary>Hardware thread: the check that opened the test session.</summary>
    private int sessionRun;
    private CancellationTokenSource? calibrationStop;
    /// <summary>Hardware thread: the settings the last session couldn't put back.</summary>
    private IReadOnlyList<string> checkNotBack = Array.Empty<string>();
    /// <summary>A profile the charger or battery asked for while a check was running.</summary>
    private string? applyAfterCheck;

    /// <summary>The running check was ended from outside; the text says why. Everything is being put back.</summary>
    public event Action<string>? CheckStopped;

    // ---- Calibration ------------------------------------------------------------------------------

    /// <summary>The main window opened: a new laptop is calibrated right away, visibly (CalibrationPolicy decides).</summary>
    private void OfferCalibration()
    {
        if (Offer(null) != CalibrationOffer.RunNow) return;
        hw.Enqueue(() =>
        {
            var temp = Ec.TryGet("cpuTemp");
            Post(() =>
            {
                if (Offer(temp) == CalibrationOffer.RunNow && main is { IsDisposed: false, Visible: true }) ShowCalibration();
            });
        });
    }

    private CalibrationOffer Offer(int? cpuTemp) => CalibrationPolicy.Decide(!Ec.ReadOnlyMode, FirmwareId, Settings.Calibration,
        Settings.CalibrationStartedOn, Settings.CalibrationHiddenOn, Store.ActiveId is not null, cpuTemp);

    /// <summary>The main window's line about calibrating; null when there's nothing to say.</summary>
    public string? CalibrationLine => Offer(Calibration.TooHotC) switch // the line only: starting is OfferCalibration's
    {
        CalibrationOffer.Line => "Calibrate my laptop  ·  a minute at most",
        CalibrationOffer.LineAfterUpdate => "Your laptop's firmware was updated. Calibrate again  ·  a minute at most",
        _ => null,
    };

    public void HideCalibrationLine()
    {
        Settings.CalibrationHiddenOn = FirmwareId;
        Settings.Save();
        Post(RebuildMain); // after the click on the window's own button is over
    }

    public void ShowCalibration()
    {
        if (Ec.ReadOnlyMode) return;
        if (verifyForm is { IsDisposed: false }) // one check at a time
        {
            if (checkRunning) { verifyForm.Activate(); return; }
            verifyForm.Close();
        }
        if (calibrateForm is null || calibrateForm.IsDisposed)
        {
            calibrateForm = new CalibrateForm(this);
            calibrateForm.FormClosed += (_, _) => RebuildMain(); // the line goes, and controls that aren't here
        }
        Present(calibrateForm);
    }

    /// <summary>Runs the calibration. All callbacks come on the UI thread; <paramref name="done"/> always comes, unless the app quits.</summary>
    public void RunCalibration(Action<IReadOnlyList<CalibrationLine>> changed, Action<CalibrationResult, IReadOnlyList<string>> done)
    {
        // Saved first: if the laptop goes down during the run, it isn't started by itself again.
        Settings.CalibrationStartedOn = FirmwareId;
        Settings.Save();
        var stop = calibrationStop = new CancellationTokenSource();
        var run = 0;
        run = VerifyBegin(async _ =>
        {
            if (verify is not { } session) // ended before it began
            {
                done(new CalibrationResult(Array.Empty<CalibrationLine>(), false, null), Array.Empty<string>());
                return;
            }
            var calibration = new Calibration(session, Ec, CustomFanModes(), job => hw.Enqueue(job));
            calibration.Changed += () => changed(calibration.Lines);
            var result = await calibration.Run(stop.Token);
            if (quitting) return;
            if (result.Finished)
            {
                Settings.Calibration = new CalibrationRecord { Firmware = FirmwareId, NotAvailable = result.NotAvailable.ToList() };
                Settings.Save();
                if (result.Fan is { } fan)
                {
                    log.Append($"calibration: at level 0x{fan.Level:X2} the fan followed " + (fan.Mode is int m ? $"mode 0x{m:X2}" : "no custom curve"));
                    FanCalibrated(fan.Level, FanControl.Running(Ec.Profile, fan.Mode));
                }
            }
            VerifyEnd(run, result.ForReport(), result.Finished ? CheckKind.Calibration : CheckKind.StoppedEarly, notBack => done(result, notBack));
        });
    }

    public void StopCalibration() => calibrationStop?.Cancel();

    /// <summary>The custom-curve modes this laptop's profile knows, its usual one first.</summary>
    private IReadOnlyList<int> CustomFanModes() =>
        new[] { FanUse.Custom, FanUse.Alternative }.Select(u => FanControl.ModeValue(Ec.Profile, u)).OfType<int>().ToList();

    /// <summary>The calibration found that this laptop doesn't have the setting (until a new calibration says otherwise).</summary>
    public bool NotOnThisLaptop(string setting) => Settings.Calibration is { } c && c.Firmware == FirmwareId && c.NotAvailable.Contains(setting);

    // ---- One check at a time, and never against the user ------------------------------------------------

    /// <summary>Ends a running check or calibration now; whatever is queued next finds everything put back.</summary>
    private void StopCheck(string why)
    {
        if (!checkRunning) return;
        checkRunning = false;
        applyAfterCheck = null; // what the user does now counts, not what the charger asked for before
        calibrationStop?.Cancel();
        VerifyLoad(false);
        var run = checkRun;
        hw.Enqueue(() => EndVerifyNow(run, null));
        CheckStopped?.Invoke(why);
    }

    /// <summary>The charger or battery picks a profile: at once, or when the running check is done.</summary>
    private void ApplyAfterCheck(string id)
    {
        if (checkRunning) applyAfterCheck = id; else ApplyProfile(id);
    }

    /// <summary>Going to sleep during a check: values go back first (Windows allows about two seconds), then it ends.</summary>
    private void SuspendCheck()
    {
        if (!checkRunning) return;
        calibrationStop?.Cancel(); // now, not when the message below arrives: nothing new may start
        VerifyLoad(false);
        hw.Enqueue(() => { PutCpuLimitBack(); verify?.PutBack(); });
        Post(() => StopCheck("the laptop went to sleep"));
        hw.WaitIdle(TimeSpan.FromSeconds(4));
    }

    // ---- What the check found, and the off switch -----------------------------------------------------

    /// <summary>The owner's answer about the keyboard light: No hides its buttons, until a later check says Yes.</summary>
    public void SetKeyboardLightWorks(bool works)
    {
        Settings.KeyboardLightDeadOn = works ? null : FirmwareId;
        if (works) Settings.Calibration?.NotAvailable.Remove("kbdBacklight");
        Settings.Save();
        RefreshCache();
    }

    /// <summary>Settings → Allow changes: saved, then Wyvern restarts by itself so it takes effect.</summary>
    /// <returns>Null when Wyvern is restarting; otherwise what went wrong.</returns>
    public string? SetChangesAllowed(bool on)
    {
        // Switching off: put the originals back now, while that's still allowed (the restart waits for it).
        if (!on && !Ec.ReadOnlyMode && (Ec.CanRestore || CanRestore)) RestoreOriginals(); // also when only Windows' own settings were changed
        var before = Settings.ChangesOff;
        Settings.ChangesOff = !on;
        Settings.Save();
        if (AppSettings.SaveError is { } error)
        {
            Settings.ChangesOff = before;
            return "Couldn't save the setting: " + error;
        }
        log.Append("changes switched " + (on ? "on" : "off") + "; restarting");
        return Restart() ? null : "Saved. To apply it: tray icon → Quit, then start Wyvern Center again.";
    }
}
