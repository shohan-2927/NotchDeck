using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media;

namespace BrimDeck;

// The blur behind the notch taskbar's glass: a window of its own, carrying Windows' acrylic (the desktop behind it blurred and
// tinted), kept just under the bar's window and sized to the bar's body (NotchTaskbar.FollowBody). Windows draws the blur over
// a window's whole rectangle; the window's corners are rounded by Windows 11, and its bottom is pushed below the screen, so it
// reads as the bar's own shape. It never takes the mouse or the focus: the bar's window above it covers it, and it is
// transparent to input besides.
internal sealed class GlassBackdrop : IDisposable
{
    private readonly HwndSource _source;
    private readonly IntPtr _bar;
    private (int X, int Y, int W, int H, bool Small) _placed;
    private bool _shown = true;

    public GlassBackdrop(IntPtr bar)
    {
        _bar = bar;
        _source = new HwndSource(new HwndSourceParameters("BrimDeck taskbar glass")
        {
            // WS_POPUP; WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT | WS_EX_TOPMOST.
            WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 | 0x08000000 | 0x20 | 0x8,
            Width = 1, Height = 1, PositionX = -32000, PositionY = -32000
        });
        // Cleared to nothing, so the blur is all that shows.
        if (_source.CompositionTarget is { } target) target.BackgroundColor = Colors.Transparent;
        // Acrylic (4) with a smoked dark tint (AABBGGRR), so the bar's white icons read over light windows too.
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
        // No border of Windows' own around it.
        int none = unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttribute(_source.Handle, 34, ref none, sizeof(int));
    }

    // Puts the blur at a place on screen in physical pixels, under the bar's window. Small: the closed notch, whose height
    // takes Windows' small corner rounding.
    public void Place(int x, int y, int width, int height, bool small)
    {
        if (!_shown || width <= 0 || height <= 0) return;
        var placed = (x, y, width, height, small);
        if (placed == _placed) return;
        if (placed.small != _placed.Small || _placed.W == 0)
        {
            int corner = small ? 3 : 2;
            DwmSetWindowAttribute(_source.Handle, 33, ref corner, sizeof(int));
        }
        _placed = placed;
        // SWP_NOACTIVATE | SWP_SHOWWINDOW, placed right below the bar's window in the order.
        SetWindowPos(_source.Handle, _bar, x, y, width, height, 0x10 | 0x40);
    }

    public void Show(bool show)
    {
        _shown = show;
        if (!show) { ShowWindow(_source.Handle, 0); _placed = default; }
    }

    public void Dispose() => _source.Dispose();

    [StructLayout(LayoutKind.Sequential)] private struct ACCENTPOLICY { public int AccentState, AccentFlags, GradientColor, AnimationId; }
    [StructLayout(LayoutKind.Sequential)] private struct WINCOMPATTRDATA { public int Attribute; public IntPtr Data; public int SizeOfData; }
    [DllImport("user32")] private static extern int SetWindowCompositionAttribute(IntPtr window, ref WINCOMPATTRDATA data);
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
}
