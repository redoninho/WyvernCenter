using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.UI;

namespace WyvernCenter;

public sealed class MainForm : Form
{
    private static readonly int[] ChargePresets = { 60, 80, 100 };
    private static readonly string[] BacklightNames = { "Off", "Low", "Mid", "High" };

    private readonly AppController app;
    private readonly Dictionary<string, RButton> profileButtons = new();
    private readonly string[] profileIds;
    private readonly Label lblProfile, lblProfileRight, lblCardCpu, lblCooling, lblCoolingRight, lblBattery, lblBatteryRight;
    private readonly Label lblChargeOffIcon, lblChargeOff;
    /// <summary>Height of the "why the charge limit is off" line; the window closes up that gap while it's hidden.</summary>
    private readonly int chargeNoticeHeight;
    private bool chargeNoticeShown = true;
    private readonly Label lblScreen, lblKeyboard, lblStatus;
    private readonly RButton btnCoolerBoost, btnEdit, btnOverlay;
    private readonly RButton? btnNew;
    private bool viewing;
    private readonly List<RButton> chargeButtons, backlightButtons, refreshButtons;
    private readonly RSlider sliderCharge;
    private readonly Label lblHotkeyHint, lblAuto;
    private readonly RButton btnAuto, btnAutoChoices;
    private readonly Label lblMsiApps;
    private readonly Label lblVersion;
    private readonly ToolTip tips = new() { InitialDelay = 300 };
    private readonly System.Windows.Forms.Timer chargeDebounce = new() { Interval = 450 };
    private RButton? btnRestore;
    private bool syncing;

    public static string GlyphFor(Profile p) => p.Id switch
    {
        Presets.Battery => Glyphs.Battery,
        Presets.Quiet => Glyphs.Moon,
        Presets.Balanced => Glyphs.Power,
        Presets.Performance => Glyphs.Bolt,
        Presets.Extreme => Glyphs.Star,
        _ => Glyphs.Brush,
    };

    public MainForm(AppController app)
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
        StartPosition = FormStartPosition.Manual;
        Text = "Wyvern Center — " + app.ModelName;
        Icon = app.AppIcon;

        var L = new UiLayout(this, 560);
        KeyPreview = true;
        L.Space(12);
        if (app.NeedsSetUp)
        {
            // Without a profile nothing below can be changed: the first thing in the window says so, and fixes it.
            var (_, setUpTitle) = L.Notice(Glyphs.Shield, "Set-up needed", Theme.Warn, 24);
            setUpTitle.Font = Theme.UiFont(11f, FontStyle.Bold);
            var why = L.Text("Wyvern Center hasn't been checked on this exact laptop yet, so for now it only shows readings. " +
                             "A short guided set-up checks what works here and switches control on.", Theme.ForeMain, 9f, 40);
            why.UseMnemonic = false;
            var setUp = L.Add(new RButton { Text = "Set up this laptop  ·  a few minutes", BorderColor = Theme.Accent, Activated = true }, 40);
            setUp.Click += (_, _) => app.ShowVerify();
            L.Space(6);
        }

        // ---- Profiles: one tile per profile, then Edit profiles ------------------------------------------
        (lblProfile, lblProfileRight) = L.Header(Glyphs.Gear, "Profile");
        lblProfileRight.ForeColor = Theme.ForeDim;
        var profiles = app.Store.Profiles;
        profileIds = profiles.Select(p => p.Id).ToArray();
        // Tiles: every profile, "+ New" while there's room for one of your own, then Edit profiles (two rows at most).
        var canAdd = app.Store.CanAddOwn;
        var tiles = profiles.Count + (canAdd ? 1 : 0) + 1;
        RButton? edit = null, add = null;
        for (var start = 0; start < tiles; start += 4)
        {
            var first = start;
            L.Row(4, 60, i =>
            {
                var index = first + i;
                if (canAdd && index == profiles.Count)
                {
                    add = new RButton { Text = "new profile", Glyph = Glyphs.Add, Hint = "n", Secondary = true, Font = Theme.UiFont(9.25f), BorderColor = Theme.Accent };
                    add.Click += (_, _) => app.AddProfileFromMain();
                    tips.SetToolTip(add, TextWrap.Lines($"Make a profile of your own (a copy of the one in use), up to {Presets.MaxOwnProfiles}"));
                    return add;
                }
                if (index == profiles.Count + (canAdd ? 1 : 0))
                {
                    edit = new RButton { Text = "edit profiles", Glyph = Glyphs.Gear, Hint = "e", Secondary = true, Font = Theme.UiFont(9.25f), BorderColor = Theme.Accent };
                    edit.Click += (_, _) => app.ShowProfiles();
                    tips.SetToolTip(edit, TextWrap.Lines("Change what each profile does: CPU, GPU and fan curves"));
                    return edit;
                }
                if (index >= tiles) return new RButton { Visible = false };
                var p = profiles[index];
                var id = p.Id;
                var b = new RButton { Text = p.Name, Glyph = GlyphFor(p), Hint = index < 9 ? (index + 1).ToString() : null, Font = Theme.UiFont(9.25f), BorderColor = AppController.ProfileColor(p), GlyphColor = AppController.ProfileColor(p) };
                b.Click += (_, _) => app.UseProfile(id);
                profileButtons[id] = b;
                return b;
            });
        }
        btnEdit = edit!;
        btnNew = add;

        // What the profile in use does (CPU and GPU caps). Live CPU readings are in the Monitor window.
        lblCardCpu = L.Text("", Theme.ForeDim, 9.5f, 22);
        lblCardCpu.UseMnemonic = false;
        lblCardCpu.AutoEllipsis = true;
        // On a laptop without a profile this line is the way in to setting it up.
        lblCardCpu.Click += (_, _) => { if (app.NeedsSetUp) app.ShowVerify(); };
        L.Space(4);

        // ---- Cooling ---------------------------------------------------------------------------------
        (lblCooling, lblCoolingRight) = L.Header(Glyphs.Thermometer, "Monitor");
        lblCoolingRight.ForeColor = Theme.ForeDim;
        var coolRow = L.Row(2, 36, i => new RButton { BorderColor = Theme.Accent });
        // Max Cooling is not on the main window any more (Edit profiles → Max fans still has it); the button object
        // stays so the rest of the window's code is unchanged, but it's never shown.
        btnCoolerBoost = new RButton();
        btnCoolerBoost.Text = "Max Cooling";
        btnCoolerBoost.Click += (_, _) => app.SetMaxCooling(!app.MaxCoolingOn);
        var btnMonitor = coolRow[0];
        btnMonitor.Text = "Live graphs";
        btnMonitor.Hint = "m";
        btnMonitor.Glyph = Glyphs.Screen;
        btnMonitor.Glyph = Glyphs.Screen;
        btnMonitor.Click += (_, _) => app.ShowMonitor();
        tips.SetToolTip(btnMonitor, TextWrap.Lines("Live graphs: temperatures, fans, power, clocks"));
        btnOverlay = coolRow[1];
        btnOverlay.Text = "Overlay";
        btnOverlay.Hint = "o";
        btnOverlay.Glyph = Glyphs.Layers;
        btnOverlay.Glyph = Glyphs.Layers;
        btnOverlay.Click += (_, _) => app.ToggleOverlay();
        L.Space(4);

        // ---- Screen ---------------------------------------------------------------------------
        (lblScreen, _) = L.Header(Glyphs.Screen, "Screen");
        var rates = app.RefreshRates;
        refreshButtons = L.Row(Math.Max(1, rates.Length + 1), 34, i =>
        {
            var b = new RButton { BorderColor = Theme.Accent };
            if (i == 0) { b.Text = "Auto"; b.Click += (_, _) => app.SetRefreshAuto(); }
            else
            {
                var hz = rates[i - 1];
                b.Text = $"{hz}Hz";
                b.BorderColor = Theme.Accent;
                b.Click += (_, _) => app.SetRefresh(hz);
            }
            return b;
        });
        tips.SetToolTip(refreshButtons[0], TextWrap.Lines("Auto: highest rate on the charger, lowest on battery"));
        L.Space(4);

        // ---- Keyboard ------------------------------------------------------------------------
        (lblKeyboard, _) = L.Header(Glyphs.Keyboard, "Keyboard");
        backlightButtons = L.Row(4, 34, i =>
        {
            var b = new RButton { Text = BacklightNames[i], BorderColor = Theme.Accent };
            b.Click += (_, _) => app.SetSetting("kbdBacklight", i, "Backlight");
            return b;
        });
        L.Space(4);

        // ---- Battery ----------------------------------------------------------------------
        (lblBattery, lblBatteryRight) = L.Header(Glyphs.Battery, "Battery Charge Limit");
        lblBatteryRight.ForeColor = Theme.ForeDim;
        (lblChargeOffIcon, lblChargeOff) = L.Notice(Glyphs.Warning, "Disabled", Theme.Accent);
        sliderCharge = L.Slider(50, 100, Theme.Accent, 5);
        chargeNoticeHeight = sliderCharge.Top - lblChargeOff.Top;
        // Sliders apply once the user stops moving them: one write, the final value.
        sliderCharge.ValueChanged += (_, _) =>
        {
            lblBattery.Text = $"Battery Charge Limit: {sliderCharge.Value}%";
            if (!syncing) { chargeDebounce.Stop(); chargeDebounce.Start(); }
        };
        chargeDebounce.Tick += (_, _) => { chargeDebounce.Stop(); app.SetSetting("chargeLimit", sliderCharge.Value, "Charge limit"); };
        chargeButtons = new List<RButton>(); // slider only (no preset buttons)
        L.Space(4);

        // ---- Switching profiles: Auto mode, and the hotkey (works from any app) -----------------------------------
        L.Header(Glyphs.Keyboard, "Switch profiles");
        var autoRow = L.Row(2, 36, i => new RButton { BorderColor = Theme.Accent, Secondary = i == 1 });
        (btnAuto, btnAutoChoices) = (autoRow[0], autoRow[1]);
        btnAuto.Hint = "a";
        btnAuto.Glyph = Glyphs.Refresh;
        btnAuto.Click += (_, _) => app.SetAuto(!app.AutoOn);
        tips.SetToolTip(btnAuto, TextWrap.Lines("Auto mode picks the profile from what you're doing: away (no input for 5 minutes), " +
            "light use, sustained work, or a full-screen game. It switches up within seconds and back down only after a minute of calm. " +
            "Picking a profile yourself turns it off."));
        btnAutoChoices.Text = "auto profiles…";
        btnAutoChoices.Click += (_, _) => app.ShowAutoProfiles();
        tips.SetToolTip(btnAutoChoices, TextWrap.Lines("Which profile Auto mode uses for each activity, on the charger and on battery"));
        lblAuto = L.Text("", Theme.ForeDim, 9.5f, 22);
        lblAuto.UseMnemonic = false;
        lblAuto.AutoEllipsis = true;
        lblHotkeyHint = L.Text("", Theme.ForeDim, 9.5f, 22);
        lblHotkeyHint.AutoEllipsis = true;
        lblHotkeyHint.UseMnemonic = false;
        tips.SetToolTip(lblHotkeyHint, TextWrap.Lines("Works anywhere, even while another app or a game is in front. " +
            "Pick which profiles are in the cycle in Profiles (\"In hotkey cycle\"); change the shortcut in Settings."));
        L.Space(6);

        L.Space(4);
        int pad = L.Pad, bh = L.S(34), gap = L.Gap;

        // ---- Commands ------------------------------------------------------------------------------------------
        var cmdTop = L.Y;
        var btnSettings = new RButton { Text = "settings", Glyph = Glyphs.Gear, Hint = "s", Bounds = new Rectangle(pad, cmdTop, L.S(140), bh) };
        btnSettings.Click += (_, _) => app.ShowSettings();
        tips.SetToolTip(btnSettings, TextWrap.Lines("UI scale, profile hotkey, start with Windows"));
        btnRestore = new RButton { Text = "restore", Glyph = Glyphs.Refresh, Bounds = new Rectangle(btnSettings.Right + gap, cmdTop, L.S(118), bh) };
        tips.SetToolTip(btnRestore, TextWrap.Lines("Put every setting Wyvern Center changed back to how it was before Wyvern Center"));
        btnRestore.Click += (_, _) => app.RestoreOriginals();
        var btnQuit = new RButton { Text = "quit", Hint = "q", Bounds = new Rectangle(btnRestore.Right + gap, cmdTop, L.S(84), bh) };
        btnQuit.Click += (_, _) => app.Quit();
        // Whether Dragon Center / MSI Center could override Wyvern Center: hover for what to disable.
        lblMsiApps = new Label
        {
            Bounds = new Rectangle(btnQuit.Right + gap, cmdTop, L.Width - pad - btnQuit.Right - gap, bh),
            Font = Theme.UiFont(9f),
            TextAlign = ContentAlignment.MiddleRight,
            AutoEllipsis = true,
            UseMnemonic = false,
        };
        Controls.AddRange(new Control[] { btnSettings, btnRestore, btnQuit, lblMsiApps });
        L.Y += bh + L.S(12);

        // ---- Status bar (OpenCode's footer): status at the left; support chips and the version at the right ----------
        int fh = L.S(40);
        var footer = new Panel { BackColor = Theme.Panel, Bounds = new Rectangle(0, L.Y, L.Width, fh) };
        var version = lblVersion = new Label
        {
            Text = "v" + AppController.Version,
            ForeColor = Theme.ForeDim,
            Font = Theme.UiFont(9.25f),
            Bounds = new Rectangle(L.Width - pad - L.S(70), 0, L.S(70), fh),
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Theme.Panel,
        };
        // Turns into an "Update" link when a newer release is out (Settings → Updates installs it).
        version.Click += (_, _) => { if (app.UpdateAvailable is not null) app.ShowSettings(); };
        // Support buttons: brand-coloured chips at the right of the status bar (Ctrl+P still opens the command palette).
        // Soft brand tints (not the loud solid brand colours): a dark wash of the colour, a matching outline, light text.
        RButton Chip(string text, string? glyph, Color brand, Color fore, string url, string tip, int width, int right)
        {
            var b = new RButton
            {
                Pill = true, Text = text, Glyph = glyph, PillBack = Theme.Blend(brand, Theme.Panel, 0.16f),
                PillBorder = Theme.Blend(brand, Theme.Panel, 0.45f), PillFore = fore, Font = Theme.UiFont(9.5f),
                Bounds = new Rectangle(right - width, L.S(5), width, fh - L.S(10)),
            };
            b.Click += (_, _) => SupportLinks.Open(url);
            tips.SetToolTip(b, TextWrap.Lines(tip));
            return b;
        }
        var btnPatreon = Chip("patreon", "", Color.FromArgb(255, 66, 77), Color.FromArgb(255, 150, 155), SupportLinks.Patreon,
            "Support Wyvern Center monthly on Patreon (opens your browser)", L.S(104), version.Left - L.S(10));
        var btnCoffee = Chip("buy me a coffee", null, Color.FromArgb(255, 205, 60), Color.FromArgb(240, 210, 120), SupportLinks.BuyMeACoffee,
            "Wyvern Center is free and stays free. If it helped, a coffee keeps it going (opens your browser)", L.S(150), btnPatreon.Left - L.S(8));
        lblStatus = new Label
        {
            ForeColor = Theme.ForeDim,
            Font = Theme.UiFont(9.25f),
            Bounds = new Rectangle(pad, (fh - L.S(18)) / 2, btnCoffee.Left - pad - L.S(10), L.S(18)), // one line, ellipsis
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true, // the whole text is in its tooltip
            UseMnemonic = false,
        };
        footer.Controls.AddRange(new Control[] { lblStatus, btnCoffee, btnPatreon, version });
        Controls.Add(footer);
        L.Y += fh;

        ClientSize = new Size(L.Width, L.Y);

        // The wyvern, dithered and faint, behind the profiles-to-battery part of the window.
        int logo = L.Width - L.S(60);
        BackgroundImage = LogoBackdrop.Make(ClientSize, BackColor,
            new Rectangle((L.Width - logo) / 2, Math.Max(0, (L.Y - L.S(90) - logo) / 2), logo, logo), 0.16f);
        BackgroundImageLayout = ImageLayout.None;
        DoubleBuffered = true;
        LogoBackdrop.SeeThroughLabels(this);
        ResumeLayout(false);

        VisibleChanged += (_, _) =>
        {
            if (Visible && !viewing) { viewing = true; app.AddViewer(); }
            else if (!Visible && viewing) { viewing = false; app.RemoveViewer(); }
        };
        app.SampleArrived += OnSample;

        app.StateChanged += SyncUI;
        SyncUI();
    }



    /// <summary>Keyboard first, like the terminal UI: number keys pick profiles, letters open things, Esc closes.</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Control && !e.Alt && e.KeyCode == Keys.P) { ShowPalette(); e.Handled = e.SuppressKeyPress = true; return; }
        if (e.Control || e.Alt) return;
        var key = e.KeyCode;
        int n = key is >= Keys.D1 and <= Keys.D9 ? key - Keys.D1 : key is >= Keys.NumPad1 and <= Keys.NumPad9 ? key - Keys.NumPad1 : -1;
        bool locked = app.Ec.ReadOnlyMode;
        if (n >= 0 && n < profileIds.Length) { if (!locked) app.UseProfile(profileIds[n]); }
        else if (key == Keys.E) app.ShowProfiles();
        else if (key == Keys.N && btnNew is { Enabled: true }) app.AddProfileFromMain();
        else if (key == Keys.M) app.ShowMonitor();
        else if (key == Keys.O) app.ToggleOverlay();
        else if (key == Keys.A && !locked) app.SetAuto(!app.AutoOn);
        else if (key == Keys.S) app.ShowSettings();
        else if (key == Keys.Q) app.Quit();
        else if (key == Keys.Escape) Close();
        else return;
        e.Handled = e.SuppressKeyPress = true;
    }

    /// <summary>Every command of this window, grouped, for the ctrl+p palette.</summary>
    private IEnumerable<PaletteCommand> PaletteCommands()
    {
        bool locked = app.Ec.ReadOnlyMode;
        if (app.NeedsSetUp) yield return new("set-up", "set up this laptop", null, app.ShowVerify);
        var profiles = app.Store.Profiles;
        for (var i = 0; i < profiles.Count; i++)
        {
            var id = profiles[i].Id;
            var inUse = app.Store.ActiveId == id ? "  (in use)" : "";
            yield return new("profiles", $"use {profiles[i].Name.ToLowerInvariant()}{inUse}", i < 9 ? (i + 1).ToString() : null, () => app.UseProfile(id), !locked);
        }
        yield return new("profiles", "edit profiles", "e", () => app.ShowProfiles());
        if (btnNew is not null) yield return new("profiles", "new profile", "n", app.AddProfileFromMain, !locked);
        yield return new("profiles", app.AutoOn ? "turn auto mode off" : "turn auto mode on", "a", () => app.SetAuto(!app.AutoOn), !locked);
        yield return new("profiles", "auto mode profiles…", null, app.ShowAutoProfiles);
        yield return new("monitor", "live graphs", "m", app.ShowMonitor);
        yield return new("monitor", app.OverlayShown ? "hide in-game overlay" : "show in-game overlay", "o", app.ToggleOverlay);
        yield return new("monitor", app.MaxCoolingOn ? "max cooling off" : "max cooling on (all fans full)", null,
            () => app.SetMaxCooling(!app.MaxCoolingOn), app.MaxCoolingAvailable);
        yield return new("screen", "refresh rate: auto", null, app.SetRefreshAuto, !locked);
        foreach (var hz in app.RefreshRates)
            yield return new("screen", $"refresh rate: {hz} hz", null, () => app.SetRefresh(hz), !locked);
        for (var i = 0; i < BacklightNames.Length; i++)
        {
            var level = i;
            yield return new("keyboard", $"backlight: {BacklightNames[i].ToLowerInvariant()}", null,
                () => app.SetSetting("kbdBacklight", level, "Backlight"), app.KeyboardLightFits && app.Ec.IsAvailable("kbdBacklight"));
        }
        foreach (var pct in ChargePresets)
            yield return new("battery", $"charge limit: {pct}%", null, () => app.SetSetting("chargeLimit", pct, "Charge limit"), app.Ec.IsAvailable("chargeLimit"));
        yield return new("app", "settings", "s", app.ShowSettings);
        yield return new("app", "restore original settings", null, app.RestoreOriginals, app.CanRestore && !locked);
        yield return new("app", "buy me a coffee", null, () => SupportLinks.Open(SupportLinks.BuyMeACoffee));
        yield return new("app", "support on patreon", null, () => SupportLinks.Open(SupportLinks.Patreon));
        yield return new("app", "quit wyvern center", "q", app.Quit);
    }

    internal CommandPalette ShowPalette(bool unseen = false)
    {
        var palette = new CommandPalette(PaletteCommands());
        var origin = PointToScreen(Point.Empty);
        palette.Location = new Point(origin.X + (ClientSize.Width - palette.Width) / 2, origin.Y + Theme.S(60));
        palette.Owner = this;
#if DEBUG
        if (unseen) { Demo.ShowUnseen(palette); return palette; }
#endif
        palette.Show(this);
        return palette;
    }

    private void OnSample()
    {
        if (IsDisposed || app.LastSample is not { } s) return;
        ShowSensors(app.LastSensors);
        if (s.BatteryPct is int pct)
            lblBatteryRight.Text = s.BatteryW is double bw && Math.Abs(bw) >= 0.05
                ? $"{pct}% · {(bw > 0 ? "charging" : "draining")} {Math.Abs(bw):F1} W"
                : $"{pct}%";
    }

    private static string Fan(int? raw) => raw is int f ? $"Fan {FanPercent.Of(f)}%" : "";

    private void ShowSensors(Sensors s)
    {
        if (IsDisposed) return;
        lblProfileRight.Text = (s.CpuTemp is int t and > 0 ? $"CPU {t}°C  {Fan(s.CpuFan)}" : "")
            + (app.TempCapMhz is int cap ? $"  · held at {cap / 1000.0:F1} GHz" : "");
        lblProfileRight.ForeColor = s.CpuTemp >= 90 ? Theme.Warn : Theme.ForeDim;
        lblCoolingRight.Text = s.GpuTemp is int g and > 0 ? $"GPU {g}°C  {Fan(s.GpuFan)}" : $"GPU asleep  {Fan(s.GpuFan)}";
        lblCoolingRight.ForeColor = s.GpuTemp >= 90 ? Theme.Warn : Theme.ForeDim;
    }

    /// <summary>
    /// Shows or hides the line under the charge-limit header, moving everything below it (and the window's bottom edge)
    /// so a hidden line leaves no gap. The window keeps its bottom edge where it is, next to the tray.
    /// </summary>
    private void ShowChargeNotice(bool show)
    {
        if (show == chargeNoticeShown) return;
        chargeNoticeShown = show;
        lblChargeOffIcon.Visible = lblChargeOff.Visible = show;
        int dy = show ? chargeNoticeHeight : -chargeNoticeHeight;
        SuspendLayout();
        int below = sliderCharge.Top;
        foreach (Control c in Controls)
            if (c != lblChargeOff && c != lblChargeOffIcon && c.Top >= below) c.Top += dy;
        var bottom = Bottom;
        ClientSize = new Size(ClientSize.Width, ClientSize.Height + dy);
        if (Visible) Top = bottom - Height;
        ResumeLayout(true);
    }

    private void SyncUI()
    {
        if (IsDisposed) return;
        syncing = true;
        var ec = app.Ec;
        Icon = app.AppIcon;
        ShowSensors(app.LastSensors);
        var update = app.UpdateAvailable;
        lblVersion.Text = update is null ? "v" + AppController.Version : "update available";
        lblVersion.ForeColor = update is null ? Theme.ForeDim : Theme.InUse;
        lblVersion.Cursor = update is null ? Cursors.Default : Cursors.Hand;
        tips.SetToolTip(lblVersion, update is null ? null : $"Version {update.Version.ToString(3)} is out (you have {AppController.Version}). Click to install it from Settings → Updates.");

        var active = app.ActiveProfile;
        lblProfile.Text = active is null ? "Profile: pick one" : $"Profile: {active.Name}";
        lblCardCpu.Cursor = app.NeedsSetUp ? Cursors.Hand : Cursors.Default;
        lblCardCpu.ForeColor = app.NeedsSetUp ? Theme.Accent : Theme.ForeMain;
        if (lblCardCpu.Font.Bold != app.NeedsSetUp) lblCardCpu.Font = Theme.UiFont(9f, app.NeedsSetUp ? FontStyle.Bold : FontStyle.Regular);
        if (app.NeedsSetUp)
        {
            lblCardCpu.Text = "Locked until this laptop is set up (button at the top) ›";
        }
        else if (ec.ReadOnlyMode)
        {
            lblCardCpu.Text = "Read-only: " + (!app.IsAdmin ? "run as administrator to change settings."
                : !SecureStorage.Ready ? "the data folder isn't available (see the status line)." : app.Support switch
            {
                ModelSupport.SameBoard => "this firmware version isn't confirmed yet. See Settings → This laptop.",
                ModelSupport.Generic => "this MSI model has no profile yet. See Settings → This laptop.",
                ModelSupport.None => "no MSI firmware interface found on this laptop.",
                _ => "the data folder couldn't be prepared.",
            });
        }
        else if (active is null)
        {
            lblCardCpu.Text = "Pick a profile. Nothing is changed until you do.";
        }
        else
        {
            lblCardCpu.Text = ProfileText.Summary(active);
        }
        foreach (var p in app.Store.Profiles)
        {
            if (!profileButtons.TryGetValue(p.Id, out var b)) continue;
            b.Activated = app.Store.ActiveId == p.Id;
            b.Enabled = !ec.ReadOnlyMode;
            tips.SetToolTip(b, TextWrap.Lines($"{ProfileText.Cpu(p)}\n{ProfileText.Fans(p)}\n{ProfileText.Gpu(p)}"));
        }
        btnEdit.Enabled = true;
        if (btnNew is not null) btnNew.Enabled = !ec.ReadOnlyMode;
        foreach (var b in refreshButtons) b.Enabled = !ec.ReadOnlyMode; // read-only: no writes, Windows settings included

        btnOverlay.Activated = app.OverlayShown;
        tips.SetToolTip(btnOverlay, TextWrap.Lines($"In-game overlay: FPS, clocks, watts, temps, fan RPM ({app.OverlayHotkeyText})"));
        var boostOn = app.MaxCoolingOn;
        btnCoolerBoost.Activated = boostOn;
        btnCoolerBoost.Text = boostOn ? "max cooling on" : "max cooling";
        btnCoolerBoost.Enabled = app.MaxCoolingAvailable;
        tips.SetToolTip(btnCoolerBoost, TextWrap.Lines(app.MaxCoolingAvailable
            ? "All fans to full speed (loud), like MSI's Cooler Boost. Click again to put your fans back."
            : "Needs a laptop whose Cooler Boost or fan curves Wyvern Center can set."));
        lblCooling.Text = app.FailsafeEngaged ? "Monitor: thermal failsafe (max fans)" : boostOn ? "Monitor: Cooler Boost on" : "Monitor";
        lblCooling.ForeColor = app.FailsafeEngaged ? Theme.Warn : Theme.ForeMain;

        var charge = app.Cached("chargeLimit");
        if (charge is < 50) charge = 100; // the EC holds 0 until a limit is first set: no limit
        var chargeOn = ec.IsAvailable("chargeLimit");
        var wmi2 = app.Interface == FirmwareInterface.Wmi2;
        lblBattery.Text = charge is int c ? $"Battery Charge Limit: {c}%" : "Battery Charge Limit";
        ShowChargeNotice(!chargeOn);
        lblChargeOff.Text = wmi2 ? (app.NeedsSetUp ? "Set up this laptop first (above)" : ec.ReadOnlyMode ? "Read-only (see Settings → This laptop)" : "Not available on this model")
            : !app.MsiServiceSwitchShown ? "Not available"
            : !app.MsiServiceInstalled ? "Needs MSI's Dragon Center service (hover)"
            : "Off: turn on in Settings → This laptop (hover)";
        var chargeWhy = chargeOn && wmi2 ? "Stop charging at this level to slow battery wear. Set directly in the laptop's firmware; no MSI software needed."
            : chargeOn ? "Stop charging at this level to slow battery wear. Set through MSI's Dragon Center service, " +
                "which Wyvern starts for the change and stops again a few seconds later."
            : wmi2 ? (ec.ReadOnlyMode
                ? "Wyvern Center isn't allowed to change this laptop yet: see Settings → This laptop."
                : "This laptop's firmware didn't answer the way Wyvern expects for the charge limit, so it is left alone.")
            : !app.MsiServiceSwitchShown ? "Needs Wyvern Center running as administrator on an MSI laptop."
            : !app.MsiServiceInstalled
                ? "On this laptop the firmware doesn't expose the charge limit, so it's set through MSI's own Dragon Center " +
                  "service (MSI Foundation Service). Install Dragon Center for this model, then turn on \"Use MSI's Dragon Center " +
                  "service\" in Settings → This laptop."
                : "On this laptop the firmware doesn't expose the charge limit, so it's set through MSI's own Dragon Center " +
                  "service. Turn on \"Use MSI's Dragon Center service\" in Settings → This laptop.";
        foreach (var ctl in chargeButtons.Cast<Control>().Append(sliderCharge).Append(lblBattery).Append(lblChargeOff).Append(lblChargeOffIcon))
            tips.SetToolTip(ctl, TextWrap.Lines(chargeWhy));
        for (var i = 0; i < chargeButtons.Count; i++)
        {
            chargeButtons[i].Activated = charge == ChargePresets[i];
            chargeButtons[i].Enabled = ec.IsAvailable("chargeLimit");
        }
        sliderCharge.Enabled = ec.IsAvailable("chargeLimit");
        if (charge is int cv) sliderCharge.SetSilently(Math.Clamp(cv, 50, 100));

        btnAuto.Text = app.AutoOn ? "auto mode on" : "auto mode";
        btnAuto.Activated = app.AutoOn;
        btnAuto.Enabled = !ec.ReadOnlyMode;
        lblAuto.Text = app.AutoOn
            ? $"Auto: {AppController.ActivityName(app.AutoActivity)}" + (app.AutoReason != "" ? $" ({app.AutoReason})" : "") + (active is not null ? $" → {active.Name}" : "")
            : "auto mode off: the profile changes only when you pick one";
        lblAuto.ForeColor = app.AutoOn ? Theme.InUse : Theme.ForeDim;
        lblHotkeyHint.Text = app.HotkeyError is null
            ? $"{app.HotkeyText.ToLowerInvariant().Replace(" ", "")} in any app: next profile"
            : app.HotkeyError;
        lblHotkeyHint.ForeColor = app.HotkeyError is null ? Theme.ForeDim : Theme.Warn;

        var hz = app.CurrentRefresh;
        lblScreen.Text = hz is int h ? $"Screen: {h}Hz" + (app.Settings.RefreshAuto ? " (Auto)" : "") : "Screen";
        refreshButtons[0].Activated = app.Settings.RefreshAuto;
        for (var i = 1; i < refreshButtons.Count; i++)
            refreshButtons[i].Activated = !app.Settings.RefreshAuto && refreshButtons[i].Text == $"{hz}Hz";

        var level = app.Cached("kbdBacklight");
        lblKeyboard.Text = level is int lv and >= 0 and < 4 ? $"Keyboard: backlight {BacklightNames[lv].ToLowerInvariant()}" : "Keyboard";
        for (var i = 0; i < backlightButtons.Count; i++)
        {
            backlightButtons[i].Activated = level == i;
            backlightButtons[i].Enabled = app.KeyboardLightFits && ec.IsAvailable("kbdBacklight");
        }
        lblMsiApps.Text = MsiServices.Summary(app.MsiApps).ToLowerInvariant() + " ?";
        lblMsiApps.ForeColor = app.MsiApps.Any(MsiServices.Interferes) ? Theme.Warn : Theme.ForeDim;
        tips.SetToolTip(lblMsiApps, TextWrap.Lines(MsiServices.Explain(app.MsiApps)));
        btnRestore!.Enabled = app.CanRestore && !ec.ReadOnlyMode;
        lblStatus.Text = (app.Busy ? "Working… " : "") + (app.FailsafeEngaged ? "THERMAL FAILSAFE ACTIVE · " : "")
                         + (app.HotkeyError is { } hk ? hk + " · " : "") + app.Status;
        tips.SetToolTip(lblStatus, TextWrap.Lines(lblStatus.Text));
        foreach (var b in Controls.OfType<RButton>()) b.Invalidate();
        syncing = false;
    }

    public void ShowNearTray()
    {
        if (!Visible)
        {
            var area = ScreenArea.AtCursor();
            Location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);
        }
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        app.RefreshCache();
        SyncUI();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.DarkTitleBar(Handle);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Closing really closes: the window is rebuilt next time it's opened, so it costs no memory meanwhile.
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (viewing) { viewing = false; app.RemoveViewer(); }
            // A charge-limit move still waiting for the slider to settle is saved, not lost, when the window closes.
            if (chargeDebounce.Enabled)
            {
                chargeDebounce.Stop();
                app.SetSetting("chargeLimit", sliderCharge.Value, "Charge limit");
            }
            app.StateChanged -= SyncUI;
            app.SampleArrived -= OnSample;
            chargeDebounce.Dispose();
            tips.Dispose();
        }
        base.Dispose(disposing);
    }
}
