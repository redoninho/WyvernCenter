using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace WyvernCenter.Core.Profile;

/// <summary>
/// The machine-readable end of a support report: everything needed to replay the laptop in a test. An allow-list: only
/// what has a property here can get into it. Raw bytes are hex without spaces ("??" = refused, "xx" = battery data, left out).
/// </summary>
public sealed record ReportData
{
    public const int CurrentFormat = 1;

    public int Format { get; init; } = CurrentFormat;
    public string App { get; init; } = "";
    /// <summary>"scm" (WMI v1) or "wmi2".</summary>
    public string Interface { get; init; } = "";
    public string? InterfaceVersion { get; init; }
    public string? Access { get; init; }
    public string Firmware { get; init; } = "";
    public string Board { get; init; } = "";
    public string Model { get; init; } = "";
    public string Bios { get; init; } = "";
    public string Support { get; init; } = "";
    public string? Profile { get; init; }
    public bool? Control { get; init; }
    /// <summary>WMI v1: SCM0 class → its bytes; null when it couldn't be read.</summary>
    public IReadOnlyDictionary<string, string?>? Scm { get; init; }
    /// <summary>WMI v2: Get_EC's flag byte, the 256 EC bytes, and MSI's typed blocks (trailing zeros cut).</summary>
    public int? EcFlags { get; init; }
    public string? EcRam { get; init; }
    public IReadOnlyDictionary<string, string?>? Blocks { get; init; }
    /// <summary>Settings whose current byte isn't recognised: "shiftMode@System[7]=0x82".</summary>
    public IReadOnlyList<string>? Unrecognised { get; init; }
    /// <summary>Per fan "cpu": asked value, RPM, °C.</summary>
    public IReadOnlyDictionary<string, int?[]>? Fans { get; init; }
    public IReadOnlyList<FanTest>? FanTests { get; init; }
    public CheckInfo? Check { get; init; }
    /// <summary>Lighting chips: USB model numbers and report shape only.</summary>
    public IReadOnlyList<string>? Lights { get; init; }
    /// <summary>"shiftMode@System[7] 0x80:0xC2=0x80 Failed didNotHold x2" (before:wanted=read back).</summary>
    public IReadOnlyList<string>? Writes { get; init; }

    public sealed record FanTest(string Fan, string Step, int? Before, int? Peak, int? Asked, double? Seconds, int? TempC);
    public sealed record CheckInfo(string? App, string? Date, IReadOnlyList<Step> Steps);
    public sealed record Step(string Id, string Answer, bool Accepted, string Note);

    // ---- Text form ----------------------------------------------------------------------------------

    private const string Begin = "WYVERN-DATA", Finish = "WYVERN-END";
    private const int LineLength = 72;
    // Relaxed: only ASCII is left by then, and "+" or "<" as \u002B would only make it longer. Never put in a web page.
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The block as pasted into an email: short lines, plain ASCII, with the number of characters and a checksum so a cut
    /// or changed paste shows. Spaces and line breaks don't count, as mail programs change those.
    /// </summary>
    public string Encode()
    {
        var json = Ascii(JsonSerializer.Serialize(this, Json));
        var (length, sum) = Fingerprint(json);
        var sb = new StringBuilder().AppendLine($"{Begin} {CurrentFormat} chars={length} sum={sum}");
        for (var at = 0; at < json.Length;)
        {
            var take = Math.Min(LineLength, json.Length - at);
            // Never a space at either end of a line (trimmed on the way) or a ">" at its start (an email's quote mark).
            while (take > 1 && at + take < json.Length && (json[at + take - 1] == ' ' || json[at + take] is ' ' or '>')) take--;
            sb.AppendLine(json.Substring(at, take));
            at += take;
        }
        return sb.AppendLine(Finish).ToString();
    }

    /// <summary>Finds and reads the block in a report as received (quoted, re-wrapped or indented is fine).</summary>
    /// <returns>The data, or what is wrong with it: missing, cut off or changed.</returns>
    public static (ReportData? Data, string? Problem) Decode(string text)
    {
        var head = Regex.Match(text, Begin + @"\s+(\d+)\s+chars=(\d+)\s+sum=([0-9a-f]+)");
        if (!head.Success) return (null, "no data block in this text");
        if (int.Parse(head.Groups[1].Value, CultureInfo.InvariantCulture) > CurrentFormat) return (null, "made by a newer Wyvern Center");
        var rest = text[(head.Index + head.Length)..];
        var end = rest.IndexOf(Finish, StringComparison.Ordinal);
        var json = string.Concat((end < 0 ? rest : rest[..end]).Split('\n').Select(l => Regex.Replace(l.Replace('\u00A0', ' '), @"^[\s>]+|\s+$", "")));
        var (length, sum) = Fingerprint(json);
        var expected = int.Parse(head.Groups[2].Value, CultureInfo.InvariantCulture);
        if (end < 0 || length < expected) return (null, $"cut off: {Math.Min(length, expected)} of {expected} characters arrived");
        if (length != expected || sum != head.Groups[3].Value) return (null, "changed on the way: the checksum doesn't match");
        try { return JsonSerializer.Deserialize<ReportData>(json, Json) is { } d ? (d, null) : (null, "empty data block"); }
        catch (JsonException) { return (null, "not readable"); }
    }

    private static (int Length, string Sum) Fingerprint(string json)
    {
        var solid = new string(json.Where(c => !char.IsWhiteSpace(c)).ToArray());
        return (solid.Length, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(solid)))[..12].ToLowerInvariant());
    }

    private static string Ascii(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Replace(" °C", " C"))
            sb.Append(c switch { '→' => "->", '–' => "-", '·' => ",", '…' => "...", '×' => "x", '`' => "'", < (char)0x7F => c.ToString(), _ => "?" });
        return sb.ToString();
    }

    public static string Hex(IEnumerable<int?> bytes) => string.Concat(bytes.Select(b => b is int v ? v.ToString("X2", CultureInfo.InvariantCulture) : "??"));

    /// <summary>The bytes of a hex text; null for refused or left-out ones.</summary>
    public static int?[] Bytes(string hex) => Enumerable.Range(0, hex.Length / 2)
        .Select(i => int.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : (int?)null).ToArray();
}
