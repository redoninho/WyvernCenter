using System.Text;
using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Verify;

/// <summary>
/// Readings: live values to judge. Observe: press a key, Wyvern watches. Change: Wyvern changes it, then puts it back.
/// Measure: Wyvern changes it under CPU load and compares power and clock itself (see <see cref="ModeMeasurement"/>).
/// </summary>
public enum StepKind { Readings, Observe, Change, Measure }

public enum StepAnswer { Unanswered, Yes, No, Skipped }

/// <param name="Setting">The setting watched or changed; null for the readings step and Max Cooling.</param>
/// <param name="Optional">Not every MSI laptop has this key or feature: Skip is a normal answer.</param>
public sealed record VerifyStep(string Id, StepKind Kind, string Title, string Instruction, string Question, string? Setting, bool Optional = false);

/// <param name="Notes">What Wyvern saw itself (values before / during / after, read-backs).</param>
/// <param name="Accepted">The MSI level was changed and read back, also where its effect couldn't be measured.</param>
public sealed record VerifyResult(string Id, string Title, StepAnswer Answer, string Notes, bool Accepted = false);

/// <summary>
/// The steps of "Verify my laptop" for this laptop: only what its profile can read (or the wizard may change). The
/// readings come first and change nothing; the change steps each change one setting briefly and put it back.
/// </summary>
public static class VerifyPlan
{
    public const string MaxCooling = "maxCooling";
    /// <summary>Where a report can be posted instead of emailed (the "Support my laptop" form).</summary>
    public const string ReportIssueUrl = "https://github.com/redoninho/WyvernCenter/issues/new?template=new-model.yml";

    /// <summary>
    /// Whether the check showed Wyvern can change settings here: a change the owner or the measurement confirmed, or an
    /// MSI level that was written and read back. The second matters on a laptop too hot to measure under load and
    /// without a plain keyboard light: nothing else could ever confirm it.
    /// </summary>
    public static bool ProvesControl(IReadOnlyList<VerifyStep> steps, IReadOnlyList<VerifyResult> results) =>
        results.Any(r => r.Accepted || (r.Answer == StepAnswer.Yes
            && steps.FirstOrDefault(s => s.Id == r.Id)?.Kind is StepKind.Change or StepKind.Measure));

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
        null => "this level",
        _ => char.ToUpperInvariant(valueName[0]) + valueName[1..],
    };

    private const string KbdSkip = "Skip if your keyboard has no backlight, or has RGB lighting (that's run by its own chip, not the firmware).";

    /// <param name="fits">False for a setting whose byte clearly isn't that setting here: it gets no steps.</param>
    public static IReadOnlyList<VerifyStep> For(EcController ec, bool maxCoolingAvailable, Func<string, bool>? fits = null)
    {
        var steps = new List<VerifyStep>
        {
            new("sensors", StepKind.Readings, "Temperatures and fans",
                "These are the temperatures and fan speeds Wyvern Center reads from the laptop. The GPU shows – while it's " +
                "asleep, which is normal on laptops that switch between graphics chips.",
                "Do they look right? Temperatures roughly 30–100 °C, and the fans speed up when the laptop is busy.", null),
        };
        bool Readable(string s) => ec.IsReadable(s);
        bool Testable(string s) => ec.IsTestable(s) && ec.IsReadable(s);

        var keyboard = fits?.Invoke("kbdBacklight") ?? true;
        if (keyboard && Readable("kbdBacklight"))
            steps.Add(new("kbdKey", StepKind.Observe, "Keyboard light key",
                "Press your keyboard backlight key a few times (often Fn + F8, F9 or F10; on some, Fn + Page Up / Page Down). " + KbdSkip,
                "Did the keyboard light itself change? (Wyvern notes its own number.)", "kbdBacklight", Optional: true));
        if (Readable("coolerBoost"))
            steps.Add(new("boostKey", StepKind.Observe, "Cooler Boost button",
                "If your laptop has a Cooler Boost button or key, press it, wait for the fans, then press it again. Skip if it hasn't.",
                "Did Wyvern show Cooler Boost turning on and off with the fans?", "coolerBoost", Optional: true));

        if (keyboard && Testable("kbdBacklight"))
            steps.Add(new("kbdChange", StepKind.Change, "Keyboard light (test)",
                "Wyvern will change the keyboard light level, then put it back. " + KbdSkip,
                "Did the keyboard light change when Wyvern changed it?", "kbdBacklight", Optional: true));
        if (Testable("shiftMode"))
            steps.Add(new("modeMeasure", StepKind.Measure, "MSI level (measured)",
                "The MSI level (Super Battery, Normal, Extreme; MSI Center calls them its modes) sets the firmware's power " +
                $"limits, so it only shows under load. Wyvern runs the CPU at full load for {ModeMeasurement.CurrentPhaseSeconds} s in your " +
                $"current level, then {ModeMeasurement.TestPhaseSeconds} s in another, and puts your level back. " +
                "Too hot? It tries a lighter load.",
                "Nothing to judge: Wyvern measures it. Click Run it.", "shiftMode"));
        // Fan curves need no step of their own: 0-150 on every laptop (MSI's own range), custom-curve mode 0x8D on WMI
        // v1 (MSI's value) and 0x4D on WMI v2 (seen working on both testers' laptops), and Wyvern watches in normal use
        // whether the firmware follows them (Features.FanObserver; the findings go into the report).
        if (Testable("coolerBoost"))
            steps.Add(new("boostChange", StepKind.Change, "Cooler Boost (test)",
                "Wyvern will turn Cooler Boost on for a few seconds, then off again. The fans get loud.",
                "Did the fans go to full speed?", "coolerBoost"));
        else if (maxCoolingAvailable)
            steps.Add(new("maxCoolingChange", StepKind.Change, "Max Cooling (test)",
                "Wyvern will set both fans to full speed for a few seconds, then put your fans back. The fans get loud.",
                "Did the fans go to full speed?", MaxCooling));
        if (Testable("chargeLimit"))
            steps.Add(new("chargeChange", StepKind.Change, "Battery charge limit (test)",
                "Wyvern will set the charge limit to a different value, then put it back.",
                "If the battery is above the new limit, does Windows' battery icon say \"not charging\"? Skip if you can't tell.",
                "chargeLimit", Optional: true));
        return steps;
    }

    /// <summary>
    /// The value a change step writes: clearly different from now, inside the setting's allowed values. Null when
    /// nothing else is allowed.
    /// </summary>
    public static int? TestValue(SettingDefView s, int current) => s switch
    {
        // Named levels: eco (lower limits: the safe direction, and clearly measurable under load), else turbo, else any
        // other allowed value.
        { Values: { Count: > 0 } v } => new[] { "eco", "turbo" }.Where(v.ContainsKey).Select(k => v[k])
            .Concat(v.Values).Where(x => x != current).Select(x => (int?)x).FirstOrDefault(),
        { Min: int min, Max: int max } when s.Name == "chargeLimit" => current > 80 ? 80 : 100,
        { Min: int min, Max: int max } => current == max ? min : max,
        _ => null,
    };

    /// <summary>The "Verify my laptop" section of a support report.</summary>
    public static string ToMarkdown(IReadOnlyList<VerifyResult> results, string firmware, DateTime when)
    {
        var sb = new StringBuilder();
        sb.AppendLine("### Verify my laptop").AppendLine();
        sb.AppendLine($"Run {when:yyyy-MM-dd HH:mm} on firmware {(firmware == "" ? "unknown" : firmware)}.").AppendLine();
        sb.AppendLine("| Step | Answer | What Wyvern saw |").AppendLine("|---|---|---|");
        foreach (var r in results)
            sb.AppendLine($"| {r.Title} | {r.Answer} | {r.Notes.Replace("|", "/").Replace("\n", " ")} |");
        return sb.ToString();
    }
}

/// <summary>The parts of a setting the test-value choice needs.</summary>
public sealed record SettingDefView(string Name, IReadOnlyDictionary<string, int>? Values, int? Min, int? Max)
{
    public static SettingDefView Of(Profile.SettingDef s) => new(s.Name, s.Values, s.Min, s.Max);
}
