using System.Security.Principal;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Monitoring;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter;

/// <summary>The support report: what is remembered for it while Wyvern runs, and putting it together. Reads only.</summary>
public sealed partial class AppController
{
    private readonly WriteHistory writeHistory = new();
    private FanResponseWatch fanResponse = new();   // hardware queue only
    private string CheckFile => Path.Combine(AppSettings.Dir, "verify.json");

    /// <summary>Hardware queue: keeps the check's results with the versions they were made on.</summary>
    private void SaveCheck(IReadOnlyList<VerifyResult> results, CheckKind kind)
    {
        fanResponse.End();
        try
        {
            File.WriteAllText(CheckFile, new SavedCheck(Version, FirmwareId, DateTime.Now, results, fanResponse.Results,
                writeHistory.Snapshot().Where(w => !w.Ok).TakeLast(10).ToList(), kind).ToJson());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Append("verify: couldn't save the results: " + ex.Message); }
        fanResponse = new();
    }

    /// <summary>The last check, also one saved by an older version; null when there is none (or it can't be read).</summary>
    private SavedCheck? LoadCheck()
    {
        try
        {
            if (File.Exists(CheckFile) && SavedCheck.FromJson(File.ReadAllText(CheckFile)) is { } saved) return saved;
            return File.Exists(VerifyFile) ? SavedCheck.FromMarkdown(File.ReadAllText(VerifyFile)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private IReadOnlyList<SupportReport.Fan> FansNow() => new[] { "cpu", "gpu" }.Select(side => new SupportReport.Fan(side.ToUpperInvariant(),
        Ec.TryGet($"{side}Fan"), FanRpm.FromTach(Ec.TryGet($"{side}FanTachLo"), Ec.TryGet($"{side}FanTachHi")),
        Ec.TryGet($"{side}Temp") is > 0 and int t ? t : null)).ToList();

    private SupportReport.State StateNow()
    {
        static T? Try<T>(Func<T?> read) { try { return read(); } catch { return default; } }
        var power = SystemInformation.PowerStatus;
        var ac = power.PowerLineStatus != PowerLineStatus.Offline;
        // A preset by its name; the user's own profiles only as "custom": their names are personal.
        var active = Store.ActiveId is not { } id ? "none" : Presets.Ids.Contains(id) ? id : "custom";
        return new SupportReport.State(
            wmi2 is not null ? "WMI v2" : scmTransport is GuidScmTransport ? "WMI v1 by firmware GUID" : scmTransport is WmiScmTransport ? "WMI v1 classes" : "nothing",
            !Ec.ReadOnlyMode,
            power.PowerLineStatus switch { PowerLineStatus.Online => "charger", PowerLineStatus.Offline => "battery", _ => "unknown" },
            power.BatteryLifePercent is >= 0 and <= 1 and var share ? (int)Math.Round(share * 100) : null,
            Try<PowerOverlay?>(() => overlay.Get())?.ToString() ?? "unknown",
            Try<int?>(() => cpu.GetMaxState(ac)), Try<int?>(() => cpu.GetMaxFrequency(ac)),
            active, applied?.TempTargetC, FailsafeEngaged, MaxCoolingOn);
    }

    /// <summary>
    /// Saves a support report (and the ACPI DSDT table) and opens its folder. Reads the hardware only.
    /// <paramref name="done"/> gets the folder, or an error message, on the UI thread.
    /// </summary>
    /// <param name="open">Open the report's folder afterwards (not when the report is being sent instead).</param>
    public void CreateSupportReport(Action<string?, string?> done, bool open = true) => hw.Enqueue(() =>
    {
        try
        {
            var folder = WriteSupportReport();
            Post(() => done(folder, null));
            if (!open) return;
            // Full path: this process is elevated, and a bare name would also search the app's (maybe user-writable) folder.
            try { System.Diagnostics.Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{folder}\""); }
            catch { }
        }
        catch (Exception ex)
        {
            Post(() => done(null, ex.Message));
        }
    });

    /// <summary>
    /// Creates the support report without opening anything, for the "Send support report" window.
    /// <paramref name="done"/> on the UI thread: the folder and report.md's text, or an error.
    /// </summary>
    public void PrepareSupportReport(Action<string?, string?, string?> done) => CreateSupportReport((folder, error) =>
    {
        if (folder is null) { done(null, null, error); return; }
        try { done(folder, File.ReadAllText(Path.Combine(folder, "report.md")), null); }
        catch (Exception ex) { done(null, null, ex.Message); }
    }, open: false);

    /// <summary>Opens a saved report's folder in Explorer. Only folders under Wyvern's own reports folder.</summary>
    public void OpenReportFolder(string folder)
    {
        try
        {
            var full = Path.GetFullPath(folder);
            var root = Path.GetFullPath(AppSettings.Dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(full)) return;
            // Full path: this process is elevated, and a bare name would also search the app's (maybe user-writable) folder.
            System.Diagnostics.Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{full}\"")?.Dispose();
        }
        catch { }
    }

    private string WriteSupportReport()
    {
        string Wmi(string cls, string prop, string where = "")
        {
            try
            {
                using var s = new System.Management.ManagementObjectSearcher($"SELECT {prop} FROM {cls}{where}");
                return string.Join(" + ", s.Get().Cast<System.Management.ManagementBaseObject>().Select(o => { using (o) return (o[prop]?.ToString() ?? "").Trim(); }).Where(v => v != ""));
            }
            catch { return "?"; }
        }
        var scm = SupportReport.ClassesToDump.ToDictionary(c => c, c =>
        {
            try { return scmTransport.ReadAll(c); } catch { return (IReadOnlyList<int>?)null; }
        });
        // Only what is installed; "running" is what the conclusions look for (MsiServices.Describe's word).
        var services = MsiServices.Installed(serviceControl, MsiServices.Known).Select(s => (s.Name, MsiServices.Describe(s))).ToList();
        var model = Wmi("Win32_ComputerSystem", "Model");
        var name = string.Concat($"{LaptopName.Of(model, Wmi("Win32_BaseBoard", "Product")) ?? "MSI laptop"} {DateTime.Now:yyyy-MM-dd HHmm}".Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        // Written inside the admin-only data folder, never to a user-writable place like the Desktop: this process is
        // elevated, and a non-admin could swap such a folder for a link into a protected one. The user gets read access
        // to just this report folder so they can attach the files.
        if (!SecureStorage.Ready) throw new InvalidOperationException("the data folder isn't available");
        var folder = Path.Combine(AppSettings.Dir, "reports", name);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);
        if (WindowsIdentity.GetCurrent().User is { } me)
        {
            var info = new DirectoryInfo(folder);
            var acl = info.GetAccessControl();
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me,
                System.Security.AccessControl.FileSystemRights.ReadAndExecute,
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
            info.SetAccessControl(acl);
        }
        var dsdt = SupportReport.ReadDsdt();
        if (dsdt is not null) File.WriteAllBytes(Path.Combine(folder, "dsdt.aml"), dsdt);
        var report = new SupportReport.Info(Version, Wmi("Win32_ComputerSystem", "Manufacturer"), model, Wmi("Win32_ComputerSystem", "SystemFamily"),
            Wmi("Win32_BaseBoard", "Product"), Wmi("Win32_BIOS", "SMBIOSBIOSVersion"), Wmi("Win32_Processor", "Name"),
            // Real GPUs only: virtual display adapters (remote-desktop and second-screen apps) would list the user's software.
            Wmi("Win32_VideoController", "Name", " WHERE PNPDeviceID LIKE 'PCI%'").Split(" + "), FirmwareId, Support, Ec.Profile?.Name, scm, services, dsdt,
            wmi2 is null ? null : Wmi2Dump.Read(wmi2),
            LoadCheck(),
            fanObserver.ToMarkdown(LevelName),
            PowerTuningText(),
            Ec.Profile, FansNow(), StateNow(), writeHistory.Snapshot(),
            bridge is not { Installed: true } ? SupportReport.MsiServiceRoute.NotInstalled
                : Settings.UseMsiService ? SupportReport.MsiServiceRoute.On : SupportReport.MsiServiceRoute.Off,
            FanRemedy: FanCurveState.Text is { Length: > 0 } fans ? fans : null,
            Lights: lights.Found.Select(c => c.ToString()).ToList(), LightResult: lights.Last);
        File.WriteAllText(Path.Combine(folder, "report.md"), SupportReport.Build(report));
        return folder;
    }

    /// <summary>Intel's power-tuning software (Dynamic Tuning / DPTF), for the report: on some laptops the levels need it.</summary>
    private static string PowerTuningText()
    {
        try
        {
            var all = System.ServiceProcess.ServiceController.GetServices()
                .Concat(System.ServiceProcess.ServiceController.GetDevices())
                .Select(s =>
                {
                    // One service that can't be queried mustn't hide the rest.
                    using (s)
                        try { return (s.ServiceName, s.DisplayName, s.Status.ToString()); }
                        catch { return (s.ServiceName, s.DisplayName, "state unknown"); }
                }).ToList();
            return PowerTuning.Describe(all);
        }
        catch (Exception ex) { return "couldn't check: " + ex.GetType().Name; }
    }
}
