using System.IO;
using System.Runtime.InteropServices;

namespace BrimDeck.Native;

// Hides Windows' own taskbar while the notch taskbar stands in for it, and brings it back.
//
// A hidden taskbar window still keeps its strip of the work area, so it is also set to hide itself (auto-hide), which gives
// that strip back; its earlier auto-hide state is restored with it. Explorer shows the taskbar again on its own now and then
// (Start, search, the pointer at the screen's edge, a shortcut, a restart of explorer). The notch taskbar replaces it
// entirely, so it is hidden again the moment it is shown: a WinEvent hook hears every window being shown and hides the
// taskbar's at once, and Keep, on a timer, catches anything the hook missed and follows explorer when it restarts.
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
            _explorer = TrayHost.ExplorerTray();
        }
        if (_hook == IntPtr.Zero)
        {
            _onShow ??= OnShow;
            // EVENT_OBJECT_SHOW from every process but this one, delivered on this thread (WINEVENT_OUTOFCONTEXT).
            _hook = SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, _onShow, 0, 0, 0x0 | 0x2);
        }
        ShowBars(false);
    }

    public static void Restore()
    {
        if (_hook != IntPtr.Zero) { UnhookWinEvent(_hook); _hook = IntPtr.Zero; }
        if (_previousState is not { } state) return;
        _previousState = null;
        SetState(state);
        ShowBars(true);
        try { File.Delete(Marker); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Hides the taskbar again if explorer showed it. After explorer restarts (its taskbar is a new window), the taskbar is
    // set to auto-hide again, which a new explorer may not carry over.
    public static void Keep()
    {
        if (_previousState is null) return;
        var explorer = TrayHost.ExplorerTray();
        if (explorer != IntPtr.Zero && explorer != _explorer)
        {
            _explorer = explorer;
            SetState(_previousState.Value | AbsAutoHide);
        }
        foreach (var bar in Bars())
            if (IsWindowVisible(bar)) ShowWindow(bar, SwHide);
    }

    private static IntPtr _hook, _explorer;
    private static WinEventProc? _onShow;

    private static void OnShow(IntPtr hook, uint winEvent, IntPtr window, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || window == IntPtr.Zero || _previousState is null) return;
        var name = new System.Text.StringBuilder(64);
        GetClassName(window, name, name.Capacity);
        if (name.ToString() is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd")) return;
        GetWindowThreadProcessId(window, out var pid);
        if (pid == (uint)Environment.ProcessId) return;
        ShowWindow(window, SwHide);
    }

    private static void ShowBars(bool show)
    {
        foreach (var bar in Bars()) ShowWindow(bar, show ? SwShowNa : SwHide);
    }

    private static IEnumerable<IntPtr> Bars()
    {
        var main = TrayHost.ExplorerTray();
        if (main != IntPtr.Zero) yield return main;
        for (var bar = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_SecondaryTrayWnd", null); bar != IntPtr.Zero;
             bar = FindWindowEx(IntPtr.Zero, bar, "Shell_SecondaryTrayWnd", null))
            yield return bar;
    }

    private static int GetState()
    {
        var data = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = TrayHost.ExplorerTray() };
        return (int)TrayHost.AppBarMessage(AbmGetState, ref data);
    }

    private static void SetState(int state)
    {
        var data = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>(), hWnd = TrayHost.ExplorerTray(), lParam = (IntPtr)state };
        TrayHost.AppBarMessage(AbmSetState, ref data);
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
    private delegate void WinEventProc(IntPtr hook, uint winEvent, IntPtr window, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);
}
