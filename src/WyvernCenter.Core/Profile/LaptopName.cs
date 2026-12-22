namespace WyvernCenter.Core.Profile;

/// <summary>The laptop's name as shown: some BIOSes (e.g. after a mainboard swap) still hold a placeholder.</summary>
public static class LaptopName
{
    private static readonly string[] Placeholders =
        { "please change", "to be filled", "system product name", "default string", "not applicable" };

    /// <returns>The model, "MSI laptop (board)" where the BIOS has no real one, or null when neither is known.</returns>
    public static string? Of(string? model, string? board)
    {
        var name = model?.Trim() ?? "";
        if (name != "" && !Placeholders.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return name;
        return string.IsNullOrWhiteSpace(board) ? null : $"MSI laptop ({board.Trim()})";
    }
}
