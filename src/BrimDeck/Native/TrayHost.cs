using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace BrimDeck.Native;

// The notification area's icons, for the notch taskbar to draw itself.
//
// Apps put their icons in the notification area with Shell_NotifyIcon, which hands each change to the window of class
// Shell_TrayWnd that comes first in the window order, as a WM_COPYDATA message. While the notch taskbar is shown, a window of
// that class of its own (on a thread of its own, so that a busy panel never holds up another app) is kept above explorer's:
// it reads every icon change and passes it on unchanged to explorer's taskbar, so explorer keeps the same icons and takes over
// again the moment this window is gone. Every other message the class receives (app bar requests from SHAppBarMessage among
// them) is passed on to explorer's window and its answer returned. On start, TaskbarCreated is broadcast so that running apps
// add their icons again, which brings them here.
//
// An icon is shown on the bar itself when Windows' settings show it on the taskbar (Control Panel\NotifyIconSettings,
// IsPromoted); the others go behind the chevron, as on Windows' taskbar. A click on an icon is sent to the app the way the
// shell sends it, according to the version of the icon interface the app chose (NIM_SETVERSION).
internal sealed class TrayHost : IDisposable
{
    internal sealed class Icon
    {
        public IntPtr Window { get; init; }
        public uint Id { get; init; }
        public Guid Guid { get; init; }
        public uint CallbackMessage { get; set; }
        public uint Version { get; set; }
        public BitmapSource? Image { get; set; }
        public string Tip { get; set; } = "";
        public bool Hidden { get; set; }
        public bool Promoted { get; set; }
        public string Path { get; set; } = "";
        public int Order { get; init; }
        public string Key => Guid != Guid.Empty ? Guid.ToString() : $"{Window}:{Id}";
    }

    private const string ClassName = "Shell_TrayWnd";
    private const int WmCopyData = 0x004A, WmDestroy = 0x0002, WmClose = 0x0010, WmUser = 0x0400, WmCommand = 0x0111, WmTimer = 0x0113;
    private const int NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4, NifState = 8, NifGuid = 0x20;
    private const uint NisHidden = 1;

    private readonly Dispatcher _ui;
    private readonly Dictionary<string, Icon> _icons = [];
    private readonly Thread _thread;
    private IntPtr _window;
    private WndProc? _proc;
    private int _order;
    private volatile bool _stopping;

    public event Action? Changed;

    public TrayHost(Dispatcher ui)
    {
        _ui = ui;
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "NotchDeck tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait(TimeSpan.FromSeconds(5));
        _current = this;
    }

    // The icons in the order they were added; read on the UI thread.
    public IReadOnlyList<Icon> Icons
    {
        get { lock (_icons) return [.. _icons.Values.Where(i => !i.Hidden && i.Image is not null).OrderBy(i => i.Order)]; }
    }

    // Each icon's place on screen in physical pixels, as the bar last laid it out; icons behind the chevron have none.
    private readonly Dictionary<string, Int32Rect> _rects = [];
    public void SetRects(IEnumerable<(string Key, Int32Rect Rect)> rects)
    {
        lock (_rects) { _rects.Clear(); foreach (var (key, rect) in rects) _rects[key] = rect; }
    }

    // The bar's place on screen in physical pixels, given to apps that ask where the taskbar is.
    public void Place(int x, int y, int width, int height)
    {
        if (_window != IntPtr.Zero) SetWindowPos(_window, new IntPtr(-1), x, y, width, height, 0x10 | 0x200);
    }

    // Runs app bar calls of this app straight to explorer's taskbar: explorer applies an app bar's room to the work area only
    // when the request reaches it from the app itself, not passed on through this window. This window steps behind explorer's
    // for the moment of the call and comes first again after it.
    private static TrayHost? _current;
    public static UIntPtr AppBarMessage(int message, ref WindowsTaskbar.APPBARDATA data)
    {
        var host = _current;
        if (host is null || host._window == IntPtr.Zero) return WindowsTaskbar.SHAppBarMessage(message, ref data);
        SetWindowPos(host._window, new IntPtr(1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x200);
        try { return WindowsTaskbar.SHAppBarMessage(message, ref data); }
        finally { host.Keep(); }
    }

    // Keeps this window ahead of explorer's in the window order: Shell_NotifyIcon and SHAppBarMessage use the first one.
    public void Keep()
    {
        if (_window == IntPtr.Zero) return;
        if (FindWindow(ClassName, null) != _window) SetWindowPos(_window, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x200);
    }

    // Asks running apps to add their icons again, which brings them here while this window is first: at the start, and after
    // explorer restarts (its new taskbar window may have come first and taken them). The time is kept so that the bar does not
    // take its own announcement for a restart of explorer.
    public static DateTime LastAnnounced { get; private set; }
    public void Announce()
    {
        Keep();
        LastAnnounced = DateTime.UtcNow;
        SendNotifyMessage(new IntPtr(0xFFFF), RegisterWindowMessage("TaskbarCreated"), IntPtr.Zero, IntPtr.Zero);
    }

    // Explorer's own taskbar window: the Shell_TrayWnd that is not this one.
    public static IntPtr ExplorerTray()
    {
        var own = (uint)Environment.ProcessId;
        for (var w = FindWindowEx(IntPtr.Zero, IntPtr.Zero, ClassName, null); w != IntPtr.Zero; w = FindWindowEx(IntPtr.Zero, w, ClassName, null))
        {
            GetWindowThreadProcessId(w, out var pid);
            if (pid != own) return w;
        }
        return IntPtr.Zero;
    }

    private void Run(ManualResetEventSlim ready)
    {
        try
        {
            _proc = Proc;
            var wc = new WNDCLASSEX { cbSize = Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc), hInstance = GetModuleHandle(null), lpszClassName = ClassName };
            RegisterClassEx(ref wc);
            // WS_POPUP, never shown; WS_EX_TOPMOST | WS_EX_TOOLWINDOW.
            _window = CreateWindowEx(0x8 | 0x80, ClassName, "", 0x80000000, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            Keep();
        }
        finally { ready.Set(); }
        if (_window == IntPtr.Zero) return;
        // The apps are asked for their icons by the bar (Announce) once its own app bar calls are done: during those this
        // window steps aside, and icons sent then would go to explorer.
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private IntPtr Proc(IntPtr hwnd, int message, IntPtr w, IntPtr l)
    {
        if (message == WmCopyData && !_stopping)
        {
            var data = Marshal.PtrToStructure<COPYDATASTRUCT>(l);
            // Shell_NotifyIconGetRect: where an icon is on screen, which an app asks to place its flyout. Answered from the
            // bar's own layout: message 1 asks for the top-left corner, 2 for the bottom-right, packed into the result.
            if (data.dwData == 3 && data.cbData >= 40)
            {
                int which = Marshal.ReadInt32(data.lpData, 4);
                var owner = new IntPtr((uint)Marshal.ReadInt32(data.lpData, 16));
                uint id = (uint)Marshal.ReadInt32(data.lpData, 20);
                var guidBytes = new byte[16]; Marshal.Copy(data.lpData + 24, guidBytes, 0, 16);
                var guid = new Guid(guidBytes);
                string key = guid != Guid.Empty ? guid.ToString() : $"{owner}:{id}";
                Int32Rect rect;
                lock (_rects) if (!_rects.TryGetValue(key, out rect)) return Forward(hwnd, message, w, l);
                static IntPtr Pack(int low, int high) => (IntPtr)((high << 16) | (low & 0xFFFF));
                return which == 1 ? Pack(rect.X, rect.Y) : Pack(rect.X + rect.Width, rect.Y + rect.Height);
            }
            IntPtr result = Forward(hwnd, message, w, l);
            if (data.dwData == 1 && data.cbData >= 8 + 24) return Notify(data) ? new IntPtr(1) : IntPtr.Zero;
            return result;
        }
        if (message == WmDestroy) { PostQuitMessage(0); return IntPtr.Zero; }
        if (!_stopping && (message >= WmUser || message == WmCommand) && message != WmTimer) return Forward(hwnd, message, w, l);
        return DefWindowProc(hwnd, message, w, l);
    }

    private static IntPtr Forward(IntPtr hwnd, int message, IntPtr w, IntPtr l)
    {
        var explorer = ExplorerTray();
        if (explorer == IntPtr.Zero) return DefWindowProc(hwnd, message, w, l);
        return SendMessageTimeout(explorer, (uint)message, w, l, 0x2, 2000, out var result) == IntPtr.Zero ? IntPtr.Zero : result;
    }

    // One Shell_NotifyIcon call: SHELLTRAYDATA is a signature, the message and the icon's data in its 32-bit layout.
    private bool Notify(COPYDATASTRUCT data)
    {
        int message = Marshal.ReadInt32(data.lpData, 4);
        // The data is read from a full-size copy: an older caller may send a shorter structure.
        int size = Marshal.SizeOf<NOTIFYICONDATA32>();
        var bytes = new byte[size];
        Marshal.Copy(data.lpData + 8, bytes, 0, Math.Min(size, data.cbData - 8));
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        NOTIFYICONDATA32 nid;
        try { nid = Marshal.PtrToStructure<NOTIFYICONDATA32>(pin.AddrOfPinnedObject()); }
        finally { pin.Free(); }
        var window = new IntPtr(nid.hWnd);
        var guid = (nid.uFlags & NifGuid) != 0 ? nid.guidItem : Guid.Empty;
        string key = guid != Guid.Empty ? guid.ToString() : $"{window}:{nid.uID}";
        lock (_icons)
        {
            _icons.TryGetValue(key, out var icon);
            switch (message)
            {
                case NimAdd:
                case NimModify:
                    if (icon is null)
                    {
                        if (message == NimModify) return false;
                        GetWindowThreadProcessId(window, out var pid);
                        icon = new Icon { Window = window, Id = nid.uID, Guid = guid, Order = ++_order, Path = pid == 0 ? "" : AppIdentity.ImagePath((int)pid) };
                        _icons[key] = icon;
                    }
                    if ((nid.uFlags & NifMessage) != 0) icon.CallbackMessage = nid.uCallbackMessage;
                    if ((nid.uFlags & NifIcon) != 0) icon.Image = Image(new IntPtr(nid.hIcon)) ?? icon.Image;
                    // A tip on several lines is shown on one, its lines joined as Windows' taskbar joins them.
                    if ((nid.uFlags & NifTip) != 0) icon.Tip = string.Join(" · ", (nid.szTip ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    if ((nid.uFlags & NifState) != 0 && (nid.dwStateMask & NisHidden) != 0) icon.Hidden = (nid.dwState & NisHidden) != 0;
                    icon.Promoted = Promoted(icon);
                    break;
                case NimDelete:
                    if (icon is null) return false;
                    _icons.Remove(key);
                    break;
                case NimSetVersion:
                    if (icon is null) return false;
                    icon.Version = nid.uVersion;
                    break;
                default:
                    return true;
            }
        }
        _ui.BeginInvoke(() => Changed?.Invoke());
        return true;
    }

    // Reads Windows' choice again (the user may change it in Settings while the bar runs).
    public void RefreshPromoted()
    {
        bool changed = false;
        _settingsRead = default;
        lock (_icons)
            foreach (var icon in _icons.Values)
            {
                bool promoted = Promoted(icon);
                if (promoted != icon.Promoted) { icon.Promoted = promoted; changed = true; }
            }
        if (changed) Changed?.Invoke();
    }

    // Removes icons whose app has ended without removing them, as explorer does when the pointer passes over them.
    public void Prune()
    {
        bool changed = false;
        lock (_icons)
            foreach (var key in _icons.Where(pair => !IsWindow(pair.Value.Window)).Select(pair => pair.Key).ToList())
            { _icons.Remove(key); changed = true; }
        if (changed) Changed?.Invoke();
    }

    // Windows' list of notification icons and whether each shows on the taskbar, read once and kept until the next refresh
    // (RefreshPromoted) or for a few seconds while icons are being added.
    private sealed record Setting(Guid Guid, string Path, uint? Uid, bool Promoted);
    private static List<Setting> _settings = [];
    private static DateTime _settingsRead;
    private static List<Setting> Settings()
    {
        if (DateTime.UtcNow - _settingsRead < TimeSpan.FromSeconds(5)) return _settings;
        var list = new List<Setting>();
        try
        {
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings");
            if (root is not null)
                foreach (var name in root.GetSubKeyNames())
                {
                    using var entry = root.OpenSubKey(name);
                    if (entry is null) continue;
                    list.Add(new Setting(
                        entry.GetValue("IconGuid") is string g && Guid.TryParse(g, out var id) ? id : Guid.Empty,
                        ResolveKnownFolder(entry.GetValue("ExecutablePath") as string ?? ""),
                        entry.GetValue("UID") is int uid ? (uint)uid : null,
                        entry.GetValue("IsPromoted") is int promoted && promoted != 0));
                }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        _settings = list; _settingsRead = DateTime.UtcNow;
        return list;
    }

    private static bool Promoted(Icon icon)
    {
        string file = System.IO.Path.GetFileName(icon.Path);
        foreach (var setting in Settings())
        {
            bool match = icon.Guid != Guid.Empty
                ? setting.Guid == icon.Guid
                : setting.Uid == icon.Id && (string.Equals(setting.Path, icon.Path, StringComparison.OrdinalIgnoreCase)
                    || file.Length > 0 && string.Equals(System.IO.Path.GetFileName(setting.Path), file, StringComparison.OrdinalIgnoreCase));
            if (match) return setting.Promoted;
        }
        return false;
    }

    // "{known folder id}\rest" as Windows writes executable paths there.
    private static string ResolveKnownFolder(string path)
    {
        if (path.Length < 39 || path[0] != '{' || path[37] != '}' || !Guid.TryParse(path[..38], out var folder)) return path;
        if (SHGetKnownFolderPath(folder, 0, IntPtr.Zero, out var pointer) != 0) return path;
        try { return Marshal.PtrToStringUni(pointer) + path[38..]; }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    private static BitmapSource? Image(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return null;
        var copy = CopyIcon(handle);
        if (copy == IntPtr.Zero) return null;
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(copy, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            // An icon that draws nothing (an app's placeholder) takes no place on the bar.
            return TaskbarApps.Blank(image) ? null : image;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException) { return null; }
        finally { DestroyIcon(copy); }
    }

    // A click on an icon, at its centre on screen (physical pixels): the messages the shell sends for it. The app gets the
    // right to come to the front first, as it would from explorer, so that its menu or window can open.
    public static void Click(Icon icon, bool right, bool dbl, int x, int y)
    {
        const uint WmMouseMove = 0x200, WmLDown = 0x201, WmLUp = 0x202, WmLDbl = 0x203, WmRDown = 0x204, WmRUp = 0x205, WmContextMenu = 0x7B, NinSelect = 0x400;
        if (icon.CallbackMessage == 0) return;
        GetWindowThreadProcessId(icon.Window, out var pid);
        AllowSetForegroundWindow(pid);
        void Send(uint mouse)
        {
            IntPtr wParam, lParam;
            if (icon.Version >= 4) { wParam = (IntPtr)((y << 16) | (x & 0xFFFF)); lParam = (IntPtr)(((int)icon.Id << 16) | (int)(mouse & 0xFFFF)); }
            else { wParam = (IntPtr)icon.Id; lParam = (IntPtr)mouse; }
            PostMessage(icon.Window, icon.CallbackMessage, wParam, lParam);
        }
        Send(WmMouseMove);
        if (right)
        {
            Send(WmRDown); Send(WmRUp);
            if (icon.Version >= 3) Send(WmContextMenu);
        }
        else if (dbl) Send(WmLDbl);
        else
        {
            Send(WmLDown); Send(WmLUp);
            if (icon.Version >= 3) Send(NinSelect);
        }
    }

    public static void Hover(Icon icon, int x, int y)
    {
        if (icon.CallbackMessage == 0) return;
        IntPtr wParam = icon.Version >= 4 ? (IntPtr)((y << 16) | (x & 0xFFFF)) : (IntPtr)icon.Id;
        IntPtr lParam = icon.Version >= 4 ? (IntPtr)(((int)icon.Id << 16) | 0x200) : (IntPtr)0x200;
        PostMessage(icon.Window, icon.CallbackMessage, wParam, lParam);
    }

    public void Dispose()
    {
        _stopping = true;
        if (_current == this) _current = null;
        if (_window != IntPtr.Zero) PostMessage(_window, WmClose, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(2));
        _window = IntPtr.Zero;
        // Apps add their icons to explorer's taskbar again (they were passed on all along; this covers any that were not).
        SendNotifyMessage(new IntPtr(0xFFFF), RegisterWindowMessage("TaskbarCreated"), IntPtr.Zero, IntPtr.Zero);
    }

    [StructLayout(LayoutKind.Sequential)] private struct COPYDATASTRUCT { public IntPtr dwData; public int cbData; public IntPtr lpData; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA32
    {
        public uint cbSize, hWnd, uID, uFlags, uCallbackMessage, hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public uint hBalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra; public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public int message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    private delegate IntPtr WndProc(IntPtr hwnd, int message, IntPtr w, IntPtr l);

    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(int ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hwnd, int message, IntPtr w, IntPtr l);
    [DllImport("user32")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32")] private static extern void PostQuitMessage(int code);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string cls, string? name);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string? name);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32")] private static extern bool SendNotifyMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32")] private static extern bool AllowSetForegroundWindow(uint pid);
    [DllImport("user32")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr CopyIcon(IntPtr icon);
    [DllImport("user32")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("shell32")] private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid folder, uint flags, IntPtr token, out IntPtr path);
}
