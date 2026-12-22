using System.Text;
using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Verify;

/// <summary>
/// Readings: live values, judged by Wyvern. Change: Wyvern changes it, then puts it back.
/// Measure: Wyvern changes it under CPU load and compares power and clock itself (see <see cref="ModeMeasurement"/>).
/// </summary>
public enum StepKind { Readings, Change, Measure }

public enum StepAnswer { Unanswered, Yes, No, Skipped }

/// <param name="Setting">The setting watched or changed; null for the readings step and Max Cooling.</param>
/// <param name="Optional">Not every MSI laptop has this key or feature: Skip is a normal answer.</param>
public sealed record VerifyStep(string Id, StepKind Kind, string Title, string Instruction, string Question, string? Setting, bool Optional = false);

/// <param name="Notes">What Wyvern saw itself (values before / during / after, read-backs).</param>
/// <param name="Accepted">The change was made and read back, whatever could be seen of its effect.</param>
public sealed record VerifyResult(string Id, string Title, StepAnswer Answer, string Notes, bool Accepted = false);

/// <summary>
/// The steps of "Check my laptop" for this laptop: only what its profile can read (or the wizard may change). The
/// readings come first and change nothing; the change steps each change one setting briefly and put it back.
/// </summary>
public static class VerifyPlan
{
    public const string MaxCooling = "maxCooling";
    /// <summary>Where a report can be posted instead of emailed (the "Support my laptop" form).</summary>
    public const string ReportIssueUrl = "https://github.com/redoninho/WyvernCenter/issues/new?template=new-model.yml";

    /// <summary>
    /// The readings step asks this instead when a fan that should be turning keeps reading 0 RPM: only the owner can tell
    /// a stopped fan from a laptop that doesn't report its fan speed.
    /// </summary>
    public const string FanStoppedQuestion = "A fan should be turning but reads 0 RPM. Can you hear it, or feel air coming out?";
    public const string FanStoppedAdvice = "If you can't, the fan may be blocked or broken: have it checked.";
    /// <summary>How many readings in a row (0.6 s apart) before asking: a fan that is just starting also reads 0.</summary>
    public const int FanStoppedReadings = 8;

    /// <summary>The note for the readings step, with what was asked when it wasn't the usual question.</summary>
    public static string ReadingsNote(string readings, bool fanQuestion, StepAnswer answer) => !fanQuestion ? readings
        : $"fan reads 0 RPM; owner hears it or feels air: {(answer == StepAnswer.Skipped ? "not answered" : answer.ToString())}; {readings}";

    /// <summary>Where testers send their report (shown at the end of the wizard).</summary>
    public const string ReportEmail = "info@noptic.net";

    /// <summary>The MSI level names the app uses (Edit profile), for the profile's shiftMode value names.</summary>
    public static string LevelName(string? valueName) => valueName switch
    {
        "eco" => "Super Battery",
        "comfort" => "Normal",
        "turbo" => "Extreme",
        null => "your current level", // none active yet, or one Wyvern has no name for
        _ => char.ToUpperInvariant(valueName[0]) + valueName[1..],
    };

    /// <param name="fits">False for a setting whose byte clearly isn't that setting here: it gets no steps.</param>
    /// <param name="writable">False where nothing may be written (a firmware interface Wyvern hasn't checked): readings only.</param>
    public static IReadOnlyList<VerifyStep> For(EcController ec, bool maxCoolingAvailable, Func<string, bool>? fits = null, bool writable = true)
    {
        var steps = new List<VerifyStep>
        {
            new("sensors", StepKind.Readings, "Temperatures and fans",
                "These are the temperatures and fan speeds Wyvern Center reads from the laptop. The GPU shows – while it's " +
                "asleep, which is normal on laptops that switch between graphics chips.", "", null),
        };
        bool Testable(string s) => writable && ec.IsTestable(s) && ec.IsReadable(s);

        if ((fits?.Invoke("kbdBacklight") ?? true) && Testable("kbdBacklight"))
            steps.Add(new("kbdChange", StepKind.Change, "Keyboard light",
                "Look at your keyboard: Wyvern changes its light, then puts it back when you answer.",
                "Did the keyboard light change?", "kbdBacklight", Optional: true));
        if (Testable("shiftMode"))
            steps.Add(new("modeMeasure", StepKind.Measure, "Performance level",
                "The level (Super Battery, Normal, Extreme) sets how much power the CPU may use, so it only shows under load. Wyvern " +
                $"keeps the CPU busy for {ModeMeasurement.CurrentPhaseSeconds} s in your current level, then {ModeMeasurement.TestPhaseSeconds} s " +
                "in another, and puts your level back. Too hot? It tries a lighter load.", "", "shiftMode"));
        // Fan curves need no step of their own: the first-start calibration measures them (Calibration), and Wyvern
        // watches in normal use whether the firmware follows them (Features.FanObserver).
        if (Testable("coolerBoost"))
            steps.Add(new("boostChange", StepKind.Change, "Cooler Boost",
                "Wyvern turns Cooler Boost on for a few seconds and watches the fan speed. The fans get loud.",
                FansLouder, "coolerBoost"));
        else if (writable && maxCoolingAvailable)
            steps.Add(new("maxCoolingChange", StepKind.Change, "Max Cooling",
                "Wyvern sets the fans to full speed for a few seconds and watches the fan speed. The fans get loud.",
                FansLouder, MaxCooling));
        if (Testable("chargeLimit"))
            steps.Add(new("chargeChange", StepKind.Change, "Battery charge limit",
                "Wyvern sets the charge limit to a different value, checks that the laptop took it, then puts it back.", "", "chargeLimit", Optional: true));
        return steps;
    }

    /// <summary>Asked only where the laptop reports no fan speed.</summary>
    private const string FansLouder = "Did the fans get louder?";

    /// <summary>
    /// Added after the readings when a fan that should be turning reads 0 RPM under a fan setting other than Auto: does
    /// it turn when the laptop controls it?
    /// </summary>
    public static VerifyStep FanAuto => new("fanAuto", StepKind.Change, "Fan in Auto",
        "The fan should be turning but reads 0 RPM. Wyvern gives the fans to the laptop (Auto) for a few seconds, reads the speed again, " +
        "then puts your fan setting back.", FanStoppedQuestion, "fanMode");

    /// <summary>What a setting is called on screen.</summary>
    public static string SettingName(string setting) => setting switch
    {
        "shiftMode" => "performance level",
        "fanMode" => "fan setting",
        "kbdBacklight" => "keyboard light",
        "chargeLimit" => "battery charge limit",
        "coolerBoost" => "Cooler Boost",
        _ when setting.Contains("CurveSpeed") => "fan curve",
        _ => setting,
    };

    /// <summary>The last page: what works, what didn't, and what (if anything) still has to be done.</summary>
    public static string Ending(IReadOnlyList<VerifyResult> results, IReadOnlyList<string> notBack, bool writable = true)
    {
        var lines = new List<string>();
        void Add(string label, Func<VerifyResult, bool> which)
        {
            var names = string.Join(", ", results.Where(which).Select(r => r.Title));
            if (names != "") lines.Add($"{label}: {names}.");
        }
        Add("Works", r => r.Answer == StepAnswer.Yes);
        Add("Can be set, effect not seen", r => r.Answer == StepAnswer.Skipped && r.Accepted);
        Add("Not working", r => r.Answer == StepAnswer.No);
        Add("Not checked", r => r.Answer is StepAnswer.Skipped or StepAnswer.Unanswered && !r.Accepted);
        if (!writable) lines.Add("Wyvern can't change settings on this laptop yet. Sending the report helps add it.");
        else lines.Add(NotBackText(notBack) ?? "Everything is back as it was.");
        return string.Join("\n", lines);
    }

    /// <summary>Which settings didn't go back and what to do; null when everything did.</summary>
    public static string? NotBackText(IReadOnlyList<string> notBack) => notBack.Count == 0 ? null
        : $"Not back as it was: {string.Join(", ", notBack.Select(SettingName).Distinct())}. Click restore in the main window.";

    /// <summary>
    /// The value a change step writes: clearly different from now, inside the setting's allowed values. Null when
    /// nothing else is allowed.
    /// </summary>
    public static int? TestValue(SettingDefView s, int current) => s switch
    {
        // Fans: only ever to the laptop's own control.
        { Name: "fanMode", Values: { } modes } => modes.TryGetValue("auto", out var auto) && auto != current ? auto : null,
        // Named levels: eco (lower limits: the safe direction, and clearly measurable under load), else turbo, else any
        // other allowed value.
        { Values: { Count: > 0 } v } => new[] { "eco", "turbo" }.Where(v.ContainsKey).Select(k => v[k])
            .Concat(v.Values).Where(x => x != current).Select(x => (int?)x).FirstOrDefault(),
        { Min: int min, Max: int max } when s.Name == "chargeLimit" => current > 80 ? 80 : 100,
        { Min: int min, Max: int max } => current == max ? min : max,
        _ => null,
    };

    /// <summary>The "Verify my laptop" section of a support report.</summary>
    public static string ToMarkdown(IReadOnlyList<VerifyResult> results, string firmware, DateTime when, CheckKind kind = CheckKind.Full)
    {
        var sb = new StringBuilder();
        sb.AppendLine("### Verify my laptop").AppendLine();
        sb.AppendLine($"Run {when:yyyy-MM-dd HH:mm} on firmware {(firmware == "" ? "unknown" : firmware)}.{Marker(kind)}").AppendLine();
        sb.AppendLine("| Step | Answer | What Wyvern saw |").AppendLine("|---|---|---|");
        foreach (var r in results)
            sb.AppendLine($"| {r.Title} | {r.Answer} | {r.Notes.Replace("|", "/").Replace("\n", " ")} |");
        return sb.ToString();
    }

    private static string Marker(CheckKind kind) => kind switch
    {
        CheckKind.StoppedEarly => " Stopped early.",
        CheckKind.Calibration => " First-start calibration only.",
        _ => "",
    };

    /// <summary>
    /// Whether new results replace the saved ones: never fewer results over more (half a check, or the short
    /// calibration, over a full check of the same firmware).
    /// </summary>
    public static bool Replaces(CheckKind kind, string? saved, string firmware)
    {
        if (saved is null || firmware == "" || !saved.Contains(firmware, StringComparison.Ordinal)) return true;
        var old = saved.Contains(Marker(CheckKind.StoppedEarly), StringComparison.Ordinal) ? CheckKind.StoppedEarly
            : saved.Contains(Marker(CheckKind.Calibration), StringComparison.Ordinal) ? CheckKind.Calibration : CheckKind.Full;
        return kind >= old;
    }
}

/// <summary>What saved check results come from, the least complete first.</summary>
public enum CheckKind { StoppedEarly, Calibration, Full }

/// <summary>The parts of a setting the test-value choice needs.</summary>
public sealed record SettingDefView(string Name, IReadOnlyDictionary<string, int>? Values, int? Min, int? Max)
{
    public static SettingDefView Of(Profile.SettingDef s) => new(s.Name, s.Values, s.Min, s.Max);
}
