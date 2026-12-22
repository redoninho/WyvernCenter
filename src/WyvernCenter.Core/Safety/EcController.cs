using WyvernCenter.Core.Profile;

namespace WyvernCenter.Core.Safety;

public enum SetOutcome { Ok, Rejected, Failed }

/// <param name="Error">The interface threw (passing, says nothing about the setting), as opposed to a refused value.</param>
public sealed record SetResult(string Setting, SetOutcome Outcome, string Message, bool Error = false)
{
    public bool Ok => Outcome == SetOutcome.Ok;
    /// <summary>The raw bytes of the attempt, where it got as far as reading the setting.</summary>
    public WriteBytes? Bytes { get; init; }
    /// <summary>The message for a support report: an error's kind instead of its own text, which can hold paths or names.</summary>
    public string ReportText => Bytes?.Error is { } kind ? $"interface error ({kind})" : Message;
}

/// <param name="Error">The kind of error (never its text) when the interface failed.</param>
public sealed record WriteBytes(int? Before, int? Wanted = null, int? ReadBack = null, string? Error = null)
{
    public static string Kind(Exception ex) =>
        ex is AcpiWmi.AcpiWmiException a ? $"AcpiWmi {a.Code}" : ex.GetType().Name;
}

/// <summary>
/// The only component allowed to write hardware. Every write is: known setting, writable, verified on this
/// firmware, not failed this session, route available, value whitelisted; then snapshot, masked
/// read-modify-write, read-back check, revert on mismatch, log.
/// </summary>
public sealed partial class EcController
{
    private readonly ModelProfile? _profile;
    private readonly IEcAccess _access;
    private readonly SnapshotStore _snapshots;
    private readonly WriteLog _log;
    private readonly bool _canWrite;
    // Settings not to write for now, and until when: for the session when the firmware refused the value, for
    // ErrorCooldown after an interface error (those pass).
    private readonly Dictionary<string, DateTime> _failed = new();
    public static readonly TimeSpan ErrorCooldown = TimeSpan.FromSeconds(60);
    /// <summary>After a write the firmware ignored. Long, but not for good: some only ignore writes for a while.</summary>
    public static readonly TimeSpan RefusedCooldown = TimeSpan.FromMinutes(10);
    /// <summary>Settable for tests.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    /// <summary>Between two tries of the same read or write. Settable for tests.</summary>
    public Action Pause { get; set; } = () => Thread.Sleep(20);
    // One lock per route (SCM0 and WMI v2 are separate firmware interfaces).
    private readonly object _scmLock = new();
    private readonly object _wmi2Lock = new();
    private readonly object _bridgeLock = new();   // MSI's service can be slow to start: never blocks firmware writes
    // The snapshot file and _snapshotted. Never held while reading hardware, so a slow read can't hold up another
    // route's writes (e.g. the thermal failsafe's).
    private readonly object _snapshotLock = new();
    private readonly object _stateLock = new();     // guards _failed and the read-error log set
    private readonly HashSet<string> _snapshotted = new();
    private bool _lostLogged;

    private readonly bool _canTest;
    private volatile bool _testing;

    /// <param name="canTest">Admin rights and a safe data folder: the "Verify my laptop" wizard may run.</param>
    public EcController(ModelProfile? profile, IEcAccess access, SnapshotStore snapshots, WriteLog log, bool canWrite, bool canTest = false)
    {
        _canTest = canTest;
        _profile = profile;
        _access = access;
        _snapshots = snapshots;
        _journal = snapshots.Journal();
        _log = log;
        _canWrite = canWrite;
    }

    public ModelProfile? Profile => _profile;

    /// <summary>Told of every write attempt, on the thread that made it (see <see cref="WriteHistory"/>).</summary>
    public event Action<SetResult>? Attempted;

    /// <summary>True when no profile matched this firmware or the process lacks admin rights.</summary>
    public bool ReadOnlyMode => _profile is null || !_canWrite;

    public bool Has(string name) => _profile?.Settings.ContainsKey(name) ?? false;

    /// <summary>Whether a setting can be written right now.</summary>
    public bool IsAvailable(string name)
    {
        if (ReadOnlyMode || !_profile!.Settings.TryGetValue(name, out var s)) return false;
        if (s.ReadOnly || !s.Verified) return false;
        lock (_stateLock)
            if (IsFailedLocked(name)) return false;
        return _access.IsAvailable(s); // must stay cheap: the UI thread calls this
    }

    private object LockFor(SettingDef s) => s.Route switch { Route.Wmi2 => _wmi2Lock, Route.Bridge => _bridgeLock, _ => _scmLock };

    /// <summary>MSI's service is running, so bridge settings can be read without starting it.</summary>
    public bool BridgeReady => _access.BridgeReady;

    /// <summary>Whether a setting can be read right now.</summary>
    public bool IsReadable(string name) =>
        _profile is not null && _profile.Settings.TryGetValue(name, out var s) && _access.IsAvailable(s);

    /// <summary>
    /// False when the setting's current byte clearly isn't this setting on this laptop (e.g. an RGB keyboard, whose light
    /// isn't at the keyboard-light byte): then it is neither shown nor tested. True when it can't be read. Reads hardware.
    /// </summary>
    public bool Fits(string name)
    {
        if (!IsReadable(name)) return true;
        var s = Def(name);
        try
        {
            lock (LockFor(s)) return s.LooksRight(_access.ReadRaw(s));
        }
        catch { return true; } // unreadable right now: reported where the value itself is read
    }

    public int Get(string name)
    {
        var s = Def(name);
        lock (LockFor(s))
            return (_access.ReadRaw(s) & s.Mask) >> s.Shift;
    }

    public int? TryGet(string name)
    {
        try { return IsReadable(name) ? Get(name) : null; }
        catch (Exception ex)
        {
            lock (_stateLock)
                if (_readErrorsLogged.Add(name)) _log.Append($"{name}: read failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private readonly HashSet<string> _readErrorsLogged = new();

    public SetResult Set(string name, int value) => SetCore(name, value, restoring: false);

    // ---- "Verify my laptop" test session ----------------------------------------------------------

    /// <summary>The wizard is running: <see cref="TestSet"/> may change testable settings.</summary>
    public bool Testing => _testing;

    public bool BeginTest()
    {
        if (!_canTest || _profile is null) return false;
        PutBackLeftovers(); // so a test never takes a left-over value for the laptop's own
        _testing = true;
        lock (_stateLock) _failed.Clear(); // the user asked for a new check: what was refused earlier gets another try
        _log.Append("verify: test session started");
        return true;
    }

    public void EndTest()
    {
        if (!_testing) return;
        _testing = false;
        EndTemporary(TestScope, _ => false); // each test change was crossed out when it went back; any other is put back later
        _log.Append("verify: test session ended");
    }

    /// <summary>
    /// The wizard may change this setting: the profile marks it testable, or it is a fan setting this laptop can
    /// already change normally (so the fan-scale measurement also runs on checked models).
    /// </summary>
    public bool IsTestable(string name) =>
        _profile is not null && _profile.Settings.TryGetValue(name, out var s) && IsTestable(s);

    private bool IsTestable(SettingDef s) =>
        s.Testable || (IsFanSetting(s.Name) && !ReadOnlyMode && !s.ReadOnly && s.Verified);

    private static bool IsFanSetting(string name) => name is "fanMode" or "coolerBoost" || name.Contains("CurveSpeed");

    /// <summary>Whether the wizard can change this setting now.</summary>
    public bool CanTest(string name)
    {
        if (!_testing || _profile is null || !_profile.Settings.TryGetValue(name, out var s) || !IsTestable(s)) return false;
        lock (_stateLock)
            if (IsFailedLocked(name)) return false;
        return _access.IsAvailable(s);
    }

    /// <summary>
    /// A wizard test write: only while testing, only testable settings, still whitelisted, layout-checked, snapshotted
    /// and read back (reverted on mismatch). <paramref name="restoring"/> puts the value from before the test back.
    /// </summary>
    public SetResult TestSet(string name, int value, bool restoring = false) => SetCore(name, value, restoring, test: true, scope: TestScope);

    /// <param name="restoring">Putting a snapshot original back: it may be a value outside the writable set (e.g.
    /// a mode Wyvern Center doesn't offer).</param>
    /// <param name="original">The whole original byte, when putting one back.</param>
    /// <param name="scope">What makes this temporary change; null = a lasting one.</param>
    /// <param name="undo">Undoing Wyvern's own change: also where it may not make new ones.</param>
    private SetResult SetCore(string name, int value, bool restoring, bool test = false, int? original = null, string? scope = null, bool undo = false)
    {
        if (undo)
        {
            if (!CanUndo) return Reject(name, "read-only mode");
        }
        else if (test)
        {
            if (!_testing) return Reject(name, "no test session");
            if (_profile is null || !_profile.Settings.TryGetValue(name, out var t) || !IsTestable(t)) return Reject(name, "not testable");
        }
        else if (ReadOnlyMode) return Reject(name, "read-only mode");
        if (!_profile!.Settings.TryGetValue(name, out var s)) return Reject(name, "unknown setting");
        if (!test && s.ReadOnly && !(undo && s.Testable)) return Reject(name, "read-only setting");
        if (!test && !s.Verified && !(undo && s.Testable)) return Reject(name, "not verified on this firmware");
        if (!restoring && !s.Allows(value)) return Reject(name, $"value {value} not allowed");

        lock (LockFor(s))
        {
            // Going back is always tried: a setting that once failed must not be stuck on a value Wyvern gave it.
            // Full cooling is too: the fans are only asked for it on a hot laptop, or by the user.
            if (!restoring && scope != CoolingScope && IsFailed(name) && !GoesBack(s, value)) return Reject(name, "failed a moment ago or refused by the firmware earlier");
            if (!_access.IsAvailable(s)) return Reject(name, "route unavailable");

            // Fail closed: without its original on the disk, a write could never be undone by Restore. Not marked as
            // failed, so the next attempt (e.g. after a transient read error) tries again. Cooling never waits for the
            // disk: what it changes is remembered here (see Keep) and by whoever holds the fans.
            if (!restoring && !EnsureSnapshot(s) && scope != CoolingScope)
                return Done(name, SetOutcome.Rejected, "not changed: its original value couldn't be read and saved first");

            int? old = null;
            try
            {
                old = Retry(() => _access.ReadRaw(s));
                if (!s.LooksRight(old.Value))
                    return Done(name, SetOutcome.Rejected, $"{Hex(old.Value)} doesn't match the expected layout for this model; not written", new(old));
                var owned = s.Mask | s.SetBits;
                var wanted = original is int raw ? (old.Value & ~owned) | (raw & owned) : s.Compose(old.Value, value);
                if (wanted == old.Value)
                {
                    // Already so because of a temporary change: from now on it's a lasting one.
                    if (!restoring && scope is null && ValueBefore(name) is int before && before != value && !NoteWrite(name, old.Value, null))
                        return Done(name, SetOutcome.Rejected, "not changed: its original value couldn't be saved first", new(old));
                    if (!undo) NoteDone(s, value, restoring, scope);
                    return Done(name, SetOutcome.Ok, $"{Hex(old.Value)} unchanged", new(old, wanted));
                }
                if (!restoring && !NoteWrite(name, old.Value, scope))
                    return Done(name, SetOutcome.Rejected, "not changed: its original value couldn't be saved first", new(old));

                // One error or lost write is retried: the interface is shared with Windows and MSI's software.
                var back = Retry(() => { _access.WriteRaw(s, wanted); return _access.ReadRaw(s); }, b => (b & owned) == (wanted & owned));
                if ((back & owned) != (wanted & owned))
                {
                    var reverted = TryRestore(s, old.Value, owned);
                    if (restoring || !s.IsAlternative(value)) MarkFailed(name, Clock() + RefusedCooldown);
                    return Done(name, SetOutcome.Failed, $"{Hex(old.Value)} -> {Hex(wanted)} read back {Hex(back)}; {reverted}", new(old, wanted, back));
                }
                lock (_stateLock) _failed.Remove(name);
                if (!undo) NoteDone(s, value, restoring, scope); // Restore crosses out all of its own at once
                return Done(name, SetOutcome.Ok, $"{Hex(old.Value)} -> {Hex(wanted)}", new(old, wanted, back));
            }
            catch (Exception ex)
            {
                var reverted = old is int before ? "; " + TryRestore(s, before, s.Mask | s.SetBits) : "";
                MarkFailed(name, Clock() + ErrorCooldown);
                return Done(name, SetOutcome.Failed, $"error: {ex.Message}{reverted}", new(old, old is int o ? s.Compose(o, value) : null, Error: WriteBytes.Kind(ex))) with { Error = true };
            }
        }
    }

    /// <summary>The value a setting had before Wyvern first changed anything; null when it isn't recorded.</summary>
    public int? Original(string name)
    {
        if (_profile is null || !_profile.Settings.TryGetValue(name, out var s)) return null;
        lock (_snapshotLock)
            return _snapshots.TryLoad(out var saved) && saved.TryGetValue(name, out var raw) ? (raw & s.Mask) >> s.Shift : null;
    }

    /// <summary>
    /// Records originals before the first write: every writable setting not yet in the snapshot.
    /// Values are read without holding the snapshot lock; entries are add-only, so an extra read can't replace an
    /// original recorded earlier.
    /// </summary>
    /// <returns>False when the target's original couldn't be recorded (the caller must not write).</returns>
    private bool EnsureSnapshot(SettingDef target)
    {
        List<SettingDef> due;
        lock (_snapshotLock)
            due = _profile!.Settings.Values
                // Bridge settings only right before their own first write (reading them starts MSI's service).
                .Where(s => (!s.ReadOnly || s.Name == target.Name) && !_snapshotted.Contains(s.Name)
                            && (s.Route != Route.Bridge || s.Name == target.Name))
                .ToList();
        if (due.Count == 0) return true;

        var values = new List<(string Name, int Raw)>();
        foreach (var s in due)
        {
            try { values.Add((s.Name, s.Name == target.Name ? Retry(() => _access.ReadRaw(s)) : _access.ReadRaw(s))); }
            catch
            {
                // unreadable right now: tried again before the next write
            }
        }

        lock (_snapshotLock)
        {
            try
            {
                // Under a temporary change the byte isn't the original; the journal has that.
                var temporary = Temporaries();
                // Damaged beyond reading, backup included: the file is kept aside and a new one started, or this laptop
                // could never be controlled again. The level and fans get MSI's normal values as the ones to go back to.
                var lost = _snapshots.Lost;
                if (lost && !_lostLogged) _log.Append("snapshot file damaged: kept as .damaged; Restore goes back to MSI's normal level and fans");
                _lostLogged |= lost;
                int Original(string name, int raw) =>
                    lost ? SafeOriginal(_profile!.Settings[name], raw) : temporary.TryGetValue(name, out var t) ? t.Original : raw;
                _snapshots.AddMissing(values.Select(v => (v.Name, (Func<int>)(() => Original(v.Name, v.Raw)))), out var recorded, written: lost);
                foreach (var name in recorded) _snapshotted.Add(name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Append("snapshot file couldn't be written: " + ex.Message);
            }
            return _snapshotted.Contains(target.Name);
        }
    }

    private bool IsFailed(string name)
    {
        lock (_stateLock) return IsFailedLocked(name);
    }

    private bool IsFailedLocked(string name) => _failed.TryGetValue(name, out var until) && Clock() < until;

    private void MarkFailed(string name, DateTime until)
    {
        lock (_stateLock) _failed[name] = until;
    }

    private const int Attempts = 3;

    /// <summary>Tries again after an error or an unwanted result, unless the interface is so slow that waiting would hurt.</summary>
    private int Retry(Func<int> action, Func<int, bool>? good = null)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            var last = attempt == Attempts || clock.ElapsedMilliseconds > 1500;
            try
            {
                var v = action();
                if (last || good is null || good(v)) return v;
            }
            catch when (!last) { }
            Pause();
        }
    }

    /// <summary>Puts the byte back after a failed write and says whether it really is back.</summary>
    private string TryRestore(SettingDef s, int raw, int owned)
    {
        try
        {
            var back = Retry(() => { _access.WriteRaw(s, raw); return _access.ReadRaw(s); }, b => (b & owned) == (raw & owned));
            return (back & owned) == (raw & owned) ? "reverted" : $"NOT put back: reads {Hex(back)}";
        }
        catch (Exception ex)
        {
            _log.Append($"{s.Name}: restore of {Hex(raw)} failed: {ex.Message}");
            return "couldn't check that it was put back";
        }
    }

    private SettingDef Def(string name) =>
        _profile is not null && _profile.Settings.TryGetValue(name, out var s)
            ? s
            : throw new KeyNotFoundException($"No setting '{name}' in the active profile.");

    private SetResult Reject(string name, string why) => Done(name, SetOutcome.Rejected, why);

    private SetResult Done(string name, SetOutcome outcome, string message, WriteBytes? bytes = null)
    {
        _log.Append($"{name}: {outcome} {message}");
        var result = new SetResult(name, outcome, message) { Bytes = bytes };
        Attempted?.Invoke(result);
        return result;
    }

    private static string Hex(int v) => $"0x{v:X2}";
}
