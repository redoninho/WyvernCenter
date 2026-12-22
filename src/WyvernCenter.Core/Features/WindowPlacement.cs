using System.Drawing;

namespace WyvernCenter.Core.Features;

/// <summary>Where a window goes and which scrollbars it needs.</summary>
public readonly record struct WindowFit(Rectangle Bounds, bool ScrollsDown, bool ScrollsAcross)
{
    public bool Scrolls => ScrollsDown || ScrollsAcross;
}

/// <summary>Size and position arithmetic that keeps a window usable on any screen (all in pixels).</summary>
public static class WindowPlacement
{
    /// <summary>
    /// A window for <paramref name="content"/> as near to <paramref name="at"/> as the usable <paramref name="area"/>
    /// allows. Content that fits gets exactly its own size; otherwise the window stops at the area's edge and scrolls,
    /// with room for the scrollbar beside the content so nothing is covered.
    /// </summary>
    /// <param name="frame">What the title bar and borders add to the content.</param>
    /// <param name="bar">Thickness of a scrollbar.</param>
    public static WindowFit Fit(Rectangle area, Point at, Size content, Size frame, int bar)
    {
        int w = content.Width + frame.Width, h = content.Height + frame.Height;
        var down = h > area.Height;
        var across = w + (down ? bar : 0) > area.Width;
        // The bar along the bottom takes height too, which can be what makes the content too tall.
        if (across && !down) down = h + bar > area.Height;
        w = Math.Min(area.Width, w + (down ? bar : 0));
        h = Math.Min(area.Height, h + (across ? bar : 0));
        return new WindowFit(new Rectangle(
            Math.Clamp(at.X, area.Left, area.Right - w), Math.Clamp(at.Y, area.Top, area.Bottom - h), w, h), down, across);
    }

    /// <summary>
    /// Where a window the user dropped may stay: anywhere, as long as its title bar can still be grabbed (not above or
    /// below the screen, and at least <paramref name="grip"/> pixels of it inside).
    /// </summary>
    public static Point KeepTitleOnScreen(Rectangle area, Rectangle window, int title, int grip)
    {
        grip = Math.Min(grip, window.Width);
        return new Point(
            Math.Clamp(window.X, area.Left + grip - window.Width, area.Right - grip),
            Math.Clamp(window.Y, area.Top, Math.Max(area.Top, area.Bottom - title)));
    }
}
