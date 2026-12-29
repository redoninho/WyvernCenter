using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Core.Profile;

/// <summary>
/// The text a laptop owner sends: what Wyvern concluded, what the machine is, what was tried and what came of it, every
/// value its MSI firmware interface reports, and the same as data for a test (<see cref="ReportData"/>). It is often
/// all the developer ever gets. Battery data is left out (it can hold serial numbers); no serial numbers, user names,
/// paths, profile names or error texts are included.
/// </summary>
public static class SupportReport
{
    /// <summary>One fan now. <paramref name="Asked"/>: the curve value the firmware is running (0-150).</summary>
    public sealed record Fan(string Name, int? Asked, int? Rpm, int? TempC);

    /// <summary>What else decides how the laptop behaves right now.</summary>
    /// <param name="Power">"charger", "battery" or "unknown".</param>
    /// <param name="ActiveProfile">The kind of profile (a preset's name, "custom" or "none"), never its own name.</param>
    public sealed record State(string Access, bool ControlOn, string Power, int? BatteryPercent, string WindowsMode, int? CpuMaxPercent,
        int? CpuMaxMhz, string ActiveProfile, int? TempTargetC, bool FailsafeOn, bool MaxCoolingOn);

    /// <summary>MSI's own service as the way to the charge limit on a WMI v1 laptop.</summary>
    public enum MsiServiceRoute { NotInstalled, Off, On }

    public sealed record Info(
        string AppVersion,
        string Manufacturer,
        string Model,
        string Family,
        string Board,
        string Bios,
        string Cpu,
        IReadOnlyList<string> Gpus,
        string FirmwareId,
        ModelSupport Support,
        string? ProfileName,
        IReadOnlyDictionary<ScmClass, IReadOnlyList<int>?> Scm,
        IReadOnlyList<(string Name, string Status)> MsiServices,
        byte[]? Dsdt,
        Wmi2Dump? Wmi2 = null,
        SavedCheck? Check = null,
        string? FansMarkdown = null,
        string? PowerTuning = null,
        ModelProfile? Profile = null,
        IReadOnlyList<Fan>? Fans = null,
        State? Now = null,
        IReadOnlyList<WriteRecord>? Writes = null,
        MsiServiceRoute ServiceRoute = MsiServiceRoute.NotInstalled,
        // One line on what Wyvern did about a fan that didn't turn; null when nothing was needed.
        string? FanRemedy = null,
        // Lighting chips by model number (no serial numbers or device paths), and what the last change did.
        IReadOnlyList<string>? Lights = null,
        string? LightResult = null);

    public static readonly IReadOnlyList<ScmClass> ClassesToDump =
        Enum.GetValues<ScmClass>().Where(c => c is not (ScmClass.MasterBattery or ScmClass.SlaveBattery)).ToList();

    /// <summary>What a report stays under, so it reads well in an email: the longest notes and oldest successes go first.</summary>
    public const int MaxLength = 12_000;

    public static string Build(Info i)
    {
        // Results from another firmware say nothing about this one: the conclusions mention them, nothing else does.
        var conclusions = ReportConclusions.For(i);
        if (i.Check is { } c && !SameFirmware(i)) i = i with { Check = null };
        var text = "";
        foreach (var (note, notes, writes) in new[] { (900, 2400, 40), (500, 1200, 25), (200, 600, 12) })
        {
            text = Build(i, conclusions, note, notes, writes);
            if (text.Length <= MaxLength) break;
        }
        return text;
    }

    internal static bool SameFirmware(Info i) => i.Check is { } c && string.Equals(c.Firmware, i.FirmwareId, StringComparison.OrdinalIgnoreCase);

    private static string Build(Info i, IReadOnlyList<string> conclusions, int noteLength, int allNotes, int maxWrites)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Wyvern Center support report").AppendLine();
        sb.AppendLine("Please send all of it: the last line reads \"End of report\".").AppendLine();
        sb.AppendLine("### Wyvern's conclusions").AppendLine();
        foreach (var line in conclusions) sb.AppendLine("- " + line);
        if (conclusions.Count == 0) sb.AppendLine("- Nothing wrong found.");
        sb.AppendLine();

        sb.AppendLine("### This laptop").AppendLine();
        sb.AppendLine($"- Wyvern Center: {i.AppVersion}");
        sb.AppendLine($"- Laptop: {Clean(i.Manufacturer)} {Clean(i.Model)} (family {Clean(i.Family)}, board {Clean(i.Board)})");
        sb.AppendLine($"- BIOS: {Clean(i.Bios)}");
        sb.AppendLine($"- CPU: {Clean(i.Cpu)}");
        sb.AppendLine($"- GPU: {Clean(string.Join(" + ", i.Gpus))}");
        sb.AppendLine($"- EC firmware: {(i.FirmwareId == "" ? "(not readable)" : i.FirmwareId)}");
        sb.AppendLine($"- Support: {i.Support}{(i.ProfileName is null ? "" : $" (profile: {i.ProfileName})")}");
        if (i.Now is { } n)
        {
            sb.AppendLine($"- Control: {(n.ControlOn ? "on" : "off (readings only)")}, through {n.Access}");
            sb.AppendLine($"- Power: {n.Power}{(n.BatteryPercent is int b ? $", battery {b} %" : "")}; Windows power mode {n.WindowsMode}; CPU limit " +
                          $"{(n.CpuMaxPercent is int p ? $"{p} %" : "unknown")}{(n.CpuMaxMhz is > 0 and int mhz ? $", {mhz} MHz" : "")}");
            sb.AppendLine($"- Profile in use: {n.ActiveProfile}; temperature target {(n.TempTargetC is int t ? $"{t} °C" : "off")}; " +
                          $"overheating protection {(n.FailsafeOn ? "ACTIVE" : "not active")}; Max Cooling {(n.MaxCoolingOn ? "on" : "off")}");
        }
        var installed = i.MsiServices.Where(s => s.Status != NotInstalled).ToList();
        sb.AppendLine("- MSI software: " + (installed.Count == 0 ? "none installed" : string.Join("; ", installed.Select(s => $"{s.Name}: {s.Status}"))));
        if (i.Lights is { Count: > 0 } lights) sb.AppendLine($"- Keyboard lighting chips: {string.Join("; ", lights)}{(i.LightResult is null ? "" : $". Last change: {i.LightResult}")}");
        if (i.PowerTuning is not null) sb.AppendLine($"- Intel power tuning (Dynamic Tuning / DPTF): {Clean(i.PowerTuning, 300)}");
        if (NotExposed(i) is { Count: > 0 } missing) sb.AppendLine($"- Not offered by this laptop's firmware interface: {string.Join(", ", missing)}");
        if (i.Dsdt is { } dsdt)
            sb.AppendLine($"- ACPI table: dsdt.aml ({dsdt.Length} bytes, SHA-256 {Convert.ToHexString(SHA256.HashData(dsdt))[..16].ToLowerInvariant()}). " +
                          $"Attach it too if you can: it shows where the firmware keeps each {(i.Wmi2 is null ? "SCM0" : "WMI v2")} value");
        sb.AppendLine();

        AddFans(sb, i);
        AddCheck(sb, i);
        AddWrites(sb, i);

        // A WMI v2 laptop has no SCM0: its section replaces the (all unreadable) SCM0 one.
        if (i.Wmi2 is null || i.Scm.Values.Any(v => v is not null))
        {
            sb.AppendLine("### SCM0 values (first index of each row, then raw bytes)").AppendLine().AppendLine("```");
            foreach (var (cls, values) in i.Scm.Where(kv => ClassesToDump.Contains(kv.Key)).OrderBy(kv => kv.Key))
            {
                var name = ScmNames.WmiClass(cls);
                if (values is null) { sb.AppendLine($"{name}: unreadable"); continue; }
                // MSI_Software from 6 on is the firmware version again (the data block has it all).
                var shown = cls == ScmClass.Software ? Math.Min(6, values.Count) : values.Count;
                for (var start = 0; start < shown; start += 16)
                    sb.AppendLine($"{name + $"[{start}]",-17}" + string.Join(" ", values.Take(shown).Skip(start).Take(16).Select(v => $"{v:X2}")));
            }
            sb.AppendLine("```").AppendLine();
        }
        if (i.Wmi2 is not null) sb.Append(i.Wmi2.ToMarkdown()).AppendLine();

        sb.AppendLine("### Data for the developer (please leave it as it is)").AppendLine().AppendLine("```");
        sb.Append(Data(i, noteLength, allNotes, maxWrites).Encode()).AppendLine("```").AppendLine();
        sb.AppendLine("End of report");
        return sb.ToString();
    }

    // ---- Sections -----------------------------------------------------------------------------------

    public const string NotInstalled = "not installed";

    private static void AddFans(StringBuilder sb, Info i)
    {
        var tests = i.Check?.Fans ?? Array.Empty<FanResponse>();
        if (i.Fans is { Count: > 0 } || tests.Count > 0 || i.FanRemedy is not null)
        {
            sb.AppendLine("### Fans").AppendLine();
            foreach (var f in i.Fans ?? Array.Empty<Fan>())
                sb.AppendLine($"- {f.Name} fan now: set to {Or(f.Asked)} of 150, {Or(f.Rpm)} RPM, {Or(f.TempC)} °C");
            foreach (var t in tests)
                sb.AppendLine($"- {t.Fan} fan in \"{t.Step}\": {Or(t.Before)} RPM before, {Or(t.Peak)} RPM at most (set to {Or(t.Asked)}), " +
                              $"{(t.Seconds is double s ? FormattableString.Invariant($"faster after {s} s") : "never clearly faster")}, {Or(t.TempC)} °C");
            if (i.FanRemedy is not null) sb.AppendLine("- Fan that didn't turn: " + Clean(i.FanRemedy, 300));
            sb.AppendLine();
        }
        if (i.FansMarkdown is not null) sb.Append(i.FansMarkdown.TrimEnd()).AppendLine().AppendLine();
    }

    private static void AddCheck(StringBuilder sb, Info i)
    {
        sb.AppendLine("### Check my laptop").AppendLine();
        if (i.Check is not { } c)
        {
            sb.AppendLine("Not run on this firmware yet (Settings → This laptop).").AppendLine();
            return;
        }
        sb.AppendLine($"Run {c.When?.ToString("yyyy-MM-dd HH:mm") ?? "(date unknown)"} with Wyvern Center {c.App ?? "(version not recorded, 0.6.1 or older)"}{c.Kind switch { CheckKind.Calibration => " (the automatic calibration only)", CheckKind.StoppedEarly => " (stopped before the end)", _ => "" }}.").AppendLine();
        foreach (var r in c.Results)
            sb.AppendLine($"- {r.Title}: {r.Answer}{(r.Accepted ? " (change accepted)" : "")}. {Clean(Condense(r.Notes), 220)}");
        sb.AppendLine();
    }

    private static void AddWrites(StringBuilder sb, Info i)
    {
        var writes = AllWrites(i);
        if (writes.Count == 0) return;
        sb.AppendLine("### Changes since Wyvern started, and during the check").AppendLine();
        var failed = writes.Where(w => !w.Ok).ToList();
        foreach (var w in failed.TakeLast(10)) sb.AppendLine("- " + Line(w, i.Profile));
        if (failed.Count > 10) sb.AppendLine($"- {failed.Count - 10} more kinds of failure are in the data below");
        var good = writes.Where(w => w.Ok).ToList();
        sb.AppendLine(good.Count == 0 ? "- Nothing was changed successfully"
            : $"- Worked and read back: {string.Join(", ", good.Select(w => FriendlyName(w.Setting)).Distinct())}");
        sb.AppendLine();
    }

    /// <summary>This run's attempts and the check's failures (Wyvern restarts at the end of set-up, which starts a new list).</summary>
    internal static IReadOnlyList<WriteRecord> AllWrites(Info i)
    {
        var now = i.Writes ?? Array.Empty<WriteRecord>();
        static WriteRecord Key(WriteRecord w) => w with { Count = 1, At = default };
        var known = now.Select(Key).ToHashSet();
        var check = SameFirmware(i) ? i.Check!.Failures : null;
        return check is null ? now : check.Where(w => !known.Contains(Key(w))).Concat(now).ToList();
    }

    /// <summary>"shiftMode@System[7] 0x80:0xC2=0x80 Failed didNotHold x2" (raw before : wanted = read back).</summary>
    private static string Line(WriteRecord w, ModelProfile? profile)
    {
        static string Byte(int? v) => v is int b ? $"0x{b:X2}" : "?";
        var where = profile?.Settings.GetValueOrDefault(w.Setting) is { } s ? "@" + Address(s) : "";
        var bytes = w.Before is null && w.Wanted is null ? "" : $" {Byte(w.Before)}:{Byte(w.Wanted)}={Byte(w.ReadBack)}";
        return $"{w.Setting}{where}{bytes} {w.Outcome}{(w.Reason == "" ? "" : " " + w.Reason)}{(w.Count > 1 ? $" x{w.Count}" : "")}";
    }

    private static ReportData Data(Info i, int noteLength, int allNotes, int maxWrites)
    {
        var left = allNotes;
        ReportData.Step Step(VerifyResult r)
        {
            var note = Clean(Condense(r.Notes), Math.Min(noteLength, left));
            left = Math.Max(0, left - note.Length);
            return new ReportData.Step(r.Id == "" ? Clean(r.Title) : r.Id, r.Answer.ToString(), r.Accepted, note);
        }
        var writes = AllWrites(i);
        // Failures first when there isn't room for all, then the newest successes; listed in their own order.
        var kept = writes.Where(w => !w.Ok).TakeLast(maxWrites).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var w in writes.Where(w => w.Ok).Reverse().Take(maxWrites - kept.Count)) kept.Add(w);
        return new ReportData
        {
            App = i.AppVersion,
            Interface = i.Wmi2 is null ? "scm" : "wmi2",
            InterfaceVersion = i.Wmi2 is { } v ? $"{v.Major}.{v.Minor}" : null,
            Access = i.Now?.Access,
            Firmware = i.FirmwareId,
            Board = Clean(i.Board),
            Model = Clean(i.Model),
            Bios = Clean(i.Bios),
            Support = i.Support.ToString(),
            Profile = i.ProfileName,
            Control = i.Now?.ControlOn,
            Scm = i.Wmi2 is not null ? null : i.Scm.Where(kv => ClassesToDump.Contains(kv.Key))
                .ToDictionary(kv => kv.Key.ToString(), kv => kv.Value is null ? null : ReportData.Hex(kv.Value.Select(x => (int?)x))),
            EcFlags = i.Wmi2?.Ec is { } ec ? (ec.TigerLakeClass ? 0x80 : 0) | (ec.EcRamPageChanged ? 0x40 : 0) | (ec.EcRamMainVersion << 4) | ec.EcRamSubVersion : null,
            EcRam = i.Wmi2 is null ? null : string.Concat(i.Wmi2.EcRam.Select((b, at) => Wmi2Dump.IsBattery(at) ? "xx" : ReportData.Hex(new[] { b }))),
            Blocks = i.Wmi2?.Blocks.ToDictionary(b => b.Name, b => b.Data is null ? null : ReportData.Hex(Wmi2Dump.Trimmed(b.Data).Select(x => (int?)x))),
            Unrecognised = Unrecognised(i).Select(u => $"{u.Setting}@{Address(i.Profile!.Settings[u.Setting])}=0x{u.Raw:X2}").ToList(),
            Fans = i.Fans?.ToDictionary(f => f.Name, f => new[] { f.Asked, f.Rpm, f.TempC }),
            FanTests = i.Check?.Fans?.Select(t => new ReportData.FanTest(t.Fan, t.Step, t.Before, t.Peak, t.Asked, t.Seconds, t.TempC)).ToList(),
            Check = i.Check is { } c ? new ReportData.CheckInfo(c.App, c.When?.ToString("yyyy-MM-dd"), c.Results.Select(Step).ToList()) : null,
            Lights = i.Lights is { Count: > 0 } ? i.Lights : null,
            Writes = writes.Where(kept.Contains).Select(w => Line(w, i.Profile)).ToList(),
        };
    }

    // ---- Helpers ------------------------------------------------------------------------------------

    /// <summary>Settings Wyvern would write whose byte, in this report's own readings, isn't one it recognises.</summary>
    internal static IReadOnlyList<(string Setting, int Raw)> Unrecognised(Info i) => i.Profile is null ? Array.Empty<(string, int)>()
        : i.Profile.Settings.Values.Where(s => !s.ReadOnly && s.Block is null)
            .Select(s => (Def: s, Raw: s.Route switch
            {
                Route.Scm => i.Scm.GetValueOrDefault(s.Class!.Value) is { } all && s.Index < all.Count ? all[s.Index!.Value] : (int?)null,
                Route.Wmi2 => i.Wmi2?.EcRam[s.EcOffset!.Value],
                _ => null,
            }))
            .Where(x => x.Raw is int raw && !x.Def.LooksRight(raw)).Select(x => (x.Def.Name, x.Raw!.Value)).ToList();

    /// <summary>What the interface has no value for at all: not the same as one that couldn't be read.</summary>
    private static IReadOnlyList<string> NotExposed(Info i) => i.Profile is null ? Array.Empty<string>()
        : new[] { "coolerBoost", "chargeLimit" }.Where(n => i.Profile.Settings.GetValueOrDefault(n) is null or { Route: Route.Bridge }).Select(FriendlyName).ToList();

    public static string Address(SettingDef s) => s.Route switch
    {
        Route.Scm => $"{s.Class}[{s.Index}]",
        Route.Bridge => $"MsiService[0x{s.EcOffset:X2}]",
        _ when s.Block is { } b => $"{b.Method}({b.Parameter})[{b.Byte}]",
        _ => $"EC[0x{s.EcOffset:X2}]",
    };

    internal static string FriendlyName(string setting) => setting switch
    {
        "shiftMode" => "MSI level",
        "fanMode" => "fan mode",
        "kbdBacklight" => "keyboard light",
        "coolerBoost" => "Cooler Boost",
        "chargeLimit" => "charge limit",
        _ when setting.StartsWith("cpuCurve", StringComparison.Ordinal) => "CPU fan curve",
        _ when setting.StartsWith("gpuCurve", StringComparison.Ordinal) => "GPU fan curve",
        _ => setting,
    };

    /// <summary>The setting at the start of a sentence.</summary>
    internal static string The(string setting) => setting == "coolerBoost" ? "Cooler Boost" : "The " + FriendlyName(setting);

    private static string Or(int? v) => v?.ToString() ?? "?";

    /// <summary>
    /// A run of live readings ("CPU 49 °C · fan 2400 RPM → CPU 50 °C · fan 2341 RPM → …") as one, with ranges: only where
    /// three or more in a row differ in nothing but their numbers.
    /// </summary>
    public static string Condense(string note)
    {
        const string arrow = " → ";
        var parts = note.Split(arrow);
        static string Shape(string s) => Regex.Replace(s, @"\d+", "#");
        var result = new List<string>();
        for (var at = 0; at < parts.Length;)
        {
            var run = parts.Skip(at).TakeWhile(p => Shape(p) == Shape(parts[at])).ToList();
            if (run.Count < 3 || !run[0].Contains("RPM", StringComparison.Ordinal)) { result.Add(parts[at++]); continue; }
            var numbers = run.Select(p => Regex.Matches(p, @"\d+").Select(m => int.Parse(m.Value)).ToArray()).ToList();
            var n = 0;
            result.Add(Regex.Replace(run[0], @"\d+", _ =>
            {
                int low = numbers.Min(x => x[n]), high = numbers.Max(x => x[n]);
                n++;
                return low == high ? $"{low}" : $"{low}–{high}";
            }) + $" ({run.Count} readings)");
            at += run.Count;
        }
        return string.Join(arrow, result);
    }

    /// <summary>One line, no Windows paths (they hold the user's name), nothing that ends a code block, not too long.</summary>
    public static string Clean(string text, int max = 100)
    {
        text = Regex.Replace(text, @"([A-Za-z]:|\\)\\[^;,""|]*", "(path)");
        text = Regex.Replace(text, @"[\s\p{Cc}]+", " ").Replace('`', '\'').Trim();
        return text.Length <= max ? text : max <= 1 ? "" : text[..(max - 1)] + "…";
    }

    /// <summary>The ACPI DSDT table (raw AML), or null. Contains the firmware's code, no personal data.</summary>
    public static byte[]? ReadDsdt()
    {
        const uint Acpi = 0x41435049, Dsdt = 0x54445344; // 'ACPI', 'DSDT' (little-endian table signature)
        try
        {
            var size = GetSystemFirmwareTable(Acpi, Dsdt, null, 0);
            if (size == 0) return null;
            var buffer = new byte[size];
            return GetSystemFirmwareTable(Acpi, Dsdt, buffer, size) == size ? buffer : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint provider, uint tableId, byte[]? buffer, uint size);
}
