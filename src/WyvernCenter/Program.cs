using System.Security.AccessControl;
using System.Security.Principal;
using WyvernCenter.Core.Update;

namespace WyvernCenter;

internal static class Program
{
    // Single instance = an exclusive lock on a file in Program Files\Wyvern Center\data\lock, a folder created with an
    // Administrators+SYSTEM-only ACL. Only administrators can create or open files there, so no normal process can hold it to make the elevated
    // instance (and its thermal failsafe) exit, and there is no "run anyway" path that could start a second writer.
    // The named event below is only used to bring up the existing window.
    private const string Id = @"Global\WyvernCenter-3b9d4e71";
    /// <summary>Passed to the copy Wyvern starts when it restarts itself (it waits for the old one to finish quitting).</summary>
    public const string RestartedArg = "--restarted";
    private static readonly SecurityIdentifier Admins = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);

    [STAThread]
    private static void Main(string[] args)
    {
        SecureStorage.CaptureStartupManifest(); // first: the file list as it is before anything could be swapped
        // A published folder build run from a download folder moves itself to Program Files and continues there.
        if (SecureStorage.ContinueFromProgramFiles(args)) return;
        SecureStorage.PrepareDataDir();
#if DEBUG
        if (Demo.On)
        {
            // A simulated laptop next to the real copy: no instance lock, no show signal.
            ApplicationConfiguration.Initialize();
            Demo.PretendScreen(args);
            Demo.ImportRealSettings();
            var demo = new AppController(startHidden: true);
            if (args.FirstOrDefault(a => a.StartsWith("--shots=", StringComparison.Ordinal)) is { } shots)
                demo.Post(() =>
                {
                    if (Demo.FakeScreen is null) Demo.RunShots(demo, shots["--shots=".Length..], args.Contains("--after-set-up"));
                    else Demo.RunScreens(demo, shots["--shots=".Length..], args);
                });
            else demo.Post(demo.ShowMain);
            Application.Run(demo);
            return;
        }
#endif
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => LogCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) LogCrash(ex); };
        var afterUpdate = args.Contains("--after-update");
        if (!TellUpdaterWeStarted(args)) return; // the old copy sees this one exit, and stays
        var waitForOld = afterUpdate || args.Contains(RestartedArg);
        var heldLock = AcquireInstanceLock(out var firstInstance);
        // Started by an update or a restart: the old copy is still quitting (putting fans back, finishing writes). Wait
        // for its lock rather than handing over to it.
        for (var i = 0; waitForOld && !firstInstance && i < 120; i++)
        {
            heldLock?.Dispose();
            Thread.Sleep(500);
            heldLock = AcquireInstanceLock(out firstInstance);
        }
        using var showSignal = OpenShowEvent();
        while (!firstInstance)
        {
            // Already running: bring its window up. Where that wouldn't help (an older version, another person's
            // desktop), say so instead of doing nothing visible.
            var (kind, message) = RunningCopies.Check();
            if (kind == RunningCopy.Kind.Show) showSignal?.Set();
            if (kind == RunningCopy.Kind.Show || args.Contains("--tray")) return;
            if (MessageBox.Show(message, "Wyvern Center", MessageBoxButtons.RetryCancel, MessageBoxIcon.Information) != DialogResult.Retry) return;
            for (var i = 0; !firstInstance && i < 20; i++) // it may still be quitting
            {
                if (i > 0) Thread.Sleep(500);
                heldLock?.Dispose();
                heldLock = AcquireInstanceLock(out firstInstance);
            }
        }
        using var instanceLock = heldLock;

        try { if (SecureStorage.RunningInstalled) UpdateInstaller.MarkIfFromOlderUpdater(SecureStorage.RunningDir, args); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        AppController app;
        try { app = new AppController(startHidden: args.Contains("--tray")); }
        catch (Exception ex) when (SecureStorage.RunningUnproven)
        {
            // A version that has never worked here, and the copy that installed it has quit: back to the one before.
            LogCrash(ex);
            if (!SecureStorage.StartOtherVersion()) throw;
            Environment.Exit(1);
            return;
        }
        if (afterUpdate) app.Post(app.AnnounceUpdated);
        if (args.Contains("--open=profiles")) app.Post(() => app.ShowProfiles());
        if (args.Contains("--open=settings")) app.Post(app.ShowSettings);
        if (args.Contains("--open=overlay")) app.Post(() => app.ShowOverlay(true));
        if (args.Contains("--open=monitor")) app.Post(app.ShowMonitor);
        if (showSignal is not null)
        {
            var watcher = new Thread(() =>
            {
                while (showSignal.WaitOne()) app.Post(app.ShowMain);
            }) { IsBackground = true };
            watcher.Start();
        }

        Application.Run(app);
    }

    /// <summary>
    /// Started by an update: checks that this version is whole and loads, then tells the old copy it may quit. False
    /// when something is wrong: nothing is signalled and the old copy keeps running.
    /// </summary>
    private static bool TellUpdaterWeStarted(string[] args)
    {
        if (UpdateHandover.NameFrom(args) is not { } name) return true;
        try
        {
            if (SecureStorage.MissingFile() is { } missing) throw new FileNotFoundException("Missing after the update: " + missing);
            _ = WyvernCenter.Core.Profile.ProfileCatalog.Models.Count;
            using (var window = new Form()) _ = window.Handle; // (the exception mode above must be set before any window)
            using var signal = EventWaitHandle.OpenExisting(name);
            signal.Set();
            return true;
        }
        catch (Exception ex)
        {
            LogCrash(ex);
            return false;
        }
    }

    /// <summary>
    /// Holds the instance lock for the process lifetime. Without a usable data folder (not elevated), Wyvern Center is
    /// read-only anyway, so a plain session mutex is enough there.
    /// </summary>
    private static IDisposable? AcquireInstanceLock(out bool first)
    {
        if (SecureStorage.Ready)
        {
            try
            {
                // The lock lives in a folder created admin-only (no Users read), so no normal process can even open
                // the file to block our exclusive open.
                var dir = new DirectoryInfo(Path.Combine(SecureStorage.DataDir, "lock"));
                var security = new DirectorySecurity();
                security.SetOwner(Admins);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (var sid in new[] { Admins, System })
                    security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                if (!dir.Exists) dir.Create(security); // ACL applied at creation: no window
                else dir.SetAccessControl(security);
                var lockFile = new FileStream(Path.Combine(dir.FullName, "instance.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                first = true;
                return lockFile;
            }
            catch (IOException)
            {
                first = false; // held by the running instance
                return null;
            }
        }
        var m = new Mutex(true, "WyvernCenter-3b9d4e71-readonly", out first);
        return m;
    }

    private static EventWaitHandle? OpenShowEvent()
    {
        try
        {
            var security = new EventWaitHandleSecurity();
            security.SetOwner(Admins);
            foreach (var sid in new[] { Admins, System })
                security.AddAccessRule(new EventWaitHandleAccessRule(sid, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            var e = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, Id + "-show", out var created, security);
            if (created || OwnedByAdmin(e.GetAccessControl())) return e;
            e.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null; // not elevated: can't create an admin-owned event (read-only mode still runs)
        }
    }

    private static bool OwnedByAdmin(NativeObjectSecurity s) =>
        s.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier o && (o.Equals(Admins) || o.Equals(System));

    private static void LogCrash(Exception ex)
    {
        try
        {
            if (!SecureStorage.Ready) return;
            File.AppendAllText(Path.Combine(AppSettings.Dir, "crash.log"), $"{DateTime.Now:u}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
