using System.Globalization;
using System.Text.RegularExpressions;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Core.Verify;

/// <summary>
/// Every firmware byte Wyvern can read, keyed by where it lives ("EC 0xD2" on WMI v2, "MSI_System[7]" on WMI v1),
/// so the MSI-level step can report which bytes a level switch changed. Reads only; battery blocks are left out
/// (they can hold serial numbers).
/// </summary>
public static class FirmwareSnapshot
{
    /// <summary>
    /// The most changes a report lists (the rest are counted). Large enough for every EC byte: under load many bytes
    /// move (temperatures, fans), and the one that matters may sit high in the address range.
    /// </summary>
    public const int MaxListed = 300;

    public static IReadOnlyDictionary<string, int> FromWmi2(Wmi2Ec ec)
    {
        var bytes = new Dictionary<string, int>();
        for (var offset = 0; offset < 256; offset++)
        {
            if (Wmi2Dump.IsBattery(offset)) continue;
            try { bytes[$"EC 0x{offset:X2}"] = ec.ReadByte(offset); }
            catch { /* refused by the firmware: left out */ }
        }
        return bytes;
    }

    public static IReadOnlyDictionary<string, int> FromScm(IScmTransport scm)
    {
        var values = new Dictionary<string, int>();
        foreach (var c in SupportReport.ClassesToDump)
        {
            IReadOnlyList<int> all;
            try { all = scm.ReadAll(c); }
            catch { continue; }
            for (var i = 0; i < all.Count; i++) values[$"{ScmNames.WmiClass(c)}[{i}]"] = all[i];
        }
        return values;
    }

    /// <summary>"EC 0xD2 0xC1→0xC2, EC 0xEB 0x00→0x0F", in address order; "no byte changed"; "not read".</summary>
    public static string Diff(IReadOnlyDictionary<string, int>? before, IReadOnlyDictionary<string, int>? after)
    {
        if (before is null || after is null) return "not read";
        var changes = before.Keys.Union(after.Keys).OrderBy(SortKey, StringComparer.Ordinal)
            .Select(k => (Key: k, Was: before.TryGetValue(k, out var b) ? (int?)b : null, Now: after.TryGetValue(k, out var a) ? (int?)a : null))
            .Where(c => c.Was != c.Now)
            .Select(c => $"{c.Key} {Show(c.Was)}→{Show(c.Now)}")
            .ToList();
        if (changes.Count == 0) return "no byte changed";
        var listed = string.Join(", ", changes.Take(MaxListed));
        return changes.Count > MaxListed ? $"{listed} and {changes.Count - MaxListed} more" : listed;
    }

    private static string Show(int? v) => v is int x ? $"0x{x:X2}" : "(unreadable)";

    /// <summary>Numbers inside a key sort by value ("MSI_CPU[2]" before "MSI_CPU[11]").</summary>
    private static string SortKey(string key) => Regex.Replace(key, @"(0x[0-9A-Fa-f]+|\d+)", m =>
    {
        var text = m.Value;
        var value = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.Parse(text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)
            : int.Parse(text, CultureInfo.InvariantCulture);
        return value.ToString("D5", CultureInfo.InvariantCulture);
    });
}
