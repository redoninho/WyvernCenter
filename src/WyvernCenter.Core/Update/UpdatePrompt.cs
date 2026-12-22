namespace WyvernCenter.Core.Update;

/// <summary>When the "a new version is out" window comes up: once a day for a version the user hasn't skipped.</summary>
public static class UpdatePrompt
{
    public static readonly TimeSpan Again = TimeSpan.FromHours(24);

    /// <param name="skipped">The tag the user chose to skip; a newer one is offered again.</param>
    /// <param name="lastShown">When the window last came up (a clock set back doesn't silence it).</param>
    public static bool Due(string tag, string? skipped, DateTime? lastShown, DateTime now) =>
        tag != skipped && (lastShown is not { } last || last > now || now - last >= Again);
}
