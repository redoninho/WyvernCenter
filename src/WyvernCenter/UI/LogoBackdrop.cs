namespace WyvernCenter.UI;

/// <summary>
/// The wyvern as a faint, ordered-dithered watermark: a window background with the logo stippled into it in its own
/// colours at a few percent, so it can be seen but never competes with text.
/// </summary>
public static class LogoBackdrop
{
    private static readonly int[,] Bayer =
    {
        { 0, 8, 2, 10 },
        { 12, 4, 14, 6 },
        { 3, 11, 1, 9 },
        { 15, 7, 13, 5 },
    };

    /// <summary>A bitmap of <paramref name="size"/> in <paramref name="back"/>, with the logo dithered into <paramref name="area"/>.</summary>
    public static Bitmap Make(Size size, Color back, Rectangle area, float strength = 0.10f)
    {
        var bmp = new Bitmap(Math.Max(1, size.Width), Math.Max(1, size.Height));
        using var g = Graphics.FromImage(bmp);
        g.Clear(back);
        using var stream = typeof(LogoBackdrop).Assembly.GetManifestResourceStream("app.ico");
        if (stream is null) return bmp;
        using var icon = new Icon(stream, 256, 256);
        using var src = icon.ToBitmap();

        var tone = Theme.Blend(Color.FromArgb(255, 70, 80), back, strength);
        // Crop to the wyvern itself (the icon has empty margins), keeping its shape square-on.
        int x0 = src.Width, y0 = src.Height, x1 = 0, y1 = 0;
        for (int y = 0; y < src.Height; y++)
        for (int x = 0; x < src.Width; x++)
            if (src.GetPixel(x, y).A >= 20) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
        if (x1 <= x0 || y1 <= y0) return bmp;
        int side = Math.Max(x1 - x0, y1 - y0) + 1;
        int ox = x0 - (side - (x1 - x0 + 1)) / 2, oy = y0 - (side - (y1 - y0 + 1)) / 2;
        int dot = Math.Max(3, area.Width / 120);
        int cells = area.Width / dot;
        for (int cy = 0; cy < cells; cy++)
        for (int cx = 0; cx < cells; cx++)
        {
            int sx = ox + cx * side / cells, sy = oy + cy * side / cells;
            if (sx < 0 || sy < 0 || sx >= src.Width || sy >= src.Height) continue;
            var px = src.GetPixel(sx, sy);
            if (px.A < 20) continue;
            // The silhouette in one even tone (the art's dark reds would vanish), denser where the art is brighter.
            float lum = (0.3f * px.R + 0.59f * px.G + 0.11f * px.B) / 255f;
            float v = px.A / 255f * (0.6f + 0.8f * lum);
            // Fade: full in the middle, thinning out towards the edges and most towards the bottom (fewer dots, not
            // dimmer dots, so the fade itself is dithered).
            float dx = (cx + 0.5f) / cells * 2 - 1, dy = (cy + 0.5f) / cells * 2 - 1;
            float dist = MathF.Sqrt(dx * dx + dy * dy * 0.8f) + Math.Max(0, dy) * 0.35f;
            float fade = 1 - Math.Clamp((dist - 0.25f) / 0.85f, 0, 1);
            v *= fade * fade * (3 - 2 * fade);
            if (v <= (Bayer[cy & 3, cx & 3] + 0.5f) / 16f) continue;
            using var b = new SolidBrush(tone);
            g.FillRectangle(b, area.X + cx * dot, area.Y + cy * dot, dot - 1, dot - 1);
        }
        return bmp;
    }

    /// <summary>
    /// Lets the watermark show through a window's own labels (they otherwise paint a solid block of the window colour).
    /// Controls with a colour of their own (panels, buttons) are left alone.
    /// </summary>
    public static void SeeThroughLabels(Control host)
    {
        foreach (Control c in host.Controls)
            if (c is Label && c.BackColor == host.BackColor) c.BackColor = Color.Transparent;
    }
}
