using WyvernCenter.Core.Profile;

namespace WyvernCenter.Core.Safety;

/// <summary>
/// Undoing what Wyvern did. Two kinds of change: a lasting one (a profile, a setting) is noted in the snapshot next to
/// its original, and goes back with Restore; a temporary one (a test, Max Cooling, the thermal failsafe, a charge
/// top-up) is noted in a journal before it is made and crossed out once it is back, so after a crash or power loss the
/// next start puts it back.
/// </summary>
public sealed partial class EcController
{
    /// <summary>Full-speed fans (Max Cooling, thermal failsafe). The only change still made when the journal can't be saved.</summary>
    public const string CoolingScope = "cooling";
    private const string TestScope = "test";

    private sealed record Temporary(int Original)
    {
        /// <summary>What is using the temporary value now; none = left over, to be put back.</summary>
        public HashSet<string> Holders { get; } = new();
    }

    // All under _snapshotLock.
    private readonly UndoFile _journal;
    private Dictionary<string, Temporary>? _temporary; // null until read from the disk
    private bool _journalUnsaved;
    private readonly HashSet<string> _written = new();

    /// <summary>
    /// Wyvern may put back its own changes: also where it may not make new ones (changes switched off, or a laptop that
    /// isn't set up).
    /// </summary>
    public bool CanUndo => _profile is not null && (_canWrite || _canTest);

    // ---- Lasting changes -------------------------------------------------------------------------

    /// <summary>There is something of ours to put back.</summary>
    public bool CanRestore
    {
        get
        {
            if (!CanUndo) return false;
            try { return Restorable() is { Count: > 0 }; }
            catch (IOException) { return true; } // can't be read right now: Restore says so if that lasts
        }
    }

    /// <summary>The saved originals were damaged, so Restore can only go to MSI's normal settings (see <see cref="SafeOriginal"/>).</summary>
    public bool OriginalsLost
    {
        get
        {
            try { lock (_snapshotLock) return _snapshots.Exists && _snapshots.Lost; }
            catch (IOException) { return false; }
        }
    }

    /// <summary>
    /// Puts everything Wyvern Center changed back to its value from before, and nothing else. Modes go last, after the
    /// curves they use. What can't be put back now stays noted, so it can be tried again.
    /// </summary>
    /// <param name="include">Only these settings (e.g. just the fans, or everything but the fans); null = all.</param>
    public IReadOnlyList<SetResult> RestoreSnapshot(Func<string, bool>? include = null)
    {
        if (!CanUndo) return new[] { Reject("*", "read-only mode") };
        IReadOnlyList<(string Name, int Raw)>? due;
        try { due = Restorable(); }
        catch (IOException ex) { return new[] { Reject("*", "the saved original settings can't be read right now: " + ex.Message) }; }
        if (due is null) return new[] { Reject("*", "the saved original settings are damaged; not guessing") };
        return PutBack(due.Where(d => include is null || include(d.Name)), "restore snapshot");
    }

    /// <summary>Everything to undo that this laptop can take back; null when the snapshot is damaged and nothing else is known.</summary>
    private IReadOnlyList<(string Name, int Raw)>? Restorable()
    {
        var found = new Dictionary<string, int>();
        lock (_snapshotLock)
        {
            var temporary = Temporaries();
            var damaged = false;
            try
            {
                var originals = _snapshots.Load();
                foreach (var name in _snapshots.Written)
                    if (originals.TryGetValue(name, out var raw)) found[name] = raw;
            }
            catch (InvalidDataException) { damaged = true; }
            foreach (var (name, t) in temporary)
                if (t.Holders.Contains(CoolingScope)) found.Remove(name); // the hold puts it back itself
                else found.TryAdd(name, t.Original);
            if (damaged && found.Count == 0) return null;
        }
        return found.Where(f => Undoable(f.Key, f.Value)).Select(f => (f.Key, f.Value)).ToList();
    }

    /// <summary>The setting exists here, and the saved byte looks like it (older versions also saved bytes that turned out to be something else).</summary>
    private bool Undoable(string name, int raw)
    {
        if (!_profile!.Settings.TryGetValue(name, out var s) || !s.LooksRight(raw)) return false;
        if (!s.Testable && (s.ReadOnly || !s.Verified)) return false;
        return !IsTopPoint(s) || InRange(s, raw);
    }

    private static bool IsTopPoint(SettingDef s) => s.Name.EndsWith("CurveSpeed6", StringComparison.Ordinal);

    private static bool InRange(SettingDef s, int raw)
    {
        var v = (raw & s.Mask) >> s.Shift;
        return s.Min is not int lo || s.Max is not int hi || (v >= lo && v <= hi);
    }

    private IReadOnlyList<SetResult> PutBack(IEnumerable<(string Name, int Raw)> due, string what)
    {
        var results = new List<SetResult>();
        foreach (var (name, raw) in due.OrderBy(d => d.Name is "fanMode" or "shiftMode" ? 1 : 0))
        {
            var s = _profile!.Settings[name];
            // The 7th fan-curve point is never written where its byte holds something else. So a byte outside the range
            // now isn't Wyvern's to put back: leave it. (The six others are, whatever they held before.)
            if (IsTopPoint(s) && TryGet(name) is int now && !InRange(s, now << s.Shift)) continue;
            results.Add(SetCore(name, (raw & s.Mask) >> s.Shift, restoring: true, original: raw, undo: true));
        }
        var back = results.Where(r => r.Ok).Select(r => r.Setting).ToList();
        lock (_snapshotLock)
        {
            _written.ExceptWith(back);
            try { _snapshots.MarkRestored(back); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Append("snapshot file couldn't be written: " + ex.Message); }
            Drop(back);
        }
        if (results.Count > 0) _log.Append($"{what}: {results.Count(r => r.Ok)}/{results.Count} ok");
        return results;
    }

    /// <summary>
    /// The original to note when the real ones were lost: what was there now may be Wyvern's own doing, so the level and
    /// fans get what every MSI laptop comes with (normal level, automatic fans, Cooler Boost off).
    /// </summary>
    private static int SafeOriginal(SettingDef s, int raw)
    {
        int? normal = s.Name switch
        {
            "shiftMode" => s.Values?.TryGetValue("comfort", out var level) == true ? level : null,
            "fanMode" => s.Values?.TryGetValue("auto", out var mode) == true ? mode : null,
            "coolerBoost" => 0,
            _ => null,
        };
        return normal is int v && s.LooksRight(raw) ? s.Compose(raw, v) : raw;
    }

    // ---- Temporary changes -----------------------------------------------------------------------

    /// <summary>
    /// A change that will be undone soon: like <see cref="Set"/>, but its original is noted in the journal first, and it
    /// goes back at the next start if Wyvern is stopped before <see cref="EndTemporary"/> (or a lasting change).
    /// </summary>
    public SetResult SetTemporary(string scope, string name, int value) => SetCore(name, value, restoring: false, scope: scope);

    /// <summary>Optional: notes several originals with one save, before the <see cref="SetTemporary"/> calls.</summary>
    public void BeginTemporary(string scope, IEnumerable<string> names)
    {
        if (ReadOnlyMode) return;
        var due = new List<(string, int)>();
        foreach (var name in names)
        {
            if (!_profile!.Settings.TryGetValue(name, out var s) || !IsAvailable(name)) continue;
            try
            {
                lock (LockFor(s))
                    if (_access.ReadRaw(s) is var raw && s.LooksRight(raw)) due.Add((name, raw));
            }
            catch { } // noted when it is written
        }
        Keep(scope, due);
    }

    /// <summary>The temporary change is over.</summary>
    /// <param name="settled">The settings that are back, or have another lasting value now. The others stay noted, to be put back.</param>
    public void EndTemporary(string scope, Func<string, bool> settled)
    {
        lock (_snapshotLock)
        {
            if (!TryTemporaries(out var all)) return;
            foreach (var t in all.Values) t.Holders.Remove(scope);
            Drop(all.Where(t => t.Value.Holders.Count == 0 && settled(t.Key)).Select(t => t.Key).ToList());
        }
    }

    /// <summary>Something temporary was left behind (a crash, or it couldn't be put back at the time).</summary>
    public bool HasLeftovers
    {
        get { lock (_snapshotLock) return CanUndo && TryTemporaries(out var all) && (_journalUnsaved || all.Values.Any(t => t.Holders.Count == 0)); }
    }

    /// <summary>
    /// Puts back temporary changes nobody is using any more. Call first thing at start-up, before anything else is
    /// written, and now and then afterwards. Writes nothing where nothing was left behind.
    /// </summary>
    /// <param name="include">Only these settings; null = all.</param>
    public IReadOnlyList<SetResult> PutBackLeftovers(Func<string, bool>? include = null)
    {
        if (!HasLeftovers) return Array.Empty<SetResult>();
        List<(string Name, int Raw)> due;
        lock (_snapshotLock)
        {
            if (_journalUnsaved) SaveJournal();
            due = Temporaries().Where(t => t.Value.Holders.Count == 0 && (include is null || include(t.Key)) && Undoable(t.Key, t.Value.Original)).Select(t => (t.Key, t.Value.Original)).ToList();
        }
        // Not PutBack's note about the snapshot: a setting Wyvern also changed for good stays Wyvern's.
        var results = due.OrderBy(d => d.Name is "fanMode" or "shiftMode" ? 1 : 0)
            .Select(d => SetCore(d.Name, (d.Raw & _profile!.Settings[d.Name].Mask) >> _profile.Settings[d.Name].Shift, restoring: true, original: d.Raw, undo: true))
            .ToList();
        lock (_snapshotLock) Drop(results.Where(r => r.Ok).Select(r => r.Setting).ToList());
        if (results.Count > 0) _log.Append($"left over from before: {results.Count(r => r.Ok)}/{results.Count} put back");
        return results;
    }

    /// <summary>Notes originals before a temporary change. False when that isn't safely on the disk.</summary>
    private bool Keep(string scope, IReadOnlyList<(string Name, int Raw)> originals)
    {
        lock (_snapshotLock)
        {
            if (!TryTemporaries(out var all)) return false;
            var added = new List<string>();
            foreach (var (name, raw) in originals)
            {
                if (!all.TryGetValue(name, out var t))
                {
                    all[name] = t = new Temporary(raw);
                    added.Add(name);
                }
                t.Holders.Add(scope);
            }
            if (added.Count == 0 && !_journalUnsaved) return true;
            if (SaveJournal()) return true;
            // Cooling goes on without it (and is remembered in memory); anything else isn't made, so there's nothing to undo.
            if (scope != CoolingScope) foreach (var name in added) all.Remove(name);
            return false;
        }
    }

    /// <summary>Notes that a write is about to happen, so it can be undone whatever happens next. False = don't write.</summary>
    private bool NoteWrite(string name, int old, string? scope)
    {
        if (scope is not null) return Keep(scope, new[] { (name, old) }) || scope == CoolingScope;
        lock (_snapshotLock)
        {
            if (_written.Contains(name)) return true;
            // A fan curve is one thing: its points are noted together (each note waits for the disk).
            var curve = name.IndexOf("CurveSpeed", StringComparison.Ordinal);
            var names = curve < 0 ? new[] { name } : _profile!.Settings.Keys.Where(n => n.StartsWith(name[..curve] + "CurveSpeed", StringComparison.Ordinal)).ToArray();
            try { _snapshots.MarkWritten(names); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Append("snapshot file couldn't be written: " + ex.Message);
                return false;
            }
            _written.UnionWith(names);
            return true;
        }
    }

    /// <summary>After a successful write (or none needed): a lasting value, or a test's original, ends the temporary one.</summary>
    private void NoteDone(SettingDef s, int value, bool restoring, string? scope)
    {
        lock (_snapshotLock)
        {
            if (scope is not null && !(restoring && scope == TestScope)) return;
            if (!TryTemporaries(out var all) || !all.TryGetValue(s.Name, out var t)) return;
            if (scope is null) t.Holders.Clear();
            else if ((t.Original & s.Mask) >> s.Shift == value) t.Holders.Remove(scope);
            else return; // not what it was before: still to be put back
            if (t.Holders.Count == 0) Drop(new[] { s.Name });
        }
    }

    /// <summary>The value from before the temporary change in force; null when there is none, or it isn't known right now.</summary>
    public int? ValueBefore(string name)
    {
        lock (_snapshotLock)
            return _profile is not null && _profile.Settings.TryGetValue(name, out var s) && TryTemporaries(out var all) && all.TryGetValue(name, out var t)
                ? (t.Original & s.Mask) >> s.Shift : null;
    }

    /// <summary>Max Cooling or the thermal failsafe holds this setting now: nothing else may lower it.</summary>
    public bool HeldForCooling(string name)
    {
        lock (_snapshotLock) return TryTemporaries(out var all) && all.TryGetValue(name, out var t) && t.Holders.Contains(CoolingScope);
    }

    /// <summary>The value is the one from before a temporary change: always worth writing, whatever failed earlier.</summary>
    private bool GoesBack(SettingDef s, int value) => ValueBefore(s.Name) == value;

    private Dictionary<string, Temporary> Temporaries()
    {
        if (_temporary is not null) return _temporary;
        var saved = _journal.Load();
        if (saved is null) _log.Append("journal of temporary changes damaged: starting a new one");
        return _temporary = (saved?.Values ?? new()).ToDictionary(v => v.Key, v => new Temporary(v.Value));
    }

    /// <summary>False when the journal can't be read right now (it must not be overwritten then).</summary>
    private bool TryTemporaries(out Dictionary<string, Temporary> all)
    {
        try
        {
            all = Temporaries();
            return true;
        }
        catch (IOException ex)
        {
            _log.Append("journal of temporary changes couldn't be read: " + ex.Message);
            all = new();
            return false;
        }
    }

    private void Drop(IReadOnlyCollection<string> names)
    {
        if (_temporary is not null && names.Count(_temporary.Remove) > 0) SaveJournal();
    }

    private bool SaveJournal()
    {
        try
        {
            _journal.Update(r =>
            {
                r.Values = _temporary!.ToDictionary(t => t.Key, t => t.Value.Original);
                return true;
            });
            _journalUnsaved = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journalUnsaved = true;
            _log.Append("journal of temporary changes couldn't be written: " + ex.Message);
        }
        return !_journalUnsaved;
    }
}
