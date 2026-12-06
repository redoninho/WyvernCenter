using System.Drawing.Drawing2D;

namespace WyvernCenter.UI;

/// <summary>Rounded G-Helper style button; shows a coloured border when <see cref="Activated"/>.</summary>
public class RButton : Button
{
    bool activated, hover, down;

    public bool Activated
    {
        get => activated;
        set { if (activated != value) { activated = value; Invalidate(); } }
    }

    public Color BorderColor { get; set; } = Theme.Accent;
    public string? Glyph { get; set; }
    /// <summary>Colour of the glyph (e.g. the profile's colour); text keeps the normal colour.</summary>
    public Color? GlyphColor { get; set; }
    public bool Secondary { get; set; }

    /// <summary>Small G-Helper "FN-Lock" style badge: filled with the accent colour when activated.</summary>
    public bool Pill { get; set; }

    /// <summary>Own fill and text colours for a pill (brand-coloured link buttons); the fill lightens on hover.</summary>
    public Color? PillBack { get; set; }
    public Color? PillFore { get; set; }

    /// <summary>Optional outline for a filled pill.</summary>
    public Color? PillBorder { get; set; }

    public RButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        ForeColor = Theme.ForeMain;
        BackColor = Theme.ButtonMain;
        Font = Theme.UiFont(10.5f);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }

    /// <summary>A key hint drawn small and muted at the right (e.g. the number key that picks this profile).</summary>
    public string? Hint { get; set; }

    /// <summary>Labels are shown lower-case, like the terminal UI they copy.</summary>
    public bool KeepCase { get; set; }

    protected override void OnPaint(PaintEventArgs e)
    {
        // OpenCode terminal look: flat square cells, no icons. Selected = filled with its colour, dark text
        // (like OpenCode's highlighted list row). A coloured left bar marks the item's own colour (profiles).
        var g = e.Graphics;
        float s = Theme.Px(this);
        var parentBack = Parent?.BackColor ?? Theme.FormBack;
        Theme.ClearToParent(g, this);
        string label = KeepCase ? Text : Text.ToLowerInvariant();

        if (Pill && PillFore is Color pillText && PillBack is Color pillFill)
        {
            // Filled brand button (support links): its own colours, a touch lighter on hover.
            var fillColor = down ? Theme.Lighten(pillFill, 22) : hover ? Theme.Lighten(pillFill, 12) : pillFill;
            using (var fb = new SolidBrush(fillColor)) g.FillRectangle(fb, ClientRectangle);
            if (PillBorder is Color pb)
                using (var bp = new Pen(hover ? Theme.Lighten(pb, 30) : pb, 1)) g.DrawRectangle(bp, 0, 0, Width - 1, Height - 1);
            using var boldPill = new Font(Font, FontStyle.Bold);
            if (Glyph is not null)
            {
                using var icon = Theme.IconFont(11f);
                var fl = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                var gs = TextRenderer.MeasureText(g, Glyph, icon, Size.Empty, fl);
                var ts = TextRenderer.MeasureText(g, label, boldPill, Size.Empty, fl);
                int gp = (int)(8 * s), x0 = (Width - gs.Width - gp - ts.Width) / 2;
                TextRenderer.DrawText(g, Glyph, icon, new Rectangle(x0, 0, gs.Width, Height), pillText, fillColor, fl);
                TextRenderer.DrawText(g, label, boldPill, new Rectangle(x0 + gs.Width + gp, 0, ts.Width + 2, Height), pillText, fillColor, fl);
            }
            else
                TextRenderer.DrawText(g, label, boldPill, ClientRectangle, pillText, fillColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            return;
        }

        if (Pill)
        {
            // Link-style text: brand colour, underlined on hover.
            var link = PillBack ?? (activated ? BorderColor : Theme.ForeDim);
            using var f = hover ? new Font(Font, Font.Style | FontStyle.Underline) : null;
            TextRenderer.DrawText(g, label, f ?? Font, ClientRectangle, down ? Theme.ForeMain : link, parentBack,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }

        // Every button is a visible box: a fill and an outline. Selected: tinted with its colour, outlined in it,
        // label in that colour and bold.
        Color back = Secondary ? parentBack : Theme.ButtonSecond;
        if (down) back = Theme.Lighten(Theme.ButtonMain, 12);
        else if (hover) back = Theme.ButtonMain;
        // Over the logo watermark the fill lets a little of it through (text stays on a solid-enough base).
        var seeThrough = Parent?.BackgroundImage is not null && !Secondary;
        using (var brush = new SolidBrush(seeThrough ? Color.FromArgb(205, back) : back))
            g.FillRectangle(brush, ClientRectangle);
        var edge = activated ? BorderColor : hover ? Theme.BorderMain : Theme.BorderSecond;
        using (var pen = new Pen(edge, activated ? Math.Max(2, (int)Math.Round(2 * s)) : 1))
        {
            pen.Alignment = PenAlignment.Inset;
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }

        // Selected (Wyvern Center's way): outlined in its colour, label bold; the fill stays.
        Color fore = Enabled ? ForeColor : Theme.ForeDim;
        Color glyphFore = !Enabled ? Theme.ForeDim : GlyphColor ?? fore;
        using var bold = activated ? new Font(Font, FontStyle.Bold) : null;
        var font = bold ?? Font;
        int pad = (int)(10 * s);
        bool stacked = Glyph != null && Height > 44 * s;

        if (Hint is not null)
        {
            using var small = Theme.UiFont(8.5f);
            var hintColor = Theme.Blend(Theme.ForeDim, back, 0.8f);
            var hr = stacked ? new Rectangle(0, (int)(5 * s), Width - (int)(7 * s), (int)(16 * s)) : new Rectangle(0, 0, Width - (int)(8 * s), Height);
            TextRenderer.DrawText(g, Hint, small, hr, hintColor, back,
                TextFormatFlags.Right | (stacked ? TextFormatFlags.Top : TextFormatFlags.VerticalCenter) | TextFormatFlags.NoPadding);
        }

        const TextFormatFlags centre = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        if (stacked)
        {
            using var icon = Theme.IconFont(15f);
            var top = new Rectangle(0, (int)(Height * 0.12f), Width, (int)(Height * 0.42f));
            var bottom = new Rectangle((int)(4 * s), (int)(Height * 0.52f), Width - (int)(8 * s), (int)(Height * 0.40f));
            TextRenderer.DrawText(g, Glyph, icon, top, glyphFore, back, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, label, font, bottom, fore, back, centre);
        }
        else if (Glyph != null)
        {
            using var icon = Theme.IconFont(11f);
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            var gs = TextRenderer.MeasureText(g, Glyph, icon, Size.Empty, flags);
            var ts = TextRenderer.MeasureText(g, label, font, Size.Empty, flags);
            int gap = (int)(8 * s);
            int x = Math.Max(pad, (Width - gs.Width - gap - ts.Width) / 2);
            TextRenderer.DrawText(g, Glyph, icon, new Rectangle(x, 0, gs.Width, Height), glyphFore, back, flags);
            TextRenderer.DrawText(g, label, font, new Rectangle(x + gs.Width + gap, 0, Width - x - gs.Width - gap - pad / 2, Height), fore, back, flags | TextFormatFlags.EndEllipsis);
        }
        else
        {
            TextRenderer.DrawText(g, label, font, ClientRectangle, fore, back, centre);
        }
    }

    /// <summary>Label at the left instead of centred (profile tiles).</summary>
    public bool AlignLeft { get; set; }
}
