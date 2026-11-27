using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace BrimDeck;

// Liquid glass behind the panel's island (DeckSettings.IslandGlass): Windows' blur under the island's surface, which is made
// see-through for it (MainWindow.ApplySurface). It follows the island wherever it is and whatever it does: the island grows,
// moves and turns its corners by animating its size, margin and corner radius, which lays it out again on every frame, so the
// blur is placed again each time the island is laid out; it also follows the window, and leaves when the island fades out.
//
// Windows blurs whole rectangles (GlassBackdrop), rounded at most by its own small corner radius, so the island's shape is
// covered by: one pane, rounded by Windows and drawn in from the island's rounded edges just enough that its corners stay inside
// the island's own; and thin strips filling the straight edges back out to the outline. Only small wedges in the corners stay
// unblurred, under the island's rim. The side along the screen edge the island hangs from runs past the screen, square; the
// shoulders beside it are left to the surface.
internal sealed class IslandGlass : IDisposable
{
    private readonly Window _window;
    private readonly IslandBorder _island;
    private readonly FrameworkElement _fade;
    private readonly GlassBackdrop _glass;
    private readonly IntPtr _handle;
    private string _placed = "";

    public IslandGlass(Window window, IslandBorder island, FrameworkElement fade)
    {
        _window = window; _island = island; _fade = fade;
        _handle = new WindowInteropHelper(window).Handle;
        _glass = new GlassBackdrop(_handle);
        _island.LayoutUpdated += Changed;
        _window.LocationChanged += Changed;
        _window.IsVisibleChanged += VisibleChanged;
        Opacity.AddValueChanged(_fade, Changed);
        Opacity.AddValueChanged(_island, Changed);
        Update();
    }

    private static readonly DependencyPropertyDescriptor Opacity = DependencyPropertyDescriptor.FromProperty(UIElement.OpacityProperty, typeof(UIElement));

    private void Changed(object? sender, EventArgs e) => Update();
    private void VisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => Update();

    public void Update()
    {
        if (!_window.IsVisible || _island.ActualWidth < 2 || _island.ActualHeight < 2 || VisibleOpacity() < 0.05 || PresentationSource.FromVisual(_island) is null)
        {
            if (_placed != "") { _glass.Show(false); _placed = ""; }
            return;
        }
        if (!GetWindowRect(_handle, out var window)) return;
        double scale = VisualTreeHelper.GetDpi(_island).DpiScaleX;
        var bounds = _island.TransformToAncestor(_window).TransformBounds(new Rect(0, 0, _island.ActualWidth, _island.ActualHeight));
        double l = window.Left + bounds.Left * scale, t = window.Top + bounds.Top * scale, r = window.Left + bounds.Right * scale, b = window.Top + bounds.Bottom * scale;
        var monitor = Monitor();
        // The edge the island hangs from: touched (within a pixel), it is run past the screen; the shoulders beside it are left out.
        bool top = Math.Abs(t - monitor.Top) <= 1.5, bottom = Math.Abs(b - monitor.Bottom) <= 1.5, left = Math.Abs(l - monitor.Left) <= 1.5, right = Math.Abs(r - monitor.Right) <= 1.5;
        double shoulder = _island.ShoulderRadius * scale;
        if (top || bottom) { l += shoulder; r -= shoulder; }
        if (left || right) { t += shoulder; b -= shoulder; }
        if (top) t -= 24; if (bottom) b += 24; if (left) l -= 24; if (right) r += 24;
        var c = _island.CornerRadius;
        double radius = Math.Min(Math.Max(Math.Max(c.TopLeft, c.TopRight), Math.Max(c.BottomLeft, c.BottomRight)) * scale, Math.Min(r - l, b - t) / 2);
        // Which corners are rounded: not those on the edge the island hangs from (run past the screen, square).
        bool tl = !top && !left, tr = !top && !right, bl = !bottom && !left, br = !bottom && !right;
        // The middle, full height, between the rounded corners' columns.
        var panes = new List<(int, int, int, int, int)> { Pane(l + radius, t, r - radius, b, 1) };
        // Each side down columns that follow the corners' curves from inside, a pixel and a half at most from the outline.
        Side(panes, l, l + radius, t, b, radius, tl, bl, leftSide: true);
        Side(panes, r - radius, r, t, b, radius, tr, br, leftSide: false);
        var key = string.Join(";", panes);
        if (key == _placed) return;
        if (_placed == "") _glass.Show(true);
        _placed = key;
        _glass.Place(panes);
    }

    // One side's strip [from, to] of width radius cut into columns; each spans a stretch where the corners' curves move by at most
    // the tolerance, and reaches from the top curve's lowest point to the bottom curve's highest there, so it stays inside.
    private static void Side(List<(int, int, int, int, int)> panes, double from, double to, double top, double bottom, double radius, bool roundTop, bool roundBottom, bool leftSide)
    {
        if (to - from < 1) return;
        if (!roundTop && !roundBottom) { panes.Add(Pane(from, top, to, bottom, 1)); return; }
        const double Tolerance = 1.5;
        // How far a rounded corner's curve stands in from its edge at a distance from the side's outer edge.
        double Depth(double x)
        {
            double fromOuter = leftSide ? x - from : to - x;
            double d = radius - Math.Clamp(fromOuter, 0, radius);
            return radius - Math.Sqrt(Math.Max(0, radius * radius - d * d));
        }
        double Top(double x) => top + (roundTop ? Depth(x) : 0);
        double Bottom(double x) => bottom - (roundBottom ? Depth(x) : 0);
        // From the outer edge inwards: the outer end of each column is where the curve stands in furthest.
        var columns = new List<(double A, double B, double Top, double Bottom)>();
        double start = 0, depth0 = Depth(leftSide ? from : to);
        for (double step = 1; step <= to - from + 0.5; step++)
        {
            double at = Math.Min(step, to - from);
            double x = leftSide ? from + at : to - at;
            if (depth0 - Depth(x) > Tolerance || at >= to - from)
            {
                double outer = leftSide ? from + start : to - start;
                double a = leftSide ? outer : x, b = leftSide ? x : outer;
                columns.Add((a, b, Top(outer), Bottom(outer)));
                start = at; depth0 = Depth(x);
            }
        }
        foreach (var (a, b, t, bt) in columns)
            if (bt - t >= 1) panes.Add(Pane(a, t, b, bt, 1));
    }

    // Sides rounded alike, so neighbouring panes share their edges; top and bottom rounded inwards, so they stay inside.
    private static (int, int, int, int, int) Pane(double left, double top, double right, double bottom, int corner)
    {
        int x = (int)Math.Round(left), y = (int)Math.Ceiling(top);
        return (x, y, (int)Math.Round(right) - x, (int)Math.Floor(bottom) - y, corner);
    }

    // The island's opacity as drawn: its own times its parents' up to the window (the panel fades in and out as a whole).
    private double VisibleOpacity()
    {
        double opacity = 1;
        for (DependencyObject? node = _island; node is not null and not Window; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement element) opacity *= element.Opacity;
        return opacity;
    }

    private RECT Monitor()
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(MonitorFromWindow(_handle, 2), ref info);
        return info.Monitor;
    }

    public void Dispose()
    {
        _island.LayoutUpdated -= Changed;
        _window.LocationChanged -= Changed;
        _window.IsVisibleChanged -= VisibleChanged;
        Opacity.RemoveValueChanged(_fade, Changed);
        Opacity.RemoveValueChanged(_island, Changed);
        _glass.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
}
