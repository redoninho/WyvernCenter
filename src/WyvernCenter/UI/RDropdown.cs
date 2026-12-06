using System.Drawing.Drawing2D;

namespace WyvernCenter.UI;

/// <summary>Dark dropdown box (G-Helper's combo look) that opens a themed menu.</summary>
public class RDropdown : Control
{
    int selected;
    bool hover;

    public List<string> Items { get; } = new();
    public string Prefix { get; set; } = "";

    public event EventHandler? SelectedIndexChanged;

    public int SelectedIndex
    {
        get => selected;
        set
        {
            if (value == selected || value < 0 || value >= Items.Count) return;
            selected = value;
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetSilently(int index)
    {
        selected = Math.Clamp(index, 0, Math.Max(0, Items.Count - 1));
        Invalidate();
    }

    public RDropdown()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        Font = Theme.UiFont(10.5f);
        ForeColor = Theme.ForeMain;
        Cursor = Cursors.Hand;
        TabStop = true;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float s = Theme.Px(this);
        Theme.ClearToParent(g, this);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        Color back = hover ? Theme.ButtonMain : Theme.ButtonSecond;
        using (var brush = new SolidBrush(back))
            g.FillRectangle(brush, ClientRectangle);
        // Outlined like the buttons; the accent while its menu is open.
        using (var pen = new Pen(openMenu is not null ? Theme.Accent : hover ? Theme.BorderMain : Theme.BorderSecond, 1))
            g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);

        string text = Items.Count > 0 ? Prefix + Items[selected] : Prefix;
        int pad = (int)(9 * s), chevron = (int)(18 * s);
        TextRenderer.DrawText(g, text, Font, new Rectangle(pad, 0, Width - pad - chevron - pad, Height), Enabled ? ForeColor : Theme.ForeDim, back,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

        using var icon = Theme.UiFont(9f);
        TextRenderer.DrawText(g, openMenu is not null ? "\u25B4" : "\u25BE", icon, new Rectangle(Width - chevron - pad / 2, 0, chevron, Height), Theme.ForeDim, back,
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
    }

    // A click on the box while its menu is open first closes the menu (Windows does that on mouse-down), then arrives
    // here as a click: without this it would open the menu again at once, so the menu seemed to flicker and stay.
    ContextMenuStrip? openMenu;
    DateTime closedAt;

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (openMenu is not null || (DateTime.UtcNow - closedAt).TotalMilliseconds < 250) return;
        var menu = new ContextMenuStrip { Renderer = new DarkMenuRenderer(), ShowImageMargin = false, ShowCheckMargin = true, Font = Font, DropShadowEnabled = false };
        for (int i = 0; i < Items.Count; i++)
        {
            int index = i;
            var item = new ToolStripMenuItem(Items[i]) { Checked = i == selected };
            item.Click += (_, _) => SelectedIndex = index;
            menu.Items.Add(item);
        }
        menu.MinimumSize = new Size(Width, 0);
        menu.Closed += (_, _) =>
        {
            openMenu = null;
            closedAt = DateTime.UtcNow;
            Invalidate();
            if (IsHandleCreated && !IsDisposed) BeginInvoke(menu.Dispose); else menu.Dispose();
        };
        openMenu = menu;
        Invalidate();
        menu.Show(this, new Point(0, Height));
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Up or Keys.Down || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Down) SelectedIndex = selected + 1;
        else if (e.KeyCode == Keys.Up) SelectedIndex = selected - 1;
        else if (e.KeyCode is Keys.Enter or Keys.Space) OnClick(EventArgs.Empty);
    }
}

/// <summary>Dark renderer for dropdown and tray menus.</summary>
public sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    public DarkMenuRenderer() : base(new DarkColors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.ForeMain : Theme.ForeDim;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = Theme.ForeMain;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        using var icon = Theme.UiFont(9f);
        var r = e.ImageRectangle;
        r.Inflate(4, 4);
        TextRenderer.DrawText(e.Graphics, "\u25CF", icon, r, Theme.Accent,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    sealed class DarkColors : ProfessionalColorTable
    {
        static readonly Color Back = Theme.Panel;
        static readonly Color Hover = Theme.ButtonMain;

        public override Color ToolStripDropDownBackground => Back;
        public override Color ImageMarginGradientBegin => Back;
        public override Color ImageMarginGradientMiddle => Back;
        public override Color ImageMarginGradientEnd => Back;
        public override Color MenuBorder => Theme.BorderMain;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color MenuItemPressedGradientBegin => Hover;
        public override Color MenuItemPressedGradientEnd => Hover;
        public override Color SeparatorDark => Theme.BorderMain;
        public override Color SeparatorLight => Theme.BorderMain;
        public override Color CheckBackground => Back;
        public override Color CheckSelectedBackground => Hover;
        public override Color CheckPressedBackground => Hover;
        public override Color ButtonSelectedBorder => Hover;
    }
}
