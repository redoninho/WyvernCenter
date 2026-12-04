using System.Text.RegularExpressions;

namespace WyvernCenter.Core.Monitoring;

/// <summary>
/// Whether Intel's power-tuning software (Dynamic Tuning / DPTF, or its successor Innovation Platform Framework) is
/// installed. On some laptops the firmware's power levels only take effect through it, so a support report says so.
/// </summary>
public static class PowerTuning
{
    private static readonly Regex Match = new(
        @"dynamic tuning|dynamic platform|thermal framework|innovation platform|\bdptf|\besif|\bipf(svc|_|\b)|\bdtt\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <param name="servicesAndDrivers">Name, display name and state of every Windows service and driver.</param>
    public static string Describe(IEnumerable<(string Name, string Display, string State)> servicesAndDrivers)
    {
        var found = servicesAndDrivers.Where(s => Match.IsMatch(s.Name) || Match.IsMatch(s.Display))
            .Select(s => $"{s.Display} ({s.Name}, {s.State})").Distinct().ToList();
        return found.Count == 0
            ? "not found (no Intel Dynamic Tuning / DPTF driver or service)"
            : "found: " + string.Join("; ", found);
    }
}
