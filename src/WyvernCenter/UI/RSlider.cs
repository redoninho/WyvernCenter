using System.Drawing.Drawing2D;

namespace WyvernCenter.UI;

/// <summary>Thin-track slider with a round thumb, like G-Helper's visual mode slider.</summary>
public class RSlider : Control
{
    int min, max = 100, value;
    bool dragging;

    public event EventHandler? ValueChanged;

    public Color Accent { get; set; } = Theme.Accent;
    public int SmallStep { get; set; } = 1;
    public int LargeStep { get; set; } = 10;

    public int Minimum { get => min; set { min = value; ClampRange(); } }
    public int Maximum { get => max; set { max = value; ClampRange(); } }

    void ClampRange()
    {
        if (max < min) max = min;
        value = Math.Clamp(value, min, max);
        Invalidate();
    }

    public int Value
    {
        get => value;
        set
        {
            int v = Math.Clamp(value, min, max);
            if (v == this.value) return;
            this.value = v;
            Invalidate();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Set the value without raising <see cref="ValueChanged"/>.</summary>
    public void SetSilently(int v)
    {
        value = Math.Clamp(v, min, max);
        Invalidate();
    }

    public RSlider()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        Cursor = Cursors.Hand;
    }

    float Dpi => Theme.Px(this);
    float ThumbRadius => 8 * Dpi;
    float ThumbWidth => ThumbRadius * 0.9f;
    float TrackLeft => ThumbWidth / 2;
    float TrackRight => Width - ThumbWidth / 2;

    float ValueToX(int v) => max == min ? TrackLeft : TrackLeft + (TrackRight - TrackLeft) * (v - min) / (float)(max - min);

    int XToValue(float x)
    {
        float t = Math.Clamp((x - TrackLeft) / (TrackRight - TrackLeft), 0, 1);
        int raw = min + (int)Math.Round(t * (max - min));
        return min + (int)Math.Round((raw - min) / (double)SmallStep) * SmallStep;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        Theme.ClearToParent(g, this);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // Terminal gauge: a thin muted rule, the filled part in the accent, a square block for the thumb.
        g.SmoothingMode = SmoothingMode.None;
        float cy = Height / 2f, x = ValueToX(value), t = Math.Max(2, 2 * Dpi);
        using (var b = new SolidBrush(Theme.Track))
            g.FillRectangle(b, 0, cy - t / 2, Width, t);
        using (var b = new SolidBrush(Enabled ? Accent : Theme.BorderMain))
            g.FillRectangle(b, 0, cy - t / 2, x, t);
        float w = ThumbWidth, h = ThumbRadius * 1.7f;
        using (var fill = new SolidBrush(!Enabled ? Theme.BorderMain : Focused ? Theme.Lighten(Accent, 25) : Accent))
            g.FillRectangle(fill, x - w / 2, cy - h / 2, w, h);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        Focus();
        dragging = true;
        Capture = true;
        Value = XToValue(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging) Value = XToValue(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        dragging = false;
        Capture = false;
    }

    /// <summary>
    /// The wheel moves the slider only after it was clicked and while the mouse is on it; in a window that scrolls, never:
    /// there the wheel belongs to the window (an unhandled wheel message goes on to it).
    /// </summary>
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Focused || !ClientRectangle.Contains(e.Location) || FindForm() is ScrollForm { Scrolls: true }) return;
        Value += Math.Sign(e.Delta) * SmallStep;
        if (e is HandledMouseEventArgs h) h.Handled = true;
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Left or Keys.Down: Value -= SmallStep; break;
            case Keys.Right or Keys.Up: Value += SmallStep; break;
            case Keys.PageDown: Value -= LargeStep; break;
            case Keys.PageUp: Value += LargeStep; break;
            case Keys.Home: Value = min; break;
            case Keys.End: Value = max; break;
        }
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
}
