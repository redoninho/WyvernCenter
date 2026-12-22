namespace WyvernCenter.UI;

/// <summary>One command in the palette: its group, what it says, its key (shown at the right) and what it does.</summary>
public sealed record PaletteCommand(string Group, string Title, string? Key, Action Run, bool Enabled = true);

/// <summary>
/// OpenCode's command palette (ctrl+p): a title with "esc" at its right, a search line, then the commands in groups,
/// each with its key at the right. Type to filter, up/down to move, enter to run, esc (or clicking away) to close.
/// </summary>
public sealed class CommandPalette : Form
{
    private readonly List<PaletteCommand> all;
    private readonly TextBox search;
    private readonly PaletteList list;

    public CommandPalette(IEnumerable<PaletteCommand> commands)
    {
        all = commands.ToList();
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Theme.Panel;
        ForeColor = Theme.ForeMain;
        KeyPreview = true;
        int w = Theme.S(440), pad = Theme.S(16);

        var title = new Label
        {
            Text = "commands", Font = Theme.UiFont(10.5f, FontStyle.Bold), ForeColor = Theme.ForeMain,
            Bounds = new Rectangle(pad, Theme.S(12), Theme.S(200), Theme.S(22)), TextAlign = ContentAlignment.MiddleLeft,
        };
        var esc = new Label
        {
            Text = "esc", Font = Theme.UiFont(9f), ForeColor = Theme.ForeDim,
            Bounds = new Rectangle(w - pad - Theme.S(60), Theme.S(12), Theme.S(60), Theme.S(22)), TextAlign = ContentAlignment.MiddleRight,
            Cursor = Cursors.Hand,
        };
        esc.Click += (_, _) => Close();
        var prompt = new Label
        {
            Text = ">", Font = Theme.UiFont(10.5f, FontStyle.Bold), ForeColor = Theme.Accent,
            Bounds = new Rectangle(pad, Theme.S(44), Theme.S(16), Theme.S(24)), TextAlign = ContentAlignment.MiddleLeft,
        };
        search = new TextBox
        {
            BorderStyle = BorderStyle.None, BackColor = Theme.Panel, ForeColor = Theme.ForeMain, Font = Theme.UiFont(10.5f),
            Bounds = new Rectangle(pad + Theme.S(18), Theme.S(47), w - 2 * pad - Theme.S(18), Theme.S(22)),
            PlaceholderText = "search",
        };
        list = new PaletteList { Bounds = new Rectangle(0, Theme.S(78), w, Theme.S(380)), Font = Theme.UiFont(10f) };
        list.Picked += Run;
        Controls.AddRange(new Control[] { title, esc, prompt, search, list });
        ClientSize = new Size(w, list.Bottom + Theme.S(10));
        // Last: set earlier, Windows Forms scales the still empty window and leaves the controls at 100 %.
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;

        search.TextChanged += (_, _) => Filter();
        Deactivate += (_, _) => { if (!runningCommand) Close(); };
        Filter();
    }

    /// <summary>Places the palette, with a shorter list (it scrolls) where the screen is too low for all of it.</summary>
    public void PlaceAt(Point at, Rectangle area)
    {
        var over = Math.Max(0, Height - area.Height);
        list.Height -= over;
        Height -= over;
        Location = new Point(Math.Clamp(at.X, area.Left, Math.Max(area.Left, area.Right - Width)), Math.Clamp(at.Y, area.Top, area.Bottom - Height));
    }

    private bool runningCommand;

    private void Filter()
    {
        var q = search.Text.Trim();
        list.SetItems(all.Where(c => q.Length == 0
            || c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || c.Group.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private void Run(PaletteCommand c)
    {
        if (!c.Enabled) return;
        runningCommand = true;
        Close();
        c.Run();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Escape: Close(); break;
            case Keys.Down: list.Move(1); break;
            case Keys.Up: list.Move(-1); break;
            case Keys.PageDown: list.Move(8); break;
            case Keys.PageUp: list.Move(-8); break;
            case Keys.Enter: if (list.Selected is { } c) Run(c); break;
            default: return;
        }
        e.Handled = e.SuppressKeyPress = true;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        search.Focus();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Theme.BorderMain);
        e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        using var bar = new SolidBrush(Theme.Accent);
        e.Graphics.FillRectangle(bar, 0, 0, Theme.S(2), ClientSize.Height);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW: lifts it off the window below
            return cp;
        }
    }

    /// <summary>The grouped, scrolling list.</summary>
    private sealed class PaletteList : Control
    {
        private List<PaletteCommand> items = new();
        private int selected, scroll, hover = -1;
        public event Action<PaletteCommand>? Picked;

        public PaletteList()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Panel;
        }

        public PaletteCommand? Selected => selected >= 0 && selected < items.Count ? items[selected] : null;

        private int RowH => Theme.S(26);

        /// <summary>Rows in order: a group title before each new group, then its commands (index into items, or -1).</summary>
        private List<(string? Group, int Item)> Rows()
        {
            var rows = new List<(string?, int)>();
            string? last = null;
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Group != last) { if (last is not null) rows.Add((null, -2)); rows.Add((items[i].Group, -1)); last = items[i].Group; }
                rows.Add((null, i));
            }
            return rows;
        }

        public void SetItems(List<PaletteCommand> list)
        {
            items = list;
            selected = items.FindIndex(c => c.Enabled);
            scroll = 0;
            Invalidate();
        }

        public new void Move(int by)
        {
            if (items.Count == 0) return;
            var next = Math.Clamp(selected + by, 0, items.Count - 1);
            selected = next;
            var rows = Rows();
            var row = rows.FindIndex(r => r.Item == selected);
            var visible = Height / RowH;
            if (row - 1 < scroll) scroll = Math.Max(0, row - 1);
            if (row >= scroll + visible) scroll = row - visible + 1;
            Invalidate();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            var max = Math.Max(0, Rows().Count - Height / RowH);
            scroll = Math.Clamp(scroll - Math.Sign(e.Delta) * 3, 0, max);
            Invalidate();
        }

        private int ItemAt(int y)
        {
            var rows = Rows();
            var r = scroll + y / RowH;
            return r >= 0 && r < rows.Count ? rows[r].Item : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var i = ItemAt(e.Y);
            if (i != hover) { hover = i; if (i >= 0) selected = i; Invalidate(); }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (ItemAt(e.Y) is var i and >= 0) Picked?.Invoke(items[i]);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            int pad = Theme.S(16), h = RowH;
            const TextFormatFlags flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
            using var groupFont = new Font(Font, FontStyle.Bold);
            using var small = Theme.UiFont(9f);
            var rows = Rows();
            if (items.Count == 0)
                TextRenderer.DrawText(g, "no matching commands", Font, new Rectangle(pad, 0, Width - 2 * pad, h), Theme.ForeDim, flags);
            for (int r = scroll, y = 0; r < rows.Count && y < Height; r++, y += h)
            {
                var (group, item) = rows[r];
                if (item == -2) continue; // gap between groups
                var rect = new Rectangle(pad, y, Width - 2 * pad, h);
                if (item == -1)
                {
                    TextRenderer.DrawText(g, group, groupFont, rect, Theme.Accent, flags);
                    continue;
                }
                var c = items[item];
                var back = BackColor;
                if (item == selected)
                {
                    back = Theme.Blend(Theme.Accent, BackColor, 0.28f);
                    using var b = new SolidBrush(back);
                    g.FillRectangle(b, Theme.S(8), y, Width - Theme.S(16), h);
                }
                var fore = !c.Enabled ? Theme.BorderMain : item == selected ? Color.White : Theme.ForeMain;
                TextRenderer.DrawText(g, c.Title, Font, new Rectangle(pad + Theme.S(4), y, Width - 2 * pad - Theme.S(80), h), fore, back, flags);
                if (c.Key is not null)
                    TextRenderer.DrawText(g, c.Key, small, new Rectangle(pad, y, Width - 2 * pad - Theme.S(4), h),
                        item == selected ? Theme.ForeMain : Theme.ForeDim, back, flags | TextFormatFlags.Right);
            }
        }
    }
}
