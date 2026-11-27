using System.IO;
using System.Runtime.InteropServices;

namespace BrimDeck.Native;

// Hides Windows' own taskbar while the notch taskbar stands in for it, and brings it back.
//
// A hidden taskbar window still keeps its strip of the work area, so it is also set to hide itself (auto-hide), which gives
// that strip back; its earlier auto-hide state is restored with it. Explorer shows the taskbar again on its own now and then
// (Start, a restart of explorer), so Keep is called on a timer and hides it again unless a shell flyout is in front.
//
// What is changed is written to a file first (taskbar-restore.txt in the data folder), so that a run that ended without
// restoring (a crash, a forced end) is undone on the next start (Recover), whether or not the notch taskbar is still on.
internal static class WindowsTaskbar
{
    private const int AbmGetState = 4, AbmSetState = 10;
    private const int AbsAutoHide = 1, AbsAlwaysOnTop = 2;
    private const int SwHide = 0, SwShowNa = 8;
    private static readonly string Marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrimDeck", "taskbar-restore.txt");
    private static int? _previousState;

    public static bool Hidden => _previousState is not null;

    // Undoes a hide that the last run left in place.
    public static void Recover()
    {
        try
        {
            if (!File.Exists(Marker)) return;
            int state = int.TryParse(File.ReadAllText(Marker).Trim(), out var saved) ? saved : AbsAlwaysOnTop;
            SetState(state);
            ShowBars(true);
            File.Delete(Marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void Hide()
    {
        if (_previousState is null)
        {
            int state = GetState();
            _previousState = state;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Marker)!);
                File.WriteAllText(Marker, state.ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            SetState(state | AbsAutoHide);
        }
        ShowBars(false);
    }

    public static void Restore()
    {
        if (_previousState is not { } state) return;
        _previousState = null;
        SetState(state);
        ShowBars(true);
        try { File.Delete(Marker); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Hides the taskbar again if explorer showed it, except while Start, search or another shell surface is in front: those
    // lift the taskbar with them and it is left alone until they close.
    public static void Keep()
    {
        if (_previousState is null || DateTime.UtcNow < _shownUntil || ShellFlyoutInFront()) return;
        foreach (var bar in Bars())
            if (IsWindowVisible(bar)) ShowWindow(bar, SwHide);
    }

    // Opens the notification area's hidden icons. The notch taskbar does not draw the tray icons itself (other apps put them
    // in Windows' taskbar, which offers no way to read them), so Windows' own flyout is opened: the taskbar is shown for a
    // moment if it is hidden, its notification area is focused (Windows+B, which starts at the hidden-icons button), and
    // Enter opens it. Keep leaves the taskbar alone while the flyout is in front and hides it again once it closes.
    public static async void ShowHiddenIcons()
    {
        if (_previousState is not null)
        {
            _shownUntil = DateTime.UtcNow.AddSeconds(4);
            ShowBars(true);
            await Task.Delay(150);
        }
        TaskbarApps.WindowsKey(0x42);
        await Task.Delay(120);
        TaskbarApps.PressKey(0x0D);
    }
    private static DateTime _shownUntil;

    private static bool ShellFlyoutInFront()
    {
        var front = GetForegroundWindow();
        if (front == IntPtr.Zero) return false;
        var name = new System.Text.StringBuilder(256);
        GetClassName(front, name, name.Capacity);
        return name.ToString() is "Windows.UI.Core.CoreWindow" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "XamlExplorerHostIslandWindow" or "TopLevelWindowForOverflowXamlIsland" or "NotifyIconOverflowWindow"
            or "ControlCenterWindow";
    }

    private static void ShowBars(bool show)
    {
        foreach (var bar in Bars()) ShowWindow(bar, show ? SwShowNa : SwHide);
    }

    private static IEnumerable<IntPtr> Bars()
    {
        var main = FindWindow("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) yield return main;
        for (var bar = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_SecondaryTrayWnd", null); bar != IntPtr.Zero;
             bar = FindWindowEx(IntPtr.Zero, bar, "Shell_SecondaryTrayWnd", null))
            yield return bar;
    }

    private static int GetState()
    {
        var data = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = FindWindow("Shell_TrayWnd", null) };
        return (int)SHAppBarMessage(AbmGetState, ref data);
    }

    private static void SetState(int state)
    {
        var data = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = FindWindow("Shell_TrayWnd", null), lParam = (IntPtr)state };
        SHAppBarMessage(AbmSetState, ref data);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct APPBARDATA
    {
        public int cbSize; public IntPtr hWnd; public uint uCallbackMessage; public uint uEdge; public RECT rc; public IntPtr lParam;
    }
    [DllImport("shell32")] internal static extern UIntPtr SHAppBarMessage(int message, ref APPBARDATA data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string? title);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);
}
