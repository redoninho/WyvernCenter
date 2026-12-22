using System.Globalization;
using WyvernCenter.Core.Bridge;
using WyvernCenter.Core.Features;
using WyvernCenter.Core.Profile;
using WyvernCenter.Core.Safety;
using WyvernCenter.Core.Scm;
using WyvernCenter.Core.Wmi2;

namespace WyvernCenter.Tests;

/// <summary>What goes wrong, at the n-th write or read the laptop gets, or at one byte every time.</summary>
internal enum FaultKind
{
    None, ReadError, WriteError, WriteErrorButStored, WriteIgnored, ReadsOldValueOnce, NeighbourChanged, OtherAppSetsLevelBack,
    /// <summary>The first so many reads fail (the interface isn't ready yet), or only that one read.</summary>
    ReadsFailUntil, OneReadFails,
    ByteAlwaysErrors, ByteAlwaysIgnored,
}

/// <param name="At">The write it happens at (1 = the first), the read for the *Read(s)Fail* kinds, or the EC address for ByteAlways*.</param>
internal readonly record struct Fault(FaultKind Kind, int At)
{
    public bool Always => Kind is FaultKind.ByteAlwaysErrors or FaultKind.ByteAlwaysIgnored;
    /// <summary>Something besides Wyvern changes a byte: the end state isn't Wyvern's alone to answer for.</summary>
    public bool Outsider => Kind is FaultKind.NeighbourChanged or FaultKind.OtherAppSetsLevelBack;
}

/// <summary>A laptop's starting bytes by EC address: from a dump, a report or made up.</summary>
internal sealed record SimState(string Firmware, bool Wmi2, IReadOnlyDictionary<int, byte> Bytes)
{
    public override string ToString() => $"{Firmware} ({(Wmi2 ? "v2" : "v1")} {string.Join(' ', DumpedLaptop.Modes(Wmi2).Select(a => Bytes.GetValueOrDefault(a).ToString("X2")))})";
}

/// <summary>
/// The firmware of one laptop behind the real transports (over <see cref="FakeScm"/>, <see cref="FakeWmi2"/> and
/// <see cref="FakeBridge"/>), addressed by EC address on both interfaces. It checks every write as it arrives and can
/// misbehave once or always (<see cref="Fault"/>).
/// </summary>
internal sealed class DumpedLaptop : IScmTransport, IWmi2Transport, IEcBridge
{
    public const int CpuBlock = 0x71, GpuBlock = 0x89, Boost = 0x98;
    public static int Level(bool wmi2) => wmi2 ? 0xD2 : 0xF2;
    public static int Light(bool wmi2) => wmi2 ? 0xD3 : 0xF3;
    public static int FanMode(bool wmi2) => wmi2 ? 0xD4 : 0xF4;
    public static int Charge(bool wmi2) => wmi2 ? 0xD7 : 0xEF;
    public static int[] Modes(bool wmi2) => new[] { Level(wmi2), Light(wmi2), FanMode(wmi2), Charge(wmi2) };

    private readonly FakeScm _scm = new();
    private readonly FakeWmi2 _fw = new();
    private readonly FakeBridge _bridge = new();
    private readonly bool _wmi2;
    private readonly Fault _fault;
    private readonly Dictionary<int, SettingDef> _owner;
    private readonly Dictionary<int, HashSet<int>> _seen = new();   // values a byte had that Wyvern didn't choose
    private readonly Dictionary<int, int> _stale = new();
    private bool _failNextRead;
    private int _reads;

    public SimState Start { get; }
    public int Writes { get; private set; }
    /// <summary>The fault is over (or never was): the laptop behaves.</summary>
    public bool Healthy { get; set; }
    /// <summary>Rules broken by a write.</summary>
    public List<string> Violations { get; } = new();

    public DumpedLaptop(SimState start, ModelProfile profile, Fault fault = default)
    {
        (Start, _wmi2, _fault) = (start, start.Wmi2, fault);
        foreach (var (a, v) in start.Bytes) this[a] = v;
        _owner = profile.Settings.Values.Where(s => !s.ReadOnly && s.Verified).ToDictionary(AddressOf);
        foreach (var a in _owner.Keys) _seen[a] = new HashSet<int> { this[a] };
    }

    public IEcAccess Access()
    {
        if (!_wmi2) return new EcAccess(this, null, this);
        var wmi2 = Wmi2Ec.Detect(this)!;
        wmi2.WritesEnabled = true;
        return new EcAccess(this, wmi2);
    }

    /// <summary>The bytes Wyvern's settings live in.</summary>
    public IEnumerable<int> Owned => _owner.Keys;
    public SettingDef Setting(int address) => _owner[address];

    public byte this[int a]
    {
        get => Where(a) is { } i ? (byte)_scm[i.Class, i.Index]
            : !_wmi2 ? _bridge.Ec[a]
            : Point(a) is var (fan, k) && fan > 0 ? _fw.FanBlocks[fan][k] : _fw.Ram[a];
        set
        {
            if (Where(a) is { } i) _scm[i.Class, i.Index] = value;
            else if (!_wmi2) _bridge.Ec[a] = value;
            else if (Point(a) is var (fan, k) && fan > 0) _fw.FanBlocks[fan][k] = _fw.Ram[a] = value;
            else _fw.Ram[a] = value;
        }
    }

    /// <summary>The seven curve points of a fan, as they are now.</summary>
    public int[] Curve(int block) => Enumerable.Range(1, 7).Select(i => (int)this[block + i]).ToArray();

    // ---- Where things are ---------------------------------------------------------------------

    public static int AddressOf(SettingDef s) => s.Route switch
    {
        Route.Scm => Address(s.Class!.Value, s.Index!.Value) ?? throw new InvalidOperationException(s.Name + " isn't at a known EC address"),
        Route.Wmi2 when s.Block is { } b => (b.Parameter == 1 ? CpuBlock : GpuBlock) + b.Byte,
        _ => s.EcOffset!.Value,
    };

    private static int? Address(ScmClass c, int index) => (c, index) switch
    {
        (ScmClass.System, >= 7 and <= 9) => 0xEB + index,
        (ScmClass.Cpu, 1) => 0x68,
        (ScmClass.Cpu, 2) => CpuBlock,
        (ScmClass.Cpu, >= 4 and <= 10) => 0x65 + index,
        (ScmClass.Cpu, >= 11 and <= 17) => 0x67 + index,
        (ScmClass.Vga, 1) => 0x80,
        (ScmClass.Vga, 2) => GpuBlock,
        (ScmClass.Vga, >= 4 and <= 10) => 0x7D + index,
        (ScmClass.Vga, >= 11 and <= 17) => 0x7F + index,
        _ => null,
    };

    private static readonly Dictionary<int, (ScmClass Class, int Index)> ScmAt =
        (from c in new[] { ScmClass.System, ScmClass.Cpu, ScmClass.Vga }
         from i in Enumerable.Range(0, ScmNames.Count(c))
         where Address(c, i) is not null
         select (Address(c, i)!.Value, (c, i))).ToDictionary(x => x.Item1, x => x.Item2);

    private (ScmClass Class, int Index)? Where(int a) => !_wmi2 && ScmAt.TryGetValue(a, out var i) ? i : null;

    private static (int Fan, int Index) Point(int a) => a is >= CpuBlock and <= CpuBlock + 7 ? (1, a - CpuBlock)
        : a is >= GpuBlock and <= GpuBlock + 7 ? (2, a - GpuBlock) : (0, 0);

    // ---- Transports ---------------------------------------------------------------------------

    int IScmTransport.Read(ScmClass c, int index) => Address(c, index) is int a ? ReadAt(a) : _scm.Read(c, index);
    IReadOnlyList<int> IScmTransport.ReadAll(ScmClass c) => _scm.ReadAll(c);
    void IScmTransport.Write(ScmClass c, int index, int value)
    {
        if (Address(c, index) is int a) WriteAt((a, value));
        else Violations.Add($"wrote {c}[{index}], which is no setting");
    }

    bool IEcBridge.Available => true;
    bool IEcBridge.Ready => true;
    byte IEcBridge.ReadByte(int ecOffset) => (byte)ReadAt(ecOffset);
    void IEcBridge.WriteByte(int ecOffset, byte value) => WriteAt((ecOffset, value));

    byte[] IWmi2Transport.Call(Wmi2Method method, byte[] input)
    {
        switch (method)
        {
            case Wmi2Method.GetData:
                return new byte[] { 1, (byte)ReadAt(input[0]) }.Concat(new byte[30]).ToArray();
            case Wmi2Method.GetFan when input[0] is 1 or 2:
                var from = input[0] == 1 ? CpuBlock : GpuBlock;
                return new byte[] { 1 }.Concat(Enumerable.Range(from, 8).Select(a => (byte)ReadAt(a))).Concat(new byte[23]).ToArray();
            case Wmi2Method.SetData:
                WriteAt((input[0], input[1]));
                return new byte[] { 1 }.Concat(new byte[31]).ToArray();
            case Wmi2Method.SetFan when input[0] is 1 or 2:
                var block = input[0] == 1 ? CpuBlock : GpuBlock;
                WriteAt(Enumerable.Range(0, 8).Where(i => this[block + i] != input[1 + i]).Select(i => (block + i, (int)input[1 + i])).ToArray());
                return new byte[] { 1 }.Concat(new byte[31]).ToArray();
            case var m when !m.ToString().StartsWith("Get", StringComparison.Ordinal):
                Violations.Add($"called {method}({input[0]:X2})");
                return new byte[32];
            default:
                return _fw.Call(method, input);
        }
    }

    // ---- Behaviour ----------------------------------------------------------------------------

    private int ReadAt(int a)
    {
        _reads++;
        if (_failNextRead || (!Healthy && (_fault.Kind == FaultKind.ReadsFailUntil && _reads <= _fault.At || _fault.Kind == FaultKind.OneReadFails && _reads == _fault.At)))
        {
            _failNextRead = false;
            throw new InvalidOperationException("simulated read error");
        }
        return _stale.Remove(a, out var old) ? old : this[a];
    }

    private void WriteAt(params (int Address, int Value)[] changes)
    {
        Writes++;
        foreach (var (a, v) in changes) Check(a, v);
        var now = !Healthy && (_fault.Always ? changes.Any(c => c.Address == _fault.At) : Writes == _fault.At);
        var kind = now ? _fault.Kind : FaultKind.None;
        if (kind is FaultKind.WriteError or FaultKind.ByteAlwaysErrors) throw new InvalidOperationException("simulated write error");
        if (kind is FaultKind.WriteIgnored or FaultKind.ByteAlwaysIgnored) return;
        foreach (var (a, v) in changes)
        {
            if (kind == FaultKind.ReadsOldValueOnce) _stale[a] = this[a];
            this[a] = (byte)v;
        }
        switch (kind)
        {
            case FaultKind.WriteErrorButStored: throw new InvalidOperationException("simulated write error (it was stored)");
            case FaultKind.ReadError: _failNextRead = true; break;
            case FaultKind.OtherAppSetsLevelBack: Outside(Level(_wmi2), Start.Bytes.GetValueOrDefault(Level(_wmi2))); break;
            case FaultKind.NeighbourChanged when changes.Length > 0:
                var next = _owner.Keys.Where(k => changes.All(c => c.Address != k)).MinBy(k => Math.Abs(k - changes[0].Address));
                // Its lowest bit; a curve point stays inside the range a curve point has.
                Outside(next, (byte)(this[next] == 150 ? 149 : this[next] ^ (_owner[next].Mask & -_owner[next].Mask)));
                break;
        }
    }

    /// <summary>What something besides Wyvern changed.</summary>
    public readonly HashSet<int> ChangedOutside = new();

    private void Outside(int a, byte v)
    {
        ChangedOutside.Add(a);
        this[a] = v;
        _seen[a].Add(v);
    }

    private void Check(int a, int v)
    {
        if (!_owner.TryGetValue(a, out var s)) { Violations.Add($"wrote 0x{v:X2} to EC 0x{a:X2}, which is no writable setting"); return; }
        if (v is < 0 or > 0xFF) Violations.Add($"{s.Name}: wrote {v}, more than a byte");
        if (((v ^ this[a]) & ~(s.Mask | s.SetBits)) != 0) Violations.Add($"{s.Name}: changed bits that aren't its own (0x{this[a]:X2} -> 0x{v:X2})");
        if (!s.Allows((v & s.Mask) >> s.Shift) && !_seen[a].Contains(v)) Violations.Add($"{s.Name}: wrote 0x{v:X2}, which the profile doesn't list");
    }

    // ---- Starting states ----------------------------------------------------------------------

    /// <summary>One laptop per line of <see cref="FleetDumps"/>.</summary>
    public static IReadOnlyList<SimState> Fleet { get; } = Parse(FleetDumps.Wmi1, false).Concat(Parse(FleetDumps.Wmi2, true)).ToList();

    private static IEnumerable<SimState> Parse(string dumps, bool wmi2)
    {
        foreach (var line in dumps.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split(' ');
            var b = p.Skip(1).Take(5).Select(x => byte.Parse(x, NumberStyles.HexNumber)).ToArray();
            var fans = Convert.FromHexString(p[6]);
            var bytes = Enumerable.Range(0, fans.Length).ToDictionary(i => 0x68 + i, i => fans[i]);
            for (var i = 0; i < 4; i++) bytes[Modes(wmi2)[i]] = b[i];
            if (wmi2) bytes[Boost] = b[4];
            yield return new SimState(p[0], wmi2, bytes);
        }
    }
}
