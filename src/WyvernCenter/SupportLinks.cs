using System.Runtime.InteropServices;
using System.Text;
using WyvernCenter.Core.Verify;

namespace WyvernCenter;

/// <summary>
/// The few links Wyvern Center opens: where people can support the project (also in .github/FUNDING.yml and the
/// README), and the ways to send a support report (a new email in Gmail, Outlook.com or the PC's email app, or the
/// GitHub form). Every link has a fixed address; only the email's subject line carries the model and firmware.
/// </summary>
internal static class SupportLinks
{
    public const string BuyMeACoffee = "https://buymeacoffee.com/noptic";
    public const string Patreon = "https://www.patreon.com/Noptic";

    /// <summary>
    /// Opens a fixed link in the user's browser. Wyvern Center runs elevated, and a browser started straight from it would
    /// run elevated too; explorer.exe hands the link to the user's own (non-elevated) shell instead. Full path, so a
    /// bare name can't pick up an explorer.exe from the app's folder.
    /// </summary>
    public static void Open(string url)
    {
        // Only these fixed links, never anything passed in from elsewhere.
        if (url != BuyMeACoffee && url != Patreon && url != VerifyPlan.ReportIssueUrl) return;
        Launch(url);
    }

    // ---- A new email to the report address ------------------------------------------------------------------
    // The email carries the address, a subject and a two-line note. The report itself is pasted in by the user (it is
    // on the clipboard): links can't carry that much text reliably, and no link can attach a file.

    private static string Subject(string model, string firmware)
    {
        static string Clean(string text) => new string(text.Where(c => !char.IsControl(c)).Take(100).ToArray());
        return Uri.EscapeDataString($"Wyvern Center report: {Clean(model)} ({Clean(firmware)})");
    }

    private static string Body(bool attach) => Uri.EscapeDataString(
        "Paste the report below this line (Ctrl + V)." + (attach ? " If you can, also attach dsdt.aml from the report folder." : "") + "\r\n\r\n");

    private static readonly string To = Uri.EscapeDataString(VerifyPlan.ReportEmail);

    /// <summary>A new email in Gmail (in the browser), addressed and titled.</summary>
    /// <remarks>The address Gmail itself redirects its older "view=cm" compose links to (one hop fewer to go wrong).</remarks>
    public static void EmailWithGmail(string model, string firmware, bool attach = true) =>
        Launch($"https://mail.google.com/mail/?tf=cm&fs=1&to={To}&su={Subject(model, firmware)}&body={Body(attach)}");

    /// <summary>A new email in Outlook.com / Hotmail (in the browser), addressed and titled.</summary>
    public static void EmailWithOutlookWeb(string model, string firmware, bool attach = true) =>
        Launch($"https://outlook.live.com/mail/0/deeplink/compose?to={To}&subject={Subject(model, firmware)}&body={Body(attach)}");

    /// <summary>A new email in the PC's own email app; only where <see cref="EmailApp"/> found one.</summary>
    public static void EmailWithApp(string model, string firmware, bool attach = true)
    {
        if (EmailApp is null) return; // Windows would only ask "Pick an app"
        Launch($"mailto:{VerifyPlan.ReportEmail}?subject={Subject(model, firmware)}&body={Body(attach)}");
    }

    /// <summary>
    /// The name of the email app Windows would open for an email link (e.g. "Outlook"), or null when none is set up:
    /// many people only use webmail, and Windows then shows a "Pick an app" box instead of an email.
    /// </summary>
    public static string? EmailApp { get; } = FindEmailApp();

    private static string? FindEmailApp()
    {
        try
        {
            const int executable = 2, friendlyName = 4;
            var exe = Query("mailto", executable);
            if (string.IsNullOrWhiteSpace(exe) || Path.GetFileName(exe).Equals("OpenWith.exe", StringComparison.OrdinalIgnoreCase)) return null;
            var name = Query("mailto", friendlyName);
            return string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(exe) : name;
        }
        catch { return null; }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryString(int flags, int str, string assoc, string? extra, StringBuilder buffer, ref uint length);

    private static string? Query(string association, int what)
    {
        uint length = 512;
        var buffer = new StringBuilder((int)length);
        return AssocQueryString(0, what, association, null, buffer, ref length) == 0 ? buffer.ToString() : null;
    }

    private static void Launch(string link)
    {
        try
        {
            System.Diagnostics.Process.Start(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{link}\"")?.Dispose();
        }
        catch { }
    }
}
