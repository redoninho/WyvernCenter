using System.ComponentModel;

namespace WyvernCenter.Core.Keyboard;

public enum LightProtocol
{
    /// <summary>MSI's own chip with 24 to 26 zones; coloured as a whole.</summary>
    Zones,
    /// <summary>MSI's own chip with 4 zones, each with its own colour.</summary>
    FourZone,
    /// <summary>MSI's own chip with one light per key: as <see cref="Zones"/>, but "off" has another number.</summary>
    PerKey,
    /// <summary>MSI's older single-zone chip (Alpha, Bravo, Delta, Pulse).</summary>
    SingleZone,
    /// <summary>SteelSeries per-key keyboards.</summary>
    SteelSeries,
    /// <summary>The 3-zone keyboards up to about 2017 ("MSI EPF USB"): eight fixed colours, four levels.</summary>
    ThreeZone,
}

public readonly record struct LightColor(byte R, byte G, byte B)
{
    public LightColor Scaled(int percent) => new((byte)(R * percent / 100), (byte)(G * percent / 100), (byte)(B * percent / 100));
    public static readonly LightColor White = new(255, 255, 255);
    public override string ToString() => $"#{R:X2}{G:X2}{B:X2}";
}

/// <summary>
/// The exact reports for steady colours. Only these are ever sent: nothing here saves to a
/// chip's memory, and commands that did damage or reach the chip's firmware (SteelSeries 0x09 and 0x0B, for example)
/// don't exist in Wyvern. Sources: MSI's own app, OpenRGB, msi-perkeyrgb, MSIKLM.
/// </summary>
public static class LightReports
{
    /// <summary>Brightness of the levels Off, Low, Mid, High in percent; these chips have no brightness of their own.</summary>
    public static readonly IReadOnlyList<int> Percent = new[] { 0, 35, 65, 100 };

    /// <summary>HID key codes lit on a SteelSeries keyboard: the standard keys, the modifiers and Fn (0xF0).</summary>
    private static readonly byte[] Keys = Enumerable.Range(0x04, 0x64 - 0x04 + 1).Where(k => k != 0x32)
        .Append(0x66).Concat(Enumerable.Range(0xE0, 7)).Append(0xF0).Select(k => (byte)k).ToArray();
    private const int KeysPerReport = 64, SteelSeriesSlots = 130;

    /// <summary>How many parts of the keyboard can have a colour of their own, from left to right.</summary>
    public static int ZoneCount(LightProtocol protocol) => protocol switch
    {
        LightProtocol.FourZone or LightProtocol.SteelSeries => 4,
        LightProtocol.ThreeZone => 3,
        _ => 1,
    };

    /// <param name="colors">One for the whole keyboard, or one per zone (<see cref="ZoneCount"/>); any other number: the first counts.</param>
    /// <param name="level">0 off to 3 high.</param>
    public static IReadOnlyList<byte[]> Steady(LightProtocol protocol, IReadOnlyList<LightColor> colors, int level)
    {
        level = Math.Clamp(level, 0, 3);
        if (level == 0 || colors.Count != ZoneCount(protocol) || colors.All(c => c == colors[0])) return Steady(protocol, colors[0], level);
        LightColor Scaled(int zone) => colors[zone].Scaled(Percent[level]);
        return protocol switch
        {
            // As MSI's app does it: one zone's bit, then its colour.
            LightProtocol.FourZone => Enumerable.Range(0, 4).SelectMany(z => new[] { Report(64, 2, 1, (byte)(1 << z)), MysticSteady(Scaled(z), 0x0F) }).ToList(),
            LightProtocol.SteelSeries => Keys.Chunk(KeysPerReport).Select(keys => SteelSeries(keys, k => Scaled(ZoneOf(k)))).ToList(),
            _ => ThreeZone(colors, level),
        };
    }

    /// <summary>A key's quarter of the keyboard, left to right (US layout; HID key codes).</summary>
    private static int ZoneOf(byte key) => key switch
    {
        // Esc, F1-F3, 1-4, Tab Q W E R, Caps A S D F, Z X C, `, left Shift/Ctrl/Alt/Win, Fn, <>
        0x29 or 0x3A or 0x3B or 0x3C or (>= 0x1E and <= 0x21) or 0x2B or 0x14 or 0x1A or 0x08 or 0x15 or 0x39 or 0x04 or 0x16 or 0x07 or 0x09
            or 0x1D or 0x1B or 0x06 or 0x35 or 0x64 or (>= 0xE0 and <= 0xE3) or 0xF0 => 0,
        // F4-F8, 5-9, T Y U I, G H J K, V B N M, Space
        (>= 0x3D and <= 0x41) or (>= 0x22 and <= 0x26) or 0x17 or 0x1C or 0x18 or 0x0C or 0x0A or 0x0B or 0x0D or 0x0E or 0x19 or 0x05 or 0x11
            or 0x10 or 0x2C => 1,
        // The number pad, the block above it and the arrows
        (>= 0x46 and <= 0x63) or 0x66 => 3,
        _ => 2,
    };

    private static IReadOnlyList<byte[]> Steady(LightProtocol protocol, LightColor color, int level)
    {
        var c = color.Scaled(Percent[level]);
        var off = c is { R: 0, G: 0, B: 0 };
        return protocol switch
        {
            LightProtocol.Zones or LightProtocol.FourZone => new[] { SelectAll(), off ? Report(64, 2, 2, 0) : MysticSteady(c, 0x0F) },
            LightProtocol.PerKey => new[] { SelectAll(), off ? Report(64, 2, 2, 6) : MysticSteady(c, 0x0A) },
            LightProtocol.SingleZone => new[] { off ? Report(64, 2) : Report(64, 2, 0, 1, 0, 10, 1, c.R, c.G, c.B) },
            LightProtocol.SteelSeries => Keys.Chunk(KeysPerReport).Select(keys => SteelSeries(keys, _ => c)).ToList(),
            LightProtocol.ThreeZone => ThreeZone(new[] { color, color, color }, off ? 0 : level),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol)),
        };
    }

    /// <summary>Back to the lighting saved in the chip; empty where there is no such command.</summary>
    public static IReadOnlyList<byte[]> BackToSaved(LightProtocol protocol) =>
        protocol is LightProtocol.Zones or LightProtocol.FourZone or LightProtocol.PerKey ? new[] { Report(64, 2, 0xB0) } : Array.Empty<byte[]>();

    private static byte[] SelectAll()
    {
        var r = Report(64, 2, 1);
        r.AsSpan(2, 32).Fill(0xFF);
        return r;
    }

    // Effect 1, then period, centre, wave length, wave and direction as MSI's app sends them (a steady colour has no use for
    // them), then the same colour at the start (0 %) and the end (100 %).
    private static byte[] MysticSteady(LightColor c, byte wave) => Report(64, 2, 2, 1, 100, 0, 50, 50, wave, 1, 0, 0, c.R, c.G, c.B, 100, c.R, c.G, c.B);

    private static byte[] SteelSeries(byte[] keys, Func<byte, LightColor> color)
    {
        var r = Report(525, 0, 0x0C, 0, 0x66, 0);
        for (var i = 0; i < SteelSeriesSlots; i++)
        {
            var used = i < keys.Length;
            r[5 + i * 4] = used ? keys[i] : (byte)0xFF; // 0xFF: no key
            if (used && color(keys[i]) is var c) (r[6 + i * 4], r[7 + i * 4], r[8 + i * 4]) = (c.R, c.G, c.B);
        }
        return r;
    }

    private static IReadOnlyList<byte[]> ThreeZone(IReadOnlyList<LightColor> colors, int level)
    {
        var list = Enumerable.Range(1, 3).Select(zone => Report(8, 1, 2, 0x42, (byte)zone, level == 0 ? (byte)0 : Preset(colors[zone - 1]), (byte)(3 - level), 0, 0xEC)).ToList();
        list.Add(Report(8, 1, 2, 0x41, 1 /* steady */, 0, 0, 0, 0xEC));
        return list;
    }

    /// <summary>The 3-zone keyboard's own colours, 1 to 8.</summary>
    private static readonly LightColor[] Presets =
    {
        new(255, 0, 0), new(255, 128, 0), new(255, 255, 0), new(0, 255, 0), new(0, 255, 255), new(0, 0, 255), new(160, 0, 255), new(255, 255, 255),
    };

    private static byte Preset(LightColor c)
    {
        int Distance(LightColor p) => (p.R - c.R) * (p.R - c.R) + (p.G - c.G) * (p.G - c.G) + (p.B - c.B) * (p.B - c.B);
        return (byte)(1 + Array.IndexOf(Presets, Presets.MinBy(Distance)));
    }

    private static byte[] Report(int length, params byte[] start)
    {
        var r = new byte[length];
        start.CopyTo(r, 0);
        return r;
    }
}

/// <summary>A lighting chip found in this laptop. <see cref="Protocol"/> is null for one Wyvern doesn't write to.</summary>
public sealed record LightChip(HidDevice Device, LightProtocol? Protocol)
{
    /// <summary>For the support report: model numbers only, never a serial number or a device path.</summary>
    public override string ToString() => $"{Device.Vid:X4}:{Device.Pid:X4} v{Device.Version:X4} page {Device.UsagePage:X4}/{Device.Usage:X2} " +
        $"feature {Device.FeatureLength}: {(Protocol is { } p ? p.ToString() : "not controlled")}";
}

/// <summary>
/// The light of RGB keyboards, which have their own USB chip and ignore the firmware's keyboard-light byte. Finds the
/// chip by its ID and shape, and writes only to those known; anything else is only listed. Call from the hardware queue.
/// </summary>
public sealed class KeyboardLights
{
    private const int Msi = 0x1462, MsiOther = 0x0DB0, SteelSeriesId = 0x1038, Epf = 0x1770;
    private static readonly HashSet<int> Vendors = new() { Msi, MsiOther, SteelSeriesId, Epf };
    private static readonly Dictionary<(int, int), LightProtocol> Known = new()
    {
        [(Msi, 0x1601)] = LightProtocol.FourZone, [(Msi, 0x1603)] = LightProtocol.Zones,
        [(MsiOther, 0x1602)] = LightProtocol.FourZone, [(MsiOther, 0x1604)] = LightProtocol.FourZone, [(MsiOther, 0x1605)] = LightProtocol.Zones,
        [(MsiOther, 0x1606)] = LightProtocol.FourZone, [(MsiOther, 0x1607)] = LightProtocol.Zones, [(MsiOther, 0x1608)] = LightProtocol.FourZone,
        [(MsiOther, 0x1801)] = LightProtocol.Zones, [(MsiOther, 0x2411)] = LightProtocol.FourZone, [(MsiOther, 0x2633)] = LightProtocol.FourZone,
        [(MsiOther, 0x2654)] = LightProtocol.Zones, [(MsiOther, 0x2655)] = LightProtocol.Zones,
        [(Msi, 0x1565)] = LightProtocol.PerKey,
        [(Msi, 0x1562)] = LightProtocol.SingleZone, [(Msi, 0x1563)] = LightProtocol.SingleZone, [(Msi, 0x1564)] = LightProtocol.SingleZone,
        [(SteelSeriesId, 0x1122)] = LightProtocol.SteelSeries, [(SteelSeriesId, 0x113A)] = LightProtocol.SteelSeries,
        [(Epf, 0xFF00)] = LightProtocol.ThreeZone,
    };

    private readonly IHid _hid;
    private readonly string _model;
    private readonly Action<int> _wait;
    private readonly Func<bool> _steelSeriesAppRuns;

    /// <param name="model">The laptop's model name: one old laptop shares a chip ID but not its commands.</param>
    public KeyboardLights(IHid hid, string model, Func<bool>? steelSeriesAppRuns = null, Action<int>? wait = null)
    {
        _hid = hid;
        _model = model;
        _steelSeriesAppRuns = steelSeriesAppRuns ?? (() => false);
        _wait = wait ?? Thread.Sleep;
    }

    /// <summary>The chip Wyvern can control; null when there is none (then nothing about the light changes).</summary>
    public LightChip? Chip { get; private set; }
    /// <summary>Every possible lighting chip, for the support report.</summary>
    public IReadOnlyList<LightChip> Found { get; private set; } = Array.Empty<LightChip>();
    /// <summary>What the last change did, for the support report; null when nothing was tried.</summary>
    public string? Last { get; private set; }

    /// <summary>Looks again (a chip gets a new address after sleep). Only reads descriptions; never throws.</summary>
    public LightChip? Find()
    {
        try
        {
            Found = _hid.List(Vendors).Where(Relevant).Select(d => new LightChip(d, ProtocolOf(d))).ToList();
        }
        catch (Exception ex) when (ex is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            Found = Array.Empty<LightChip>();
        }
        return Chip = Found.FirstOrDefault(c => c.Protocol is not null);
    }

    /// <returns>Null when the chip took it, else what went wrong.</returns>
    public string? Set(IReadOnlyList<LightColor> colors, int level) =>
        Send($"{string.Join(" ", colors)} level {level}", p => LightReports.Steady(p, colors, level));

    /// <summary>Back to the lighting saved in the chip, where it has that command.</summary>
    public string? BackToSaved() => Send("back to saved", LightReports.BackToSaved);

    private string? Send(string what, Func<LightProtocol, IReadOnlyList<byte[]>> reports)
    {
        if (Find() is not { Protocol: { } protocol } chip) return Note(what, "the keyboard's lighting chip isn't there right now");
        if (protocol == LightProtocol.SteelSeries && _steelSeriesAppRuns())
            return Note(what, "SteelSeries GG is running and controls the keyboard; close it first");
        var list = reports(protocol);
        if (list.Count == 0) return null;
        try
        {
            using var link = _hid.Open(chip.Device);
            for (var i = 0; i < list.Count; i++)
            {
                if (i > 0) _wait(20); // sent without a pause, some chips drop reports
                link.SetFeature(Fit(list[i], chip.Device.FeatureLength));
            }
            return Note(what, null);
        }
        catch (Win32Exception ex) { return Note(what, $"the keyboard didn't take it (error {ex.NativeErrorCode})"); }
    }

    private string? Note(string what, string? problem)
    {
        Last = $"{what}: {problem ?? "accepted"}";
        return problem;
    }

    /// <summary>Windows wants the device's full report length; only the 3-zone keyboard's may differ from the data's.</summary>
    private static byte[] Fit(byte[] report, int length)
    {
        if (report.Length < length) Array.Resize(ref report, length);
        return report;
    }

    // SteelSeries mice and headsets share the maker's ID; its laptop chips use this page.
    private static bool Relevant(HidDevice d) => d.FeatureLength > 0 && (d.Vid != SteelSeriesId || d.UsagePage == 0xFFC0);

    private LightProtocol? ProtocolOf(HidDevice d)
    {
        if (!Known.TryGetValue((d.Vid, d.Pid), out var protocol)) return null;
        var makersOwn = d.UsagePage == 0x00FF || d.UsagePage >= 0xFF00;
        return protocol switch
        {
            LightProtocol.SteelSeries => d.UsagePage == 0xFFC0 && d.FeatureLength == 525,
            LightProtocol.ThreeZone => d.FeatureLength >= 8 && !_model.Contains("GT683", StringComparison.OrdinalIgnoreCase),
            _ => makersOwn && d.FeatureLength == 64,
        } ? protocol : null;
    }
}
