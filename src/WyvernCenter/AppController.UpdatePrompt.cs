using System.Runtime.InteropServices;
using WyvernCenter.Core.Update;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>The window that offers a new version. Nothing installs until the user clicks Update.</summary>
public sealed partial class AppController
{
    private UpdateForm? updateForm;

    /// <summary>After a check and at every update tick: shows the window when it's due and nothing would be interrupted.</summary>
    private void OfferUpdate()
    {
        if (UpdateAvailable is not { } release || UpdateBusy || quitting || !Settings.CheckForUpdates || updateForm is { IsDisposed: false }) return;
        if (!UpdatePrompt.Due(release.Tag, Settings.UpdateSkipped, Settings.UpdateShownAt, DateTime.Now)) return;
        if (checkRunning || UserIsBusy())
        {
            updateTimer.Interval = 300_000; // a game or film in full screen: look again in five minutes
            return;
        }
        Settings.UpdateShownAt = DateTime.Now;
        Settings.Save();
        updateForm = new UpdateForm(this, release.Version.ToString(3));
        var area = ScreenArea.AtCursor();
        var margin = Theme.S(12);
        updateForm.Location = new Point(area.Right - updateForm.Width - margin, area.Bottom - updateForm.Height - margin);
        updateForm.Show();
    }

    public void SkipUpdate()
    {
        Settings.UpdateSkipped = UpdateAvailable?.Tag;
        Settings.Save();
    }

    /// <summary>Something runs in full screen, or a presentation is on (Windows' own test for holding back notifications).</summary>
    private static bool UserIsBusy()
    {
        const int busy = 2, fullScreen3D = 3, presentation = 4;
        return SHQueryUserNotificationState(out var state) == 0 && state is busy or fullScreen3D or presentation;
    }

    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
}
