using System.Reflection;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Verify;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>Turns the data block of a support report back into a simulated laptop.</summary>
public static class ReportLoader
{
    public static FirmwareInterface InterfaceOf(ReportData d) => d.Interface == "wmi2" ? FirmwareInterface.Wmi2 : FirmwareInterface.Scm;

    public static FakeScm Scm(ReportData d)
    {
        var scm = new FakeScm();
        foreach (var (name, hex) in d.Scm ?? new Dictionary<string, string?>())
        {
            var bytes = ReportData.Bytes(hex ?? "");
            for (var i = 0; i < bytes.Length; i++) scm[Enum.Parse<ScmClass>(name), i] = bytes[i] ?? 0;
        }
        return scm;
    }

    public static FakeWmi2 Wmi2(ReportData d)
    {
        var fw = new FakeWmi2
        {
            Major = int.Parse(d.InterfaceVersion!.Split('.')[0]), EcFlags = (byte)(d.EcFlags ?? 0),
            Firmware = d.Firmware.Replace(" ", "").PadRight(28, '\0'), Tach = Block("GetFan(0)", 4),
        };
        var ram = ReportData.Bytes(d.EcRam!);
        for (var i = 0; i < ram.Length; i++) fw.Ram[i] = (byte)(ram[i] ?? 0);
        foreach (var fan in new[] { 1, 2 }) Block($"GetFan({fan})", Wmi2Ec.FanBlockLength).CopyTo(fw.FanBlocks[fan], 0);
        return fw;

        byte[] Block(string name, int length) =>
            ReportData.Bytes(d.Blocks!.GetValueOrDefault(name) ?? "").Select(b => (byte)(b ?? 0)).Concat(new byte[length]).Take(length).ToArray();
    }

    /// <summary>The report's own profile and the generic one: a fix in one must hold in the other.</summary>
    public static IReadOnlyList<ModelProfile> Profiles(ReportData d) =>
        new[] { ProfileCatalog.Resolve(FirmwareId.Version(d.Firmware), InterfaceOf(d)).Profile!, ProfileCatalog.GenericFor(InterfaceOf(d)) }
            .DistinctBy(p => p.Name).ToList();

    /// <summary>
    /// The thermal failsafe, every preset and Restore on the simulated laptop. Returns everything that went wrong: writes
    /// refused or failed, and bytes that didn't come back.
    /// </summary>
    public static IReadOnlyList<string> Replay(ReportData d, ModelProfile profile, string dir)
    {
        var problems = new List<string>();
        FakeScm scm = Scm(d);
        FakeWmi2? fw = d.EcRam is null ? null : Wmi2(d);
        var wmi2 = fw is null ? null : Wmi2Ec.Detect(fw);
        if (wmi2 is not null) wmi2.WritesEnabled = true;
        var ec = new EcController(profile, new EcAccess(scm, wmi2), new SnapshotStore(Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json")),
            new WriteLog(Path.Combine(dir, "l.txt")), canWrite: true);
        string State() => fw is null
            ? string.Join(" ", SupportReport.ClassesToDump.Select(c => ReportData.Hex(scm.ReadAll(c).Select(v => (int?)v))))
            : Convert.ToHexString(fw.Ram) + Convert.ToHexString(fw.FanBlocks[1]) + Convert.ToHexString(fw.FanBlocks[2]);
        void Check(string when, IEnumerable<SetResult> results) =>
            problems.AddRange(results.Where(r => !r.Ok).Select(r => $"{profile.Name}, {when}: {r.Setting}: {r.Message}"));

        var before = State();
        var failsafe = new FailsafeCooling(ec);
        Check("failsafe", failsafe.Engage());
        if (failsafe.Release().UserFanPending) Check("failsafe over", ec.RestoreSnapshot(n => n is "fanMode" or "coolerBoost" || n.Contains("CurveSpeed")));
        foreach (var id in Presets.Ids)
            Check(id, new ProfileApplier(ec, new FakeCpuPower(), new FakeOverlay()).Apply(Presets.Create(id)));
        Check("restore", ec.RestoreSnapshot());
        if (State() != before) problems.Add($"{profile.Name}: not everything came back\n{before}\n{State()}");
        return problems;
    }
}

/// <summary>
/// Every received report in ReceivedReports\ must be controllable by every profile that can match it, and go back
/// exactly. How to add one: docs/adding-a-model.md, "Adding a received report as a test".
/// </summary>
public class ReceivedReportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wc-received-" + Guid.NewGuid().ToString("N"));
    public ReceivedReportTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    public static TheoryData<string> Files
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var n in Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n => n.StartsWith("ReceivedReports."))) data.Add(n);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void ReceivedReport_CanBeControlled_AndGoesBackExactly(string file)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(file)!;
        var (data, problem) = ReportData.Decode(new StreamReader(stream).ReadToEnd());
        Assert.True(data is not null, $"{file}: {problem}");
        AssertReplays(data);
    }

    private void AssertReplays(ReportData data)
    {
        var problems = ReportLoader.Profiles(data).SelectMany(p => ReportLoader.Replay(data, p, _dir)).ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // ---- The way there: a laptop → report → data block → the same laptop --------------------------------------

    public static SupportReport.Info Report(FakeScm scm, string firmware)
    {
        var match = ProfileCatalog.Resolve(firmware);
        return new SupportReport.Info(AppVersion: "0.6.2", "Micro-Star International Co., Ltd.", "GS65", "GS", "MS-16Q4", "E16Q4IMS.10D", "i7", new[] { "RTX" }, firmware,
            match.Support, match.Profile!.Name, SupportReport.ClassesToDump.ToDictionary(c => c, c => (IReadOnlyList<int>?)scm.ReadAll(c)),
            Array.Empty<(string, string)>(), null, Profile: match.Profile);
    }

    public static SupportReport.Info Report(FakeWmi2 fw)
    {
        var ec = Wmi2Ec.Detect(fw)!;
        var match = ProfileCatalog.Resolve(FirmwareId.Version(ec.Firmware), FirmwareInterface.Wmi2);
        return new SupportReport.Info(AppVersion: "0.6.2", "Micro-Star International Co., Ltd.", "Thin 15", "GF", "MS-16R8", "E16R8IMS.508", "i5", new[] { "RTX" }, ec.Firmware,
            match.Support, match.Profile!.Name, SupportReport.ClassesToDump.ToDictionary(c => c, _ => (IReadOnlyList<int>?)null),
            Array.Empty<(string, string)>(), null, Wmi2Dump.Read(ec), Profile: match.Profile);
    }

    public static FakeWmi2 Laptop2()
    {
        var fw = new FakeWmi2 { Firmware = "16R8IMS2.1160823202410:37:57" };
        (fw.Ram[0x68], fw.Ram[0x71], fw.Ram[0xD2], fw.Ram[0xD3], fw.Ram[0xD4], fw.Ram[0xD7]) = (50, 43, 0xC1, 0x83, 0x0D, 0x80);
        return fw;
    }

    [Theory]
    [MemberData(nameof(RealLaptopReplayTests.Reports), MemberType = typeof(RealLaptopReplayTests))]
    public void OlderLaptop_ComesBackFromItsReport_ByteForByte(string firmware, string system, string cpu, string vga)
    {
        var scm = new FakeScm();
        foreach (var (c, hex) in new[] { (ScmClass.System, system), (ScmClass.Cpu, cpu), (ScmClass.Vga, vga) })
        {
            var bytes = ReportData.Bytes(hex.Replace(" ", ""));
            for (var i = 0; i < bytes.Length; i++) scm[c, i] = bytes[i]!.Value;
        }
        var (data, problem) = ReportData.Decode(SupportReport.Build(Report(scm, firmware)));
        Assert.Null(problem);
        Assert.Equal(firmware, data!.Firmware);
        foreach (var c in SupportReport.ClassesToDump) Assert.Equal(scm.ReadAll(c), ReportLoader.Scm(data).ReadAll(c));
        AssertReplays(data);
    }

    [Fact]
    public void NewerLaptop_ComesBackFromItsReport_ExceptItsBatteryBytes()
    {
        var fw = Laptop2();
        foreach (var i in new[] { 0x31, 0x32 }.Concat(Enumerable.Range(0x38, 0x30))) fw.Ram[i] = 0xAB;
        var text = SupportReport.Build(Report(fw));
        Assert.DoesNotContain("AB AB", text);
        Assert.DoesNotContain("ABAB", text);
        var data = ReportData.Decode(text).Data!;
        var back = ReportLoader.Wmi2(data);
        Assert.Equal(fw.Ram.Select((b, i) => Wmi2Dump.IsBattery(i) ? (byte)0 : b), back.Ram);
        Assert.Equal(fw.FanBlocks[1], back.FanBlocks[1]);
        Assert.Equal(fw.Tach, back.Tach);
        Assert.Equal(Wmi2Ec.Detect(fw)!.Ec, Wmi2Ec.Detect(back)!.Ec);
        AssertReplays(data);
    }

    [Fact]
    public void LaptopWithAnUnknownValue_FailsItsReplay_AndItsReportSaysSo()
    {
        var fw = Laptop2();
        fw.Ram[0xD2] = 0x93;
        var text = SupportReport.Build(Report(fw));
        Assert.Contains("The MSI level holds a value Wyvern doesn't recognise (0x93), so nothing was changed there. " + ReportConclusions.NeedsDeveloper, text);
        var data = ReportData.Decode(text).Data!;
        Assert.Equal(new[] { "shiftMode@EC[0xD2]=0x93" }, data.Unrecognised);
        Assert.Contains(ReportLoader.Replay(data, ReportLoader.Profiles(data)[0], _dir), p => p.Contains("shiftMode"));
    }

    [Fact]
    public void DataBlock_SurvivesAnEmail_AndSaysWhenItDidNot()
    {
        var text = SupportReport.Build(Report(Laptop2()) with
        {
            Check = new SavedCheck("0.6.2", "16R8IMS2.116 08232024 10:37:57", null, new[] { new VerifyResult("x", "Test", StepAnswer.Yes, "49 °C → 50 °C, a  b; 0x80 -> 0xC2 > done") }),
        });
        var quoted = string.Join("\r\n", text.Split(Environment.NewLine).Select(l => "> " + l.Replace(' ', '\u00A0') + "  "));
        Assert.Null(ReportData.Decode(quoted).Problem);
        Assert.Equal(ReportData.Decode(text).Data!.Check!.Steps[0], ReportData.Decode(quoted).Data!.Check!.Steps[0]);
        Assert.StartsWith("cut off", ReportData.Decode(text[..(text.IndexOf("WYVERN-DATA") + 600)]).Problem);
        Assert.StartsWith("changed", ReportData.Decode(text.Replace("\"app\":\"0.6.2\"", "\"app\":\"0.6.3\"")).Problem);
        Assert.StartsWith("no data block", ReportData.Decode("hello").Problem);
    }
}
