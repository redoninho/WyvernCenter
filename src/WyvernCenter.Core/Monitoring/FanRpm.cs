namespace WyvernCenter.Core.Monitoring;

/// <summary>
/// Fan speed in RPM from the firmware's tachometer bytes (MSI_AP 2/3 for the CPU fan, 4/5 for the GPU fan), the
/// same formula MSI Center uses: 60,000,000 / (raw × 2 × 62.5) = 480,000 / raw.
/// </summary>
public static class FanRpm
{
    public static int? FromTach(int? lo, int? hi)
    {
        if (lo is not int l || hi is not int h) return null;
        var raw = h * 256 + l;
        return raw > 0 ? 480000 / raw : 0;
    }

    /// <summary>From this curve value on a fan should be turning on every laptop seen.</summary>
    private const int ShouldTurn = 30;

    /// <summary>
    /// The RPM in words. A fan the firmware tells to run (<paramref name="duty"/>, the live curve value) that reads 0 is
    /// either not turning or not reported by this laptop: the value says so, since 0 alone looks like a fan that is off.
    /// </summary>
    public static string Describe(int? rpm, int? duty) =>
        rpm is not int r ? "–" : ShouldBeTurning(rpm, duty) ? $"0 RPM (set to {duty})" : $"{r} RPM";

    /// <summary>The firmware tells this fan to run, but it reads 0 RPM.</summary>
    public static bool ShouldBeTurning(int? rpm, int? duty) => rpm == 0 && duty >= ShouldTurn;
}
