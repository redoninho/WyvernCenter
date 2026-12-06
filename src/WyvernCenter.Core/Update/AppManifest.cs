using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WyvernCenter.Core.Update;

/// <summary>
/// The list of every file in a published Wyvern Center folder with its SHA-256 (<c>WyvernCenter.manifest</c>, one
/// "&lt;sha256&gt;  &lt;path&gt;" line per file, '/' separators, sorted). publish.ps1 writes it next to the files; the
/// maintainer's release signature covers its hash, so every file of an update is pinned, not just the exe.
/// </summary>
/// <remarks>
/// Why a folder at all: the runtime files keep Microsoft's own signatures (about 145 of the 146 MB), which Defender
/// trusts. Packed into one single-file exe they lose them, and the whole 147 MB is scanned as unknown code at every start.
/// </remarks>
public static partial class AppManifest
{
    public const string FileName = "WyvernCenter.manifest";
    public const string ExeName = "WyvernCenter.exe";

    /// <summary>Most files a release may hold (the real folder has ~245).</summary>
    public const int MaxFiles = 2000;

    [GeneratedRegex(@"^([0-9a-f]{64})  (\S(?:.*\S)?)\z")]
    private static partial Regex Line();

    [GeneratedRegex(@"^[A-Za-z0-9._+\- ]+\z")]
    private static partial Regex Segment();

    public sealed record Entry(string Path, string Sha256);

    /// <summary>
    /// A relative path that can only land inside the folder: '/' separators, no drive, no root, no "." or "..", only
    /// ordinary file-name characters.
    /// </summary>
    public static bool SafePath(string path)
    {
        if (path.Length is 0 or > 200 || path.StartsWith('/') || path.EndsWith('/')) return false;
        foreach (var part in path.Split('/'))
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || !Segment().IsMatch(part))
                return false;
        return true;
    }

    /// <summary>Reads a manifest. Throws <see cref="InvalidDataException"/> on anything unexpected.</summary>
    public static IReadOnlyList<Entry> Parse(string text)
    {
        var entries = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            if (raw.Length == 0) continue;
            var m = Line().Match(raw);
            if (!m.Success) throw new InvalidDataException("The file list has a line it doesn't understand.");
            var path = m.Groups[2].Value;
            if (!SafePath(path)) throw new InvalidDataException($"The file list names an unsafe path: {path}");
            if (string.Equals(path, FileName, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The file list lists itself.");
            if (!seen.Add(path)) throw new InvalidDataException($"The file list names {path} twice.");
            entries.Add(new Entry(path, m.Groups[1].Value));
            if (entries.Count > MaxFiles) throw new InvalidDataException("The file list is far longer than a Wyvern Center release.");
        }
        if (!seen.Contains(ExeName)) throw new InvalidDataException("The file list has no WyvernCenter.exe.");
        return entries;
    }

    /// <summary>The manifest text for every file under <paramref name="dir"/> (the manifest itself left out).</summary>
    public static string Build(string dir)
    {
        var root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        var lines = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = file[root.Length..].Replace('\\', '/');
            if (string.Equals(rel, FileName, StringComparison.OrdinalIgnoreCase)) continue;
            lines.Add($"{FileSha(file)}  {rel}");
        }
        lines.Sort((a, b) => string.CompareOrdinal(a[66..], b[66..]));
        return string.Join("\n", lines) + "\n";
    }

    public static string FileSha(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    public static string TextSha(byte[] manifestBytes) => Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();

    /// <summary>Full path of <paramref name="rel"/> under <paramref name="dir"/>, refusing anything that would land outside it.</summary>
    public static string Under(string dir, string rel)
    {
        if (!SafePath(rel)) throw new InvalidDataException($"Unsafe path: {rel}");
        var root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', '\\')));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"Unsafe path: {rel}");
        return full;
    }

    /// <summary>
    /// Copies exactly the listed files from <paramref name="from"/> to <paramref name="to"/> (a new, empty folder) and checks
    /// each copy against the list; the manifest is copied too. Nothing that isn't listed is copied.
    /// </summary>
    public static void CopyVerified(string from, string to, IReadOnlyList<Entry> entries, byte[] manifestBytes)
    {
        Directory.CreateDirectory(to);
        foreach (var e in entries)
        {
            var src = Under(from, e.Path);
            var dst = Under(to, e.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: false);
            if (FileSha(dst) != e.Sha256) throw new InvalidDataException($"{e.Path} doesn't match the file list.");
        }
        File.WriteAllBytes(Path.Combine(to, FileName), manifestBytes);
    }

    /// <summary>The bytes signed for a folder release: distinct from the single-exe message, so neither signature fits the other.</summary>
    public static byte[] SignedMessage(string tag, string manifestSha256) =>
        Encoding.ASCII.GetBytes($"WyvernCenter folder release\n{tag}\n{manifestSha256.ToLowerInvariant()}\n");
}
