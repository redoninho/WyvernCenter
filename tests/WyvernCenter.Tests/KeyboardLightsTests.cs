using System.ComponentModel;
using WyvernCenter.Core.Keyboard;

namespace WyvernCenter.Tests;

public class KeyboardLightsTests
{
    private static readonly LightColor Orange = new(255, 128, 0);

    private sealed class FakeHid : IHid, IHidLink
    {
        public List<HidDevice> Devices = new();
        public List<byte[]> Sent = new();
        public int Opened;
        public bool Refuse;
        public IReadOnlyList<HidDevice> List(IReadOnlySet<int> vendors) => Devices.Where(d => vendors.Contains(d.Vid)).ToList();
        public IHidLink Open(HidDevice device) { Opened++; return this; }
        public void SetFeature(byte[] report) { if (Refuse) throw new Win32Exception(31); Sent.Add(report); }
        public void Dispose() { }
    }

    private static HidDevice Device(int vid, int pid, int page = 0x00FF, int feature = 64) => new(@"\\?\hid#secret-serial", vid, pid, 0x0100, page, 1, feature, 0);

    private static (KeyboardLights Lights, FakeHid Hid) With(HidDevice? device, string model = "Katana 15", bool gg = false)
    {
        var hid = new FakeHid();
        if (device is not null) hid.Devices.Add(device);
        return (new KeyboardLights(hid, model, () => gg, _ => { }), hid);
    }

    private static IReadOnlyList<byte[]> One(LightProtocol protocol, LightColor color, int level) => LightReports.Steady(protocol, new[] { color }, level);
    private static readonly LightColor[] Four = { new(255, 0, 0), new(0, 255, 0), new(0, 0, 255), new(255, 255, 255) };

    [Fact]
    public void FourZones_EachZonesBitThenItsColour()
    {
        var r = LightReports.Steady(LightProtocol.FourZone, Four, 3);
        Assert.Equal(new[] { "02010100", "02010200", "02010400", "02010800" }, r.Where((_, i) => i % 2 == 0).Select(p => Start(p, 4)));
        Assert.Equal(new[] { "00FF0000", "0000FF00", "000000FF", "00FFFFFF" }, r.Where((_, i) => i % 2 == 1).Select(p => Convert.ToHexString(p.AsSpan(10, 4))));
        Assert.Equal(2, LightReports.Steady(LightProtocol.FourZone, Four, 0).Count); // off: all at once
        Assert.Equal(2, LightReports.Steady(LightProtocol.FourZone, new[] { Orange, Orange, Orange, Orange }, 3).Count);
        Assert.Equal(2, LightReports.Steady(LightProtocol.Zones, Four, 3).Count); // no zones known: the first colour
    }

    [Fact]
    public void SteelSeries_AndThreeZone_ColourTheirParts()
    {
        var colour = LightReports.Steady(LightProtocol.SteelSeries, Four, 3).SelectMany(p => Enumerable.Range(0, 130).Select(i => p.AsSpan(5 + i * 4, 4).ToArray()))
            .Where(s => s[0] != 0xFF).ToDictionary(s => s[0], s => Convert.ToHexString(s.AsSpan(1)));
        Assert.Equal(("FF0000", "00FF00", "0000FF", "FFFFFF"), (colour[0x04], colour[0x0B], colour[0x28], colour[0x59])); // A, H, Enter, pad 1
        Assert.Equal(new[] { "01", "04", "06" }, LightReports.Steady(LightProtocol.ThreeZone, Four[..3], 3).Take(3).Select(r => Convert.ToHexString(r.AsSpan(4, 1))));
    }

    private static string Start(byte[] report, int count) => Convert.ToHexString(report.AsSpan(0, count));

    [Theory]
    [InlineData(0x1462, 0x1601, 0x00FF, 64, LightProtocol.FourZone)]
    [InlineData(0x0DB0, 0x2633, 0xFF00, 64, LightProtocol.FourZone)]
    [InlineData(0x0DB0, 0x2654, 0xFF00, 64, LightProtocol.Zones)]
    [InlineData(0x1462, 0x1565, 0x00FF, 64, LightProtocol.PerKey)]
    [InlineData(0x1462, 0x1563, 0x00FF, 64, LightProtocol.SingleZone)]
    [InlineData(0x1038, 0x1122, 0xFFC0, 525, LightProtocol.SteelSeries)]
    [InlineData(0x1038, 0x113A, 0xFFC0, 525, LightProtocol.SteelSeries)]
    [InlineData(0x1770, 0xFF00, 0xFF00, 8, LightProtocol.ThreeZone)]
    [InlineData(0x1462, 0x7C35, 0x00FF, 64, null)]  // an MSI motherboard: never written
    [InlineData(0x1462, 0x1601, 0x0001, 64, null)]  // the keys' own collection of a known chip
    [InlineData(0x1462, 0x1601, 0x00FF, 185, null)] // a known ID with another shape
    [InlineData(0x1038, 0x1161, 0xFFC0, 525, null)] // a light bar
    [InlineData(0x1038, 0x2062, 0xFFC0, 525, null)]
    public void OnlyKnownChipsOfTheRightShapeAreWritten(int vid, int pid, int page, int feature, LightProtocol? expected)
    {
        var (lights, hid) = With(Device(vid, pid, page, feature));
        Assert.Equal(expected, lights.Find()?.Protocol);
        Assert.Equal(0, hid.Opened); // looking never opens it for writing
        var problem = lights.Set(new[] { Orange }, 3);
        Assert.Equal(expected is null, problem is not null);
        Assert.Equal(expected is null, hid.Sent.Count == 0);
        Assert.All(hid.Sent, r => Assert.Equal(feature, r.Length));
    }

    [Fact]
    public void NoChip_NothingHappens()
    {
        var (lights, hid) = With(null);
        Assert.Null(lights.Find());
        Assert.NotNull(lights.Set(new[] { Orange }, 3));
        Assert.Equal(0, hid.Opened);
    }

    [Fact]
    public void TheOldLaptopWithOtherCommandsIsLeftAlone()
    {
        Assert.Null(With(Device(0x1770, 0xFF00, 0xFF00, 8), "GT683R").Lights.Find());
        Assert.Null(With(Device(0x1038, 0xFFFF, 1, 91)).Lights.Find()); // a SteelSeries mouse…
        var mouse = With(Device(0x1038, 0x1702, 1, 91)).Lights;
        mouse.Find();
        Assert.Empty(mouse.Found); // …isn't even in the report
    }

    [Fact]
    public void MsiChip_SelectsAllThenOneSteadyColour()
    {
        var r = One(LightProtocol.Zones, Orange, 3);
        Assert.Equal(2, r.Count);
        Assert.Equal("0201" + string.Concat(Enumerable.Repeat("FF", 32)) + "0000", Start(r[0], 36));
        Assert.Equal("020201" + "640032320F0100", Start(r[1], 10));
        Assert.Equal("00FF8000" + "64FF8000" + "00", Convert.ToHexString(r[1].AsSpan(10, 9)));
        Assert.Equal("02020000", Start(One(LightProtocol.Zones, Orange, 0)[1], 4));
        Assert.Equal("02020600", Start(One(LightProtocol.PerKey, Orange, 0)[1], 4));
    }

    [Fact]
    public void SingleZoneChip()
    {
        Assert.Equal("020001000A01FF800000", Start(One(LightProtocol.SingleZone, Orange, 3).Single(), 10));
        Assert.Equal("020000000000", Start(One(LightProtocol.SingleZone, Orange, 0).Single(), 6));
    }

    [Fact]
    public void SteelSeries_EveryKeyOnce_UnusedPlacesMarked()
    {
        var r = One(LightProtocol.SteelSeries, Orange, 3);
        Assert.Equal(2, r.Count);
        Assert.All(r, p => { Assert.Equal(525, p.Length); Assert.Equal("000C006600", Start(p, 5)); });
        var slots = r.SelectMany(p => Enumerable.Range(0, 130).Select(i => p.AsSpan(5 + i * 4, 4).ToArray())).ToList();
        var used = slots.Where(s => s[0] != 0xFF).ToList();
        Assert.Equal(used.Count, used.Select(s => s[0]).Distinct().Count());
        Assert.Contains(used, s => s[0] == 0x04);
        Assert.Contains(used, s => s[0] == 0xF0);
        Assert.All(used, s => Assert.Equal("FF8000", Convert.ToHexString(s.AsSpan(1))));
        Assert.All(r, p => Assert.True(Enumerable.Range(0, 130).Count(i => p[5 + i * 4] != 0xFF) <= 64));
    }

    [Fact]
    public void ThreeZone_NearestOfItsEightColours()
    {
        Assert.Equal(new[] { "01024201020000EC", "01024202020000EC", "01024203020000EC", "01024101000000EC" },
            One(LightProtocol.ThreeZone, Orange, 3).Select(r => Convert.ToHexString(r)));
        Assert.Equal("01024201000300EC", Convert.ToHexString(One(LightProtocol.ThreeZone, Orange, 0)[0]));
        Assert.Equal("01024201080200EC", Convert.ToHexString(One(LightProtocol.ThreeZone, new(255, 255, 255), 1)[0]));
    }

    /// <summary>Whatever colour or level: only these commands. Never a save, a flash write or one that broke keyboards.</summary>
    [Fact]
    public void OnlyTheKnownSafeCommandsAreEverSent()
    {
        var allowed = new Dictionary<LightProtocol, string[]>
        {
            [LightProtocol.Zones] = new[] { "0201", "0202", "02B0" }, [LightProtocol.FourZone] = new[] { "0201", "0202", "02B0" }, [LightProtocol.PerKey] = new[] { "0201", "0202", "02B0" },
            [LightProtocol.SingleZone] = new[] { "0200" }, [LightProtocol.SteelSeries] = new[] { "000C" }, [LightProtocol.ThreeZone] = new[] { "0102" },
        };
        foreach (var protocol in Enum.GetValues<LightProtocol>())
            foreach (var color in new LightColor[] { default, new(1, 2, 3), new(9, 11, 0xA0), new(255, 255, 255) })
                for (var level = -1; level <= 4; level++)
                    Assert.All(One(protocol, color, level).Concat(LightReports.Steady(protocol, new[] { color, Orange, new(9, 0xB, 0xF1), Orange }[..LightReports.ZoneCount(protocol)], level)).Concat(LightReports.BackToSaved(protocol)),
                        r => Assert.Contains(Start(r, 2), allowed[protocol]));
    }

    [Fact]
    public void LevelsScaleTheColour() => Assert.Equal(new[] { "#000000", "#592C00", "#A55300", "#FF8000" },
        LightReports.Percent.Select(p => Orange.Scaled(p).ToString()));

    [Fact]
    public void SteelSeriesOwnAppRunning_NothingIsSent()
    {
        var (lights, hid) = With(Device(0x1038, 0x1122, 0xFFC0, 525), gg: true);
        Assert.Contains("SteelSeries GG", lights.Set(new[] { Orange }, 3));
        Assert.Empty(hid.Sent);
    }

    [Fact]
    public void Refused_IsReportedNotThrown()
    {
        var (lights, hid) = With(Device(0x1462, 0x1601));
        hid.Refuse = true;
        Assert.Contains("error 31", lights.Set(new[] { Orange }, 2));
        Assert.Contains("error 31", lights.Last);
    }

    [Fact]
    public void ReportText_HasNoDevicePath()
    {
        var chip = With(Device(0x1462, 0x1601)).Lights.Find()!;
        Assert.Equal("1462:1601 v0100 page 00FF/01 feature 64: FourZone", chip.ToString());
    }

    [Fact]
    public void RealWindowsListing_NeverThrows() => new KeyboardLights(new WindowsHid(), "").Find();
}
