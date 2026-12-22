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
/// through set-up, invisibly and without taking focus, and saves pictures of them.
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
    public static void ShowUnseen(Form f)
    {
        f.ShowInTaskbar = false;
        f.Opacity = 0;
        const int exStyle = -20, noActivate = 0x08000000, toolWindow = 0x80, showNoActivate = 4;
        SetWindowLong(f.Handle, exStyle, GetWindowLong(f.Handle, exStyle) | noActivate | toolWindow);
        ShowWindow(f.Handle, showNoActivate);
    }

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

    /// <summary>One scripted step: when <paramref name="Ready"/> holds, <paramref name="Act"/> runs once.</summary>
    private sealed record Step(string Name, Func<bool> Ready, Action Act);

    public static void RunShots(AppController app, string dir, bool afterSetUp)
    {
        var steps = new Queue<Step>();
        var main = new MainForm(app);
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
            // What the set-up run's last step leaves behind ("Turn on control" + learned fan speeds), without the wizard.
            Add("prep", () => true, () =>
            {
                app.Settings.ExperimentalFirmware = app.FirmwareId;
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
            Add("main", () => true, () => ShowUnseen(main));
            Add("main shot", () => Held(2.5), () => Save(main, dir, "1-main-window-not-set-up"));
            Add("locked curves", () => true, () => { profiles = new ProfilesForm(app); ShowUnseen(profiles); });
            Add("locked curves shot", () => Held(2), () => { Save(profiles!, dir, "1b-fan-curves-locked"); profiles!.Close(); });
            Add("wizard", () => true, () => { v = new VerifyForm(app); ShowUnseen(v); });
            Add("intro shot", () => Held(1), () => { Save(v!, dir, "2-wizard-start"); v!.DemoClickPrimary(); });
            Add("readings", () => v!.DemoTitle == "Temperatures and fans" && v.DemoLive != "", () => { Save(v!, dir, "3-readings"); v!.DemoAnswer(StepAnswer.Yes); });
            Title("Keyboard light key", () => v!.DemoAnswer(StepAnswer.Skipped));
            Title("Cooler Boost button", () => v!.DemoAnswer(StepAnswer.Skipped));
            Title("Short tests", () => v!.DemoClickPrimary());
            Title("Keyboard light (test)", () => v!.DemoAnswer(StepAnswer.Skipped));
            Title("MSI level (measured)", () => { Save(v!, dir, "5-msi-level"); v!.DemoAnswer(StepAnswer.Skipped); });
            Title("Cooler Boost (test)", () => v!.DemoClickPrimary(), "Change it");
            Add("boost changed", () => v!.DemoTitle == "Cooler Boost (test)" && v.DemoLive.StartsWith("Changed", StringComparison.Ordinal), () => v!.DemoAnswer(StepAnswer.Yes));
            Title("Battery charge limit (test)", () => v!.DemoAnswer(StepAnswer.Skipped));
            Form? send = null;
            Title("This laptop is ready", () =>
            {
                Save(v!, dir, "8-ready");
                // The send window, as "Send report…" opens it (shown here without the clipboard or a real report folder).
                send = ReportDialog.Create(app, Demo.DataDir, "## Wyvern Center support report\n");
                ShowUnseen(send);
            });
            Add("send window", () => Held(1), () =>
            {
                Save(send!, dir, "8b-send-report-window");
                // What "Turn on control" does, without the restart: the second run shows the laptop afterwards.
                app.Settings.ExperimentalFirmware = app.FirmwareId;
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
                if ((DateTime.Now - stepStarted).TotalSeconds > (Site ? 200 : 90))
                {
                    Finish($"stuck at '{step.Name}' after {(DateTime.Now - started).TotalSeconds:F0} s; wizard shows title '{v?.DemoTitle}', " +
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

    public DemoWmi2()
    {
        _ram[0x68] = 47;    // CPU temperature
        _ram[0x71] = 40;    // fan duty
        _ram[0x98] = 0x06;  // Cooler Boost off
        _ram[0xD2] = 0xC1;  // MSI level: normal
        _ram[0xD3] = 0x83;  // keyboard light 3
        _ram[0xD4] = 0x0D;  // fans: auto
        _ram[0xD7] = 0x80;  // charge limit never set
        Encoding.ASCII.GetBytes(Firmware).CopyTo(_ram, 0xA0);
    }

    private int Rpm()
    {
        var target = (_ram[0x98] & 0x80) != 0 ? 6233 : _ram[0xD4] == 0x4D ? _fan[1][1] * 60.0 : 2400;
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
            switch (method)
            {
                case Wmi2Method.GetWmi: output[1] = 2; output[2] = 8; break;
                case Wmi2Method.GetEc: output[1] = 0x81; Encoding.ASCII.GetBytes(Firmware).CopyTo(output, 2); break;
                case Wmi2Method.GetData when input[0] == 0x68 && Demo.Site:
                    // A CPU temperature that moves like a real one for the website's graphs.
                    var t = _clock.Elapsed.TotalSeconds;
                    output[1] = (byte)Math.Round(54 + 5 * Math.Sin(t / 11) + 2 * Math.Sin(t / 3.1) + _noise.Next(-1, 2));
                    break;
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
