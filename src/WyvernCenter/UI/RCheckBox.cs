using System.Drawing.Drawing2D;

namespace WyvernCenter.UI;

/// <summary>A check box drawn in the app's own style: a square outlined box, filled with the accent and ticked when on.</summary>
public class RCheckBox : CheckBox
{
    bool hover;

    public RCheckBox()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        ForeColor = Theme.ForeMain;
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnCheckedChanged(EventArgs e) { Invalidate(); base.OnCheckedChanged(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float s = Theme.Px(this);
        Theme.ClearToParent(g, this);
        int box = (int)(16 * s);
        var r = new Rectangle(0, (Height - box) / 2, box, box);
        var accent = Enabled ? Theme.Accent : Theme.BorderMain;
        using (var fill = new SolidBrush(Checked ? accent : hover && Enabled ? Theme.ButtonMain : Theme.ButtonSecond))
            g.FillRectangle(fill, r);
        using (var pen = new Pen(Checked ? accent : hover || Focused ? Theme.ForeDim : Theme.BorderMain, 1))
            g.DrawRectangle(pen, r.X, r.Y, r.Width - 1, r.Height - 1);
        if (Checked)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var tick = new Pen(Color.White, 1.8f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(tick, new[]
            {
                new PointF(r.X + box * 0.24f, r.Y + box * 0.52f),
                new PointF(r.X + box * 0.43f, r.Y + box * 0.70f),
                new PointF(r.X + box * 0.77f, r.Y + box * 0.30f),
            });
        }
        var text = new Rectangle(box + (int)(9 * s), 0, Width - box - (int)(9 * s), Height);
        TextRenderer.DrawText(g, Text, Font, text, Enabled ? ForeColor : Theme.ForeDim,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}
