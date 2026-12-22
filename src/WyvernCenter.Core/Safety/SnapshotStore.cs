namespace WyvernCenter.Core.Safety;

/// <summary>
/// Original raw byte of every writable setting, captured before Wyvern Center first changes anything, and which of them
/// it changed. Originals are only ever added, never replaced, so the file always holds the pre-Wyvern Center state. Kept
/// per firmware and interface, with a backup copy that is used when the file is damaged.
/// </summary>
public sealed class SnapshotStore
{
    private readonly string _path;
    private readonly LaptopId? _laptop;
    private readonly UndoFile _file;

    /// <param name="laptop">Whose originals these are; null = don't tell laptops apart (tests).</param>
    /// <param name="legacyIsOurs">An older version's file (which names no firmware) is this laptop's: see <see cref="LaptopId.LegacyIsOurs"/>.</param>
    /// <param name="flushToDisk">Off only for simulations: a power loss could then lose the file.</param>
    /// <param name="memory">Only for simulations that run thousands of laptops: kept here, nothing on the disk.</param>
    public SnapshotStore(string path, LaptopId? laptop = null, bool legacyIsOurs = true, bool flushToDisk = true, Dictionary<string, string>? memory = null)
    {
        _path = path;
        _laptop = laptop;
        _file = new UndoFile(path, laptop, backup: true, legacyIsOurs) { FlushToDisk = flushToDisk, Memory = memory };
    }

    /// <summary>The temporary changes still to be put back, next to the snapshot.</summary>
    internal UndoFile Journal() => new(Path.ChangeExtension(_path, ".temporary.json"), _laptop, backup: false) { FlushToDisk = _file.FlushToDisk, Memory = _file.Memory };

    public bool Exists => _file.Exists;

    /// <summary>
    /// The originals were damaged beyond reading, backup included: what is recorded from here on is how the laptop was
    /// later, not before Wyvern Center.
    /// </summary>
    public bool Lost => _file.Load()?.Lost ?? true;

    public IReadOnlyDictionary<string, int> Load() => (_file.Load() ?? throw new InvalidDataException("snapshot damaged")).Values;

    /// <summary>The settings Wyvern changed and hasn't put back.</summary>
    public IReadOnlySet<string> Written => _file.Load()?.Written ?? new HashSet<string>();

    /// <summary>False when the file exists but can't be read (damaged, or just now): callers must not guess.</summary>
    public bool TryLoad(out IReadOnlyDictionary<string, int> values)
    {
        try
        {
            values = Load();
            return true;
        }
        catch (Exception)
        {
            values = new Dictionary<string, int>();
            return false;
        }
    }

    /// <summary>
    /// Brings an older version's file to this format now, while what tells whose it is (<see cref="LaptopId.LegacyIsOurs"/>)
    /// is still true. Never throws: it is tried again with the next change.
    /// </summary>
    public void MigrateLegacy()
    {
        try { if (_file.IsLegacy) _file.Update(_ => true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Adds entries for names not yet recorded. Returns how many were added.</summary>
    public int AddMissing(IEnumerable<(string Name, Func<int> Read)> candidates) => AddMissing(candidates, out _);

    /// <param name="recorded">The candidates that are in the snapshot afterwards (already there or just added).</param>
    /// <param name="written">Also note them as changed by Wyvern.</param>
    public int AddMissing(IEnumerable<(string Name, Func<int> Read)> candidates, out IReadOnlyCollection<string> recorded, bool written = false)
    {
        var present = new List<string>();
        var added = 0;
        _file.Update(r =>
        {
            foreach (var (name, read) in candidates)
            {
                if (r.Values.ContainsKey(name)) { present.Add(name); continue; }
                try
                {
                    r.Values[name] = read();
                    if (written) r.Written.Add(name);
                    added++;
                    present.Add(name);
                }
                catch
                {
                    // unreadable right now: try again before the next write
                }
            }
            return added > 0;
        });
        recorded = present;
        return added;
    }

    /// <summary>Notes that Wyvern is about to change these.</summary>
    public void MarkWritten(params string[] names) => _file.Update(r => names.Count(r.Written.Add) > 0);

    /// <summary>These are back as they were.</summary>
    public void MarkRestored(IEnumerable<string> names) => _file.Update(r => names.Count(r.Written.Remove) > 0);
}
