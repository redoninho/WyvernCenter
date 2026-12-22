using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Update;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter;

/// <summary>What differs between PCs: starting up, updating, Windows' power mode per power source, and the screen.</summary>
public sealed partial class AppController
{
    // ---- Starting up ------------------------------------------------------------------------

    /// <summary>
    /// Finds the firmware interface. Right after signing in Windows may not answer yet: look again for up to half a
    /// minute then (nothing is on screen), and only briefly when someone opened the window and waits for it.
    /// </summary>
    private FirmwareFound DetectFirmware(bool atSignIn)
    {
        FirmwareFound Once() => FirmwareDetect.Once(
            note => IsAdmin ? GuidWmi2Transport.TryOpen(note) : null,
            () => new WmiScmTransport(),
            () =>
            {
                if (!IsAdmin) return null;
                var byGuid = new GuidScmTransport();
                if (byGuid.Present()) return byGuid;
                byGuid.Dispose();
                return null;
            },
            log.Append);
        var justBooted = Environment.TickCount64 < 5 * 60_000;
        int[] seconds = !IsAdmin ? Array.Empty<int>() : atSignIn ? new[] { 1, 2, 3, 5, 8, 10 } : justBooted ? new[] { 1, 2, 3, 4 } : new[] { 1 };
        return FirmwareDetect.WithRetries(Once, seconds.Select(s => TimeSpan.FromSeconds(s)).ToList(), Thread.Sleep, log.Append);
    }

    /// <summary>First thing once the window loop turns.</summary>
    private void UpAndRunning()
    {
        try { SecureStorage.MarkStarted(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.Append("couldn't mark this version as working: " + ex.Message); }
        // A Restore that was still waiting for this power source.
        if (Store.ActiveId is null) SwitchPowerMode(OnCharger);
    }

    /// <summary>Worker thread, launcher in place. Once per laptop: a shortcut the user deleted stays deleted.</summary>
    private void AddToStartMenuOnce()
    {
        if (Settings.StartMenuShortcutMade) return;
        try
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            if (programs == "") return;
            if (StartMenuShortcut.Create(programs, UpdateInstaller.LauncherPath(SecureStorage.InstallDir))) log.Append("added to the Start menu");
            Post(() => { Settings.StartMenuShortcutMade = true; Settings.Save(); });
        }
        catch (Exception ex) { log.Append("Start menu shortcut: " + ex.Message); }
    }

    // ---- Updating ---------------------------------------------------------------------------

    /// <summary>
    /// Starts the version an update just installed and waits until it says it is up (it then waits for this copy to
    /// quit). When it doesn't, it is removed again. Null when it's up, else what went wrong.
    /// </summary>
    private static string? StartNewVersion(string exe)
    {
        string problem;
        try
        {
            var name = UpdateHandover.NewName();
            var security = new EventWaitHandleSecurity();
            foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
                security.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(sid, null), EventWaitHandleRights.FullControl, AccessControlType.Allow));
            using var started = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, name, out _, security);
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            psi.ArgumentList.Add("--after-update");
            psi.ArgumentList.Add(UpdateHandover.ArgPrefix + name);
            UpdateInstaller.ScrubRuntimeSettings(psi);
            using var process = Process.Start(psi)!;
            var outcome = UpdateHandover.Wait(started, process, UpdateHandover.Timeout);
            if (outcome == UpdateHandover.Outcome.Started) return null;
            problem = outcome == UpdateHandover.Outcome.Exited ? "it closed again right away" : "it didn't respond";
            if (!process.HasExited) process.Kill();
            process.WaitForExit(5000);
        }
        catch (Exception ex) { problem = ex.Message; }
        try { UpdateInstaller.Remove(exe); } catch { } // what's left is still marked as never started: the launcher passes it over
        return problem;
    }

    // ---- Windows' power mode, kept separately for charger and battery -------------------------

    private static bool OnCharger => SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Offline;

    private PowerModeOriginals OriginalModes
    {
        get
        {
            Settings.PowerModeOriginals = PowerModeOriginals.From(Settings.PowerModeOriginals, Settings.OriginalPowerMode);
            Settings.OriginalPowerMode = null;
            return Settings.PowerModeOriginals;
        }
    }

    private void RememberPowerMode(bool onAc) => OriginalModes.Remember(onAc, overlay.SavedFor);

    /// <summary>
    /// After a real plug or unplug Windows uses that source's own power mode: set the profile's again, or put back the
    /// original a Restore still owes this source.
    /// </summary>
    private async void SwitchPowerMode(bool onAc)
    {
        await Task.Delay(1500); // let Windows finish switching (and a loose plug settle)
        if (quitting || Ec.ReadOnlyMode || checkRunning || OnCharger != onAc) return;
        var profile = applied;
        if (profile is not null) RememberPowerMode(onAc);
        if (OriginalModes.AfterSwitch(onAc, profile?.Windows) is not { } mode) return;
        _ = hw.Enqueue(() =>
        {
            try
            {
                overlay.Set(mode);
                Post(() =>
                {
                    if (profile is null && applied is null) OriginalModes.Forget(onAc);
                    Settings.Save();
                });
            }
            catch (Exception ex) { log.Append("power mode after a change of power source: " + ex.Message); }
        });
    }

    // ---- Screen -----------------------------------------------------------------------------

    private void FindInternalDisplay()
    {
        DisplayDevice = DisplayRefresh.InternalDisplay();
        RefreshRates = DisplayDevice is null ? Array.Empty<int>() : DisplayRefresh.SupportedRates(DisplayDevice);
    }

    /// <summary>A monitor was plugged in, the lid was opened or closed, or a resolution changed.</summary>
    private void OnDisplayChanged()
    {
        var (device, rates) = (DisplayDevice, RefreshRates);
        FindInternalDisplay();
        if (device == DisplayDevice && rates.SequenceEqual(RefreshRates)) return; // e.g. only the rate, which we may have set
        if (Settings.RefreshAuto) ApplyAutoRefresh();
        if (!rates.SequenceEqual(RefreshRates)) RebuildMain(); // it has a button per rate
    }
}
