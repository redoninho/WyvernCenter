namespace WyvernCenter.Core.Update;

/// <summary>The copy that already runs (null version: couldn't be read).</summary>
public sealed record RunningCopy(Version? Version, int Session)
{
    public enum Kind { Show, Older, OtherUser }

    /// <summary>What a second start does: bring the running copy's window up, or say why that wouldn't help.</summary>
    public static Kind Decide(RunningCopy? running, Version mine, int mySession) =>
        running is null ? Kind.Show
        : running.Session != mySession ? Kind.OtherUser
        : running.Version is { } v && v < mine ? Kind.Older
        : Kind.Show;

    public static string Message(Kind kind, Version? running, Version mine) => kind switch
    {
        Kind.OtherUser => "Wyvern Center is already running for another person signed in on this laptop, and only one copy can control it at a time.\n\n" +
                          "Switch to that account and quit Wyvern Center there (or sign that account out), then click Retry.",
        _ => $"An older Wyvern Center ({running?.ToString(3)}) is still running, so version {mine.ToString(3)} can't start yet.\n\n" +
             "Right-click its icon next to the clock and choose Quit, then click Retry.",
    };
}
