using System.Runtime.InteropServices;
using System.Security.Principal;

namespace WyvernCenter.Core.Safety;

/// <summary>
/// The person signed in to this desktop. On a standard account the administrator prompt is answered with another
/// account, and Wyvern then runs as that one.
/// </summary>
public static class SessionUser
{
    /// <summary>
    /// False only when both are known and differ: "Run when Windows starts" can't work then, because the person signing
    /// in isn't an administrator and Windows won't ask for a password at sign-in.
    /// </summary>
    public static bool CanStartAtSignIn(string? processSid, string? sessionSid) =>
        processSid is null || sessionSid is null || string.Equals(processSid, sessionSid, StringComparison.OrdinalIgnoreCase);

    /// <summary>Null when Windows doesn't say or the account can't be looked up (e.g. a work account, offline).</summary>
    public static string? Sid()
    {
        try
        {
            var name = Query(UserName);
            if (string.IsNullOrEmpty(name)) return null;
            var domain = Query(DomainName);
            return new NTAccount(string.IsNullOrEmpty(domain) ? name : domain + "\\" + name).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch { return null; }
    }

    private const int UserName = 5, DomainName = 7;

    private static string? Query(int what)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, what, out var buffer, out _)) return null;
        try { return Marshal.PtrToStringUni(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int what, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(IntPtr buffer);
}
