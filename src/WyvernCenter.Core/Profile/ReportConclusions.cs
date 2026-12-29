using System.Text.RegularExpressions;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Monitoring;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Verify;

namespace WyvernCenter.Core.Profile;

/// <summary>
/// What the report's own data already says, in plain words at its top: the owner can act on most of it at once, and the
/// lines marked <see cref="NeedsDeveloper"/> are the ones only a change to Wyvern can solve.
/// </summary>
public static class ReportConclusions
{
    public const string NeedsDeveloper = "[NEEDS DEVELOPER]";

    public static IReadOnlyList<string> For(SupportReport.Info i)
    {
        var lines = new List<string>();
        var check = SupportReport.SameFirmware(i) ? i.Check : null;
        var results = check?.Results ?? Array.Empty<VerifyResult>();

        if (results.Any(r => r.Notes.Contains("NOT put back", StringComparison.Ordinal)))
            lines.Add("After the check something was not put back: use Restore original settings in the main window.");

        foreach (var fan in new[] { "CPU", "GPU" })
        {
            var now = i.Fans?.FirstOrDefault(f => f.Name == fan);
            var tests = check?.Fans?.Where(t => t.Fan == fan).ToList() ?? new();
            var asked = FanRpm.ShouldBeTurning(now?.Rpm, now?.Asked) ? now!.Asked : tests.FirstOrDefault(t => FanRpm.ShouldBeTurning(t.Peak, t.Asked))?.Asked;
            if (asked is int value)
                lines.Add($"The {fan} fan is told to spin (set to {value} of 150) but reads 0 RPM. " +
                          (fan == "CPU" ? "Check that it turns and that air comes out." : "Normal if this laptop has only one fan."));
            else if (tests.FirstOrDefault(t => t.Before > 0 && t.Peak > 0 && t.Seconds is null) is { } slow)
                lines.Add($"The {fan} fan didn't clearly speed up at full speed ({slow.Before} → {slow.Peak} RPM).");
        }

        if (i.Wmi2 is { Major: not 2 } w) lines.Add($"This laptop uses version {w.Major} of MSI's interface, which Wyvern doesn't control yet. {NeedsDeveloper}");

        // The readings in this report first; then what was refused earlier, if it reads differently by now.
        var unknown = SupportReport.Unrecognised(i).ToList();
        var writes = SupportReport.AllWrites(i);
        unknown.AddRange(writes.Where(r => r.Reason == WriteHistory.NotRecognised && r.Before is not null).Select(r => (r.Setting, r.Before!.Value)));
        foreach (var (setting, raw) in unknown.Distinct())
            lines.Add($"{SupportReport.The(setting)} holds a value Wyvern doesn't recognise (0x{raw:X2}), so nothing was changed there." +
                      (setting == "kbdBacklight" ? " Normal for an RGB keyboard, which has its own chip; otherwise" : "") + " " + NeedsDeveloper);
        foreach (var g in writes.Where(r => r.Outcome == SetOutcome.Failed).GroupBy(r => SupportReport.The(r.Setting)))
            lines.Add(g.Any(r => r.Reason == WriteHistory.DidNotHold)
                ? $"{g.Key} was set but the laptop didn't keep it. {NeedsDeveloper}"
                : $"{g.Key} couldn't be set ({g.Last().Reason}, {g.Sum(r => r.Count)}×). {NeedsDeveloper}");

        // The level step never answers No (ModeMeasurement.Verdict): a level without effect is Skipped, with this note.
        if (results.FirstOrDefault(r => r is { Id: "modeMeasure", Accepted: true } && r.Notes.StartsWith("no clear difference:", StringComparison.Ordinal)) is { } level)
            lines.Add("The MSI level is accepted, but the CPU's power didn't change with it. " + (
                i.Now is { Power: "battery" } ? "Wyvern sees it on battery now: try again on the charger."
                : !level.Notes.Contains(CpuLimitLift.Note, StringComparison.Ordinal) && i.Now is ({ CpuMaxPercent: < 100 } or { CpuMaxMhz: > 0 }) ? "A CPU limit in Windows' power plan is on, which can hide the difference."
                : "Something else limits the CPU on this laptop. " + NeedsDeveloper));
        if (results.FirstOrDefault(r => r.Answer == StepAnswer.Skipped && Regex.IsMatch(r.Notes, "CPU reached|didn't cool down|failsafe engaged")) is { } hot)
            lines.Add("Too hot to compare the MSI levels" + (hot.Accepted ? "; changing the level itself works." : "."));
        foreach (var r in results.Where(r => r.Answer == StepAnswer.No))
            lines.Add(r is { Id: "kbdChange", Accepted: true }
                ? "The laptop takes the keyboard light setting, but the owner saw no change. Normal for an RGB keyboard, which has its own chip; " +
                  (i.Lights?.Any(l => !l.EndsWith("not controlled", StringComparison.Ordinal)) == true ? "Wyvern found that chip, and its buttons use it now." : "its buttons are hidden now.")
                : $"In the check, the owner answered No to \"{r.Title}\".");

        if (i.MsiServices.Any(s => s.Status.StartsWith("running", StringComparison.OrdinalIgnoreCase)))
            lines.Add("MSI's own software is running and can change the same settings behind Wyvern's back.");
        if (i.Profile is not null && (i.Profile.Settings.GetValueOrDefault("chargeLimit") is not { } charge
                || charge.Route == Route.Bridge && i.ServiceRoute == SupportReport.MsiServiceRoute.NotInstalled))
            lines.Add("The battery charge limit isn't available on this laptop: its firmware doesn't offer it" +
                      (i.Wmi2 is null ? " and MSI's Dragon Center service isn't installed." : "."));
        else if (i.Profile?.Settings["chargeLimit"].Route == Route.Bridge && i.ServiceRoute == SupportReport.MsiServiceRoute.Off)
            lines.Add("The battery charge limit needs MSI's Dragon Center service here, and using it is switched off in Settings.");

        if (i.Check is null) lines.Add("The check (Check my laptop) hasn't been run on this laptop.");
        else if (check is null) lines.Add("The last check was made on another firmware version, so its results are left out: run it again.");
        else if (check.App != i.AppVersion)
            lines.Add($"The check was made with {(check.App is null ? "an older version of Wyvern" : "Wyvern " + check.App)}, not this one ({i.AppVersion}): run it again.");
        return lines;
    }
}
