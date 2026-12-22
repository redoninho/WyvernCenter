using System.Diagnostics;
using WyvernCenter.Core.Update;

namespace WyvernCenter;

/// <summary>Finds the copy that holds the instance lock. Works with every released version: it only looks at the process.</summary>
internal static class RunningCopies
{
    public static (RunningCopy.Kind Kind, string Message) Check()
    {
        var mine = UpdateRelease.ParseVersion(AppController.Version);
        using var self = Process.GetCurrentProcess();
        var running = Find(self);
        var kind = RunningCopy.Decide(running, mine, self.SessionId);
        return (kind, RunningCopy.Message(kind, running?.Version, mine));
    }

    /// <summary>The one that started first: anything later (the download that started this copy, a second try) came after it.</summary>
    private static RunningCopy? Find(Process self)
    {
        var all = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(AppManifest.ExeName));
        try
        {
            return all.Where(p => p.Id != self.Id).Select(p => (Process: p, At: Try(() => (DateTime?)p.StartTime)))
                .Where(p => p.At is not null).OrderBy(p => p.At)
                .Select(p => new RunningCopy(Try(() => VersionOf(p.Process)), p.Process.SessionId)).FirstOrDefault();
        }
        finally { foreach (var p in all) p.Dispose(); }
    }

    private static Version? VersionOf(Process p)
    {
        var info = p.MainModule?.FileVersionInfo;
        return info is null || info.FileMajorPart + info.FileMinorPart + info.FileBuildPart == 0 ? null
            : new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    private static T? Try<T>(Func<T?> read)
    {
        try { return read(); }
        catch { return default; } // it just exited
    }
}
