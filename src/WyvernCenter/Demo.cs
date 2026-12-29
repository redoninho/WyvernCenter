#if DEBUG
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>
/// Debug builds only (none of this is compiled into a release). With WYVERN_DEMO=1 the app runs against a simulated
/// newer MSI laptop that has no profile, keeps its data in a temp folder, takes no instance lock, shows no tray icon and
/// registers no hotkeys, so it can run next to the real, elevated copy. "--shots=dir" then walks the real windows
/// through first start and the check, invisibly and without taking focus, and saves pictures of them.
/// </summary>
internal static class Demo
{
    public static readonly bool On = Environment.GetEnvironmentVariable("WYVERN_DEMO") == "1";
    /// <summary>Taking the website's pictures: the windows look as in a published build (no development-build notes).</summary>
    public static readonly bool Site = On && Environment.GetEnvironmentVariable("WYVERN_SITE") == "shots";
    public static readonly string DataDir = Path.Combine(Path.GetTempPath(), "WyvernCenterDemo", "data");

    /// <summary>
    /// Preview only (WYVERN_PREVIEW_REAL=1): copy the user's own profiles and choices from the installed copy's
    /// settings into the demo's settings, so the preview shows their real profiles. The real file is only read;
    /// everything the preview changes stays in the demo's temp folder, and the hardware stays simulated.
    /// </summary>
    public static void ImportRealSettings()
    {
        if (Environment.GetEnvironmentVariable("WYVERN_PREVIEW_REAL") != "1") return;
        try
        {
            var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Wyvern Center", "data", "settings.json");
            var mine = Path.Combine(DataDir, "settings.json");
            if (!File.Exists(real)) return;
            var from = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(real))!.AsObject();
            var to = File.Exists(mine) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(mine))!.AsObject() : new System.Text.Json.Nodes.JsonObject();
            foreach (var key in new[] { "ActiveProfile", "Profiles", "AutoProfiles", "RefreshAuto", "ChargeLimit", "UiScale",
                                        "HotkeyModifiers", "HotkeyKey", "OverlayHotkeyModifiers", "OverlayHotkeyKey" })
                if (from[key] is { } v) to[key] = v.DeepClone();
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(mine, to.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* a preview without the user's profiles is still a preview */ }
    }

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    /// <summary>Shows a window fully transparent, off the taskbar and without activating it: nothing appears on screen.</summary>
    /// <param name="load">Also what Show() does before a window appears, so its Load and Shown handlers run.</param>
    public static void ShowUnseen(Form f, bool load = false)
    {
        load &= !f.Visible;
        f.ShowInTaskbar = false;
        f.Opacity = 0;
        const int exStyle = -20, noActivate = 0x08000000, toolWindow = 0x80, showNoActivate = 4;
        SetWindowLong(f.Handle, exStyle, GetWindowLong(f.Handle, exStyle) | noActivate | toolWindow);
        ShowWindow(f.Handle, showNoActivate);
        if (load) typeof(Form).GetMethod("OnLoad", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(f, new object[] { EventArgs.Empty });
    }

    /// <summary>Pictures are being taken: the app's own windows open unseen too.</summary>
    public static bool Unseen { get; private set; }

    /// <summary>The window's client area, drawn by the window itself (no screen capture).</summary>
    public static void Save(Form f, string dir, string name)
    {
        using var whole = new Bitmap(f.Width, f.Height);
        f.DrawToBitmap(whole, new Rectangle(Point.Empty, f.Size));
        var origin = f.PointToScreen(Point.Empty);
        var client = new Rectangle(origin.X - f.Left, origin.Y - f.Top, f.ClientSize.Width, f.ClientSize.Height);
        using var shot = whole.Clone(client, PixelFormat.Format32bppArgb);
        Directory.CreateDirectory(dir);
        shot.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
    }

    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out RECT value, int size);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>The whole window as Windows draws it (PrintWindow, full content: title bar included), cropped to the visible
    /// frame (no invisible resize borders). No screen capture: the window may be invisible.</summary>
    public static void SaveWindow(Form f, string dir, string name)
    {
        GetWindowRect(f.Handle, out var win);
        if (DwmGetWindowAttribute(f.Handle, 9, out var frame, Marshal.SizeOf<RECT>()) != 0) frame = win;
        using var whole = new Bitmap(win.Right - win.Left, win.Bottom - win.Top, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(whole))
        {
            var hdc = g.GetHdc();
            try { PrintWindow(f.Handle, hdc, 2); } finally { g.ReleaseHdc(hdc); }
        }
        var crop = new Rectangle(frame.Left - win.Left, frame.Top - win.Top, frame.Right - frame.Left, frame.Bottom - frame.Top);
        using var shot = whole.Clone(crop, PixelFormat.Format32bppArgb);
        Directory.CreateDirectory(dir);
        shot.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
    }

    // ---- Pretend screens: --screen=1536x816[,1366x720…] [--scale=150] [--ui=70,100,125] [--no-pictures] [--live] [--old-hotkeys]

    /// <summary>The usable part of the pretend screen, in pixels (null: the real screens).</summary>
    public static Rectangle? FakeScreen { get; private set; }
    /// <summary>The pretend Windows scaling: 144 for 150 %.</summary>
    public static int FakeDpi { get; private set; } = 96;

    private static string[] List(string[] args, string name) =>
        args.FirstOrDefault(a => a.StartsWith(name, StringComparison.Ordinal))?[name.Length..].Split(',') ?? Array.Empty<string>();

    private static Rectangle Area(string size)
    {
        var wh = size.Split('x').Select(int.Parse).ToArray();
        return new Rectangle(0, 0, wh[0], wh[1]);
    }

    /// <summary>
    /// Before any window exists: Windows Forms itself is told the pretend scaling (its own field, by reflection), so its
    /// real scaling code runs; fonts follow through <see cref="Theme.FontScale"/>.
    /// </summary>
    public static void PretendScreen(string[] args)
    {
        DemoHid.Present = args.Contains("--rgb");
        DemoWmi2.Major = (byte)(args.Contains("--wmi3") ? 3 : 2);
        if (args.Contains("--changes-off"))
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(Path.Combine(DataDir, "settings.json"), """{ "ChangesOff": true }""");
        }
        if (List(args, "--screen=").FirstOrDefault() is not { } first) return;
        FakeScreen = Area(first);
        if (args.Contains("--old-hotkeys"))
        {
            // Settings as 0.6.1 left them: the old default hotkeys, never checked against the keyboard.
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(Path.Combine(DataDir, "settings.json"),
                """{ "HotkeyModifiers": 3, "HotkeyKey": 80, "OverlayHotkeyModifiers": 3, "OverlayHotkeyKey": 79 }""");
        }
        if (List(args, "--scale=").FirstOrDefault() is not { } scale) return;
        FakeDpi = 96 * int.Parse(scale) / 100;
        var helper = System.Reflection.Assembly.Load("System.Windows.Forms.Primitives").GetType("System.Windows.Forms.DpiHelper", true)!;
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        helper.GetField("s_perMonitorAware", any)!.SetValue(null, false); // otherwise every new window asks the real screen again
        helper.GetProperty("DeviceDpi", any)!.SetValue(null, FakeDpi);
    }

    /// <summary>
    /// Every window on each pretend screen at each UI scale: checks that it stays on the screen and that all of it can be
    /// scrolled to, writes the sizes to layout.txt and saves the top and, where it scrolls, the bottom of the window.
    /// </summary>
    public static void RunScreens(AppController app, string dir, string[] args)
    {
        Directory.CreateDirectory(dir);
        Unseen = Control.CheckForIllegalCrossThreadCalls = true;
        var lines = new List<string>();
        var ok = true;
        void Look(string name, ScrollForm f, string tag, bool pictures)
        {
            ShowUnseen(f);
            // What Show() does before a window appears; ShowUnseen goes around it so that nothing takes the focus.
            typeof(Form).GetMethod("OnLoad", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(f, new object[] { EventArgs.Empty });
            Application.DoEvents();
            var area = FakeScreen!.Value;
            var good = area.Contains(f.Bounds);
            // The furthest right and bottom any control reaches must be inside the window once scrolled to the end.
            var shown = f.Controls.Cast<Control>().Where(c => c.Visible).ToList();
            var need = new Size(shown.Max(c => c.Right) - f.AutoScrollPosition.X, shown.Max(c => c.Bottom) - f.AutoScrollPosition.Y);
            if (pictures) SaveWindow(f, dir, tag + "-" + name);
            f.AutoScrollPosition = new Point(9999, 9999);
            Application.DoEvents();
            var end = new Size(shown.Max(c => c.Right), shown.Max(c => c.Bottom));
            good &= end.Width <= f.ClientSize.Width + 1 && end.Height <= f.ClientSize.Height + 1; // a pixel of rounding in the scaling
            if (pictures && f.Scrolls) SaveWindow(f, dir, tag + "-" + name + "-end");
            ok &= good;
            lines.Add($"{(good ? "ok " : "BAD")} {tag,-22} {name,-9} window {f.Bounds}  controls need {need.Width}x{need.Height}  client {f.ClientSize.Width}x{f.ClientSize.Height}{(f.Scrolls ? "  scrolls" : "")}");
            f.Close();
        }
        try
        {
            var uis = List(args, "--ui=");
            foreach (var screen in List(args, "--screen="))
                foreach (var ui in (uis.Length == 0 ? new[] { "100" } : uis).Select(int.Parse))
                {
                    FakeScreen = Area(screen);
                    Theme.UserScale = ui / 100f;
                    var tag = $"{screen}@{FakeDpi * 100 / 96}-ui{ui}";
                    var pictures = !args.Contains("--no-pictures");
                    var area = FakeScreen.Value;
                    var main = new MainForm(app);
                    main.FitTo(area, new Point(area.Right, area.Bottom));
                    var palette = main.ShowPalette(unseen: true);
                    Application.DoEvents();
                    if (pictures) SaveWindow(palette, dir, tag + "-palette");
                    ok &= area.Contains(palette.Bounds);
                    lines.Add($"{(area.Contains(palette.Bounds) ? "ok " : "BAD")} {tag,-22} palette   window {palette.Bounds}");
                    palette.Close();
                    Look("main", main, tag, pictures);
                    ScrollForm Beside(ScrollForm f, bool match) { app.PlaceBeside(f, match); return f; }
                    Look("settings", Beside(new SettingsForm(app), false), tag, pictures);
                    Look("profiles", Beside(new ProfilesForm(app), true), tag, pictures);
                    Look("monitor", Beside(new MonitorForm(app), true), tag, pictures);
                    Look("verify", new VerifyForm(app), tag, pictures);
                    Look("report", (ScrollForm)ReportDialog.Create(app, DataDir, "## Wyvern Center support report\n"), tag, pictures);
                    Look("auto", new AutoProfilesForm(app), tag, pictures);
                    Look("update", new UpdateForm(app, "9.9.9"), tag, pictures);
                    // The longest results the calibration can end with.
                    foreach (var (name, result, notBack, why) in LongestResults())
                    {
                        var c = new CalibrateForm(app);
                        c.DemoShow(result, notBack, why);
                        Look(name, c, tag, pictures);
                    }
                }
            if (args.Contains("--live")) ok &= LiveChecks(app, dir, lines);
        }
        catch (Exception ex) { ok = false; lines.Add(ex.ToString()); }
        File.WriteAllLines(Path.Combine(dir, "layout.txt"), lines);
        Environment.Exit(ok ? 0 : 1);
    }

    private static IEnumerable<(string Name, CalibrationResult Result, string[] NotBack, string? Why)> LongestResults()
    {
        static CalibrationLine Line(string id, string title, CalibrationState state, string detail) => new(id, title, state, detail);
        var lines = new[]
        {
            Line("sensors", "Temperatures and fans", CalibrationState.Works, "CPU 47 °C · fan 2400 RPM"),
            Line("shiftMode", "Performance level", CalibrationState.Unsure, "couldn't be checked this time"),
            Line("fanControl", "Fan control", CalibrationState.Unsure, "can be set; the laptop shows no fan speed to measure"),
            Line("chargeLimit", "Charge limit", CalibrationState.NotAvailable, "not available on this laptop"),
            Line("kbdBacklight", "Keyboard light", CalibrationState.NotAvailable, "not available on this laptop"),
            Line("maxCooling", "Max Cooling", CalibrationState.Unsure, "Cooler Boost is on, so the fans couldn't be measured"),
        };
        yield return ("cal-long", new CalibrationResult(lines, true, null), Array.Empty<string>(), null);
        yield return ("cal-notback", new CalibrationResult(lines, true, null), new[] { "shiftMode", "fanMode", "cpuCurveSpeed0", "chargeLimit" }, null);
        yield return ("cal-stopped", new CalibrationResult(lines.Select(l => l with { State = CalibrationState.Waiting, Detail = "not checked" }).ToList(), false, null),
            new[] { "fanMode", "cpuCurveSpeed0" }, "you changed a setting");
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref RECT lParam);

    /// <summary>
    /// What changes while a window is open, with the messages Windows would send, given to this program's own unseen
    /// windows only: the wheel over each kind of control, a smaller and a larger screen, and another scaling.
    /// </summary>
    private static bool LiveChecks(AppController app, string dir, List<string> lines)
    {
        var ok = true;
        void Check(string what, bool good) { ok &= good; lines.Add((good ? "ok  " : "BAD ") + what); }
        void Wait(int ms) { var until = DateTime.Now.AddMilliseconds(ms); while (DateTime.Now < until) { Application.DoEvents(); Thread.Sleep(10); } }
        Theme.UserScale = 1;
        foreach (var f in new ScrollForm[] { new SettingsForm(app), new MainForm(app) })
        {
            FakeScreen = Area("1366x720");
            app.PlaceBeside(f, matchHeight: false);
            ShowUnseen(f);
            typeof(Form).GetMethod("OnLoad", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(f, new object[] { EventArgs.Empty });
            Wait(100);
            foreach (var c in f.Controls.Cast<Control>().Where(c => c is RSlider or RDropdown or RButton or CheckBox or Label or Panel && c.Visible).GroupBy(c => c.GetType()).Select(g => g.First()).ToList())
            {
                f.AutoScrollPosition = Point.Empty;
                var before = (c as RSlider)?.Value ?? (c as RDropdown)?.SelectedIndex;
                var at = c.PointToScreen(new Point(5, 5));
                SendMessage(c.Handle, 0x20A, -120 << 16, (at.Y << 16) | (at.X & 0xFFFF));
                Check($"{f.Text}: wheel over {c.GetType().Name} scrolls ({-f.AutoScrollPosition.Y} px) and changes nothing",
                    f.AutoScrollPosition.Y < 0 && before == ((c as RSlider)?.Value ?? (c as RDropdown)?.SelectedIndex));
            }
            var content = f.AutoScrollMinSize;
            f.AutoScrollPosition = new Point(0, 9999);
            FakeScreen = Area("1920x1032");
            SendMessage(f.Handle, 0x7E, 32, 0);
            Wait(700);
            Check($"{f.Text}: larger screen: all of it shows again, {f.Bounds}, first control at {f.Controls.Cast<Control>().Min(c => c.Top)}", !f.Scrolls && f.ClientSize == content && f.Controls.Cast<Control>().Min(c => c.Top) >= 0);
            FakeScreen = Area("1280x600");
            SendMessage(f.Handle, 0x1A, 0x2F, 0);
            Wait(700);
            Check($"{f.Text}: smaller screen: back inside, {f.Bounds}", f.Scrolls && FakeScreen.Value.Contains(f.Bounds));
            FakeScreen = Area("1920x1020");
            var suggested = new RECT { Left = f.Left, Top = f.Top, Right = f.Left + f.Width * 5 / 4, Bottom = f.Top + f.Height * 5 / 4 };
            SendMessage(f.Handle, 0x2E0, (120 << 16) | 120, ref suggested);
            Wait(700);
            var need = new Size(f.Controls.Cast<Control>().Max(c => c.Right), f.Controls.Cast<Control>().Max(c => c.Bottom) - f.AutoScrollPosition.Y);
            Check($"{f.Text}: moved to 125 %: {f.Bounds}, controls need {need.Width}x{need.Height}, client {f.ClientSize}, was {content}",
                f.Scrolls && FakeScreen.Value.Contains(f.Bounds) && Math.Abs(f.AutoScrollMinSize.Height - content.Height * 1.25) <= 1 && need.Width <= f.ClientSize.Width + 1);
            SaveWindow(f, dir, "live-125-" + f.GetType().Name);
            f.Close();
        }
        return ok;
    }

    /// <summary>One scripted step: when <paramref name="Ready"/> holds, <paramref name="Act"/> runs once.</summary>
    private sealed record Step(string Name, Func<bool> Ready, Action Act);

    public static void RunShots(AppController app, string dir, bool afterSetUp)
    {
        Unseen = Control.CheckForIllegalCrossThreadCalls = true;
        var steps = new Queue<Step>();
        var main = !afterSetUp && Environment.GetEnvironmentVariable("WYVERN_SITE") is null ? null! : new MainForm(app);
        VerifyForm? v = null;
        ProfilesForm? profiles = null;
        DateTime? hold = null;
        bool Held(double seconds)
        {
            hold ??= DateTime.Now;
            return (DateTime.Now - hold.Value).TotalSeconds >= seconds;
        }
        void Add(string name, Func<bool> ready, Action act) => steps.Enqueue(new Step(name, ready, act));
        void Title(string title, Action act, string? primary = null) =>
            Add(title, () => v!.DemoTitle == title && (primary is null || v.DemoPrimary == primary), act);

        var site = Environment.GetEnvironmentVariable("WYVERN_SITE");
        if (site == "prep")
        {
            // What a first run leaves behind (calibrated, learned fan speeds), without running it.
            Add("prep", () => true, () =>
            {
                app.Settings.Calibration = new CalibrationRecord { Firmware = app.FirmwareId };
                app.Settings.FanLearning = new WyvernCenter.Core.Features.FanLearning
                {
                    Firmware = app.FirmwareId,
                    Rpm = { [0xC1] = new Dictionary<int, int> { [40] = 2400, [70] = 3500, [100] = 4600, [130] = 5600, [150] = 6200 } },
                };
                app.Settings.LastUpdateCheck = DateTime.Now;
                app.Settings.Save();
            });
        }
        else if (site == "shots")
        {
            // The website's pictures: whole windows (title bar too), drawn by Windows itself, nothing on screen.
            if (app.Store.ActiveId is null) app.Store.ActiveId = Presets.Balanced;
            Add("main", () => true, () => ShowUnseen(main));
            Add("main shot", () => Held(3), () => SaveWindow(main, dir, "wyvern-main"));
            MonitorForm? monitor = null;
            Add("monitor", () => true, () => { monitor = new MonitorForm(app); ShowUnseen(monitor); });
            Add("monitor shot", () => Held(150), () => { SaveWindow(monitor!, dir, "wyvern-monitor"); monitor!.Close(); });
            SettingsForm? settings = null;
            Add("settings", () => true, () => { settings = new SettingsForm(app); ShowUnseen(settings); });
            Add("settings shot", () => Held(2), () => { SaveWindow(settings!, dir, "wyvern-settings"); settings!.Close(); });
            Add("profiles", () => true, () => { profiles = new ProfilesForm(app); ShowUnseen(profiles); });
            Add("cpu shot", () => Held(3), () =>
            {
                SaveWindow(profiles!, dir, "wyvern-edit-profile-cpu");
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                typeof(ProfilesForm).GetField("gpuTab", flags)!.SetValue(profiles, true);
                typeof(ProfilesForm).GetMethod("Sync", flags, Type.EmptyTypes)!.Invoke(profiles, null);
            });
            Add("gpu shot", () => Held(2), () => SaveWindow(profiles!, dir, "wyvern-edit-profile-gpu"));
        }
        else if (afterSetUp)
        {
            Add("main", () => true, () => ShowUnseen(main));
            Add("main shot", () => Held(2.5), () => Save(main, dir, "9-main-window-after-set-up"));
            // The look with a profile in use (the flag only: nothing is applied to the simulated laptop).
            MainForm? picked = null;
            Add("picked", () => true, () => { app.Store.ActiveId = Presets.Balanced; picked = new MainForm(app); ShowUnseen(picked); });
            CommandPalette? palette = null;
            Add("picked shot", () => Held(1.5), () => { Save(picked!, dir, "9b-main-window-profile-in-use"); palette = picked!.ShowPalette(unseen: true); });
            Add("palette shot", () => Held(1), () => { Save(palette!, dir, "9c-command-palette"); palette!.Close(); picked!.Close(); app.Store.ActiveId = null; });
            Add("profiles", () => true, () => { profiles = new ProfilesForm(app); ShowUnseen(profiles); });
            Add("profiles shot", () => Held(2.5), () => Save(profiles!, dir, "10-fan-curves-with-rpm"));
            // The same window on the Extreme profile (crowded curve points), with the clock slider at a few positions.
            ProfilesForm? extreme = null;
            Add("extreme", () => true, () => { app.Store.ActiveId = Presets.Extreme; extreme = new ProfilesForm(app); ShowUnseen(extreme); });
            Add("extreme shot", () => Held(2), () => Save(extreme!, dir, "10b-edit-profile-extreme"));
            foreach (var step in new[] { 30, 12 })
            {
                Add("clock " + step, () => true, () =>
                {
                    var slider = (RSlider)typeof(ProfilesForm).GetField("sliderClock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(extreme)!;
                    slider.Value = step;
                });
                Add("clock shot " + step, () => Held(1), () => Save(extreme!, dir, "10c-edit-profile-clock-" + step));
            }
            Add("extreme close", () => true, () => { extreme!.Close(); app.Store.ActiveId = null; });
            // Auto mode as the window shows it (the flag only: nothing is applied, the simulated laptop isn't switched).
            MainForm? autoMain = null;
            Add("auto", () => true, () => { app.Settings.AutoMode = true; autoMain = new MainForm(app); ShowUnseen(autoMain); });
            Add("auto main shot", () => Held(1.5), () => { Save(autoMain!, dir, "11-main-window-auto-mode"); app.Settings.AutoMode = false; autoMain!.Close(); });
            AutoProfilesForm? auto = null;
            Add("auto profiles", () => true, () => { auto = new AutoProfilesForm(app); ShowUnseen(auto); });
            Add("auto profiles shot", () => Held(1.5), () => Save(auto!, dir, "12-auto-profiles"));
        }
        else
        {
            // The first start as it really goes: the app opens its window, and the calibration opens by itself.
            void Must(bool good, string problem) { if (!good) throw new InvalidOperationException(problem); }
            // A new laptop, even a hot one: until the user picks something or the calibration runs, nothing is written.
            Add("hot", () => true, () => { DemoWmi2.CpuTemp = 97; app.ShowMain(); });
            Add("hot main shot", () => Held(2.5), () => Save(app.DemoMain!, dir, "1-main-window-first-start"));
            Add("nothing written", () => Held(12), () =>
            {
                Must(app.DemoCalibration is null, "the calibration started on a hot laptop");
                DemoWmi2.CpuTemp = 47;
                if (DemoWmi2.Writes > 0) throw new InvalidOperationException($"{DemoWmi2.Writes} writes before the user did anything");
                if (app.CalibrationLine is null) throw new InvalidOperationException("no calibration line on a new laptop");
                Must(DemoHid.Reports == 0, "the RGB keyboard was changed before the user did anything");
            });
            CalibrateForm? cal = null;
            Add("opened again", () => true, () => app.ShowMain());
            Add("calibration opened by itself", () => app.DemoCalibration is { DemoRunning: true }, () => cal = app.DemoCalibration);
            Add("calibrating fans", () => cal!.DemoLine("fanControl") == "Running" && Held(0.7), () => Save(cal!, dir, "2-calibration-running"));
            Add("calibrated", () => !cal!.DemoRunning, () =>
            {
                Save(cal!, dir, "2b-calibration-done");
                if (app.Settings.Calibration?.Firmware != app.FirmwareId) throw new InvalidOperationException("the calibration wasn't remembered: " + cal!.DemoResult);
                if (!DemoWmi2.AsFound) throw new InvalidOperationException("the calibration left something changed");
                app.DemoMain!.Close(); // closed meanwhile: "Open Wyvern" must still open it
                cal!.DemoClickMain();
                Must(app.DemoMain is { IsDisposed: false, Visible: true }, "\"Open Wyvern\" didn't open the main window");
                Must(app.CalibrationLine is null, "the calibration line is still there");
            });
            // Closed half-way and started again right away: the new run must not be ended by the old one.
            Add("again", () => !app.DemoCheckRunning, () => { app.ShowCalibration(); cal = app.DemoCalibration; });
            Add("closed and again", () => cal!.DemoLine("fanControl") == "Running" && Held(0.7), () =>
            {
                DemoWmi2.RgbKeyboard = true;
                cal!.DemoClickMain();
                app.ShowCalibration();
                cal = app.DemoCalibration;
            });
            Add("running on", () => cal!.DemoLine("shiftMode") == "Works" && Held(1.5), () => Must(app.DemoCheckRunning, "the closed run ended the new one"));
            Add("not all available", () => !cal!.DemoRunning, () =>
            {
                Save(cal!, dir, "2d-calibration-not-all-available");
                Must(cal!.DemoLine("kbdBacklight") == "NotAvailable" && cal.DemoLine("fanControl") == "Works", "expected only the keyboard light missing: " + cal.DemoResult);
                Must(app.NotOnThisLaptop("kbdBacklight") && DemoWmi2.AsFound, "the result wasn't remembered, or something is still changed");
                cal.DemoClickMain();
            });
            Add("not all main shot", () => Held(1), () => { Save(app.DemoMain!, dir, "2e-main-window-no-keyboard-light"); DemoWmi2.RgbKeyboard = false; });
            Add("skipped", () => true, () => { app.ShowCalibration(); cal = app.DemoCalibration; });
            Add("skip", () => cal!.DemoLine("fanControl") == "Running" && Held(0.7), () => app.StopCalibration());
            Add("skipped shot", () => !cal!.DemoRunning, () =>
            {
                Save(cal!, dir, "2c-calibration-skipped");
                if (!DemoWmi2.AsFound) throw new InvalidOperationException("skipping the calibration left something changed");
                cal!.DemoClickMain();
            });
            // A setting changed while it runs: that ends it, and the new value is what the laptop holds. (Not a profile: that
            // would also set this PC's own Windows power plan.)
            Add("interrupted", () => true, () => { app.ShowCalibration(); cal = app.DemoCalibration; });
            Add("change a setting", () => cal!.DemoLine("fanControl") == "Running" && Held(0.7), () => app.SetSetting("shiftMode", 0xC4, "Level"));
            Add("setting in force", () => !cal!.DemoRunning && !app.Busy && Held(1), () =>
            {
                Save(cal!, dir, "2f-calibration-interrupted");
                Must(DemoWmi2.Level == 0xC4, $"level 0x{DemoWmi2.Level:X2} after setting it during the calibration");
                cal!.DemoClickMain();
                app.SetSetting("shiftMode", 0xC1, "Level");
            });
            Add("restored", () => !app.Busy && Held(1), () =>
            {
                Must(DemoWmi2.AsFound, "something is still changed");
                app.SetKeyboardLightWorks(true);
                app.DemoMain!.Close();
            });
            MainForm? ready = null;
            Add("ready main", () => true, () => { ready = new MainForm(app); ShowUnseen(ready); });
            Add("ready main shot", () => Held(2), () => { Save(ready!, dir, "3-main-window-calibrated"); ready!.Close(); });
            if (!DemoHid.Present)
            {
                KeyboardNoteForm? note = null;
                Add("keyboard note", () => true, () => { app.ShowKeyboard(); note = Application.OpenForms.OfType<KeyboardNoteForm>().Single(); });
                Add("keyboard note shot", () => Held(1), () => { Save(note!, dir, "3c-keyboard-note"); note!.Close(); });
            }
            if (DemoHid.Present)
            {
                Add("firmware light first", () => true, () => app.SetBacklight(2));
                Add("colour", () => !app.Busy && Held(1), () =>
                {
                    Must(DemoHid.Reports == 0 && app.BacklightLevel == 2, "the brightness buttons went to the chip before a colour was picked");
                    app.SetKeyboardLight(new WyvernCenter.Core.Keyboard.LightColor[] { new(0, 0, 255), new(0, 0, 255), new(0, 0, 255), new(0, 0, 255) }, 2);
                });
                Add("dimmed", () => !app.Busy && Held(1), () => { Must(DemoHid.Reports == 2, $"{DemoHid.Reports} reports for a colour"); app.SetBacklight(3); });
                Add("rgb main", () => !app.Busy && Held(1), () =>
                {
                    Must(DemoHid.Reports == 4 && app.Settings.KeyboardLight is { Level: 3, Colors: { Length: 4 } }, "the brightness wasn't sent or remembered");
                    ready = new MainForm(app);
                    ShowUnseen(ready);
                });
                Add("rgb main shot", () => Held(2), () => { Save(ready!, dir, "3a-main-window-rgb-keyboard"); ready!.Close(); });
                KeyboardForm? keys = null;
                Add("keyboard window", () => true, () =>
                {
                    app.ShowKeyboard();
                    keys = Application.OpenForms.OfType<KeyboardForm>().Single();
                    keys.DemoPick(null, new(255, 0, 0));
                });
                Add("zone colour", () => !app.Busy && Held(1), () => keys!.DemoPick(3, new(64, 128, 255)));
                Add("keyboard shot", () => !app.Busy && Held(1), () =>
                {
                    Must(DemoHid.Reports == 14 && app.Settings.KeyboardLight!.Colors.SequenceEqual(new[] { "#FF0000", "#FF0000", "#FF0000", "#4080FF" }),
                        $"zones: {DemoHid.Reports} reports, {string.Join(" ", app.Settings.KeyboardLight!.Colors)}");
                    Save(keys!, dir, "3c-keyboard-colours");
                    app.ForgetKeyboardLight();
                });
                Add("keyboard forgotten", () => !app.Busy && Held(1), () =>
                {
                    Must(DemoHid.Reports == 15 && app.Settings.KeyboardLight is null, "the keyboard didn't go back to its own lighting");
                    keys!.Close();
                });
            }
            SettingsForm? settings = null;
            Add("settings", () => true, () => { settings = new SettingsForm(app); ShowUnseen(settings); });
            Add("settings shot", () => Held(1), () => { Save(settings!, dir, "3b-settings"); settings!.Close(); });
            Add("check", () => true, () => { v = new VerifyForm(app); ShowUnseen(v); });
            Add("intro shot", () => Held(1), () => { Save(v!, dir, "4-check-start"); v!.DemoClickPrimary(); });
            Title("Temperatures and fans", () => { Save(v!, dir, "4b-check-readings"); v!.DemoClickPrimary(); }, "Next");
            Title("Short tests", () => { Save(v!, dir, "4c-check-consent"); v!.DemoClickPrimary(); });
            Title("Keyboard light", () => v!.DemoClickPrimary(), "Test it");
            Add("light question", () => v!.DemoQuestion.StartsWith("Did the keyboard", StringComparison.Ordinal), () => { Save(v!, dir, "5-check-keyboard"); v!.DemoAnswer(StepAnswer.No); });
            Title("Keyboard light", () =>
            {
                if (app.KeyboardLightFits) throw new InvalidOperationException("a No to the keyboard light wasn't remembered");
                app.SetKeyboardLightWorks(true);
                v!.DemoClickPrimary();
            }, "Next");
            Title("Performance level", () => { Save(v!, dir, "5b-check-level"); v!.DemoSkip(); }, "Test it");
            Title("Cooler Boost", () => v!.DemoClickPrimary(), "Test it");
            Title("Cooler Boost", () => { Save(v!, dir, "6-check-cooler-boost"); v!.DemoClickPrimary(); }, "Next");
            Title("Battery charge limit", () => v!.DemoClickPrimary(), "Test it");
            Title("Battery charge limit", () => { Save(v!, dir, "6b-check-charge"); v!.DemoClickPrimary(); }, "Next");
            Form? send = null;
            Title("Thank you!", () =>
            {
                Save(v!, dir, "8-check-done");
                if (!DemoWmi2.AsFound) throw new InvalidOperationException("the check left something changed");
                // The send window, as "Send report…" opens it (shown here without the clipboard or a real report folder).
                send = ReportDialog.Create(app, Demo.DataDir, "## Wyvern Center support report\n");
                ShowUnseen(send);
            }, "Send report…");
            Add("send window", () => Held(1), () =>
            {
                Save(send!, dir, "8b-send-report-window");
                // Example of what Wyvern learns about the fans in use (demo data), so the second run shows RPM in the editor.
                app.Settings.FanLearning = new WyvernCenter.Core.Features.FanLearning
                {
                    Firmware = app.FirmwareId,
                    Rpm = { [0xC1] = new Dictionary<int, int> { [40] = 2400, [70] = 3500, [100] = 4600, [130] = 5600, [150] = 6200 } },
                };
                app.Settings.Save();
            });
        }

        var started = DateTime.Now;
        var stepStarted = DateTime.Now;
        var timer = new System.Windows.Forms.Timer { Interval = 150 };
        void Finish(string? problem)
        {
            timer.Stop();
            if (problem is not null) File.WriteAllText(Path.Combine(dir, afterSetUp ? "problem-2.txt" : "problem.txt"), problem);
            Environment.Exit(problem is null ? 0 : 1);
        }
        timer.Tick += (_, _) =>
        {
            try
            {
                if (steps.Count == 0) { Finish(null); return; }
                var step = steps.Peek();
                if ((DateTime.Now - stepStarted).TotalSeconds > (Site ? 200 : 40))
                {
                    Finish($"stuck at '{step.Name}' after {(DateTime.Now - started).TotalSeconds:F0} s; calibration lines {app.DemoCalibration?.DemoLines}; wizard shows title '{v?.DemoTitle}', " +
                           $"live '{v?.DemoLive}', primary '{v?.DemoPrimary}'");
                    return;
                }
                if (!step.Ready()) return;
                steps.Dequeue();
                hold = null;
                stepStarted = DateTime.Now;
                step.Act();
            }
            catch (Exception ex) { Finish(ex.ToString()); }
        };
        Directory.CreateDirectory(dir);
        timer.Start();
    }
}

/// <summary>With --rgb: a 4-zone RGB keyboard that remembers what it was sent.</summary>
internal sealed class DemoHid : WyvernCenter.Core.Keyboard.IHid, WyvernCenter.Core.Keyboard.IHidLink
{
    public static bool Present;
    public static volatile int Reports;
    public IReadOnlyList<WyvernCenter.Core.Keyboard.HidDevice> List(IReadOnlySet<int> vendors) => !Present
        ? Array.Empty<WyvernCenter.Core.Keyboard.HidDevice>()
        : new[] { new WyvernCenter.Core.Keyboard.HidDevice("demo", 0x1462, 0x1601, 0x0100, 0x00FF, 1, 64, 0) };
    public WyvernCenter.Core.Keyboard.IHidLink Open(WyvernCenter.Core.Keyboard.HidDevice device) => this;
    public void SetFeature(byte[] report) => Reports++;
    public void Dispose() { }
}

/// <summary>
/// A pretend 12th-gen MSI laptop for <see cref="Demo"/>: EC RAM, fan curve blocks and a fan that spins up and down.
/// Custom curves follow fan mode 0x4D (MSI Center's value), the fan speeds up with the curve's first point, Cooler Boost
/// runs it at full speed.
/// </summary>
internal sealed class DemoWmi2 : IWmi2Transport
{
    private const string Firmware = "17L5IMS1.105" + "09122024" + "10:11:12";
    private readonly byte[] _ram = new byte[256];
    private readonly byte[][] _fan =
    {
        Array.Empty<byte>(),
        new byte[] { 0x28, 0, 40, 50, 60, 70, 80, 85 },
        new byte[] { 0x00, 0, 40, 50, 60, 70, 80, 85 },
    };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Random _noise = new(7);
    private double _rpm = 2400, _last;

    /// <summary>For RunShots: a hot laptop, how much was written, and whether everything is as it was at the start.</summary>
    public static volatile byte CpuTemp = 47;
    public static volatile int Writes;
    /// <summary>The firmware interface's version, and a keyboard whose light isn't at the usual byte.</summary>
    public static volatile byte Major = 2;
    public static volatile bool RgbKeyboard;
    public static int Level => current!._ram[0xD2];
    public static bool AsFound => current is { } d && Watched.All(a => d._ram[a] == d._found[a])
        && d._fan[1].AsSpan(1).SequenceEqual(new byte[] { 0, 40, 50, 60, 70, 80, 85 });
    private static readonly int[] Watched = { 0x98, 0xD2, 0xD3, 0xD4, 0xD7 };
    private static DemoWmi2? current;
    private readonly byte[] _found;

    public DemoWmi2()
    {
        current = this;
        _ram[0x68] = 47;    // CPU temperature
        _ram[0x71] = 40;    // fan duty
        _ram[0x98] = 0x06;  // Cooler Boost off
        _ram[0xD2] = 0xC1;  // MSI level: normal
        _ram[0xD3] = 0x83;  // keyboard light 3
        _ram[0xD4] = 0x0D;  // fans: auto
        _ram[0xD7] = 0x80;  // charge limit never set
        Encoding.ASCII.GetBytes(Firmware).CopyTo(_ram, 0xA0);
        _found = (byte[])_ram.Clone();
    }

    private int Rpm()
    {
        var target = (_ram[0x98] & 0x80) != 0 ? 6233 : _ram[0xD4] == 0x4D ? Math.Max(2400, _fan[1][1] * 41.0) : 2400;
        var now = _clock.Elapsed.TotalSeconds;
        _rpm += (target - _rpm) * (1 - Math.Exp(-(now - _last) / 1.4));
        _last = now;
        return (int)Math.Max(0, _rpm + _noise.Next(-12, 13));
    }

    public byte[] Call(Wmi2Method method, byte[] input)
    {
        lock (_ram)
        {
            var output = new byte[32];
            output[0] = 1;
            if (method is Wmi2Method.SetData or Wmi2Method.SetFan) Writes++;
            _ram[0x68] = CpuTemp;
            switch (method)
            {
                case Wmi2Method.GetWmi: output[1] = Major; output[2] = 8; break;
                case Wmi2Method.GetEc: output[1] = 0x81; Encoding.ASCII.GetBytes(Firmware).CopyTo(output, 2); break;
                case Wmi2Method.GetData when input[0] == 0x68 && Demo.Site:
                    // A CPU temperature that moves like a real one for the website's graphs.
                    var t = _clock.Elapsed.TotalSeconds;
                    output[1] = (byte)Math.Round(54 + 5 * Math.Sin(t / 11) + 2 * Math.Sin(t / 3.1) + _noise.Next(-1, 2));
                    break;
                case Wmi2Method.GetData when input[0] == 0xD3 && RgbKeyboard: output[1] = 0x14; break;
                case Wmi2Method.GetData: output[1] = _ram[input[0]]; break;
                case Wmi2Method.SetData: _ram[input[0]] = input[1]; break;
                case Wmi2Method.GetFan when input[0] == 0:
                    var raw = 480000 / Math.Max(1, Rpm());
                    output[1] = (byte)(raw >> 8);
                    output[2] = (byte)raw;
                    break;
                case Wmi2Method.GetFan when input[0] is 1 or 2: _fan[input[0]].CopyTo(output, 1); break;
                case Wmi2Method.SetFan when input[0] is 1 or 2: Array.Copy(input, 1, _fan[input[0]], 0, Wmi2Ec.FanBlockLength); break;
            }
            return output;
        }
    }
}
#endif
