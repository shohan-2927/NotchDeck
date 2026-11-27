using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;

namespace BrimDeck;

// The blur behind the notch taskbar's glass. Windows blurs what lies behind a window over its whole rectangle and cannot
// confine the blur to a shape (window and blur regions are ignored), so the glass is built of rectangles:
//  - the body: one window under the bar's body, its top corners rounded by Windows 11 and its bottom below the screen;
//  - the swell: while the bar rises under the pointer, a row of narrow columns above the body, each as tall as the swell over
//    it (at its lowest point there), so the blur follows the curve in steps of a pixel or two, under the bar's rim.
// All of them sit just under the bar's window, never take the mouse or the focus, and share one smoked tint.
internal sealed class GlassBackdrop : IDisposable
{
    private readonly IntPtr _bar;
    private readonly Pane _body;
    private readonly List<Pane> _columns = [];
    private bool _shown = true;

    public GlassBackdrop(IntPtr bar)
    {
        _bar = bar;
        _body = new Pane(rounded: true);
    }

    // Places the body (x, y, width, height in physical pixels; small: the closed notch, which takes Windows' small corner
    // rounding) and the swell's columns (left, top, width, each reaching down to the body's top).
    public void Place(int x, int y, int width, int height, bool small, IReadOnlyList<(int X, int Top, int Width)> columns)
    {
        if (!_shown || width <= 0 || height <= 0) return;
        _body.Corner(small);
        var after = _bar;
        _body.Place(after, x, y, width, height);
        after = _body.Handle;
        for (int i = 0; i < columns.Count; i++)
        {
            if (i == _columns.Count) _columns.Add(new Pane(rounded: false));
            var (cx, top, w) = columns[i];
            // Down into the body by a few pixels, so no seam shows where they meet.
            _columns[i].Place(after, cx, top, w, y - top + 4);
        }
        for (int i = columns.Count; i < _columns.Count; i++) _columns[i].Hide();
    }

    // Places any set of blurred rectangles (physical pixels), each with Windows 11's corner rounding of its own (Corner:
    // 1 square, 2 rounded, 3 slightly rounded), under the owner's window. Used by the island (IslandGlass).
    public void Place(IReadOnlyList<(int X, int Y, int W, int H, int Corner)> panes)
    {
        if (!_shown) return;
        var after = _bar;
        for (int i = 0; i < panes.Count; i++)
        {
            var pane = i == 0 ? _body : Column(i - 1);
            var (x, y, w, h, corner) = panes[i];
            if (w <= 0 || h <= 0) { pane.Hide(); continue; }
            pane.Corner(corner);
            pane.Place(after, x, y, w, h);
            after = pane.Handle;
        }
        if (panes.Count == 0) _body.Hide();
        for (int i = Math.Max(0, panes.Count - 1); i < _columns.Count; i++) _columns[i].Hide();
    }

    private Pane Column(int index)
    {
        while (_columns.Count <= index) _columns.Add(new Pane(rounded: false));
        return _columns[index];
    }

    public void Show(bool show)
    {
        _shown = show;
        if (show) return;
        _body.Hide();
        foreach (var column in _columns) column.Hide();
    }

    public void Dispose()
    {
        _body.Dispose();
        foreach (var column in _columns) column.Dispose();
    }

    // One blurred rectangle.
    private sealed class Pane : IDisposable
    {
        private readonly HwndSource _source;
        private readonly bool _rounded;
        private (int X, int Y, int W, int H) _placed;
        public IntPtr Handle => _source.Handle;

        public Pane(bool rounded)
        {
            _rounded = rounded;
            _source = new HwndSource(new HwndSourceParameters("NotchDeck taskbar glass")
            {
                // WS_POPUP; WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST.
                WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 | 0x08000000 | 0x20 | 0x8,
                Width = 1, Height = 1, PositionX = -32000, PositionY = -32000
            });
            if (_source.CompositionTarget is { } target) target.BackgroundColor = Colors.Transparent;
            // Acrylic (4) with a smoked tint (AABBGGRR), so the bar's white icons read over light windows too.
            var accent = new ACCENTPOLICY { AccentState = 4, GradientColor = unchecked((int)0x60181414) };
            int size = Marshal.SizeOf<ACCENTPOLICY>();
            var pointer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, pointer, false);
                var data = new WINCOMPATTRDATA { Attribute = 19, Data = pointer, SizeOfData = size };
                SetWindowCompositionAttribute(_source.Handle, ref data);
            }
            finally { Marshal.FreeHGlobal(pointer); }
            int none = unchecked((int)0xFFFFFFFE);
            DwmSetWindowAttribute(_source.Handle, 34, ref none, sizeof(int));
            if (!rounded) { int square = 1; DwmSetWindowAttribute(_source.Handle, 33, ref square, sizeof(int)); }
        }

        public void Corner(bool small)
        {
            if (!_rounded) return;
            Corner(small ? 3 : 2);
        }

        private int _corner = -1;
        public void Corner(int corner)
        {
            if (_corner == corner) return;
            _corner = corner;
            DwmSetWindowAttribute(_source.Handle, 33, ref corner, sizeof(int));
        }

        // Under the given window in the order; SWP_NOACTIVATE | SWP_SHOWWINDOW.
        public void Place(IntPtr after, int x, int y, int width, int height)
        {
            var placed = (x, y, width, height);
            if (placed == _placed) return;
            _placed = placed;
            SetWindowPos(_source.Handle, after, x, y, width, height, 0x10 | 0x40);
        }

        public void Hide()
        {
            if (_placed == default) return;
            _placed = default;
            ShowWindow(_source.Handle, 0);
        }

        public void Dispose() => _source.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct ACCENTPOLICY { public int AccentState, AccentFlags, GradientColor, AnimationId; }
    [StructLayout(LayoutKind.Sequential)] private struct WINCOMPATTRDATA { public int Attribute; public IntPtr Data; public int SizeOfData; }
    [DllImport("user32")] private static extern int SetWindowCompositionAttribute(IntPtr window, ref WINCOMPATTRDATA data);
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
}
