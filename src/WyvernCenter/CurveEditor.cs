using WyvernCenter.Core.Features;
using System.Drawing.Drawing2D;
using WyvernCenter.UI;

namespace WyvernCenter;

/// <summary>
/// G-Helper-style fan curve: six points at the EC's fixed temperature thresholds (x), fan speed (y). Values are
/// MSI's 0–150 range (the same on every model); everything is shown as percent of it, plus the RPM Wyvern has seen a
/// value give. Drag a point up or down; points to its right are raised so the curve never falls.
/// </summary>
public sealed class CurveEditor : Control
{
    public const int MaxSpeed = 150;
    private const int MaxTemp = 100;

    private int[] thresholds = { 0, 55, 64, 73, 76, 82 };
    private int[] speeds = new int[6];
    private int drag = -1;

    /// <summary>True while the user is dragging a point (hosts must not replace the curve meanwhile).</summary>
    public bool IsDragging => drag >= 0;

    public Color Accent { get; set; } = Theme.Accent;
    public string Title { get; set; } = "";
    public event EventHandler? CurveChanged;

    /// <summary>When true the curve is shown greyed out and can't be dragged (read-only, or the failsafe holds the fans).</summary>
    public bool Dimmed { get => dimmed; set { dimmed = value; UpdateCursor(); Invalidate(); } }
    private bool dimmed;

    /// <summary>Text drawn over a dimmed curve.</summary>
    public string? OverlayText { get => overlayText; set { overlayText = value; Invalidate(); } }
    private string? overlayText;

    /// <summary>A click on the dimmed curve does something (e.g. opens the set-up that unlocks it): raises <see cref="LockedClick"/>.</summary>
    public bool LockedClickable { get => lockedClickable; set { lockedClickable = value; UpdateCursor(); } }
    private bool lockedClickable;

    /// <summary>The user clicked the curve while it was dimmed and <see cref="LockedClickable"/>.</summary>
    public event EventHandler? LockedClick;

    private void UpdateCursor() => Cursor = !dimmed || lockedClickable ? Cursors.Hand : Cursors.Default;

    /// <summary>Live position: current temperature (°C) and fan value (0–150). Null hides the marker.</summary>
    public (int Temp, int Fan)? Live { get => live; set { live = value; Invalidate(); } }
    private (int Temp, int Fan)? live;

    /// <summary>
    /// The CPU fan RPM a curve value gives, as Wyvern has seen it in use (null where it hasn't). Known values show on
    /// the right edge at the grid lines, and on the point being dragged. Nothing is guessed beyond what was seen.
    /// </summary>
    public Func<int, int?>? RpmAt { get => rpmAt; set { rpmAt = value; Invalidate(); } }
    private Func<int, int?>? rpmAt;

    private static readonly int[] GridPercents = { 25, 50, 75, 100 };

    private int? Rpm(int value) => rpmAt?.Invoke(value);

    /// <summary>Some grid line has an RPM to show (then the right margin makes room for it).</summary>
    private bool ShowsRpm => rpmAt is not null && GridPercents.Any(pct => Rpm(ValueAt(pct)) is not null);

    private static int ValueAt(int percent) => (int)Math.Round(MaxSpeed * percent / 100.0);

    public CurveEditor()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.ButtonSecond;
        ForeColor = Theme.ForeMain;
        Cursor = Cursors.Hand;
    }

    public int[] Speeds
    {
        get => (int[])speeds.Clone();
        set { speeds = value.Take(6).Select(v => Math.Clamp(v, 0, MaxSpeed)).ToArray(); Invalidate(); }
    }

    public int[] Thresholds
    {
        get => (int[])thresholds.Clone();
        set { thresholds = value.Take(6).ToArray(); Invalidate(); }
    }

    private Rectangle Plot
    {
        get
        {
            var px = Theme.Px(this);
            int l = (int)(44 * px), t = (int)(30 * px), r = (int)((ShowsRpm ? 46 : 24) * px), b = (int)(26 * px);
            return new Rectangle(l, t, Width - l - r, Height - t - b);
        }
    }

    private PointF PointAt(int i)
    {
        var p = Plot;
        var x = p.Left + p.Width * (thresholds[i] / (float)MaxTemp);
        var y = p.Bottom - p.Height * (speeds[i] / (float)MaxSpeed);
        return new PointF(x, y);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var p = Plot;
        var px = Theme.Px(this);
        using var small = Theme.UiFont(8f);
        using var dim = new SolidBrush(Theme.ForeDim);
        using var grid = new Pen(Theme.BorderMain);

        using (var title = Theme.UiFont(9.5f, FontStyle.Bold))
        using (var fore = new SolidBrush(ForeColor))
            g.DrawString(Title, title, fore, p.Left, 4 * px);

        var showsRpm = ShowsRpm;
        // Quiet grid: faint lines, labels muted; the plot area a shade darker than the card.
        using (var plotBack = new SolidBrush(Theme.Blend(Color.Black, BackColor, 0.25f)))
            g.FillRectangle(plotBack, p);
        using var faint = new Pen(Color.FromArgb(60, Theme.ForeDim), 1f) { DashStyle = DashStyle.Dot };
        var right = new StringFormat { Alignment = StringAlignment.Far };
        for (var pct = 0; pct <= 100; pct += 25)
        {
            var y = p.Bottom - p.Height * (pct / 100f);
            g.DrawLine(pct == 0 ? grid : faint, p.Left, y, p.Right, y);
            g.DrawString($"{pct}%", small, dim, new RectangleF(0, y - 8 * px, p.Left - 6 * px, 16 * px), right);
            if (showsRpm && pct > 0 && Rpm(ValueAt(pct)) is int rpm) g.DrawString($"{Math.Round(rpm / 100.0) * 100:F0}", small, dim, p.Right + 5 * px, y - 8 * px);
        }
        if (showsRpm) g.DrawString("RPM", small, dim, p.Right + 5 * px, p.Bottom - 8 * px);
        for (var t = 0; t <= MaxTemp; t += 20)
        {
            var x = p.Left + p.Width * (t / (float)MaxTemp);
            if (t > 0) g.DrawLine(faint, x, p.Top, x, p.Bottom);
            g.DrawString($"{t}°C", small, dim, x - 10 * px, p.Bottom + 5 * px);
        }

        var pts = Enumerable.Range(0, 6).Select(PointAt).ToArray();
        var accent = dimmed ? Theme.Lighten(Theme.Track, 20) : Accent;
        // Above the hottest point the firmware holds that speed: show it as a dashed run to the right edge.
        var tail = new PointF(p.Right, pts[^1].Y);
        // Soft fill under the curve, fading towards the bottom.
        using (var area = new GraphicsPath())
        {
            area.AddLine(pts[0].X, p.Bottom, pts[0].X, pts[0].Y);
            area.AddLines(pts);
            area.AddLine(pts[^1], tail);
            area.AddLine(tail.X, tail.Y, tail.X, p.Bottom);
            area.CloseFigure();
            using var shade = new LinearGradientBrush(new PointF(0, p.Top), new PointF(0, p.Bottom),
                Color.FromArgb(dimmed ? 25 : 70, accent), Color.FromArgb(0, accent));
            g.FillPath(shade, area);
        }
        using (var held = new Pen(Color.FromArgb(150, accent), 2f * px) { DashStyle = DashStyle.Dash })
            g.DrawLine(held, pts[^1], tail);
        using var line = new Pen(accent, 2.5f * px) { LineJoin = LineJoin.Round };
        g.DrawLines(line, pts);
        using var fill = new SolidBrush(accent);
        using var ring = new SolidBrush(BackColor);
        using var fore2 = new SolidBrush(ForeColor);
        using var chip = new SolidBrush(Color.FromArgb(230, Theme.ButtonMain));
        for (var i = 0; i < pts.Length; i++)
        {
            var big = i == drag || i == hoverPoint;
            var r = (big ? 7.5f : 5.5f) * px;
            g.FillEllipse(ring, pts[i].X - r - 2 * px, pts[i].Y - r - 2 * px, 2 * r + 4 * px, 2 * r + 4 * px);
            g.FillEllipse(fill, pts[i].X - r, pts[i].Y - r, 2 * r, 2 * r);
        }
        if (!dimmed)
        {
            // Labels: a point's value sits above it, or below when it's at the top of the plot. A label is left out
            // when it would touch one already drawn (points bunched together, or a flat run at one speed), so a crowded
            // curve stays readable; the point under the mouse always shows its full label, on top of the rest.
            RectangleF Place(int i, string text, float r)
            {
                var size = g.MeasureString(text, small);
                var x = Math.Clamp(pts[i].X - size.Width / 2, p.Left, p.Right - size.Width);
                var above = pts[i].Y - r - size.Height - 4 * px;
                var y = above >= p.Top - 2 * px ? above : pts[i].Y + r + 4 * px;
                return new RectangleF(x, y, size.Width, size.Height);
            }
            var active = drag >= 0 ? drag : hoverPoint;
            var drawn = new List<RectangleF>();
            for (var i = 0; i < pts.Length; i++)
            {
                if (i == active) continue;
                var text = $"{FanPercent.Of(speeds[i])}%";
                var box = Place(i, text, 5.5f * px);
                var roomy = RectangleF.Inflate(box, 3 * px, 1 * px);
                if (drawn.Any(d => d.IntersectsWith(roomy))) continue;
                // A flat run says its speed once, at its first point.
                if (i > 0 && speeds[i] == speeds[i - 1] && Math.Abs(pts[i].X - pts[i - 1].X) < box.Width * 2.2f) continue;
                drawn.Add(box);
                g.DrawString(text, small, dim, box.X, box.Y);
            }
            if (active >= 0)
            {
                var text = Rpm(speeds[active]) is int seen
                    ? $"{thresholds[active]}°C · {FanPercent.Of(speeds[active])}% · ≈{Math.Round(seen / 100.0) * 100:F0} RPM"
                    : $"{thresholds[active]}°C · {FanPercent.Of(speeds[active])}%";
                var box = Place(active, text, 7.5f * px);
                g.FillRectangle(chip, box.X - 3 * px, box.Y, box.Width + 6 * px, box.Height);
                g.DrawString(text, small, fore2, box.X, box.Y);
            }
        }

        if (live is { } lv && lv.Temp > 0)
        {
            var x = p.Left + p.Width * Math.Clamp(lv.Temp / (float)MaxTemp, 0, 1);
            var y = p.Bottom - p.Height * Math.Clamp(lv.Fan / (float)MaxSpeed, 0, 1);
            using var guide = new Pen(Color.FromArgb(120, Theme.ForeMain), 1f * px) { DashStyle = DashStyle.Dash };
            g.DrawLine(guide, x, p.Top, x, p.Bottom);
            using var dot = new SolidBrush(Theme.ForeMain);
            g.FillEllipse(dot, x - 5 * px, y - 5 * px, 10 * px, 10 * px);
            // The readout sits at the foot of its line, clear of the curve's points and their labels at the top.
            var label = $"now {lv.Temp}°C · {FanPercent.Of(lv.Fan)}%";
            var ls = g.MeasureString(label, small);
            var lx = x + 6 * px + ls.Width <= p.Right ? x + 6 * px : x - 6 * px - ls.Width;
            var ly = p.Bottom - ls.Height - 3 * px;
            using (var back = new SolidBrush(Color.FromArgb(200, BackColor)))
                g.FillRectangle(back, lx - 2 * px, ly, ls.Width + 4 * px, ls.Height);
            g.DrawString(label, small, dot, lx, ly);
        }

        if (dimmed && !string.IsNullOrEmpty(overlayText))
        {
            using var overlayFont = Theme.UiFont(9f, FontStyle.Bold);
            var size = g.MeasureString(OverlayText, overlayFont, (int)(p.Width - 20 * px));
            var box = new RectangleF(p.Left + (p.Width - size.Width) / 2 - 8 * px, p.Top + (p.Height - size.Height) / 2 - 6 * px, size.Width + 16 * px, size.Height + 12 * px);
            using var back = new SolidBrush(Color.FromArgb(220, Theme.ButtonMain));
            g.FillRectangle(back, box);
            g.DrawString(OverlayText, overlayFont, fore2, new RectangleF(box.X + 8 * px, box.Y + 6 * px, size.Width + 2, size.Height + 2));
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (dimmed)
        {
            if (lockedClickable && e.Button == MouseButtons.Left) LockedClick?.Invoke(this, EventArgs.Empty);
            return;
        }
        var best = -1;
        var bestDist = float.MaxValue;
        for (var i = 0; i < 6; i++)
        {
            var pt = PointAt(i);
            var d = Math.Abs(pt.X - e.X) + Math.Abs(pt.Y - e.Y) * 0.25f;
            if (d < bestDist) { bestDist = d; best = i; }
        }
        drag = best;
        MoveTo(e.Y);
    }

    /// <summary>The point under the mouse (drawn larger, with its temperature): -1 when none.</summary>
    private int hoverPoint = -1;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drag >= 0 && e.Button == MouseButtons.Left) { MoveTo(e.Y); return; }
        var near = -1;
        var px = Theme.Px(this);
        for (var i = 0; i < 6 && !dimmed; i++)
        {
            var pt = PointAt(i);
            if (Math.Abs(pt.X - e.X) < 14 * px && Math.Abs(pt.Y - e.Y) < 14 * px) { near = i; break; }
        }
        if (near != hoverPoint) { hoverPoint = near; Cursor = near >= 0 ? Cursors.SizeNS : dimmed && !lockedClickable ? Cursors.Default : Cursors.Hand; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hoverPoint >= 0) { hoverPoint = -1; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        var wasDragging = drag >= 0;
        drag = -1; // always end the drag, even if the editor was dimmed meanwhile (failsafe)
        if (dimmed || !wasDragging) { Invalidate(); return; }
        Invalidate();
        CurveChanged?.Invoke(this, EventArgs.Empty);
    }

    private void MoveTo(int y)
    {
        if (drag < 0) return;
        var p = Plot;
        var v = (int)Math.Round((p.Bottom - y) / (float)p.Height * MaxSpeed);
        v = Math.Clamp(v, 0, MaxSpeed);
        speeds[drag] = v;
        // Keep the curve non-decreasing: drag neighbours along.
        for (var i = drag + 1; i < 6; i++) speeds[i] = Math.Max(speeds[i], v);
        for (var i = drag - 1; i >= 0; i--) speeds[i] = Math.Min(speeds[i], v);
        Invalidate();
    }
}
