using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Safety;

namespace WyvernCenter;

public sealed class AppSettings
{
    public static readonly string Dir = SecureStorage.DataDir;
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    /// <summary>The profile in use; null until the user picks one (nothing is written before that).</summary>
    public string? ActiveProfile { get; set; }
    public List<Profile>? Profiles { get; set; }
    public bool AutoSwitchEnabled { get; set; }
    public string? ProfileOnAc { get; set; }
    public string? ProfileOnBattery { get; set; }
    public bool RefreshAuto { get; set; }
    /// <summary>Auto mode: the profile follows what the laptop is doing (off until the user turns it on).</summary>
    public bool AutoMode { get; set; }
    /// <summary>Which profile Auto mode uses per activity, on the charger and on battery.</summary>
    public WyvernCenter.Core.Features.AutoProfiles? AutoProfiles { get; set; }
    /// <summary>
    /// What Wyvern learned about this laptop's fans in normal use (RPM per curve value, whether the firmware follows
    /// the curve, per MSI level); bound to its firmware. Replaces 0.5.7's "FanCalibration" (an older settings file's
    /// entry is ignored when read).
    /// </summary>
    public WyvernCenter.Core.Features.FanLearning? FanLearning { get; set; }
    /// <summary>The one-time note about 0.5.8's fan-curve change (MSI's full range, the 7th point) was shown.</summary>
    public bool FanRuleNoticeShown { get; set; }
    /// <summary>Battery charge limit through MSI's Dragon Center service (WMI v1 laptops): started only for the change.</summary>
    public bool UseMsiService { get; set; }
    /// <summary>The charge limit the user last set (put back at start-up if the laptop lost it, e.g. after a full power-off).</summary>
    public int? ChargeLimit { get; set; }
    /// <summary>The NVIDIA GPU's limits, read once (reading them wakes the GPU). Null until found.</summary>
    public GpuLimits? GpuLimits { get; set; }
    /// <summary>Before 0.6.2: one original power mode for both power sources; moved to <see cref="PowerModeOriginals"/>.</summary>
    public PowerOverlay? OriginalPowerMode { get; set; }
    /// <summary>Ask GitHub at start-up and once a day whether a newer release is out (only Wyvern's version number is sent).</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>When the last update check got an answer (local time, shown in Settings).</summary>
    public DateTime? LastUpdateCheck { get; set; }
    /// <summary>The release tag the user chose to skip in the update window.</summary>
    public string? UpdateSkipped { get; set; }
    /// <summary>When the update window last came up (local time): once a day at most.</summary>
    public DateTime? UpdateShownAt { get; set; }
    /// <summary>UI scale in percent (70–125), like D-Helper.</summary>
    public int UiScale { get; set; } = 100;
    /// <summary>Profile hotkey: RegisterHotKey modifiers and virtual key (default Ctrl + Alt + Shift + P).</summary>
    public uint HotkeyModifiers { get; set; } = HotkeyDefaults.Profile.Modifiers;
    public int HotkeyKey { get; set; } = HotkeyDefaults.Profile.Key;

    /// <summary>In-game overlay: shown, background opacity (0–90 %), corner (0 TL, 1 TR, 2 BL, 3 BR), lines, hotkey (Ctrl + Alt + Shift + O).</summary>
    public bool OverlayOn { get; set; }
    public int OverlayOpacity { get; set; } = 45;
    public int OverlayCorner { get; set; }
    public bool OverlayFps { get; set; } = true;
    public bool OverlayCpu { get; set; } = true;
    public bool OverlayGpu { get; set; } = true;
    public bool OverlaySys { get; set; } = true;
    public bool OverlayPower { get; set; } = true;
    public bool OverlayGraph { get; set; } = true;
    public uint OverlayHotkeyModifiers { get; set; } = HotkeyDefaults.Overlay.Modifiers;
    public int OverlayHotkeyKey { get; set; } = HotkeyDefaults.Overlay.Key;
    /// <summary>The default hotkeys were checked once against this keyboard (a combination that types a letter was replaced).</summary>
    public bool HotkeysSettled { get; set; }
    /// <summary>That check replaced this hotkey, and Settings hasn't shown it yet.</summary>
    public bool ProfileHotkeyMoved { get; set; }
    public bool OverlayHotkeyMoved { get; set; }

    /// <summary>The note that the saved original settings were damaged was shown.</summary>
    public bool LostOriginalsTold { get; set; }

    /// <summary>What is known about custom fan curves on this laptop (which mode works, where they aren't followed); bound to its firmware.</summary>
    public WyvernCenter.Core.Features.FanMemory? FanMemory { get; set; }
    /// <summary>The Start-menu shortcut was made (or was there already): never made again, so deleting it sticks.</summary>
    public bool StartMenuShortcutMade { get; set; }
    /// <summary>Windows' power mode for the charger and for battery, each from before Wyvern first changed it.</summary>
    public WyvernCenter.Core.Features.PowerModeOriginals? PowerModeOriginals { get; set; }
    /// <summary>
    /// The user switched "Allow changes" off. Control is on unless they did: up to 0.6.1 an unknown model needed an
    /// opt-in ("ExperimentalFirmware", ignored now), so an older file without this means on.
    /// </summary>
    public bool ChangesOff { get; set; }
    /// <summary>What the last finished calibration found; null until one has finished.</summary>
    public WyvernCenter.Core.Verify.CalibrationRecord? Calibration { get; set; }
    /// <summary>The firmware a calibration was last started on, saved before it starts: it never starts by itself twice.</summary>
    public string? CalibrationStartedOn { get; set; }
    /// <summary>The firmware on which the user closed the "Calibrate my laptop" line.</summary>
    public string? CalibrationHiddenOn { get; set; }
    /// <summary>The firmware on which the owner said the keyboard light doesn't change (its buttons are hidden).</summary>
    public string? KeyboardLightDeadOn { get; set; }
    /// <summary>The colour picked for an RGB keyboard; null until the user picks one.</summary>
    public KeyboardLightChoice? KeyboardLight { get; set; }

    // v0.2.0 fields, read once for migration and then dropped from the file.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Mode { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ModeOnAc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ModeOnBattery { get; set; }
    /// <summary>Up to 0.6.1: the firmware of an opt-in. Only tells whose originals an old snapshot file holds.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExperimentalFirmware { get; set; }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
                if (s is not null) return s;
            }
        }
        catch
        {
            try { File.Copy(FilePath, Path.Combine(Dir, "settings.bad.json"), overwrite: true); } catch { }
        }
        return new AppSettings();
    }

    /// <summary>The last save error (null when the last save worked).</summary>
    public static string? SaveError { get; private set; }

    /// <summary>Writes a temp file and swaps it in, so a crash mid-write never leaves a broken settings file. Never throws.</summary>
    public void Save()
    {
        if (!SecureStorage.Ready) return; // fail closed: never write outside the admin-only folder
        try
        {
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Json));
            File.Move(temp, FilePath, overwrite: true);
            SaveError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveError = ex.Message;
        }
    }
}

/// <summary>Run at logon, elevated, without a UAC prompt: a scheduled task with highest privileges.</summary>
public static class StartupTask
{
    private const string TaskName = "Wyvern Center";
    /// <summary>The task's earlier names (MSI-Helper, M-Helper).</summary>
    private static readonly string[] LegacyTaskNames = { "MSI-Helper", "M-Helper" };

    /// <summary>False when Wyvern runs under another account than the person signed in: it would never start for them.</summary>
    private static readonly Lazy<bool> WorksHere = new(() => SessionUser.CanStartAtSignIn(WindowsIdentity.GetCurrent().User?.Value, SessionUser.Sid()));

    /// <summary>Wyvern starts when the person at this desktop signs in.</summary>
    public static bool IsEnabled() => Exists() && WorksHere.Value;

    private static bool Exists() => Schtasks("/Query", "/TN", TaskName) == 0 || LegacyTaskNames.Any(n => Schtasks("/Query", "/TN", n) == 0);

    /// <summary>
    /// Replaces a startup task from before the rename (pointing at Program Files\M-Helper) with the new one, then
    /// removes the old installed copy. Returns a message for the log, or null when there was nothing to do.
    /// </summary>
    public static string? MigrateLegacy()
    {
        var legacy = LegacyTaskNames.Where(n => Schtasks("/Query", "/TN", n) == 0).ToList();
        if (legacy.Count == 0) return null;
        if (Set(true) is { } error)
        {
            // Never leave an old copy starting at logon next to this one: switch its task off, and say so.
            foreach (var n in legacy) Schtasks("/Change", "/TN", n, "/DISABLE");
            return "The old startup task was switched off (" + error + "). Turn on Settings → Startup again from an installed build.";
        }
        foreach (var n in legacy) Schtasks("/Delete", "/TN", n, "/F");
        try
        {
            // Only the program files earlier versions installed; the "data" marker file stays, so an old copy runs read-only.
            var running = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
            foreach (var dir in SecureStorage.LegacyInstallDirs.Where(d => !string.Equals(running, d, StringComparison.OrdinalIgnoreCase)))
                foreach (var name in SecureStorage.NativeCompanions.Append("MSI-Helper.exe").Append("M-Helper.exe"))
                {
                    var f = Path.Combine(dir, name);
                    if (File.Exists(f)) File.Delete(f);
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "startup task migrated; old copy not removed yet: " + ex.Message;
        }
        return "startup task migrated to " + TaskName;
    }

    /// <summary>
    /// Enabling installs this build to Program Files first: an elevated logon task must never point at a file a
    /// normal user can replace (e.g. a build on the Desktop).
    /// </summary>
    /// <returns>null on success, otherwise a message for the user.</returns>
    public static string? Set(bool enabled)
    {
        if (!enabled)
        {
            foreach (var n in LegacyTaskNames) Schtasks("/Delete", "/TN", n, "/F");
            return Schtasks("/Delete", "/TN", TaskName, "/F") == 0 || !Exists() ? null : "Could not remove the startup task.";
        }
        if (!WorksHere.Value)
            return "Wyvern Center can't start by itself on this Windows account. It needs an administrator, and you opened it with a different " +
                   "account's password, which Windows can't ask for while you sign in.\n\nOpen it yourself after signing in, or use an administrator account.";
        string exe;
        try { exe = SecureStorage.Install(); }
        catch (Exception ex) { return ex.Message; }
        return Create(exe) ? null : "Could not create the startup task.";
    }

    /// <summary>
    /// Rebuilds a task made by an older version (schtasks defaults: no start on battery, stopped when unplugged or
    /// after 72 hours). Returns a message for the log, or null when there was nothing to do.
    /// </summary>
    public static string? RepairIfOld()
    {
        var (code, xml) = SchtasksOutput("/Query", "/TN", TaskName, "/XML");
        if (code != 0 || !StartupTaskXml.NeedsRepair(xml)) return null;
        // Only ever point the elevated task at the installed copy in Program Files.
        var exe = SecureStorage.RunningInstalled ? SecureStorage.StartPath : Path.Combine(SecureStorage.InstallDir, "WyvernCenter.exe");
        if (!xml.Contains(exe, StringComparison.OrdinalIgnoreCase) || !File.Exists(exe)) return null;
        return Create(exe) ? "startup task rebuilt (starts on battery, no time limit)" : "startup task could not be rebuilt";
    }

    /// <summary>
    /// When the installed copy runs from a version folder and the startup task starts something else (a version folder's
    /// exe from before the launcher existed), points the task at the launcher, or at this exe when there is no launcher.
    /// Returns a message for the log, or null.
    /// </summary>
    public static string? FollowRunningCopy()
    {
        if (!SecureStorage.RunningInstalled) return null;
        var (code, xml) = SchtasksOutput("/Query", "/TN", TaskName, "/XML");
        var exe = SecureStorage.StartPath;
        if (code != 0 || xml.Contains("\"" + exe + "\"", StringComparison.OrdinalIgnoreCase)) return null;
        return Create(exe) ? "startup task now starts " + exe : "startup task could not be pointed at " + exe;
    }

    /// <summary>Points an existing startup task at <paramref name="exe"/> (an installed copy). False when there's no task or it failed.</summary>
    public static bool PointAt(string exe) => Schtasks("/Query", "/TN", TaskName) == 0 && Create(exe);

    /// <summary>The XML goes in Program Files (admin-only), so nothing can swap it before schtasks reads it.</summary>
    private static bool Create(string exe)
    {
        var me = WindowsIdentity.GetCurrent();
        var file = Path.Combine(SecureStorage.InstallDir, "startup-task.xml");
        try
        {
            File.WriteAllText(file, StartupTaskXml.Build(exe, me.User!.Value), Encoding.Unicode);
            return Schtasks("/Create", "/TN", TaskName, "/XML", file, "/F") == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    private static int Schtasks(params string[] args) => SchtasksOutput(args).ExitCode;

    private static (int ExitCode, string Output) SchtasksOutput(params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10000)) return (-1, ""); // still busy (a slow sign-in): asking for its exit code would throw
        return (p.ExitCode, output.Wait(1000) ? output.Result : "");
    }
}
