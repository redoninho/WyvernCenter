using WyvernCenter.Core.Features;

namespace WyvernCenter.UI;

/// <summary>
/// A window that always fits its screen. While its content fits it is a plain <see cref="Form"/>; on a screen too small
/// for it (or at a large scale) it stops at the usable area and scrolls. It fits itself again when it moves to another
/// screen or the resolution, scaling or taskbar changes.
/// </summary>
public class ScrollForm : Form
{
    /// <summary>The client size the content was laid out for (Windows itself cuts a window at the screen's size, so ClientSize can't tell).</summary>
    private Size content;
    private bool scrolls, moving, tabbing;
    private string? screen;
    private System.Windows.Forms.Timer? settle;

    /// <summary>The window is smaller than its content right now.</summary>
    public bool Scrolls => scrolls;

    /// <summary>A layout size (already in the user's UI scale) in pixels of the screen the window is on.</summary>
    protected int Dpi(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

    protected override void SetClientSizeCore(int x, int y)
    {
        if (!scrolls) content = new Size(x, y);
        base.SetClientSizeCore(x, y);
    }

    protected override void ScaleControl(SizeF factor, BoundsSpecified specified)
    {
        var scaled = specified.HasFlag(BoundsSpecified.Size)
            ? new Size((int)Math.Round(content.Width * factor.Width), (int)Math.Round(content.Height * factor.Height)) : content;
        base.ScaleControl(factor, specified);
        content = scaled;
    }

    /// <summary>Sizes the window for its content inside <paramref name="area"/> and moves it there if it sticks out.</summary>
    public void FitTo(Rectangle area, Point? at = null)
    {
        if (content.IsEmpty || WindowState != FormWindowState.Normal) return;
        var frame = SizeFromClientSize(Size.Empty);
        if (this is IFitsHeight f && content.Height + frame.Height > area.Height)
        {
            StopScrolling();
            f.FitHeight(area.Height); // lays itself out for less height first; it scrolls only below its minimum
        }
        // Windows' own idea of the bar's size can be the main screen's: leave room for the wider of the two.
        var bar = Math.Max(SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi), SystemInformation.VerticalScrollBarWidth);
        var fit = WindowPlacement.Fit(area, at ?? Location, content, frame, bar);
        if (fit.Scrolls)
        {
            scrolls = true;
            DarkBars();
            AutoScrollMinSize = content; // turns AutoScroll on
            VerticalScroll.SmallChange = HorizontalScroll.SmallChange = Dpi(40);
        }
        else StopScrolling();
        if (Bounds != fit.Bounds) Bounds = fit.Bounds;
        screen = Screen.FromRectangle(fit.Bounds).DeviceName;
    }

    /// <summary>Changes the height of the content (a line shown or hidden), keeping the window's bottom edge where it is.</summary>
    protected void GrowContent(int dy)
    {
        var size = new Size(content.Width, content.Height + dy);
        if (!IsHandleCreated && !scrolls) { ClientSize = size; return; }
        var top = scrolls ? Top : Top - dy;
        content = size;
        FitTo(UsableArea(), new Point(Left, top));
    }

    private void StopScrolling()
    {
        if (!scrolls) return;
        AutoScrollPosition = Point.Empty;
        AutoScrollMinSize = Size.Empty;
        AutoScroll = false;
        scrolls = false;
    }

    private Rectangle UsableArea() => ScreenArea.Usable(Screen.FromRectangle(Bounds));

    private void DarkBars()
    {
        if (IsHandleCreated) Theme.DarkScrollBars(Handle);
    }

    // ---- When to fit again ------------------------------------------------------------------------------

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (scrolls) DarkBars();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitTo(UsableArea());
    }

    protected override void OnResizeBegin(EventArgs e)
    {
        moving = true;
        base.OnResizeBegin(e);
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        moving = false;
        base.OnResizeEnd(e);
        if (Screen.FromRectangle(Bounds).DeviceName != screen) FitTo(UsableArea());
        else Location = WindowPlacement.KeepTitleOnScreen(UsableArea(), Bounds, SystemInformation.CaptionHeight, Dpi(120));
    }

    /// <summary>Moved without dragging (Win + Shift + arrow): fit it once Windows is done moving it.</summary>
    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        if (Visible && !moving && screen is not null && Screen.FromRectangle(Bounds).DeviceName != screen) FitSoon(1);
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        StopScrolling(); // Windows Forms scales the controls from where they are now
        var factor = (double)e.DeviceDpiNew / e.DeviceDpiOld;
        var scaled = new Size((int)Math.Round(content.Width * factor), (int)Math.Round(content.Height * factor));
        base.OnDpiChanged(e);
        content = scaled;
        screen = ""; // fit again, also at the end of a drag
        if (!moving) FitSoon(1);
    }

    protected override void WndProc(ref Message m)
    {
        const int wmSettingChange = 0x1A, wmDisplayChange = 0x7E, spiSetWorkArea = 0x2F;
        base.WndProc(ref m);
        // The taskbar follows a moment after a new resolution.
        if (m.Msg == wmDisplayChange || m.Msg == wmSettingChange && (int)m.WParam == spiSetWorkArea) FitSoon(400);
    }

    private void FitSoon(int ms)
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (settle is null)
        {
            settle = new System.Windows.Forms.Timer();
            settle.Tick += (_, _) =>
            {
                settle.Stop();
                if (Visible && !moving) FitTo(UsableArea());
            };
        }
        settle.Stop();
        settle.Interval = ms;
        settle.Start();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) settle?.Dispose();
        base.Dispose(disposing);
    }

    // ---- Scrolling ----------------------------------------------------------------------------------------

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (scrolls && ActiveControl is not (RSlider or TextBoxBase))
        {
            var page = ClientSize.Height * 9 / 10;
            int? to = keyData switch
            {
                Keys.PageDown => -AutoScrollPosition.Y + page,
                Keys.PageUp => Math.Max(0, -AutoScrollPosition.Y - page),
                Keys.Home => 0,
                Keys.End => content.Height,
                _ => null,
            };
            if (to is int y)
            {
                AutoScrollPosition = new Point(-AutoScrollPosition.X, y);
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        tabbing = true;
        try { return base.ProcessDialogKey(keyData); }
        finally { tabbing = false; }
    }

    /// <summary>
    /// Only the Tab and arrow keys bring the focused control into view. A click on a button that is partly cut off, or
    /// coming back to the window, would otherwise make the content jump under the mouse.
    /// </summary>
    protected override Point ScrollToControl(Control activeControl) =>
        tabbing ? base.ScrollToControl(activeControl) : AutoScrollPosition;

    /// <summary>While scrolling, the picture behind the controls moves with them.</summary>
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (!scrolls || BackgroundImage is not { } picture) { base.OnPaintBackground(e); return; }
        using var back = new SolidBrush(BackColor);
        e.Graphics.FillRectangle(back, e.ClipRectangle);
        e.Graphics.DrawImage(picture, new Rectangle(AutoScrollPosition, picture.Size));
    }
}
