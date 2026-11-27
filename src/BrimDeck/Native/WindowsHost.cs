using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck.Native;

public sealed class WindowsHost : IDisposable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly Func<IntPtr> _monitor;
    // The foreground window's app, as the detection reads it: the empty pair on the desktop.
    private string _appName = "", _appPath = "";
    // The app the answer resolves for: the window whose context was detected. On a background full screen that is the
    // window behind the foreground one, which is the window the user is looking at, so its own rule has to answer.
    private string _resolvedName = "", _resolvedPath = "";
    public (string Name, string Path) App => (_resolvedName, _resolvedPath);
    // How that background window fills the screen — Maximized or Borderless — so that the app's own rule can answer for
    // the context it is in; Desktop when the context is not a background full screen.
    private ScreenContext _backgroundKind = ScreenContext.Desktop;
    public ScreenContext BackgroundKind => _backgroundKind;
    // The background window's app, kept apart from the foreground one: another app taking the screen behind the
    // foreground window changes which rule speaks, but it is not the foreground app changing.
    private string _backgroundName = "", _backgroundPath = "";
    // The foreground window changes rarely but is polled several times a second, so its process is read once per window.
    private IntPtr _identityWindow;
    private uint _identityPid;
    private string _identityName = "", _identityPath = "";
    // The background window gets a reading of its own, so that reading one window does not throw the other away.
    private IntPtr _backgroundWindow;
    private uint _backgroundPid;
    private string _backgroundIdentityName = "", _backgroundIdentityPath = "";
    public event Action<ScreenContext>? ContextChanged;
    // A panel that took the foreground for the keyboard (PanelKeyboard). While it is the foreground window the user's
    // application has not changed: every panel keeps the context and app it had, so nothing closes or hides because of it.
    public static IntPtr KeyboardPanel { get => s_keyboardPanel; set => s_keyboardPanel = value; }
    private static volatile nint s_keyboardPanel;
    // The app the answer was resolved for changed while the context stayed, carrying that app and the way its window
    // fills the screen, as they were for the last answer. The app rules may now answer differently for the same context,
    // but nothing about the panel's own state needs to change — the panel does not fold away for an app switch, only for
    // a context switch.
    public event Action<(string Name, string Path, ScreenContext Kind)>? AppChanged;
    public ScreenContext Current { get; private set; }
    // monitor gives the monitor whose foreground window decides the context. The context is reported with the app it was
    // detected for, and a change of either is a change: two apps can read as the same context with different app rules.
    // backgroundWindows says whether a full-screen window behind the foreground one counts; off, only the foreground is read.
    // alwaysOnTop says whether the panel is a topmost overlay; off, it is an ordinary window (see WatchDesktop).
    // occupiedArea gives the place a window must overlap for the Occupied context; null while that rule is not in use.
    public WindowsHost(Func<IntPtr> monitor, Func<IntPtr> window, Func<Rect?> island, Func<bool>? forceTopmost = null,
        Func<bool>? backgroundWindows = null, Func<bool>? alwaysOnTop = null, Func<Rect?>? occupiedArea = null,
        Func<bool>? interactingWithCapturePanel = null)
    {
        _monitor = monitor; _window = window; _island = island; _forceTopmost = forceTopmost; _backgroundWindows = backgroundWindows;
        _alwaysOnTop = alwaysOnTop; _occupiedArea = occupiedArea;
        _interactingWithCapturePanel = interactingWithCapturePanel;
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
        DisplayPower.Changed += DisplayChanged;
        if (DisplayPower.Off) _timer.Stop(); // created while the display is already off: it rests until the display comes on
        _desktopSettle.Tick += (_, _) => { _desktopSettle.Stop(); RaiseOverDesktop(_window()); };
        _lowerAgain.Tick += (_, _) => { _lowerAgain.Stop(); if (!_overDesktop) Lower(_window()); };
        _orderEvent = OnOrderEvent;
        _hooks = [Hook(0x0003), Hook(0x8002), Hook(0x8004)]; // EVENT_SYSTEM_FOREGROUND, EVENT_OBJECT_SHOW, EVENT_OBJECT_REORDER
    }
    // Polling alone leaves the panel covered for up to a poll, longer while this thread is busy, each time another window
    // raises itself. A z-order change among top-level windows is reported as a reorder of the desktop window's children,
    // and a window coming up as a show or a foreground event, so each of these asks for a check of the order at once; the
    // poll stays for whatever the events miss. The hooks are out of context and skip this process: the events arrive as
    // messages on this thread, and a burst of them runs one check.
    private readonly WinEventProc _orderEvent;
    private readonly IntPtr[] _hooks;
    private bool _orderCheckPending;
    private static readonly IntPtr DesktopWindow = GetDesktopWindow();
    private IntPtr Hook(uint winEvent) => SetWinEventHook(winEvent, winEvent, IntPtr.Zero, _orderEvent, 0, 0, 0x0002); // WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS
    private void OnOrderEvent(IntPtr hook, uint winEvent, IntPtr window, int idObject, int idChild, uint thread, uint time)
    {
        // Reorders of the desktop's children only, which are the top-level windows; other events for windows only, not
        // for carets or cursors.
        if (winEvent == 0x8004 ? window != DesktopWindow : idObject != 0 || idChild != 0) return;
        // A window coming to the front may be a program just started: the players' shared process list is taken anew.
        if (winEvent == 0x0003) { ProcessSnapshot.Expire(); _foregroundPending = true; }
        if (_orderCheckPending) return;
        _orderCheckPending = true;
        _timer.Dispatcher.BeginInvoke(() =>
        {
            _orderCheckPending = false; WatchOrder(_window());
            if (_foregroundPending) { _foregroundPending = false; ForegroundSwitched?.Invoke(); }
        });
    }
    private bool _foregroundPending;
    // After every check of the panel's order, and when another window has taken the foreground (TaskbarMirror).
    public event Action? OrderChecked;
    public event Action? ForegroundSwitched;
    // Checks the panel's order at once, without raising OrderChecked.
    public void CheckOrder() => WatchOrderOnce(_window());
    private readonly Func<IntPtr> _window;
    private readonly Func<bool>? _forceTopmost;
    // Whether the mirror can be shown; where it cannot, ForceTopmost raises the panel again whenever it is covered.
    public Func<bool>? CanMirror { get; set; }
    // While the panel has a pop-up open it is raised instead, with its pop-ups: under the mirror a menu's items did not light up
    // or take clicks, for WPF finds the item under the pointer by asking Windows which window is there, and the answer was the
    // mirror. Raised, every pop-up gets the mouse as usual; once none is open, the mirror takes over again.
    public bool MirrorsTopmost => _forceTopmost?.Invoke() == true && CanMirror?.Invoke() != false && !PopupOpen(_window());
    private readonly Func<bool>? _backgroundWindows;
    private readonly Func<bool>? _alwaysOnTop;
    private readonly Func<Rect?>? _occupiedArea;
    private readonly Func<bool>? _interactingWithCapturePanel;
    private (IntPtr Window, uint Pid) _previousForeground;
    // The strip the island actually draws in, in screen physical pixels, as of the last layout; null before the first.
    private readonly Func<Rect?> _island;
    private string _raisedName = "", _raisedPath = "";
    private ScreenContext _raisedKind = ScreenContext.Desktop;
    // With the display off nothing can be seen or covered, so the poll rests; when it comes on again one check runs at once.
    private void DisplayChanged()
    {
        if (DisplayPower.Off) { _timer.Stop(); return; }
        if (_timer.IsEnabled) return;
        _timer.Start();
        Poll();
    }
    private void Poll()
    {
        var taken = _taken;
        var context = DetectNow();
        _taken = null;
        var change = ScreenPolicy.WhatChanged(context, _resolvedName, _resolvedPath, Current, _raisedName, _raisedPath, taken);
        if (change == ScreenPolicy.ForegroundChange.None) { WatchOrder(_window()); return; }
        var previous = (_raisedName, _raisedPath, _raisedKind);
        Current = context; _raisedName = _resolvedName; _raisedPath = _resolvedPath; _raisedKind = _backgroundKind;
        if (change == ScreenPolicy.ForegroundChange.Context) ContextChanged?.Invoke(context);
        else AppChanged?.Invoke(previous);
        WatchOrder(_window());
    }

    // The panel is a topmost overlay: nothing belongs over it but another topmost window, and nothing ordinary may
    // cover it. A show-desktop sweep, or an app that moves itself about in the z-order, can leave the panel beneath
    // ordinary windows — and then no window rule can be seen to act, for the panel is simply covered. The watch looks
    // every poll, and distinguishes what it finds:
    //
    //  - the topmost flag lost, or an ordinary window above the panel: a real anomaly, and the panel is put back at
    //    once, since no ordinary window has any business over a topmost overlay;
    //  - another topmost window covering the island: often deliberate, a pinned video, a screenshot mask, another
    //    overlay. Leave it above the panel unless the user enabled ForceTopmost. The taskbar is always recovered from.
    //    A menu open over the island is always left alone, and so is an app that keeps raising itself (see Yield).
    //    With ForceTopmost the panel is not raised: the covered part is shown above the other window by the mirror
    //    (TopmostCover), so the two do not trade places and the other window keeps its order and focus. Only where the mirror
    //    cannot be shown is the panel raised again; that keeps keyboard focus unchanged and runs only when an overlapping
    //    window is found.
    //
    // A panel the user made an ordinary window (DeckSettings.AlwaysOnTop off) is watched only for show desktop (WatchDesktop).
    private void WatchOrder(IntPtr window) { WatchOrderOnce(window); OrderChecked?.Invoke(); }
    private void WatchOrderOnce(IntPtr window)
    {
        if (window == IntPtr.Zero || !IsWindowVisible(window) || IsIconic(window)) return;
        if (_alwaysOnTop?.Invoke() == false) { WatchDesktop(window); return; }
        _overDesktop = _open = false; _desktopSettle.Stop(); _lowerAgain.Stop();
        var island = _island();
        string? cause = null;
        // The window the cause names, if any; its process is looked up only for the log.
        var culprit = IntPtr.Zero;
        bool recover = false, mirrored = false;
        if ((GetWindowLongPtr(window, -20).ToInt64() & 0x8) == 0) { cause = "topmost flag lost"; recover = true; }
        else
        {
            // The windows above the panel in z-order, nearest first: the first one that is shown, not cloaked and not
            // this app's own decides.
            int walked = 0;
            for (var above = GetWindow(window, 3); above != IntPtr.Zero && walked < 32; above = GetWindow(above, 3), walked++)
            {
                if (!IsWindowVisible(above) || IsIconic(above)) continue;
                if (DwmGetWindowAttribute(above, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
                if (IsPenCanvas(above)) continue;
                GetWindowThreadProcessId(above, out var pid);
                if (pid == Environment.ProcessId) continue;
                bool over = (GetWindowLongPtr(above, -20).ToInt64() & 0x8) != 0;
                if (!over) { cause = "under"; culprit = above; recover = true; break; }
                if (island is { } strip && Covers(above, strip))
                {
                    // The taskbar puts itself on top whenever it is used, and would then hide a capsule moved down over it
                    // until the next use of the panel. Other topmost windows require the explicit setting.
                    if (IsTaskbar(above)) { cause = "covered by topmost taskbar"; recover = true; }
                    else if (IsMenu(above)) { cause = "covered by a menu of"; culprit = above; }
                    else
                    {
                        cause = "covered by topmost"; culprit = above;
                        mirrored = MirrorsTopmost;
                        recover = !mirrored && _forceTopmost?.Invoke() == true;
                        if (recover && Yield()) { cause = "repeatedly covered by topmost"; recover = false; }
                    }
                    break;
                }
            }
        }
        if (cause is null) return;
        if (recover) RaiseWithOwn(window);
        // The same note, by cause, process and outcome, is logged at most every ten seconds. An app can cover the panel
        // with a new window every moment, or uncover it for a moment between two, so neither the window nor a break in
        // the obstruction makes a note new.
        if (culprit != _namedWindow) { _namedWindow = culprit; _namedProcess = culprit == IntPtr.Zero ? "" : ProcessName(culprit); }
        var note = "panel " + (_namedProcess.Length == 0 ? cause : cause + " " + _namedProcess) + (recover ? "; topmost restored" : mirrored ? "; mirrored" : "; left as is");
        var now = Environment.TickCount64;
        if (_orderNotes.TryGetValue(note, out var at) && now - at < 10000) return;
        if (_orderNotes.Count >= 32) foreach (var old in _orderNotes.Where(n => now - n.Value >= 10000).Select(n => n.Key).ToList()) _orderNotes.Remove(old);
        _orderNotes[note] = now;
        NoteOrder($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {note}");
    }
    // Puts the panel on top of the topmost windows, and its own windows that were above it (its menus, tooltips and detail
    // windows) back above it, in the order they had: raised alone, the panel would cover an open menu of its own.
    private static void RaiseWithOwn(IntPtr window)
    {
        var own = new List<IntPtr>();
        for (var above = GetWindow(window, 3); above != IntPtr.Zero && own.Count < 32; above = GetWindow(above, 3))
        {
            if (!IsWindowVisible(above) || (GetWindowLongPtr(above, -20).ToInt64() & 0x8) == 0) continue;
            GetWindowThreadProcessId(above, out var pid);
            if (pid == Environment.ProcessId) own.Add(above);
        }
        SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // HWND_TOPMOST; SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
        foreach (var above in own) SetWindowPos(above, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
    }
    // The part of an area, in screen physical pixels, that other apps' topmost windows above the panel cover where they reach the
    // island, as one rectangle around every covered part; null when none does or ForceTopmost is off. Menus over the island are
    // left above it, as WatchOrder leaves them; the taskbar is not counted, for WatchOrder raises the panel over it.
    public Rect? TopmostCover(Rect island, Rect area)
    {
        var window = _window();
        if (!MirrorsTopmost || window == IntPtr.Zero || !(island.Width > 0) || !(island.Height > 0)) return null;
        Rect? cover = null;
        int walked = 0;
        for (var above = GetWindow(window, 3); above != IntPtr.Zero && walked < 64; above = GetWindow(above, 3), walked++)
        {
            if (!IsWindowVisible(above) || IsIconic(above)) continue;
            if ((GetWindowLongPtr(above, -20).ToInt64() & 0x8) == 0) continue;
            if (DwmGetWindowAttribute(above, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            if (IsPenCanvas(above)) continue;
            GetWindowThreadProcessId(above, out var pid);
            if (pid == Environment.ProcessId || !GetWindowRect(above, out var r)) continue;
            var reach = Rect.Intersect(island, r.ToRect());
            if (reach.IsEmpty || !(reach.Width >= 1) || !(reach.Height >= 1) || IsTaskbar(above) || IsMenu(above)) continue;
            var part = Rect.Intersect(area, r.ToRect());
            if (part.IsEmpty) continue;
            cover = cover is { } so ? Rect.Union(so, part) : part;
        }
        return cover;
    }
    // An ordinary panel. Show desktop puts the desktop above every ordinary window, the panel among them; a click on the
    // desktop leaves it beneath them. Once the desktop has stayed in front for a moment, the panel is made topmost over
    // it: a change of order sooner ends show desktop and brings every window back. When another window takes the
    // foreground, the panel stops being topmost and goes beneath every ordinary window — the windows coming back would
    // otherwise be put below it — and once more when they have all come back.
    private bool _overDesktop;
    private readonly DispatcherTimer _desktopSettle = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _lowerAgain = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private void WatchDesktop(IntPtr window)
    {
        // An open panel is left as Front put it.
        if (_open) { _desktopSettle.Stop(); return; }
        bool desktop = IsDesktop(GetForegroundWindow());
        if (_overDesktop)
        {
            if (desktop) return;
            _overDesktop = false;
            SetWindowPos(window, new IntPtr(-2), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // HWND_NOTOPMOST
            Lower(window);
            _lowerAgain.Stop(); _lowerAgain.Start();
            return;
        }
        if (desktop && DesktopInFront()) { if (!_desktopSettle.IsEnabled) _desktopSettle.Start(); }
        else _desktopSettle.Stop();
    }
    private void RaiseOverDesktop(IntPtr window)
    {
        if (_overDesktop || _open || _alwaysOnTop?.Invoke() != false || window == IntPtr.Zero || !IsWindowVisible(window)) return;
        if (!IsDesktop(GetForegroundWindow()) || !DesktopInFront()) return;
        _overDesktop = SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
    }
    // An open ordinary panel is topmost, so that it opens in front of the window in use: put on top as an ordinary window,
    // it was seen to stay beneath the foreground window of another app. A closed one goes back beneath the window in use,
    // which a click there would not do, for clicking the active window does not bring it forward; over a shown desktop it
    // stays topmost, as WatchDesktop would have put it. Also called closed when the panel becomes ordinary.
    private bool _open;
    public bool Open => _open;
    public void Front(bool open)
    {
        var window = _window();
        if (_alwaysOnTop?.Invoke() != false || window == IntPtr.Zero) return;
        if (open)
        {
            if (_open) return;
            _open = true; _desktopSettle.Stop();
            SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            return;
        }
        _open = false;
        var foreground = GetForegroundWindow();
        _overDesktop = IsDesktop(foreground) && DesktopInFront();
        if (_overDesktop) return;
        SetWindowPos(window, new IntPtr(-2), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
        // Only beneath another app's ordinary window: not the desktop, the taskbar or BrimDeck's own settings.
        if (foreground == IntPtr.Zero || !IsWindowVisible(foreground) || IsIconic(foreground) || IsShell(foreground)) return;
        if ((GetWindowLongPtr(foreground, -20).ToInt64() & 0x8) != 0) return;
        GetWindowThreadProcessId(foreground, out var pid);
        if (pid != Environment.ProcessId) SetWindowPos(window, foreground, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
    }
    private static bool IsDesktop(IntPtr window) => window != IntPtr.Zero && ClassName(window, stackalloc char[32]) is "Progman" or "WorkerW";
    // Whether the desktop is in front of every ordinary window, as show desktop puts it: the first shown window that is
    // neither topmost nor this app's own, nor empty, is the desktop's.
    private static bool DesktopInFront()
    {
        for (var window = GetTopWindow(IntPtr.Zero); window != IntPtr.Zero; window = GetWindow(window, 2)) // GW_HWNDNEXT
        {
            if (!IsWindowVisible(window) || IsIconic(window) || (GetWindowLongPtr(window, -20).ToInt64() & 0x8) != 0) continue;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            GetWindowThreadProcessId(window, out var pid);
            if (pid == Environment.ProcessId) continue;
            if (IsDesktop(window)) return true;
            if (!GetWindowRect(window, out var r) || r.Right <= r.Left || r.Bottom <= r.Top) continue;
            return false;
        }
        return false;
    }
    // Directly beneath the lowest shown window of another app, which leaves the panel just above the desktop.
    private static void Lower(IntPtr window)
    {
        if (window == IntPtr.Zero) return;
        for (var above = GetWindow(FindWindow("Progman", null), 3); above != IntPtr.Zero; above = GetWindow(above, 3))
        {
            if (!IsWindowVisible(above) || IsIconic(above) || IsShell(above)) continue;
            if (DwmGetWindowAttribute(above, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            GetWindowThreadProcessId(above, out var pid);
            if (pid == Environment.ProcessId) continue;
            SetWindowPos(window, above, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            return;
        }
    }
    // When each note of the order watch was last logged; the window last named and its process, which is looked up only
    // when the window changes.
    private readonly Dictionary<string, long> _orderNotes = [];
    private IntPtr _namedWindow;
    private string _namedProcess = "";
    // An app that raises itself whenever it is covered would trade places with the panel without end, the two flickering
    // in turn. Past ten recoveries from topmost windows within two seconds, the panel leaves them above it for five.
    private long _raisesFrom, _yieldUntil;
    private int _raises;
    private bool Yield()
    {
        var now = Environment.TickCount64;
        if (now < _yieldUntil) return true;
        if (now - _raisesFrom > 2000) { _raisesFrom = now; _raises = 0; }
        if (++_raises <= 10) return false;
        _yieldUntil = now + 5000;
        return true;
    }
    // A menu open over the island: the user is at work in that app, and the panel stays beneath it. Besides the system's
    // own menus, a narrow window owned by a shown one, such as a dropdown under a menu bar. A bar across the screen is
    // not a menu even when owned, and neither is a window whose owner is hidden, which is only how some frameworks keep a
    // window off the taskbar.
    private static bool IsMenu(IntPtr window)
    {
        if (ClassName(window, stackalloc char[32]) is "#32768") return true;
        var owner = GetWindow(window, 4); // GW_OWNER
        if (owner == IntPtr.Zero || !IsWindowVisible(owner) || !GetWindowRect(window, out var r)) return false;
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfo(MonitorFromWindow(window, 2), ref info) && r.Right - r.Left < (info.Monitor.Right - info.Monitor.Left) / 2;
    }
    // Whether the window above reaches into the island's drawn area, given in screen physical pixels.
    private static bool Covers(IntPtr above, Rect island)
    {
        if (!(island.Width > 0) || !GetWindowRect(above, out var r)) return false;
        return r.Left < island.Right && r.Right > island.Left && r.Top < island.Bottom && r.Bottom > island.Top;
    }
    private static bool IsTaskbar(IntPtr window) => ClassName(window, stackalloc char[32]) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    // The pen input's writing surface (TabTip): a topmost window across the whole screen that lets the mouse through and draws
    // only while a pen writes. It covers nothing; counted as a cover, it put the mirror over the panel and its menus all the time.
    // Its class name goes on with a GUID ("ShellHandwritingCanvas {18E91349-…}"), cut short by the buffer.
    private static bool IsPenCanvas(IntPtr window) => ClassName(window, stackalloc char[32]).StartsWith("ShellHandwritingCanvas");
    // Whether the panel has a pop-up open: a menu, a tooltip or a detail window — any shown topmost window of this app's that the
    // panel owns or that reaches over the panel's window. Found by window, so a pop-up added later needs nothing of its own.
    private static bool PopupOpen(IntPtr panel)
    {
        if (panel == IntPtr.Zero || !GetWindowRect(panel, out var p)) return false;
        foreach (PresentationSource source in PresentationSource.CurrentSources)
        {
            if (source is not HwndSource { IsDisposed: false } hwnd || hwnd.Handle == panel) continue;
            var window = hwnd.Handle;
            if (!IsWindowVisible(window) || IsIconic(window) || (GetWindowLongPtr(window, -20).ToInt64() & 0x8) == 0) continue;
            if (GetWindow(window, 4) == panel) return true; // GW_OWNER
            if (GetWindowRect(window, out var r) && r.Left < p.Right && r.Right > p.Left && r.Top < p.Bottom && r.Bottom > p.Top) return true;
        }
        return false;
    }
    // The desktop and the taskbars.
    private static bool IsShell(IntPtr window) => ClassName(window, stackalloc char[32]) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    // The window's class name, read into the caller's buffer: the windows are polled several times a second.
    private static ReadOnlySpan<char> ClassName(IntPtr window, Span<char> buffer) =>
        buffer[..Math.Max(0, GetClassName(window, ref Unsafe.As<char, ushort>(ref MemoryMarshal.GetReference(buffer)), buffer.Length))];
    private static string ProcessName(IntPtr window)
    {
        GetWindowThreadProcessId(window, out var pid);
        return AppIdentity.NameAndPath((int)pid).Name is { Length: > 0 } name ? name : "pid " + pid;
    }
    // Notes of buried panels, in the data folder. The current file is kept and a full one moved aside, so earlier
    // notes survive a rotation: zorder.log, then zorder.1.log, zorder.2.log, up to three.
    private const long OrderLogLimit = 262144;
    private const int OrderLogKept = 3;
    private static void NoteOrder(string line)
    {
        try
        {
            var file = Path.Combine(Brand.DataFolder, "zorder.log");
            var folder = Path.GetDirectoryName(file);
            if (folder is { Length: > 0 }) Directory.CreateDirectory(folder);
            if (File.Exists(file) && new FileInfo(file).Length >= OrderLogLimit)
                for (int i = OrderLogKept - 1; i >= 1; i--)
                {
                    var from = $"{file}.{i}";
                    if (File.Exists(from)) File.Move(from, $"{file}.{i + 1}", true);
                }
            if (File.Exists(file) && new FileInfo(file).Length >= OrderLogLimit) File.Move(file, file + ".1", true);
            File.AppendAllText(file, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    // The context right now, without raising ContextChanged; a caller applies it itself, for instance at startup.
    public ScreenContext DetectNow()
    {
        var context = Detect(_monitor());
        // A background full screen is answered for by the window behind the foreground one; every other context by the
        // foreground app the detection has just read.
        (_resolvedName, _resolvedPath) = context == ScreenContext.BackgroundFullscreen
            ? (_backgroundName, _backgroundPath) : (_appName, _appPath);
        _taken = context;
        return context;
    }
    // The context last handed out by DetectNow outside a poll, which the panel then goes by; the next poll compares with it
    // (ScreenPolicy.WhatChanged) and clears it.
    private ScreenContext? _taken;
    public static IntPtr PrimaryMonitor() => MonitorFromPoint(new POINT(), 1);
    public static (Rect Bounds, Rect Work, double Scale) PrimaryScreen() => Screen(PrimaryMonitor());
    // Null when the handle no longer names a connected monitor.
    public static (Rect Bounds, Rect Work, double Scale)? MonitorScreen(IntPtr monitor)
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        return monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) ? Screen(monitor) : null;
    }
    // Moves the window without resizing it, in one step and in device pixels.
    public static void MoveTo(Window window, int x, int y)
        => SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, x, y, 0, 0, 0x0001 | 0x0004 | 0x0010); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
    // Raises a visible panel once, preserving focus and display/hide rules; an ordinary panel (topmost false) stays ordinary,
    // in front of the other ordinary windows, the window in use included.
    public static void RaiseOnce(Window window, bool topmost = true)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || !IsWindowVisible(handle) || IsIconic(handle)) return;
        SetWindowPos(handle, new IntPtr(topmost ? -1 : 0), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
    }
    // Whether the window under a point, in screen physical pixels, belongs to this app.
    public static bool OwnWindowAt(Point point)
    {
        var hit = WindowFromPoint(new POINT { X = (int)point.X, Y = (int)point.Y });
        if (hit == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hit, out var pid);
        return pid == Environment.ProcessId;
    }
    // Whether another window is over the panel at a point in device pixels: the window the pointer reaches there belongs to
    // another app and lies above the panel. The panel's transparent parts, and windows that let the mouse through, are
    // passed over as the pointer passes them.
    public static bool CoveredAt(Window window, Point point)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var hit = WindowFromPoint(new POINT { X = (int)point.X, Y = (int)point.Y });
        if (handle == IntPtr.Zero || hit == IntPtr.Zero) return false;
        hit = GetAncestor(hit, 2); // GA_ROOT
        if (hit == handle) return false;
        GetWindowThreadProcessId(hit, out var pid);
        if (pid == Environment.ProcessId) return false;
        for (var above = GetWindow(handle, 3); above != IntPtr.Zero; above = GetWindow(above, 3))
            if (above == hit) return true;
        return false;
    }
    // Puts a window directly beneath another, without moving, sizing or activating it.
    public static void PlaceBelow(IntPtr window, IntPtr above)
        => SetWindowPos(window, above, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
    // The monitor under the mouse pointer, where a window opened with CenterScreen appears.
    public static (Rect Bounds, Rect Work, double Scale) CursorScreen()
    { GetCursorPos(out var point); return Screen(MonitorFromPoint(point, 2)); }
    // The work area of the monitor nearest to a point given in device pixels.
    public static Rect WorkAreaAt(Point point) => Screen(MonitorFromPoint(new POINT { X = (int)point.X, Y = (int)point.Y }, 2)).Work;
    // The monitor that holds most of the window; the handle tells whether the window has moved to another monitor.
    public static (IntPtr Monitor, Rect Bounds, Rect Work, double Scale) WindowScreen(Window window)
    {
        var monitor = MonitorFromWindow(new WindowInteropHelper(window).Handle, 2);
        var (bounds, work, scale) = Screen(monitor);
        return (monitor, bounds, work, scale);
    }
    private static (Rect Bounds, Rect Work, double Scale) Screen(IntPtr monitor)
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        GetDpiForMonitor(monitor, 0, out var dpi, out _);
        return (info.Monitor.ToRect(), info.Work.ToRect(), dpi > 0 ? dpi / 96.0 : 1);
    }
    public static Point Cursor()
    { GetCursorPos(out var point); return new Point(point.X, point.Y); }
    // Clicking a capturable overlay can leave Windows with no foreground window, or with the overlay itself
    // in front. While the pointer is on that open panel, keep evaluating the window the user was working in.
    internal IntPtr ForegroundForRules(IntPtr foreground)
    {
        if (foreground != IntPtr.Zero && foreground != _window())
        {
            GetWindowThreadProcessId(foreground, out var pid);
            _previousForeground = (foreground, pid);
            return foreground;
        }
        var (previous, previousPid) = _previousForeground;
        if (previousPid != 0 && _interactingWithCapturePanel?.Invoke() == true && IsWindowVisible(previous) && !IsIconic(previous))
        {
            GetWindowThreadProcessId(previous, out var pid);
            if (pid == previousPid && (DwmGetWindowAttribute(previous, 14, out int cloaked, sizeof(int)) != 0 || cloaked == 0))
                return previous;
        }
        _previousForeground = default;
        return foreground;
    }

    // Only a foreground window on the given monitor counts; each panel follows the windows on its own monitor.
    private ScreenContext Detect(IntPtr monitor)
    {
        var foreground = GetForegroundWindow();
        // The panel holding the keyboard is in front: nothing has changed, and the background app read last time is kept.
        if (foreground != IntPtr.Zero && foreground == KeyboardPanel && IsWindowVisible(foreground) && !IsIconic(foreground)) return Current;
        foreground = ForegroundForRules(foreground);
        _backgroundName = ""; _backgroundPath = ""; _backgroundKind = ScreenContext.Desktop;
        // Nothing but the desktop: a full-screen window elsewhere on this monitor still owns the screen, so the answer is
        // BackgroundFullscreen rather than Desktop, and a window behind that overlaps the panel's place makes it Occupied.
        // Looked up once, only where it can matter, and only while the settings ask for windows behind the foreground one to count.
        ScreenContext? background = null;
        var area = _occupiedArea?.Invoke();
        ScreenContext Desktop()
        {
            if (background is null)
            {
                bool behind = _backgroundWindows?.Invoke() != false;
                var filled = behind ? BackgroundFilled(monitor, foreground) : IntPtr.Zero;
                background = filled != IntPtr.Zero ? ScreenContext.BackgroundFullscreen
                    : behind && area is { } place && AnyOccupies(place) ? ScreenContext.Occupied : ScreenContext.Desktop;
                if (filled != IntPtr.Zero)
                {
                    // The rules answer for the app that fills the screen, so its identity and the way it fills the screen
                    // travel with the answer: an app that asked to keep the panel's style is then left alone here too.
                    GetWindowThreadProcessId(filled, out var filledPid);
                    DescribeBackground(filled, filledPid, out _backgroundName, out _backgroundPath);
                    _backgroundKind = KindOf(filled, monitor);
                }
            }
            return background.Value;
        }
        if (foreground == IntPtr.Zero || !IsWindowVisible(foreground) || IsIconic(foreground)) { _appName = ""; _appPath = ""; return Desktop(); }
        GetWindowThreadProcessId(foreground, out var pid);
        if (pid == Environment.ProcessId) { _appName = ""; _appPath = ""; return Desktop(); }
        if (MonitorFromWindow(foreground, 2) != monitor) { _appName = ""; _appPath = ""; return Desktop(); }
        if (IsShell(foreground)) { _appName = ""; _appPath = ""; return Desktop(); }
        // The window's app travels with its context, so the app rules can answer for it; the read is cached per window.
        Describe(foreground, pid, out _appName, out _appPath);
        if (SHQueryUserNotificationState(out var state) == 0 && state == 3) return ScreenContext.Exclusive;
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        GetMonitorInfo(monitor, ref info);
        if (DwmGetWindowAttribute(foreground, 9, out RECT rect, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(foreground, out rect);
        var style = GetWindowLongPtr(foreground, -16).ToInt64();
        bool caption = (style & 0x00C00000) != 0;
        bool covers = rect.Left <= info.Monitor.Left + 2 && rect.Top <= info.Monitor.Top + 2 && rect.Right >= info.Monitor.Right - 2 && rect.Bottom >= info.Monitor.Bottom - 2;
        var context = ScreenPolicy.Classify(false, covers, caption, IsZoomed(foreground));
        if (context != ScreenContext.Desktop) return context;
        return area is { } own && Occupies(foreground, own) ? ScreenContext.Occupied : Desktop();
    }
    // Whether a window overlaps the place of the collapsed panel (in screen physical pixels). Windows that let the mouse
    // through and tool windows are passed over: overlays and floating palettes are not where the user works.
    private static bool Occupies(IntPtr window, Rect area)
    {
        if ((GetWindowLongPtr(window, -20).ToInt64() & 0xA0) != 0) return false; // WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW
        if (DwmGetWindowAttribute(window, 9, out RECT r, Marshal.SizeOf<RECT>()) != 0 && !GetWindowRect(window, out r)) return false;
        return r.Right > r.Left && r.Bottom > r.Top
            && r.Left < area.Right && r.Right > area.Left && r.Top < area.Bottom && r.Bottom > area.Top;
    }
    // Whether any shown window of another app, in front or behind, overlaps that place. The desktop, the taskbars, minimised
    // windows and the ones the window manager keeps cloaked are passed over.
    private static bool AnyOccupies(Rect area)
    {
        for (var window = GetTopWindow(IntPtr.Zero); window != IntPtr.Zero; window = GetWindow(window, 2)) // GW_HWNDNEXT
        {
            if (!IsWindowVisible(window) || IsIconic(window) || !Occupies(window, area)) continue;
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            GetWindowThreadProcessId(window, out var pid);
            if (pid == Environment.ProcessId || IsShell(window)) continue;
            return true;
        }
        return false;
    }
    // A window on this monitor that fills the screen — maximised, or full screen without a frame (browser F11, a
    // borderless game). It counts even while another app holds the foreground: the island is a topmost strip, so the
    // filled window is partly hidden behind it, which is what the user opened it for. Excluded: the desktop shell, tool
    // windows, our own windows, minimised windows and the ones the window manager keeps cloaked (the windows of other
    // virtual desktops are still "visible" to the API).
    private static IntPtr BackgroundFilled(IntPtr monitor, IntPtr foreground)
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
        var found = IntPtr.Zero;
        EnumWindows((window, _) =>
        {
            if (window == foreground) return true;
            if (!IsWindowVisible(window) || IsIconic(window)) return true;
            if ((GetWindowLongPtr(window, -20).ToInt64() & 0x00000080) != 0) return true;              // WS_EX_TOOLWINDOW
            if (MonitorFromWindow(window, 2) != monitor) return true;
            // A maximised window counts here too. The island is a topmost strip at the top of the screen, so a window that
            // fills the screen is partly hidden behind it even when that window is not in front — the case reported for a
            // browser left maximised behind another app. Only the window the user is actually working in is excluded, by
            // being the foreground window itself.
            //
            // A maximised window fills the work area, not the monitor: with a taskbar on screen its rectangle stops above
            // the taskbar, so testing it against the monitor rectangle would never match. IsZoomed answers it directly.
            if (DwmGetWindowAttribute(window, 9, out RECT rect, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(window, out rect);
            var coversMonitor = rect.Left <= info.Monitor.Left + 2 && rect.Top <= info.Monitor.Top + 2
                             && rect.Right >= info.Monitor.Right - 2 && rect.Bottom >= info.Monitor.Bottom - 2;
            var caption = (GetWindowLongPtr(window, -16).ToInt64() & 0x00C00000) != 0;
            // Maximised, or frameless across the whole monitor (browser F11, a borderless game, a full-screen video).
            if (!IsZoomed(window) && !(coversMonitor && !caption)) return true;
            // Asked only of a window that fills the screen, which few do.
            if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            GetWindowThreadProcessId(window, out var pid);
            if (pid == Environment.ProcessId || IsShell(window)) return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }
    // The way a background window fills the screen, in the same terms the foreground context is read in, so that the
    // app's own rule can answer for it: a frameless window across the whole monitor is Borderless, a maximised one is
    // Maximized. The two tests that accept the window above are the ones deciding here, so an accepted window never
    // reads as Desktop.
    private static ScreenContext KindOf(IntPtr window, IntPtr monitor)
    {
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info)) return ScreenContext.Desktop;
        if (DwmGetWindowAttribute(window, 9, out RECT rect, Marshal.SizeOf<RECT>()) != 0) GetWindowRect(window, out rect);
        var coversMonitor = rect.Left <= info.Monitor.Left + 2 && rect.Top <= info.Monitor.Top + 2
                         && rect.Right >= info.Monitor.Right - 2 && rect.Bottom >= info.Monitor.Bottom - 2;
        var caption = (GetWindowLongPtr(window, -16).ToInt64() & 0x00C00000) != 0;
        return ScreenPolicy.Classify(false, coversMonitor, caption, IsZoomed(window));
    }
    // A window's process name and executable, read once per window. Both reads can fail when the process exited, runs as
    // administrator or has another bitness; the name alone still matches a saved exception. The foreground window and the
    // one that fills the screen are both read every poll, so each keeps a reading of its own.
    private void Describe(IntPtr window, uint pid, out string processName, out string imagePath)
        => Describe(ref _identityWindow, ref _identityPid, ref _identityName, ref _identityPath, window, pid, out processName, out imagePath);
    private void DescribeBackground(IntPtr window, uint pid, out string processName, out string imagePath)
        => Describe(ref _backgroundWindow, ref _backgroundPid, ref _backgroundIdentityName, ref _backgroundIdentityPath, window, pid, out processName, out imagePath);
    private static void Describe(ref IntPtr cachedWindow, ref uint cachedPid, ref string cachedName, ref string cachedPath,
        IntPtr window, uint pid, out string processName, out string imagePath)
    {
        if (window != cachedWindow || pid != cachedPid)
        {
            cachedWindow = window; cachedPid = pid;
            (cachedName, cachedPath) = AppIdentity.NameAndPath((int)pid);
        }
        processName = cachedName; imagePath = cachedPath;
    }
    public static void ConfigureOverlay(Window window, bool capturable)
    {
        var handle = new WindowInteropHelper(window).Handle;
        // Mouse activation is rejected without swallowing the click, which keeps focus where it was whether or not the window
        // is capturable. ShowActivated=False separately prevents activation when the window is shown.
        HwndSource.FromHwnd(handle)?.AddHook(OverlayMessages);
        SetCapturable(window, capturable);
    }
    // WS_EX_NOACTIVATE keeps the window out of Alt+Tab, but makes WGC CreateForWindow fail with E_INVALIDARG, so recording
    // apps cannot capture the window on its own. Capturable drops it (DeckSettings.WindowCapture).
    public static void SetCapturable(Window window, bool capturable)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        long style = GetWindowLongPtr(handle, -20).ToInt64();
        long wanted = capturable ? style & ~0x08000000L : style | 0x08000000L;
        if (wanted != style) SetWindowLongPtr(handle, -20, new IntPtr(wanted));
    }
    private static IntPtr OverlayMessages(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0021) return IntPtr.Zero; // WM_MOUSEACTIVATE
        handled = true;
        return new IntPtr(3); // MA_NOACTIVATE: deliver the click without taking focus.
    }
    public void Dispose()
    {
        DisplayPower.Changed -= DisplayChanged;
        _timer.Stop(); _desktopSettle.Stop(); _lowerAgain.Stop();
        foreach (var hook in _hooks) if (hook != IntPtr.Zero) UnhookWinEvent(hook);
    }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT
    { public int Left, Top, Right, Bottom; public readonly Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top); }
    [StructLayout(LayoutKind.Sequential)] private struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }
    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
    private delegate void WinEventProc(IntPtr hook, uint winEvent, IntPtr window, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc callback, uint pid, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    // ushort: a char is not blittable to DllImport, which would copy a single ANSI byte.
    [DllImport("user32", EntryPoint = "GetClassNameW")] private static extern int GetClassName(IntPtr window, ref ushort name, int max);
    [DllImport("user32")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);
    [DllImport("user32")] private static extern IntPtr MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("shell32")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out RECT rect, int size);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32")] private static extern IntPtr GetTopWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? className, string? title);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);}
