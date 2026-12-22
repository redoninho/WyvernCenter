using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace WyvernCenter.Core.Safety;

/// <summary>Which laptop saved values belong to: its firmware (which names the board too) and the interface it answers on.</summary>
public sealed record LaptopId(string Firmware, string Interface)
{
    /// <summary>
    /// Whether a file that names no firmware (0.6.1 and older) may be taken as this firmware's: not when what the older
    /// version remembered (the firmware it was allowed on, or learned the fans of) names another one.
    /// </summary>
    public static bool LegacyIsOurs(string firmware, params string?[] remembered) =>
        remembered.All(r => string.IsNullOrEmpty(r) || r == firmware);
}

/// <summary>What is saved for one laptop: raw bytes by setting name.</summary>
internal sealed class UndoRecord
{
    /// <summary>Null: from an older version's file, and not from this firmware as far as can be told. Kept, never applied.</summary>
    public string? Firmware { get; set; }
    public string? Interface { get; set; }
    public Dictionary<string, int> Values { get; set; } = new();
    /// <summary>The settings Wyvern has changed, and not put back since.</summary>
    public HashSet<string> Written { get; set; } = new();
    /// <summary>The first record was damaged beyond reading; these values were noted later.</summary>
    public bool Lost { get; set; }
}

/// <summary>
/// The file format shared by the snapshot and the journal of temporary changes: one record per laptop, so another
/// laptop's or firmware's values are kept but never used. Every save is on the disk before it returns.
/// </summary>
internal sealed class UndoFile
{
    private const int FormatVersion = 2;
    private sealed class Content
    {
        public int Version { get; set; } = FormatVersion;
        public List<UndoRecord> Laptops { get; set; } = new();
    }

    private readonly string _path;
    private readonly string? _backup;
    private readonly LaptopId _laptop;
    private readonly bool _legacyIsOurs;

    public UndoFile(string path, LaptopId? laptop, bool backup, bool legacyIsOurs = false)
    {
        _path = path;
        _backup = backup ? path + ".bak" : null;
        _laptop = laptop ?? new LaptopId("", "");
        _legacyIsOurs = legacyIsOurs;
    }

    public bool FlushToDisk { get; init; } = true;
    /// <summary>Only for simulations of thousands of laptops: file contents by path, instead of the disk.</summary>
    public Dictionary<string, string>? Memory { get; init; }

    public bool Exists => ExistsAt(_path) || (_backup is not null && ExistsAt(_backup));
    private bool ExistsAt(string path) => Memory?.ContainsKey(path) ?? File.Exists(path);

    /// <summary>The file is there but it and its backup are damaged. Throws IOException when it just can't be read right now.</summary>
    public bool Damaged => Read(out _) is null;

    /// <summary>The main file is still in 0.6.1's format.</summary>
    public bool IsLegacy => TryParse(_path, out var legacy, out _) is not null && legacy;

    /// <summary>This laptop's record (empty when there is none), or null when the file is damaged. Throws IOException when it can't be read right now.</summary>
    public UndoRecord? Load() => Read(out _) is { } c ? Mine(c) ?? new UndoRecord() : null;

    /// <summary>Changes this laptop's record and saves; the others stay as they are.</summary>
    /// <param name="change">Returns false when nothing changed (then nothing is saved).</param>
    public void Update(Func<UndoRecord, bool> change)
    {
        var content = Read(out var mainOld);
        var fresh = content is null;
        content ??= new Content();
        var mine = Mine(content);
        if (mine is null) content.Laptops.Add(mine = new UndoRecord { Firmware = _laptop.Firmware, Interface = _laptop.Interface });
        if (fresh) mine.Lost = true;
        if (!change(mine)) return;
        // What this replaces for good (damaged, or an older format) is kept next to it, once.
        if (Memory is null && mainOld is { } suffix && !File.Exists(_path + suffix)) File.Copy(_path, _path + suffix);
        var json = JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true });
        WriteDurable(_path, json);
        if (_backup is not null) WriteDurable(_backup, json);
    }

    private UndoRecord? Mine(Content c) => c.Laptops.FirstOrDefault(l => l.Firmware == _laptop.Firmware && l.Interface == _laptop.Interface);

    /// <param name="mainOld">Set when saving will replace a main file worth keeping: the suffix to keep it under.</param>
    private Content? Read(out string? mainOld)
    {
        mainOld = null;
        var main = TryParse(_path, out var legacy, out var damaged);
        if (main is not null)
        {
            if (legacy) mainOld = ".v1";
            return main;
        }
        if (damaged) mainOld = ".damaged";
        var damagedBackup = false;
        if (_backup is not null && TryParse(_backup, out _, out damagedBackup) is { } saved) return saved;
        return damaged || damagedBackup ? null : new Content();
    }

    private Content? TryParse(string path, out bool legacy, out bool damaged)
    {
        legacy = damaged = false;
        string json;
        try { json = Memory is null ? File.ReadAllText(path) : Memory.TryGetValue(path, out var kept) ? kept : throw new FileNotFoundException(); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException ex) { throw new IOException(ex.Message, ex); }
        try
        {
            using var doc = JsonDocument.Parse(json);
            Content content;
            if (doc.RootElement.TryGetProperty(nameof(Content.Version), out _))
                content = JsonSerializer.Deserialize<Content>(json)!;
            else
            {
                legacy = true;
                var values = JsonSerializer.Deserialize<Dictionary<string, int>>(json)!;
                // It doesn't say what was changed, so all of it may have been.
                content = new Content { Laptops = { new UndoRecord { Values = values, Written = _legacyIsOurs ? values.Keys.ToHashSet() : new() } } };
                if (_legacyIsOurs) (content.Laptops[0].Firmware, content.Laptops[0].Interface) = (_laptop.Firmware, _laptop.Interface);
            }
            if (content.Laptops.Any(l => l.Values.Values.Any(v => v is < 0 or > 0xFF))) throw new JsonException("not a byte");
            return content;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or ArgumentNullException)
        {
            damaged = true;
            return null;
        }
    }

    /// <summary>Writes a temporary file through to the disk, then swaps it in, also through to the disk: a crash or power loss leaves the old file or the new one.</summary>
    private void WriteDurable(string path, string text)
    {
        if (Memory is not null) { Memory[path] = text; return; }
        var temp = path + ".tmp"; // the folder is the app's to create: a missing one fails the write (fail closed)
        using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            f.Write(System.Text.Encoding.UTF8.GetBytes(text));
            f.Flush(FlushToDisk);
        }
        const int replaceExisting = 1, writeThrough = 8;
        if (!MoveFileEx(temp, path, replaceExisting | (FlushToDisk ? writeThrough : 0)))
            throw new IOException($"{path}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string from, string to, int flags);
}
