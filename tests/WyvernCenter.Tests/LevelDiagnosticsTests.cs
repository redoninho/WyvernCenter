using WyvernCenter.Core.Monitoring;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>
/// What the MSI-level step records so a report explains a level that changes nothing (seen on a GP66 Leopard 11UH):
/// which firmware bytes the switch changed, and whether Intel's Dynamic Tuning software is there.
/// </summary>
public class LevelDiagnosticsTests
{
    [Fact]
    public void Diff_ListsWhatChanged_InAddressOrder()
    {
        var before = new Dictionary<string, int> { ["EC 0xD2"] = 0xC1, ["EC 0xEB"] = 0x00, ["EC 0x50"] = 0x00, ["EC 0x68"] = 70 };
        var after = new Dictionary<string, int> { ["EC 0xD2"] = 0xC2, ["EC 0xEB"] = 0x0F, ["EC 0x50"] = 0x00, ["EC 0x68"] = 72 };
        Assert.Equal("EC 0x68 0x46→0x48, EC 0xD2 0xC1→0xC2, EC 0xEB 0x00→0x0F", FirmwareSnapshot.Diff(before, after));
    }

    [Fact]
    public void Diff_SaysSoWhenNothingChanged_OrSomethingCouldntBeRead()
    {
        var same = new Dictionary<string, int> { ["EC 0xD2"] = 0xC1 };
        Assert.Equal("no byte changed", FirmwareSnapshot.Diff(same, same));
        Assert.Equal("not read", FirmwareSnapshot.Diff(null, same));
        Assert.Equal("EC 0xD2 0xC1→(unreadable)", FirmwareSnapshot.Diff(same, new Dictionary<string, int>()));
    }

    [Fact]
    public void Diff_KeepsALongListShort()
    {
        var all256 = Enumerable.Range(0, 256).ToDictionary(i => $"EC 0x{i:X2}", _ => 0);
        Assert.DoesNotContain("more", FirmwareSnapshot.Diff(all256, all256.ToDictionary(kv => kv.Key, _ => 1)));   // every EC byte fits
        Assert.Contains("EC 0xFF 0x00→0x01", FirmwareSnapshot.Diff(all256, all256.ToDictionary(kv => kv.Key, _ => 1)));
        var many = Enumerable.Range(0, 400).ToDictionary(i => $"MSI_CPU[{i}]", _ => 0);
        Assert.EndsWith("and 100 more", FirmwareSnapshot.Diff(many, many.ToDictionary(kv => kv.Key, _ => 1)));
    }

    [Fact]
    public void FromWmi2_ReadsEveryEcByteButTheBatterys()
    {
        var fw = new FakeWmi2();
        fw.Ram[0xD2] = 0xC1;
        fw.Ram[0xEB] = 0x0F;
        var snap = FirmwareSnapshot.FromWmi2(Wmi2Ec.Detect(fw)!);
        Assert.Equal(256 - 50, snap.Count);
        Assert.Equal(0xC1, snap["EC 0xD2"]);
        Assert.Equal(0x0F, snap["EC 0xEB"]);
    }

    [Fact]
    public void FromScm_ReadsTheFirmwareClasses()
    {
        var scm = new FakeScm();
        scm[ScmClass.System, 7] = 0xC2;
        var snap = FirmwareSnapshot.FromScm(scm);
        Assert.Equal(0xC2, snap["MSI_System[7]"]);
        Assert.DoesNotContain(snap.Keys, k => k.Contains("Battery"));     // battery blocks can hold serial numbers
    }

    [Theory]
    [InlineData("esifsvc", "Intel(R) Dynamic Tuning service", "Running", true)]
    [InlineData("dptftcs", "Intel(R) Dynamic Platform and Thermal Framework", "Running", true)]
    [InlineData("Spooler", "Print Spooler", "Running", false)]
    public void IntelTuning_IsFoundByName(string name, string display, string state, bool found)
    {
        var text = PowerTuning.Describe(new[] { (name, display, state) });
        Assert.Equal(found, text.StartsWith("found", StringComparison.Ordinal));
        if (found) Assert.Contains(display, text);
        else Assert.Equal("not found (no Intel Dynamic Tuning / DPTF driver or service)", text);
    }
}
