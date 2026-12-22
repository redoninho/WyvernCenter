using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using WyvernCenter.Core.Safety;

namespace WyvernCenter.Core.Verify;

/// <summary>
/// The last "Verify my laptop" run, kept for the next support report together with what it was run on: results from
/// another firmware don't belong in the report, and results from an older Wyvern have to say so.
/// </summary>
/// <param name="App">The Wyvern version that ran it; null when it was saved before that was recorded (0.6.1 and older).</param>
/// <param name="Failures">Write attempts that failed or were refused during the check (Wyvern restarts after set-up).</param>
public sealed record SavedCheck(string? App, string Firmware, DateTime? When, IReadOnlyList<VerifyResult> Results,
    IReadOnlyList<FanResponse>? Fans = null, IReadOnlyList<WriteRecord>? Failures = null,
    CheckKind Kind = CheckKind.Full)
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Null when the text isn't a saved check.</summary>
    public static SavedCheck? FromJson(string text)
    {
        try { return JsonSerializer.Deserialize<SavedCheck>(text, Json) is { Results: not null, Firmware: not null } c ? c : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads the verify.md older versions left (<see cref="VerifyPlan.ToMarkdown"/>).</summary>
    public static SavedCheck? FromMarkdown(string text)
    {
        var head = Regex.Match(text, @"^Run (\S+ \S+) on firmware (.+)\.\s*$", RegexOptions.Multiline);
        if (!head.Success) return null;
        var results = Regex.Matches(text, @"^\| (.*?) \| (Yes|No|Skipped|Unanswered) \| (.*) \|\s*$", RegexOptions.Multiline)
            .Select(m => new VerifyResult("", m.Groups[1].Value, Enum.Parse<StepAnswer>(m.Groups[2].Value), m.Groups[3].Value)).ToList();
        return new SavedCheck(null, head.Groups[2].Value, DateTime.TryParse(head.Groups[1].Value, out var when) ? when : null, results);
    }
}
