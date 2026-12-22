using WyvernCenter.Core.Profile;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>App settings that aren't about the laptop: UI scale, hotkeys, the in-game overlay, start with Windows.</summary>
public sealed class SettingsForm : ScrollForm
{
    private static readonly int[] Scales = { 70, 75, 80, 85, 90, 100, 110, 125 };
    private static readonly string[] Corners = { "Top left", "Top right", "Bottom left", "Bottom right" };

    private readonly AppController app;
    private readonly Label lblHotkey, lblHotkeyStatus;
    private readonly RButton btnHotkey;
    private readonly CheckBox chkStartup, chkOverlay;
    private readonly Label lblReport;
    private readonly CheckBox chkUpdates;
    private readonly RButton btnUpdate;
    private readonly Label lblUpdateVersion, lblUpdateStatus;
    private readonly Label lblOverlayHotkey, lblOverlayStatus, lblOpacity;
    private readonly RButton btnOverlayHotkey;
    private bool capturing, captureOverlay, syncing;
    // The last capture result per hotkey, redrawn by Sync so a refusal message stays visible.
    private (string Text, Color Color)? profileMessage, overlayMessage;

    public SettingsForm(AppController app)
    {
        this.app = app;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Theme.FormBack;
        ForeColor = Theme.ForeMain;
        Font = Theme.UiFont(10.5f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Text = "Settings";
        Icon = app.AppIcon;

        var L = new UiLayout(this, 400);
        L.Space(12);

        L.Header(Glyphs.Screen, "UI scale", "Makes every Wyvern Center window bigger or smaller.");
        var ddScale = L.Add(new RDropdown { Prefix = "UI scale: " }, 32);
        ddScale.Items.AddRange(Scales.Select(s => $"{s}%"));
        var current = Array.IndexOf(Scales, app.Settings.UiScale);
        ddScale.SetSilently(current >= 0 ? current : Array.IndexOf(Scales, 100));
        // Changing the scale rebuilds this window too: do it after the dropdown's click has finished.
        ddScale.SelectedIndexChanged += (_, _) => { var v = Scales[ddScale.SelectedIndex]; app.Post(() => app.SetUiScale(v)); };
        L.Space(4);

        (_, lblHotkey, _) = L.Header(Glyphs.Keyboard, "Profile hotkey",
            "Switches to the next profile ticked \"In hotkey cycle\" in Edit profiles. A popup shows which one.");
        lblHotkey.ForeColor = Theme.ForeMain;
        btnHotkey = L.Add(new RButton { Text = "Change…", BorderColor = Theme.Accent }, 32);
        btnHotkey.Click += (_, _) => StartCapture(overlay: false);
        lblHotkeyStatus = L.Text("", Theme.ForeDim, 8.75f, 34);
        lblHotkeyStatus.UseMnemonic = false;
        L.Space(4);

        (_, lblOverlayHotkey, _) = L.Header(Glyphs.Layers, "In-game overlay",
            "FPS (with 1% low and frame time) and a graph of the last minute, CPU, GPU, power draw and system readings, in a corner of the screen. " +
            "Clicks pass through it. It shows over windowed and borderless games; true exclusive fullscreen hides it, so set the game to borderless. " +
            "FPS works for DirectX 9–12 games.");
        lblOverlayHotkey.ForeColor = Theme.ForeMain;
        chkOverlay = L.Add(new RCheckBox { Text = "Show overlay", ForeColor = Theme.ForeMain }, 26);
        chkOverlay.CheckedChanged += (_, _) => { if (!syncing) app.ShowOverlay(chkOverlay.Checked); };
        lblOpacity = L.Text("", Theme.ForeMain, 9f, 20);
        var sliderOpacity = L.Slider(0, 90, Theme.Accent, 5);
        sliderOpacity.SetSilently(app.Settings.OverlayOpacity);
        ShowOpacity(app.Settings.OverlayOpacity);
        sliderOpacity.ValueChanged += (_, _) =>
        {
            ShowOpacity(sliderOpacity.Value);
            app.Settings.OverlayOpacity = sliderOpacity.Value;
            app.OverlaySettingsChanged();
        };
        var ddCorner = L.Add(new RDropdown { Prefix = "Corner: " }, 30);
        ddCorner.Items.AddRange(Corners);
        ddCorner.SetSilently(Math.Clamp(app.Settings.OverlayCorner, 0, 3));
        ddCorner.SelectedIndexChanged += (_, _) => { app.Settings.OverlayCorner = ddCorner.SelectedIndex; app.OverlaySettingsChanged(); };
        // Which lines it shows: two rows of three.
        var lines = new (string Name, Func<bool> Get, Action<bool> Set)[]
        {
            ("FPS", () => app.Settings.OverlayFps, v => app.Settings.OverlayFps = v),
            ("FPS graph", () => app.Settings.OverlayGraph, v => app.Settings.OverlayGraph = v),
            ("CPU", () => app.Settings.OverlayCpu, v => app.Settings.OverlayCpu = v),
            ("GPU", () => app.Settings.OverlayGpu, v => app.Settings.OverlayGpu = v),
            ("Power", () => app.Settings.OverlayPower, v => app.Settings.OverlayPower = v),
            ("System", () => app.Settings.OverlaySys, v => app.Settings.OverlaySys = v),
        };
        for (var row = 0; row < 2; row++)
        {
            var first = row * 3;
            L.Row(3, 24, i =>
            {
                var line = lines[first + i];
                var c = new RCheckBox { Text = line.Name, ForeColor = Theme.ForeMain, Checked = line.Get() };
                c.CheckedChanged += (_, _) => { line.Set(c.Checked); app.OverlaySettingsChanged(); };
                return c;
            });
        }
        btnOverlayHotkey = L.Add(new RButton { Text = "Change hotkey…", BorderColor = Theme.Accent }, 30);
        btnOverlayHotkey.Click += (_, _) => StartCapture(overlay: true);
        lblOverlayStatus = L.Text("", Theme.ForeDim, 8.75f, 22);
        lblOverlayStatus.UseMnemonic = false;
        L.Space(4);

        L.Header(Glyphs.Power, "Startup");
        chkStartup = L.Add(new RCheckBox { Text = "Run Wyvern Center when Windows starts", ForeColor = Theme.ForeMain, Checked = StartupTask.IsEnabled() }, 28);
        chkStartup.CheckedChanged += (_, _) =>
        {
            if (syncing) return;
            var error = StartupTask.Set(chkStartup.Checked);
            if (error is null) return;
            syncing = true; // revert without re-entering this handler
            chkStartup.Checked = !chkStartup.Checked;
            syncing = false;
            MessageBox.Show(this, error, "Run on startup", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        L.Space(4);

        (_, lblUpdateVersion, _) = L.Header(Glyphs.Refresh, "Updates",
            "Wyvern Center asks GitHub for the newest release when it starts and once a day after that. Only its version number " +
            "is sent. When a new version is out, a window offers it. Nothing installs on its own: you click Update. The download comes from the project's GitHub releases and " +
            "is used only if it matches the release's SHA-256 checksums; it then replaces the copy in Program Files and restarts.");
        lblUpdateVersion.Text = "v" + AppController.Version;
        chkUpdates = L.Add(new RCheckBox
        {
            Text = "Check for updates automatically",
            ForeColor = Theme.ForeMain,
            Checked = app.Settings.CheckForUpdates,
            Enabled = CanUpdate,
        }, 28);
        chkUpdates.CheckedChanged += (_, _) => { if (!syncing) app.SetCheckForUpdates(chkUpdates.Checked); };
        btnUpdate = L.Add(new RButton { BorderColor = Theme.Accent }, 30);
        btnUpdate.Click += (_, _) =>
        {
            if (app.UpdateAvailable is not null) app.InstallUpdate();
            else _ = app.CheckForUpdate(manual: true);
        };
        lblUpdateStatus = L.Text("", Theme.ForeDim, 8.75f, 48);
        lblUpdateStatus.UseMnemonic = false;
        L.Space(4);

        // ---- This laptop: support level, the off switch, the checks, and a report for adding the model ----------------
        var (_, lblSupport, _) = L.Header(Glyphs.Shield, "This laptop", app.Support switch
        {
            ModelSupport.Supported => "Supported: this exact firmware has a checked profile.",
            ModelSupport.SameBoard => "This model is known, but nobody has confirmed this firmware version yet. Everything works as on the known one, and " +
                "each value is checked before it's changed.",
            ModelSupport.Generic => "Nobody has confirmed this exact model yet. Wyvern still controls what the laptop has (performance level, fan curves, " +
                "Max Cooling, keyboard light, charge limit) and checks each value before it's changed. Sending a report gets it confirmed.",
            _ => "No MSI controls found: Wyvern Center can only show readings here.",
        });
        lblSupport.Text = app.Support switch
        {
            ModelSupport.Supported => "Supported",
            ModelSupport.SameBoard or ModelSupport.Generic when !app.FirmwareWritable => "Readings only",
            ModelSupport.SameBoard => "New firmware version",
            ModelSupport.Generic => "Not confirmed yet",
            _ => "Not supported",
        };
        lblSupport.ForeColor = app.Support == ModelSupport.Supported ? Theme.ForeDim : Theme.Warn;
        L.Text($"{app.ModelName} · EC firmware {(app.FirmwareId == "" ? "unknown" : app.FirmwareId)}", Theme.ForeMain, 8.75f, 22).UseMnemonic = false;
        if (app.Support != ModelSupport.None)
        {
            var on = app.WhyReadOnly is null;
            var canSwitch = on || app.Settings.ChangesOff && app.IsAdmin && SecureStorage.Ready && app.FirmwareWritable;
            var chkChanges = L.Add(new RCheckBox { Text = "Allow changes on this laptop", ForeColor = Theme.ForeMain, Checked = on, Enabled = canSwitch }, 28);
            L.Tips.SetToolTip(chkChanges, TextWrap.Lines("Off: your laptop's original settings come back and Wyvern Center only shows readings. Wyvern restarts itself either way."));
            if (!canSwitch) L.Text(app.WhyReadOnly ?? "", Theme.Warn, 8.75f, 50).UseMnemonic = false;
            chkChanges.CheckedChanged += (_, _) =>
            {
                if (syncing) return;
                var allow = chkChanges.Checked;
                if (!allow && MessageBox.Show(this, "Wyvern Center will put this laptop's original settings back, restart, and then only show readings.\n\nSwitch changes off?",
                        "Allow changes", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes
                    || app.SetChangesAllowed(allow) is { } problem && Failed(problem))
                {
                    syncing = true;
                    chkChanges.Checked = !allow;
                    syncing = false;
                }
            };
            bool Failed(string problem)
            {
                MessageBox.Show(this, problem, "Allow changes", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return problem.StartsWith("Couldn't", StringComparison.Ordinal); // saved but not restarted: the tick stays
            }
        }
        if (app.MsiServiceSwitchShown)
        {
            var chkMsi = L.Add(new RCheckBox
            {
                Text = "Use MSI's Dragon Center service (battery charge limit)",
                ForeColor = Theme.ForeMain,
                Checked = app.Settings.UseMsiService,
                Enabled = SecureStorage.Ready,
            }, 28);
            L.Tips.SetToolTip(chkMsi, TextWrap.Lines(
                "This laptop's firmware doesn't expose the battery charge limit, so Wyvern sets it through MSI's own Dragon Center " +
                "service (MSI Foundation Service), the way Dragon Center does. Wyvern starts the service only for the change and " +
                "stops it again about 10 seconds later; if you had it Disabled, it goes back to Disabled. Note: while it runs, " +
                "that MSI service has a known security hole (CVE-2026-37452/-37453), so it's kept off the rest of the time." +
                (app.MsiServiceInstalled ? "" : "\n\nMSI Foundation Service isn't installed: install Dragon Center for this model first.")));
            chkMsi.CheckedChanged += (_, _) => { if (!syncing) app.SetUseMsiService(chkMsi.Checked); };
        }
        var checks = L.Row(2, 30, i => new RButton { BorderColor = Theme.Accent });
        checks[0].Text = "Calibrate…";
        checks[0].Enabled = !app.Ec.ReadOnlyMode;
        L.Tips.SetToolTip(checks[0], TextWrap.Lines("Tries each setting for a moment, puts it back, and shows what works on this laptop. No questions, a minute at most; the fans get loud for a few seconds."));
        checks[0].Click += (_, _) => app.ShowCalibration();
        checks[1].Text = "Check my laptop…";
        checks[1].Enabled = app.CanVerify;
        L.Tips.SetToolTip(checks[1], TextWrap.Lines(app.CanVerify
            ? "Optional, a few minutes: the full check, with the performance level measured under load. It helps us support your model better; the results go into the support report."
            : "Needs Wyvern Center running as administrator on an MSI laptop."));
        checks[1].Click += (_, _) => app.ShowVerify();
        var btnReport = L.Add(new RButton { Text = "Send support report…", BorderColor = Theme.Accent }, 30);
        L.Tips.SetToolTip(btnReport, TextWrap.Lines($"Creates this laptop's support report (model, firmware version, firmware readings; no personal data) and shows every " +
            $"way to send it: your email app, any webmail, GitHub, or just the files. It goes to {WyvernCenter.Core.Verify.VerifyPlan.ReportEmail}. Nothing is sent by Wyvern itself."));
        lblReport = L.Text($"Goes to {WyvernCenter.Core.Verify.VerifyPlan.ReportEmail}. {ReportDialog.ReplyPromise}", Theme.ForeDim, 8.25f, 34);
        lblReport.UseMnemonic = false;
        var reportHint = lblReport.Text;
        btnReport.Click += (_, _) => ReportDialog.Show(app, this, (text, failed) =>
        {
            if (IsDisposed) return;
            btnReport.Enabled = text is null || failed;
            lblReport.ForeColor = failed ? Theme.Warn : Theme.ForeDim;
            lblReport.Text = text ?? reportHint;
        });
        L.Space(8);

        ClientSize = new Size(L.Width, L.Y);
        ResumeLayout(false);
        app.StateChanged += Sync;
        // Clicking away while recording would otherwise leave the hotkey switched off.
        Deactivate += (_, _) => { if (capturing) { EndCapture(); SayTarget("Unchanged.", Theme.ForeDim); } };
        Sync();
    }

    private void ShowOpacity(int pct) => lblOpacity.Text = pct == 0 ? "Background: none (text only)" : $"Background: {pct}% opaque";

    private void Sync()
    {
        if (IsDisposed || capturing) return;
        syncing = true;
        chkOverlay.Checked = app.OverlayShown;
        syncing = false;
        SyncUpdate();
        lblOverlayHotkey.Text = app.OverlayHotkeyText;
        if (app.OverlayHotkeyError is { } overlayError) ShowOverlayStatus(overlayError, Theme.Warn);
        else if (overlayMessage is null && app.HotkeyNote(overlay: true) is { } overlayNote) ShowOverlayStatus(overlayNote.Text, overlayNote.Warn ? Theme.Warn : Theme.InUse);
        else ShowOverlayStatus(overlayMessage?.Text ?? "", overlayMessage?.Color ?? Theme.ForeDim);
        lblHotkey.Text = app.HotkeyText;
        if (app.HotkeyError is { } error) ShowProfileStatus(error, Theme.Warn);
        else if (profileMessage is { } m) ShowProfileStatus(m.Text, m.Color);
        else if (app.HotkeyNote(overlay: false) is { } note) ShowProfileStatus(note.Text, note.Warn ? Theme.Warn : Theme.InUse);
        else if (app.Store.NextInCycle(null) is null) ShowProfileStatus("No profiles are in the hotkey cycle: tick \"In hotkey cycle\" in Edit profiles.", Theme.Warn);
        else ShowProfileStatus("Cycles: " + string.Join(" → ", app.Store.Profiles.Where(p => p.IsInCycle).Select(p => p.Name)), Theme.ForeDim);
    }

    private void SyncUpdate()
    {
        var update = app.UpdateAvailable;
        btnUpdate.Text = update is not null ? $"Update to {update.Version.ToString(3)} and restart" : "Check now";
        btnUpdate.Enabled = CanUpdate && !app.UpdateBusy;
        lblUpdateVersion.ForeColor = update is not null ? Theme.InUse : Theme.ForeDim;
        string text;
        if (!CanUpdate)
            text = !app.IsAdmin || !SecureStorage.Ready ? "Updates need Wyvern Center running as administrator."
                : "Development build: updates only work in a published build (publish.ps1).";
        else if (app.UpdateStatus != "")
            text = app.UpdateStatus;
        else
            text = app.Settings.LastUpdateCheck is { } last ? $"Last checked {last:d MMM, HH:mm}." : "Not checked yet.";
        if (update is not null && !app.UpdateBusy && !SecureStorage.RunningInstalled)
            text += " It installs into Program Files; start it from there next time (or tick Run when Windows starts).";
        lblUpdateStatus.Text = text;
        lblUpdateStatus.ForeColor = app.UpdateStatusIsError ? Theme.Warn : update is not null ? Theme.ForeMain : Theme.ForeDim;
    }

    /// <summary>Updates possible here (the demo's website pictures show them as a published build does).</summary>
    private bool CanUpdate =>
#if DEBUG
        Demo.Site ||
#endif
        app.CanUpdate;

    private RButton CaptureButton => captureOverlay ? btnOverlayHotkey : btnHotkey;

    private void StartCapture(bool overlay)
    {
        if (capturing) EndCapture();
        captureOverlay = overlay;
        capturing = true;
        app.PauseHotkey(true); // otherwise pressing the current combination would trigger it instead
        CaptureButton.Text = "Press the new keys… (Esc cancels)";
        CaptureButton.Activated = true;
        SayTarget("Hold Ctrl and/or Alt, then press a key.", Theme.ForeDim);
    }

    private void EndCapture()
    {
        capturing = false;
        app.PauseHotkey(false);
        btnHotkey.Text = "Change…";
        btnOverlayHotkey.Text = "Change hotkey…";
        btnHotkey.Activated = btnOverlayHotkey.Activated = false;
        Sync();
    }

    private void SayTarget(string text, Color color)
    {
        if (captureOverlay) SayOverlay(text, color);
        else Say(text, color);
    }

    private void SayOverlay(string text, Color color)
    {
        overlayMessage = (text, color);
        ShowOverlayStatus(text, color);
    }

    private void ShowOverlayStatus(string text, Color color)
    {
        lblOverlayStatus.Text = text;
        lblOverlayStatus.ForeColor = color;
    }

    private void ShowProfileStatus(string text, Color color)
    {
        lblHotkeyStatus.Text = text;
        lblHotkeyStatus.ForeColor = color;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!capturing) return base.ProcessCmdKey(ref msg, keyData);
        var key = keyData & Keys.KeyCode;
        if (key == Keys.Escape)
        {
            EndCapture();
            SayTarget("Unchanged.", Theme.ForeDim);
            return true;
        }
        if (key is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin) return true; // wait for the real key
        uint mods = 0;
        if (keyData.HasFlag(Keys.Control)) mods |= HotkeyWindow.ModControl;
        if (keyData.HasFlag(Keys.Alt)) mods |= HotkeyWindow.ModAlt;
        if (keyData.HasFlag(Keys.Shift)) mods |= HotkeyWindow.ModShift;
        capturing = false;
        var overlay = captureOverlay;
        var error = app.SetHotkey(overlay, mods, (int)key);
        EndCapture();
        if (error is null && app.HotkeyNote(overlay) is { Warn: true } note) SayTarget(note.Text, Theme.Warn);
        else if (error is null) SayTarget("Saved: " + (overlay ? app.OverlayHotkeyText : app.HotkeyText), Theme.ForeMain);
        else SayTarget(error, Theme.Warn);
        return true;
    }

    private void Say(string text, Color color)
    {
        profileMessage = (text, color);
        ShowProfileStatus(text, color);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (capturing) EndCapture();
        app.HotkeyNoteSeen();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) app.StateChanged -= Sync;
        base.Dispose(disposing);
    }
}
