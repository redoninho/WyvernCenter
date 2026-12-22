using System.Diagnostics;
using System.Text.RegularExpressions;

namespace WyvernCenter.Core.Update;

/// <summary>
/// The hand-over from the running copy to the one an update installed. The new copy is started with the name of an
/// event only administrators can touch; it sets that event once it has loaded and checked itself, and only then does
/// the old copy quit. Later versions must keep doing this: an updater of this version removes a copy that stays silent.
/// </summary>
public static partial class UpdateHandover
{
    public const string ArgPrefix = "--started-signal=";
    /// <summary>Long enough for an antivirus scanning every new file on a throttled laptop (2-3 minutes seen).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    public enum Outcome { Started, Exited, TimedOut }

    [GeneratedRegex(@"^Global\\WyvernCenter-started-[0-9a-f]{32}\z")]
    private static partial Regex Name();

    public static string NewName() => @"Global\WyvernCenter-started-" + Guid.NewGuid().ToString("N");

    /// <summary>The event to set, or null when this copy wasn't started by such an update.</summary>
    public static string? NameFrom(IEnumerable<string> args) =>
        args.FirstOrDefault(a => a.StartsWith(ArgPrefix, StringComparison.Ordinal))?[ArgPrefix.Length..] is { } n && Name().IsMatch(n) ? n : null;

    public static Outcome Wait(WaitHandle started, Process process, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            var signalled = started.WaitOne(200);
            if (process.HasExited) return Outcome.Exited; // also when it signalled and then fell over
            if (signalled) return Outcome.Started;
        }
        return Outcome.TimedOut;
    }
}
