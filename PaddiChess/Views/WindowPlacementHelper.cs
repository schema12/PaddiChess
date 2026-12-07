using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace PaddiXiangqi.Views;

/// <summary>
/// One window-sizing policy for every sizable window in the app.
/// <para>
/// Avalonia 12 reports <see cref="Screen.Bounds"/> and <see cref="Screen.WorkingArea"/> in
/// <em>physical pixels</em>, while <see cref="Window.Width"/>, <see cref="Window.Height"/>
/// and <see cref="Window.Position"/> are <em>device-independent pixels</em>. Mixing them is
/// what makes a "900 px" dialog taller than the screen on a 125% display. Every value this
/// helper returns is in DIPs, ready to assign to a Window.
/// </para>
/// </summary>
public static class WindowPlacementHelper
{
    public sealed record Placement(double Width, double Height, double MinWidth, double MinHeight, PixelPoint Position);

    /// <summary>Fraction of the screen's working area a fresh window may occupy.</summary>
    public const double PreferredFraction = 0.88;
    /// <summary>Never ask for more than this, even on a very large display.</summary>
    public const double AbsoluteMaxWidth = 1920;
    public const double AbsoluteMaxHeight = 1080;

    /// <summary>
    /// Computes a safe initial size and a centred position for a window on the monitor that
    /// owns <paramref name="owner"/>, falling back to the primary monitor.
    /// </summary>
    public static Placement ForWindow(Window? owner, double preferredWidth, double preferredHeight,
        double minimumWidth, double minimumHeight, bool hasSavedBounds = false,
        double savedWidth = 0, double savedHeight = 0, PixelPoint? savedPosition = null)
    {
        var screen = ScreenFor(owner);
        var scaling = screen?.Scaling ?? 1;
        if (!double.IsFinite(scaling) || scaling <= 0) scaling = 1;

        var (workX, workY, workWidth, workHeight) = WorkingAreaInDips(screen, scaling);

        // A saved position on a monitor that no longer exists must not strand the window.
        var savedFits = hasSavedBounds && savedPosition is { } p &&
            p.X >= workX - 40 && p.Y >= workY - 40 &&
            p.X < workX + workWidth && p.Y < workY + workHeight;

        var maxWidth = Math.Max(320, Math.Min(workWidth, AbsoluteMaxWidth));
        var maxHeight = Math.Max(240, Math.Min(workHeight, AbsoluteMaxHeight));
        var preferredW = Math.Min(preferredWidth, maxWidth);
        var preferredH = Math.Min(preferredHeight, maxHeight);
        // Min must never exceed the working area, or the window can no longer be shrunk
        // enough to reach its own close button on a small display.
        var minW = Math.Min(minimumWidth, maxWidth);
        var minH = Math.Min(minimumHeight, maxHeight);

        if (hasSavedBounds && savedWidth > 0 && savedHeight > 0)
        {
            preferredW = Math.Clamp(savedWidth, minW, maxWidth);
            preferredH = Math.Clamp(savedHeight, minH, maxHeight);
        }
        else
        {
            // First run: fill most of the work area, but never exceed the requested size.
            preferredW = Math.Min(preferredW, Math.Max(minW, workWidth * PreferredFraction));
            preferredH = Math.Min(preferredH, Math.Max(minH, workHeight * PreferredFraction));
        }

        var position = savedFits
            ? savedPosition!.Value
            : new PixelPoint(
                (int)Math.Round(workX + (workWidth - preferredW * scaling) / 2),
                (int)Math.Round(workY + (workHeight - preferredH * scaling) / 2));

        // Keep the whole window, including its native title bar, inside the work area.
        var pxW = preferredW * scaling;
        var pxH = preferredH * scaling;
        position = new PixelPoint(
            (int)Math.Clamp(position.X, workX, Math.Max(workX, workX + workWidth - pxW)),
            (int)Math.Clamp(position.Y, workY, Math.Max(workY, workY + workHeight - pxH)));

        return new Placement(preferredW, preferredH, minW, minH, position);
    }

    /// <summary>
    /// Clamps an already-open window into the work area after a resize or a monitor change.
    /// </summary>
    public static void Constrain(Window window)
    {
        var screen = ScreenFor(window);
        var scaling = screen?.Scaling ?? 1;
        if (!double.IsFinite(scaling) || scaling <= 0) scaling = 1;
        var (workX, workY, workWidth, workHeight) = WorkingAreaInDips(screen, scaling);

        var width = Math.Clamp(window.Width, Math.Min(window.MinWidth, workWidth), workWidth);
        var height = Math.Clamp(window.Height, Math.Min(window.MinHeight, workHeight), workHeight);
        if (window.WindowState == WindowState.Normal)
        {
            window.Width = width;
            window.Height = height;
        }
        var bounds = window.Bounds;
        var x = bounds.X;
        var y = bounds.Y;
        if (x + width * scaling > workX + workWidth) x = workX + workWidth - width * scaling;
        if (y + height * scaling > workY + workHeight) y = workY + workHeight - height * scaling;
        if (window.WindowState == WindowState.Normal)
            window.Position = new PixelPoint((int)Math.Max(workX, x), (int)Math.Max(workY, y));
    }

    /// <summary>Applies the computed policy to a window before it is shown.</summary>
    public static void Apply(Window window, double preferredWidth, double preferredHeight,
        double minimumWidth, double minimumHeight, bool hasSavedBounds = false,
        double savedWidth = 0, double savedHeight = 0, PixelPoint? savedPosition = null)
    {
        var placement = ForWindow(window, preferredWidth, preferredHeight, minimumWidth, minimumHeight,
            hasSavedBounds, savedWidth, savedHeight, savedPosition);
        window.Width = placement.Width;
        window.Height = placement.Height;
        window.MinWidth = placement.MinWidth;
        window.MinHeight = placement.MinHeight;
        window.Position = placement.Position;
    }

    private static Screen? ScreenFor(Window? window)
    {
        // Avalonia 12 exposes monitors through TopLevel.Screens, not static Screen APIs.
        // A window that has not been shown yet has no platform impl, so fall back to the
        // application's screens via a created-but-not-shown top level when available.
        if (window?.Screens is { } screens)
            return screens.ScreenFromWindow(window) ?? screens.ScreenFromVisual(window) ?? screens.Primary;
        return null;
    }

    private static (double X, double Y, double Width, double Height) WorkingAreaInDips(Screen? screen, double scaling)
    {
        if (screen is null) return (0, 0, 1280 / scaling, 720 / scaling);
        var area = screen.WorkingArea;
        return (area.X / scaling, area.Y / scaling, area.Width / scaling, area.Height / scaling);
    }
}
