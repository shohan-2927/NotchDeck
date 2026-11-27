using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// A taskbar drawn as a black notch rising from the bottom edge of the primary screen (DeckSettings.NotchTaskbar).
//
// From left to right: Start, the pinned and open apps (TaskbarApps), the song playing, the notification area's icons
// (TrayHost) with the chevron that opens the hidden ones in place, the microphone in use, one button for the network, volume
// and battery (quick settings), the clock and date (calendar), the bell (notifications), and a sliver that shows the desktop.
//
// The surface is drawn by LiquidShape: its top edge rises in a soft swell under the pointer and follows it, and its ends
// flare into the screen's bottom edge. The window is taller than the bar by the swell's height and clear above it, so the
// clear part lets the mouse through.
//
// The window is registered as an application desktop toolbar (SHAppBarMessage) for the bar's own height: Windows keeps
// that strip out of the work area, so maximized windows stop above the bar, and it tells the bar when an app goes full
// screen, where the bar steps aside. The window never takes the focus (WS_EX_NOACTIVATE).
internal sealed class NotchTaskbar : Window
{
    // The bar's contents are laid out at Design size and drawn at Scale of it, which gives the reference bar's proportions:
    // a body 46 DIP tall (57 pixels at 125%).
    internal const double Scale = 0.82, DesignHeight = 56, BodyHeight = DesignHeight * Scale, Swell = 12;
    private const double Pad = 18, AppSlot = 54, AppIcon = 30, TraySlot = 30;
    private const int AbmNew = 0, AbmRemove = 1, AbmQueryPos = 2, AbmSetPos = 3, AbeBottom = 3;
    private const int AbnPosChanged = 1, AbnFullScreenApp = 2;

    // The app's text wraps by default (App.xaml); the bar's labels stay on one line.
    internal static readonly Style SingleLine = MakeSingleLine();
    private static Style MakeSingleLine()
    {
        var style = new Style(typeof(TextBlock));
        style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.NoWrap));
        style.Seal();
        return style;
    }

    private static readonly Brush White = Frozen(Colors.White), Dim = Frozen(Color.FromRgb(0xC8, 0xC8, 0xC8)), Mark = Frozen(Color.FromRgb(0x8C, 0x8C, 0x8C)),
        Line = Frozen(Color.FromRgb(0x3C, 0x3C, 0x3C)), HoverFill = Frozen(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));

    private readonly App _app;
    private readonly LiquidShape _shape = new();
    private readonly StackPanel _row = new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Height = DesignHeight,
        LayoutTransform = new ScaleTransform(Scale, Scale)
    };
    private readonly StackPanel _apps = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _music = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _tray = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _network = Glyph(""), _volume = Glyph("");
    // An ethernet port, as Windows 11's taskbar shows a wired connection: a rounded socket with its contacts along the top.
    private readonly Path _ethernet = new()
    {
        Data = Geometry.Parse("M 2.5,1.5 H 15.5 A 1.5,1.5 0 0 1 17,3 V 10.5 A 1.5,1.5 0 0 1 15.5,12 H 12 V 13.5 H 6 V 12 H 2.5 A 1.5,1.5 0 0 1 1,10.5 V 3 A 1.5,1.5 0 0 1 2.5,1.5 Z M 5,4.5 V 6 M 7.7,4.5 V 6 M 10.3,4.5 V 6 M 13,4.5 V 6"),
        Stroke = White, StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        Width = 18, Height = 15, VerticalAlignment = VerticalAlignment.Center
    };
    // A battery drawn as a capsule with its terminal: the charge fills it on battery, a bolt sits in it while plugged in.
    private readonly Grid _batteryFace = new() { Width = 20, Height = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _batteryLevel = new() { Height = 6, Width = 12, CornerRadius = new CornerRadius(2), Background = White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Path _batteryBolt = new() { Data = Geometry.Parse("M 9.6,1.6 L 6.6,6.4 H 9 L 8.2,10.4 L 11.4,5.4 H 9 Z"), Fill = White, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _time = new() { FontSize = 15, FontWeight = FontWeights.Bold, Foreground = White, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI") };
    private readonly TextBlock _date = new() { FontSize = 13, Foreground = Frozen(Color.FromRgb(0xC2, 0xC9, 0xD6)), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, -1, 0, 0) };
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _previewShow = new() { Interval = TimeSpan.FromMilliseconds(380) };
    private readonly DispatcherTimer _previewHide = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly WindowPreview _preview = new();
    private readonly SystemStatus _status = new();
    private TrayHost? _trayHost;
    private IntPtr _handle;
    private uint _callback;
    private IntPtr _explorer;
    private bool _registered, _trayOpen;
    private IntPtr _lastFront;
    private string _appsSignature = "", _traySignature = "";
    private TaskbarApps.App? _pendingPreview;
    private FrameworkElement? _pendingAnchor;
    private int _slowTicks;

    public NotchTaskbar(App app)
    {
        _app = app;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; AllowsTransparency = true;
        Background = Brushes.Transparent; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        Title = "NotchDeck Taskbar";
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        Resources[typeof(TextBlock)] = SingleLine;

        var root = new Grid();
        root.Children.Add(_shape);
        root.Children.Add(_row);
        root.Children.Add(_edge);
        Content = root;
        _row.RenderTransform = _rowSlide;
        _shape.BodyDrawn += FollowBody;
        _row.LayoutUpdated += (_, _) => { FitShape(); TrayRects(); };
        MouseMove += (_, e) => _shape.Follow(e.GetPosition(this).X);
        MouseEnter += (_, _) => { _collapseSoon.Stop(); Expand(); };
        MouseLeave += (_, _) => { _shape.Rest(); if (AutoHide) _collapseSoon.Start(); };
        _collapseSoon.Tick += (_, _) => { _collapseSoon.Stop(); if (AutoHide) Collapse(); };
        _preview.PointerLeft += () => { if (AutoHide && !IsMouseOver) _collapseSoon.Start(); };
        _preview.PointerEntered += () => _collapseSoon.Stop();

        _tick.Tick += (_, _) => Tick();
        _previewShow.Tick += (_, _) => { _previewShow.Stop(); ShowPreview(); };
        _previewHide.Tick += (_, _) => { _previewHide.Stop(); _preview.HideNow(); };
        _preview.PointerEntered += () => _previewHide.Stop();
        _preview.PointerLeft += () => _previewHide.Start();
        SourceInitialized += (_, _) => Initialize();
        Closed += (_, _) => Shutdown();
        app.MediaChanged += UpdateMusic;
        _batteryFace.Children.Add(new Border { Width = 18, Height = 12, CornerRadius = new CornerRadius(4), BorderBrush = White, BorderThickness = new Thickness(1.2), HorizontalAlignment = HorizontalAlignment.Left });
        _batteryFace.Children.Add(new Border { Width = 1.6, Height = 4.5, CornerRadius = new CornerRadius(0, 1, 1, 0), Background = White, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        _batteryFace.Children.Add(_batteryLevel);
        _batteryFace.Children.Add(_batteryBolt);
        Build();
    }

    // Kept for the app's theme changes: the bar keeps its own black look whatever the panel's theme. Also called when the
    // settings change, so the auto-hide choice is applied here.
    public void ApplyTheme()
    {
        ApplyLook();
        Build();
        Place();
        if (!AutoHide) Expand();
        else if (!IsMouseOver) _collapseSoon.Start();
    }

    // ---- Look: liquid glass or black ----

    private bool Glass => _app.Settings.NotchTaskbarGlass;
    private GlassBackdrop? _backdrop;

    // Glass: a window of its own behind the bar's body carries Windows' acrylic blur (GlassBackdrop), resized with the body
    // every frame as it swells, grows and closes; the bar's own window draws the glass's tint, rim and highlight over it, with
    // the smooth edges its transparency gives. Windows' blur fills a window's whole rectangle and cannot be clipped to a shape,
    // hence the separate window. Black: no backdrop.
    private void ApplyLook()
    {
        _shape.Glass = Glass;
        _shape.Redraw();
        if (_handle == IntPtr.Zero) return;
        if (Glass && _backdrop is null) { _backdrop = new GlassBackdrop(_handle); _shape.Redraw(); }
        else if (!Glass && _backdrop is not null) { _backdrop.Dispose(); _backdrop = null; }
    }

    // Moves the blur under the body as just drawn (in the window's coordinates), its bottom pushed below the screen so only its
    // top corners show rounded, with the swell's columns above it.
    private void FollowBody(Rect body, List<(double Left, double Right, double Top)> swell)
    {
        if (_backdrop is null || _handle == IntPtr.Zero || !IsVisible) return;
        if (!GetWindowRect(_handle, out var window)) return;
        double scale = GetDpiForWindow(_handle) / 96.0;
        int X(double v) => window.Left + (int)Math.Round(v * scale);
        int Y(double v) => window.Top + (int)Math.Round(v * scale);
        int x = X(body.X), y = Y(body.Y), w = X(body.Right) - x, h = (int)Math.Round(body.Height * scale) + (int)Math.Ceiling(12 * scale);
        // Neighbouring columns share their edge (rounded the same way), so no gap shows between them; each top is rounded down,
        // so the blur never shows above the curve.
        var columns = swell.Select(c => (X: X(c.Left), Top: (int)Math.Ceiling(window.Top + c.Top * scale), Right: X(c.Right)))
            .Where(c => c.Right > c.X && c.Top < y).Select(c => (c.X, c.Top, c.Right - c.X)).ToList();
        _backdrop.Place(x, y, w, h, small: body.Height < 20, columns);
    }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out RECT rect);

    // ---- Hiding when not in use ----

    private bool AutoHide => _app.Settings.NotchTaskbarAutoHide;
    private bool _collapsed;
    private readonly DispatcherTimer _collapseSoon = new() { Interval = TimeSpan.FromMilliseconds(700) };
    private readonly TranslateTransform _rowSlide = new();
    // A strip along the bottom edge under the open bar's place, there only while the bar is hidden: the pointer reaching the
    // screen's edge there opens the bar, as Windows' hidden taskbar opens. It is drawn all but clear (alpha 1), which is still
    // enough to receive the mouse in a transparent window.
    private readonly Border _edge = new()
    {
        Height = 3, VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Left,
        Background = Frozen(Color.FromArgb(1, 0, 0, 0)), Visibility = Visibility.Collapsed
    };

    private void Collapse()
    {
        if (_collapsed || IsMouseOver || _preview.IsMouseOver || _menuOpen) return;
        // Not while Start, search, quick settings, the notification centre or a tray flyout is in front: the pointer is busy
        // there, often having come from the bar, and the bar stays to go back to.
        if (ShellSurfaceInFront()) { _collapseSoon.Start(); return; }
        _collapsed = true;
        _preview.HideNow(); _previewShow.Stop();
        if (_trayOpen) { _trayOpen = false; RefreshTray(); }
        _shape.Collapse(true);
        Fade(0, 10);
        _row.IsHitTestVisible = false;
        _edge.Visibility = Visibility.Visible;
    }

    private void Expand()
    {
        if (!_collapsed) return;
        _collapsed = false;
        _shape.Collapse(false);
        Fade(1, 0);
        _row.IsHitTestVisible = true;
        _edge.Visibility = Visibility.Collapsed;
    }

    // The row's contents fade and settle as the surface opens and fade and sink as it closes.
    private void Fade(double opacity, double drop)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var time = TimeSpan.FromMilliseconds(opacity > 0 ? 220 : 140);
        _row.BeginAnimation(OpacityProperty, new DoubleAnimation(opacity, time) { EasingFunction = ease, BeginTime = opacity > 0 ? TimeSpan.FromMilliseconds(60) : TimeSpan.Zero });
        _rowSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(drop, time) { EasingFunction = ease });
    }

    private bool _menuOpen;

    private static bool ShellSurfaceInFront()
    {
        var front = TaskbarApps.Foreground();
        if (front == IntPtr.Zero) return false;
        var name = new System.Text.StringBuilder(128);
        GetClassName(front, name, name.Capacity);
        return name.ToString() is "Windows.UI.Core.CoreWindow" or "ControlCenterWindow" or "TopLevelWindowForOverflowXamlIsland"
            or "XamlExplorerHostIslandWindow" or "NotifyIconOverflowWindow" or "#32768";
    }

    private void Initialize()
    {
        _handle = new WindowInteropHelper(this).Handle;
        const int GwlExStyle = -20;
        SetWindowLongPtr(_handle, GwlExStyle, (IntPtr)(GetWindowLongPtr(_handle, GwlExStyle).ToInt64() | 0x80 | 0x08000000));
        HwndSource.FromHwnd(_handle)?.AddHook(Hook);

        ApplyLook();
        _trayHost = new TrayHost(Dispatcher);
        _trayHost.Changed += RefreshTray;
        _callback = RegisterWindowMessage("NotchDeck.NotchTaskbar");
        // Windows reserves the rectangle given with ABM_SETPOS (the bar's body), not the window, which is taller by the swell.
        HwndSource.FromHwnd(_handle)?.AddHook(AppBarHook);
        Register();
        // The bar replaces Windows' taskbar entirely while it runs.
        WindowsTaskbar.Hide();
        _explorer = TrayHost.ExplorerTray();
        // Now that the bar's app bar calls are done, the apps are asked to bring their notification icons here.
        _trayHost.Announce();
        WatchWindows();
        Tick();
        RefreshApps();
        _tick.Start();
        // Shown at start, then hidden once the pointer is elsewhere.
        if (AutoHide) _collapseSoon.Start();
    }

    private void Register()
    {
        var data = Data(); data.uCallbackMessage = _callback;
        _registered = SHAppBarMessage(AbmNew, ref data) != UIntPtr.Zero;
        Place();
    }

    private void Shutdown()
    {
        _tick.Stop(); _previewShow.Stop(); _previewHide.Stop(); _appsSoon.Stop(); _collapseSoon.Stop(); _backdrop?.Dispose(); _backdrop = null;
        foreach (var hook in _hooks) UnhookWinEvent(hook);
        _hooks.Clear();
        _app.MediaChanged -= UpdateMusic;
        _preview.Close();
        if (_registered) { var data = Data(); SHAppBarMessage(AbmRemove, ref data); _registered = false; }
        _trayHost?.Dispose(); _trayHost = null;
        _status.Dispose();
        WindowsTaskbar.Restore();
    }

    // Reserves the bar's strip along the bottom of the primary screen and puts the window over it with the swell's room above.
    private void Place()
    {
        if (_handle == IntPtr.Zero) return;
        var screens = Displays.Current();
        var screen = screens.FirstOrDefault(d => d.Primary) ?? screens.FirstOrDefault();
        if (screen is null) return;
        double scale = GetDpiForWindow(_handle) / 96.0;
        int body = (int)Math.Ceiling(BodyHeight * scale), room = (int)Math.Ceiling(Swell * scale);
        // While the bar hides when not in use, it reserves nothing: maximized windows take the whole screen and the bar,
        // above them, opens over their bottom edge, as Windows' own auto-hide taskbar does.
        int reserved = AutoHide ? 0 : body;
        var b = screen.Bounds;
        var data = Data();
        data.uEdge = AbeBottom;
        data.rc = new WindowsTaskbar.RECT { Left = (int)b.Left, Right = (int)b.Right, Top = (int)b.Bottom - reserved, Bottom = (int)b.Bottom };
        if (_registered)
        {
            SHAppBarMessage(AbmQueryPos, ref data);
            data.rc.Top = data.rc.Bottom - reserved;
            SHAppBarMessage(AbmSetPos, ref data);
        }
        const uint SwpNoActivate = 0x10;
        SetWindowPos(_handle, new IntPtr(-1), data.rc.Left, data.rc.Bottom - body - room, data.rc.Right - data.rc.Left, body + room, SwpNoActivate);
        _trayHost?.Place(data.rc.Left, data.rc.Top, data.rc.Right - data.rc.Left, body);
    }

    // The app bar notifications: the reserved strip moved, or an app went full screen.
    private IntPtr AppBarHook(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        // As every app bar must: Windows is told when the window moves or is activated, which is when it applies the
        // reserved area to the work area.
        const int WmWindowPosChanged = 0x0047, WmActivate = 0x0006, AbmActivate = 6, AbmWindowPosChanged = 9;
        if (_registered && message is WmWindowPosChanged or WmActivate)
        {
            var data = Data();
            SHAppBarMessage(message == WmActivate ? AbmActivate : AbmWindowPosChanged, ref data);
            return IntPtr.Zero;
        }
        if (_callback == 0 || message != _callback) return IntPtr.Zero;
        switch ((int)w)
        {
            case AbnPosChanged: Place(); break;
            case AbnFullScreenApp:
                Visibility = l != IntPtr.Zero ? Visibility.Hidden : Visibility.Visible;
                _backdrop?.Show(l == IntPtr.Zero);
                if (l != IntPtr.Zero) _preview.HideNow(); else _shape.Redraw();
                break;
        }
        handled = true;
        return IntPtr.Zero;
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        const int WmDisplayChange = 0x007E, WmDpiChanged = 0x02E0, WmMouseActivate = 0x0021, MaNoActivate = 3;
        if (message is WmDisplayChange or WmDpiChanged) Dispatcher.BeginInvoke(Place, DispatcherPriority.Background);
        else if (message == WmMouseActivate) { handled = true; return (IntPtr)MaNoActivate; }
        return IntPtr.Zero;
    }

    // Explorer restarted (its taskbar is a new window): the new explorer knows nothing of this bar. Once it has settled, the bar
    // takes its strip of the screen again, the new taskbar is hidden, and the apps are asked to bring their icons back here.
    private void FollowExplorer()
    {
        var explorer = TrayHost.ExplorerTray();
        if (explorer == IntPtr.Zero || explorer == _explorer) return;
        _explorer = explorer;
        var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        settle.Tick += (_, _) =>
        {
            settle.Stop();
            if (_registered) { var data = Data(); SHAppBarMessage(AbmRemove, ref data); }
            Register();
            WindowsTaskbar.Keep();
            _trayHost?.Announce();
        };
        settle.Start();
    }

    private WindowsTaskbar.APPBARDATA Data() => new() { cbSize = Marshal.SizeOf<WindowsTaskbar.APPBARDATA>(), hWnd = _handle };

    // Once a second, on the second: the clock, the status icons, and the checks that keep Windows' taskbar away. The apps
    // follow Windows' window events instead (WindowEvent), with a slow check behind them.
    private void Tick()
    {
        var now = DateTime.Now;
        _tick.Interval = TimeSpan.FromMilliseconds(1000 - now.Millisecond + 5);
        Front(TaskbarApps.Foreground());
        FollowExplorer();
        WindowsTaskbar.Keep();
        _trayHost?.Keep();
        _time.Text = now.ToString(_app.Settings.NotchTaskbarShowsSeconds ? "T" : "t");
        _date.Text = now.ToString("d");
        _status.Refresh();
        UpdateStatus();
        ++_slowTicks;
        if (_slowTicks % 5 == 0) RefreshApps();
        if (_slowTicks % 10 == 0) { _trayHost?.RefreshPromoted(); _trayHost?.Prune(); }
    }

    private void Front(IntPtr front)
    {
        if (front != _handle && front != IntPtr.Zero && front != _previewHandle) _lastFront = front;
    }
    private IntPtr _previewHandle => new WindowInteropHelper(_preview).Handle;

    // Windows' events for top-level windows appearing, disappearing, being renamed or coming to the front: the app list is
    // read again a moment later, once for a burst of them.
    private readonly DispatcherTimer _appsSoon = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly List<IntPtr> _hooks = [];
    private WinEventProc? _onWindowEvent;
    private void WatchWindows()
    {
        _appsSoon.Tick += (_, _) => { _appsSoon.Stop(); RefreshApps(); };
        _onWindowEvent = (_, winEvent, window, idObject, idChild, _, _) =>
        {
            if (idObject != 0 || idChild != 0 || window == IntPtr.Zero || window == _handle) return;
            if (winEvent == 0x0003) Front(window);
            else if (GetAncestor(window, 2) != window) return;
            if (!_appsSoon.IsEnabled) _appsSoon.Start();
        };
        // Foreground; destroy, show, hide; name change. Out of context (delivered on this thread), skipping this process.
        foreach (var (min, max) in new (uint, uint)[] { (0x0003, 0x0003), (0x8001, 0x8003), (0x800C, 0x800C) })
            _hooks.Add(SetWinEventHook(min, max, IntPtr.Zero, _onWindowEvent, 0, 0, 0x2));
    }

    // ---- Layout ----

    private void Build()
    {
        _row.Children.Clear();
        _row.Margin = new Thickness(0);
        _row.Children.Add(new Border { Width = Pad - 6 });
        _row.Children.Add(StartButton());
        // Search, beside Start as on Windows' taskbar: opens Windows search (Windows+S).
        var search = Glyph("", 21);
        _row.Children.Add(Button(search, () => TaskbarApps.WindowsKey(0x53), () => Loc.T("搜索", "Search"), AppSlot, grow: search));
        _row.Children.Add(new Border { Width = 4 });
        _row.Children.Add(_apps);
        _row.Children.Add(_music);
        _row.Children.Add(Divider());
        _row.Children.Add(_tray);
        _row.Children.Add(StatusButton());
        _row.Children.Add(ClockButton());
        _row.Children.Add(Button(Glyph("", 17), () => TaskbarApps.WindowsKey(0x4E), () => Loc.T("通知", "Notifications"), 40));
        _row.Children.Add(Divider());
        var desktop = new Border { Width = 12, Height = DesignHeight, Background = Brushes.Transparent };
        desktop.MouseLeftButtonUp += (_, e) => { e.Handled = true; TaskbarApps.WindowsKey(0x44); };
        Tip(desktop, () => Loc.T("显示桌面", "Show desktop"));
        _row.Children.Add(desktop);
        _row.Children.Add(new Border { Width = Pad - 12 });
        _appsSignature = ""; _traySignature = "";
        RefreshApps();
        RefreshTray();
        UpdateMusic();
        UpdateStatus();
    }

    // The bar's surface follows the row's ends as they change (apps opening and closing, the tray opening).
    private void FitShape()
    {
        if (!_row.IsLoaded || ActualWidth <= 0) return;
        var left = _row.TranslatePoint(new Point(0, 0), this).X;
        var right = _row.TranslatePoint(new Point(_row.ActualWidth, 0), this).X;
        _shape.Fit(left, right);
        _edge.Margin = new Thickness(left, 0, 0, 0);
        _edge.Width = Math.Max(0, right - left);
    }

    private FrameworkElement StartButton()
    {
        var logo = new Grid { Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (x, y) in new[] { (0.0, 0.0), (12.6, 0.0), (0.0, 12.6), (12.6, 12.6) })
            logo.Children.Add(new Rectangle { Width = 11.4, Height = 11.4, RadiusX = 2, RadiusY = 2, Fill = White, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(x, y, 0, 0) });
        return Button(logo, () => TaskbarApps.WindowsKey(), () => Loc.T("开始", "Start"), AppSlot, grow: logo);
    }

    private void RefreshApps()
    {
        var apps = TaskbarApps.Current(_handle);
        var signature = string.Join("|", apps.Select(a => a.Key + ":" + string.Join(",", a.Windows.Select(w => w.Handle)))) + "#" + _lastFront;
        if (signature == _appsSignature) return;
        _appsSignature = signature;
        _apps.Children.Clear();
        foreach (var app in apps) _apps.Children.Add(AppButton(app));
        if (_preview.App is { } shown && apps.FirstOrDefault(a => a.Key == shown.Key) is { Windows.Count: > 0 } fresh && _pendingAnchor is { } anchor)
            _preview.ShowFor(fresh, AnchorOf(anchor), White, Focus);
    }

    private FrameworkElement AppButton(TaskbarApps.App app)
    {
        bool running = app.Windows.Count > 0;
        bool front = app.Windows.Any(w => w.Handle == _lastFront);
        var face = new Grid();
        FrameworkElement picture = app.Icon is { } icon
            ? new Image { Source = icon, Width = AppIcon, Height = AppIcon, Stretch = Stretch.Uniform }
            : new TextBlock { Text = app.Name.Length > 0 ? app.Name[..1].ToUpperInvariant() : "?", Foreground = White, FontSize = 18, FontWeight = FontWeights.SemiBold };
        picture.HorizontalAlignment = HorizontalAlignment.Center; picture.VerticalAlignment = VerticalAlignment.Center;
        picture.Margin = new Thickness(0, 0, 0, 4);
        RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
        face.Children.Add(picture);
        if (running)
            face.Children.Add(new Border
            {
                Height = 3, Width = front ? 16 : 7, CornerRadius = new CornerRadius(1.5), Background = front ? White : Mark,
                VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4)
            });
        var button = Button(face, () => { _preview.HideNow(); _previewShow.Stop(); TaskbarApps.Activate(app, _lastFront); },
            () => app.Name, AppSlot, grow: picture, showTip: !running);
        button.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) TaskbarApps.Launch(app); };
        if (running)
        {
            button.MouseEnter += (_, _) =>
            {
                _previewHide.Stop();
                _pendingPreview = app; _pendingAnchor = button;
                if (_preview.IsVisible) ShowPreview(); else { _previewShow.Stop(); _previewShow.Start(); }
            };
            button.MouseLeave += (_, _) => { _previewShow.Stop(); if (_preview.IsVisible) _previewHide.Start(); };
        }
        var menu = new ContextMenu();
        if (app.Shortcut is not null || app.Path.Length > 0) menu.Items.Add(MenuItem(running ? Loc.T("新窗口", "New window") : Loc.T("打开", "Open"), () => TaskbarApps.Launch(app)));
        if (running) menu.Items.Add(MenuItem(app.Windows.Count > 1 ? Loc.T("关闭所有窗口", "Close all windows") : Loc.T("关闭窗口", "Close window"), () => TaskbarApps.Close(app)));
        if (menu.Items.Count > 0)
        {
            button.ContextMenu = menu;
            menu.Opened += (_, _) => { _preview.HideNow(); _menuOpen = true; _collapseSoon.Stop(); };
            menu.Closed += (_, _) => { _menuOpen = false; if (AutoHide && !IsMouseOver) _collapseSoon.Start(); };
        }
        return button;
    }

    private void ShowPreview()
    {
        if (_pendingPreview is not { Windows.Count: > 0 } app || _pendingAnchor is not { IsLoaded: true } anchor) return;
        _preview.ShowFor(app, AnchorOf(anchor), White, Focus);
    }

    // The top centre of a button's slot on the bar's surface, in physical pixels.
    private Point AnchorOf(FrameworkElement element)
    {
        var centre = element.TranslatePoint(new Point(element.ActualWidth / 2, 0), this);
        return PointToScreen(new Point(centre.X, Swell - 4));
    }

    private static void Focus(IntPtr window) => TaskbarApps.Focus(window);

    private static MenuItem MenuItem(string header, Action click)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => click();
        return item;
    }

    private void UpdateMusic()
    {
        _music.Children.Clear();
        if (!_app.Settings.NotchTaskbarShowsMusic || _app.Media?.Current is not { Title.Length: > 0 } track) return;
        _music.Children.Add(Divider());
        bool playing = track.State == Core.MediaState.Playing;
        string id = track.Id;
        _music.Children.Add(Button(Glyph(playing ? "" : "", 14), () => { if (_app.Media is { } media) _ = media.CommandAsync(id, MediaCommand.PlayPause); },
            () => playing ? Loc.T("暂停", "Pause") : Loc.T("播放", "Play"), 34));
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 190, Margin = new Thickness(2, 0, 6, 0) };
        text.Children.Add(new TextBlock { Text = track.Title, Foreground = White, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (track.Artist.Length > 0) text.Children.Add(new TextBlock { Text = track.Artist, Foreground = Dim, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
        _music.Children.Add(text);
    }

    // ---- Notification area ----

    private void RefreshTray()
    {
        var icons = _trayHost?.Icons ?? [];
        var mic = _status.Microphone;
        var signature = string.Join("|", icons.Select(i => $"{i.Key}:{i.Promoted}:{i.Image?.GetHashCode()}:{i.Tip}")) + "#" + _trayOpen + "#" + string.Join(",", mic);
        if (signature == _traySignature) return;
        _traySignature = signature;
        _tray.Children.Clear();
        var hidden = icons.Where(i => !i.Promoted).ToList();
        if (_trayOpen) foreach (var icon in hidden) _tray.Children.Add(TrayButton(icon));
        foreach (var icon in icons.Where(i => i.Promoted)) _tray.Children.Add(TrayButton(icon));
        if (mic.Count > 0)
            _tray.Children.Add(Button(Glyph("", 15), () => Open("ms-settings:privacy-microphone"),
                () => Loc.T($"{string.Join("、", mic)} 正在使用你的麦克风", $"{string.Join(", ", mic)} {(mic.Count > 1 ? "are" : "is")} using your microphone"), TraySlot));
        if (hidden.Count > 0)
            _tray.Children.Add(Button(Glyph(_trayOpen ? "" : "", 11), () => { _trayOpen = !_trayOpen; RefreshTray(); },
                () => _trayOpen ? Loc.T("隐藏图标", "Hide icons") : Loc.T("显示隐藏的图标", "Show hidden icons"), 26));
    }

    // Tells the tray where each icon is now, for apps that place their flyout next to it.
    private string _rectsSignature = "";
    private void TrayRects()
    {
        if (_trayHost is null || PresentationSource.FromVisual(this) is null) return;
        var rects = new List<(string, Int32Rect)>();
        foreach (var button in _tray.Children.OfType<FrameworkElement>())
        {
            if (button.Tag is not TrayHost.Icon icon || !button.IsLoaded) continue;
            var a = button.PointToScreen(new Point(0, 0));
            var b = button.PointToScreen(new Point(button.ActualWidth, button.ActualHeight));
            rects.Add((icon.Key, new Int32Rect((int)a.X, (int)a.Y, (int)(b.X - a.X), (int)(b.Y - a.Y))));
        }
        var signature = string.Join("|", rects);
        if (signature == _rectsSignature) return;
        _rectsSignature = signature;
        _trayHost.SetRects(rects);
    }

    private FrameworkElement TrayButton(TrayHost.Icon icon)
    {
        var image = new Image { Source = icon.Image, Width = 18, Height = 18, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        Border? button = null;
        (int X, int Y) Centre() { var p = button!.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2)); return ((int)p.X, (int)p.Y); }
        button = Button(image, () => { var (x, y) = Centre(); TrayHost.Click(icon, right: false, dbl: false, x, y); }, () => icon.Tip, TraySlot, grow: image);
        button.Tag = icon;
        button.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) { var (x, y) = Centre(); TrayHost.Click(icon, right: false, dbl: true, x, y); } };
        button.MouseRightButtonUp += (_, e) => { e.Handled = true; var (x, y) = Centre(); TrayHost.Click(icon, right: true, dbl: false, x, y); };
        button.MouseEnter += (_, _) => { var (x, y) = Centre(); TrayHost.Hover(icon, x, y); };
        return button;
    }

    // ---- Status, clock ----

    private FrameworkElement StatusButton()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _network.Margin = new Thickness(0, 0, 12, 0); _ethernet.Margin = new Thickness(0, 0, 12, 0); _volume.Margin = new Thickness(0, 0, 12, 0);
        foreach (var piece in new FrameworkElement[] { _network, _ethernet, _volume, _batteryFace }) { (piece.Parent as Panel)?.Children.Remove(piece); row.Children.Add(piece); }
        var button = Button(row, () => TaskbarApps.WindowsKey(0x41), StatusText, double.NaN);
        button.Padding = new Thickness(10, 0, 10, 0);
        // The wheel turns the volume, as over Windows' own volume icon.
        button.MouseWheel += (_, e) => { e.Handled = true; TaskbarApps.PressKey(e.Delta > 0 ? (ushort)0xAF : (ushort)0xAE); };
        return button;
    }

    private string StatusText()
    {
        var parts = new List<string>
        {
            _status.Connection switch { SystemStatus.Network.Ethernet => "Ethernet", SystemStatus.Network.WiFi => "Wi-Fi", _ => Loc.T("未连接", "Not connected") }
                + (_status.Connection != SystemStatus.Network.None && !_status.Internet ? Loc.T("（无 Internet）", " (no internet)") : "")
        };
        if (_status.Volume >= 0) parts.Add(_status.Muted ? Loc.T("已静音", "Muted") : Loc.T($"音量 {_status.Volume}%", $"Volume {_status.Volume}%"));
        if (_status.Battery is { } battery) parts.Add(Loc.T($"电池 {battery}%", $"Battery {battery}%"));
        if (_status.Battery is not null) parts.Add(_status.PluggedIn ? Loc.T("已接通电源", "Plugged in") : Loc.T("使用电池", "On battery"));
        return string.Join(" · ", parts);
    }

    private void UpdateStatus()
    {
        bool ethernet = _status.Connection == SystemStatus.Network.Ethernet;
        _ethernet.Visibility = ethernet ? Visibility.Visible : Visibility.Collapsed;
        _network.Visibility = ethernet ? Visibility.Collapsed : Visibility.Visible;
        _network.Text = _status.Connection == SystemStatus.Network.WiFi ? "" : "";
        _volume.Text = _status.Volume < 0 || _status.Muted ? "" : _status.Volume == 0 ? "" : _status.Volume < 34 ? "" : _status.Volume < 67 ? "" : "";
        if (_status.Battery is { } battery)
        {
            _batteryFace.Visibility = Visibility.Visible;
            _batteryLevel.Width = 12 * battery / 100.0;
            _batteryLevel.Visibility = _status.PluggedIn ? Visibility.Collapsed : Visibility.Visible;
            _batteryBolt.Visibility = _status.PluggedIn ? Visibility.Visible : Visibility.Collapsed;
        }
        else _batteryFace.Visibility = Visibility.Collapsed;
        RefreshTray();
    }

    private FrameworkElement ClockButton()
    {
        (_time.Parent as Panel)?.Children.Clear();
        var clock = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        clock.Children.Add(_time); clock.Children.Add(_date);
        var button = Button(clock, () => TaskbarApps.WindowsKey(0x4E), () => DateTime.Now.ToString("D"), double.NaN);
        button.Padding = new Thickness(10, 0, 10, 0);
        return button;
    }

    // ---- Pieces ----

    // A slot on the bar: a soft fill while the pointer is over it, the picture (grow) swelling a little with the surface, a
    // black pill tooltip above, and the action on a left click.
    private Border Button(UIElement content, Action click, Func<string> tip, double width, FrameworkElement? grow = null, bool showTip = true)
    {
        var border = new Border
        {
            Child = content, Height = 44, CornerRadius = new CornerRadius(10), Background = Brushes.Transparent, Margin = new Thickness(1, 0, 1, 0),
            VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Arrow
        };
        if (!double.IsNaN(width)) border.Width = width;
        System.Windows.Automation.AutomationProperties.SetName(border, tip());
        if (grow is not null)
        {
            var scale = new ScaleTransform(1, 1);
            grow.RenderTransformOrigin = new Point(0.5, 0.7);
            grow.RenderTransform = scale;
            void To(double size)
            {
                var animation = new DoubleAnimation(size, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
            }
            border.MouseEnter += (_, _) => To(1.14);
            border.MouseLeave += (_, _) => To(1);
        }
        else
        {
            border.MouseEnter += (_, _) => border.Background = HoverFill;
            border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
        }
        border.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        if (showTip) Tip(border, tip);
        return border;
    }

    private static void Tip(FrameworkElement element, Func<string> text)
    {
        var label = new TextBlock { Foreground = White, FontSize = 11, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.NoWrap };
        var tip = new ToolTip
        {
            Content = label, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), HasDropShadow = false,
            Template = PillTemplate(), Placement = PlacementMode.Custom,
            CustomPopupPlacementCallback = (popup, target, _) => [new CustomPopupPlacement(new Point((target.Width - popup.Width) / 2, -popup.Height - 14), PopupPrimaryAxis.Horizontal)]
        };
        tip.Opened += (_, _) => label.Text = text();
        label.Text = text();
        element.ToolTip = tip;
        element.ToolTipOpening += (_, e) => { label.Text = text(); if (label.Text.Length == 0) e.Handled = true; };
        ToolTipService.SetInitialShowDelay(element, 350);
        ToolTipService.SetBetweenShowDelay(element, 0);
    }

    private static ControlTemplate? _pill;
    private static ControlTemplate PillTemplate()
    {
        if (_pill is not null) return _pill;
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BackgroundProperty, Brushes.Black);
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        border.SetValue(Border.PaddingProperty, new Thickness(11, 5, 11, 6));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        border.AppendChild(presenter);
        _pill = new ControlTemplate(typeof(ToolTip)) { VisualTree = border };
        _pill.Seal();
        return _pill;
    }

    private static Border Divider() => new() { Width = 1, Height = 30, Background = Line, Margin = new Thickness(9, 0, 9, 0), VerticalAlignment = VerticalAlignment.Center };

    private static TextBlock Glyph(string glyph, double size = 15) => new()
    {
        Text = glyph, FontFamily = TaskbarGlyphs.Font, FontSize = size, Foreground = White,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    private static Brush Frozen(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }

    private static void Open(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private static UIntPtr SHAppBarMessage(int message, ref WindowsTaskbar.APPBARDATA data) => TrayHost.AppBarMessage(message, ref data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int size);
    private delegate void WinEventProc(IntPtr hook, uint winEvent, IntPtr window, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}

// The bar's black surface: a body of BodyHeight along the bottom, its top corners rounded, its bottom ends flaring into the
// screen's edge, and its top edge rising in a soft swell under the pointer. The ends and the swell ease towards where they are
// asked to be, frame by frame, so the surface moves like a liquid as apps come and go and as the pointer travels.
internal sealed class LiquidShape : FrameworkElement
{
    private const double Corner = 13, Flare = 12, Width_ = 92;
    // The small notch the bar draws back into while it hides (NotchTaskbar.Collapse): its width and height.
    internal const double NotchWidth = 150, NotchHeight = 7;
    private double _left, _right, _toLeft, _toRight, _x, _toX, _lift, _toLift;
    private double _body = NotchTaskbar.BodyHeight, _toBody = NotchTaskbar.BodyHeight;
    private bool _placed, _running, _collapsed;
    private (double Left, double Right) _open;
    private static readonly Brush Fill = Brushes.Black;

    // The open bar's ends; while collapsed they are kept for when it opens.
    public void Fit(double left, double right)
    {
        _open = (left, right);
        if (_collapsed) return;
        if (_placed && Math.Abs(left - _toLeft) < 0.5 && Math.Abs(right - _toRight) < 0.5) return;
        _toLeft = left; _toRight = right;
        if (!_placed) { _left = left; _right = right; _placed = true; }
        Run();
    }

    // Draws the surface back into the small notch at the centre of the bottom edge, or opens it out again to the bar.
    public void Collapse(bool collapse)
    {
        if (collapse == _collapsed || !_placed) return;
        _collapsed = collapse;
        double centre = (_open.Left + _open.Right) / 2;
        (_toLeft, _toRight) = collapse ? (centre - NotchWidth / 2, centre + NotchWidth / 2) : _open;
        _toBody = collapse ? NotchHeight : NotchTaskbar.BodyHeight;
        if (collapse) _toLift = 0;
        Run();
    }

    public void Follow(double x)
    {
        if (_collapsed) return;
        _toX = x; _toLift = NotchTaskbar.Swell - 2;
        if (_lift < 0.5) _x = x;
        Run();
    }

    public void Rest() { _toLift = 0; Run(); }

    private void Run()
    {
        if (_running) return;
        _running = true;
        CompositionTarget.Rendering += Frame;
    }

    private void Frame(object? sender, EventArgs e)
    {
        static double Ease(double value, double to, double rate) => Math.Abs(to - value) < 0.05 ? to : value + (to - value) * rate;
        _left = Ease(_left, _toLeft, 0.22); _right = Ease(_right, _toRight, 0.22);
        _x = Ease(_x, _toX, 0.18); _lift = Ease(_lift, _toLift, 0.16); _body = Ease(_body, _toBody, 0.22);
        InvalidateVisual();
        if (_left == _toLeft && _right == _toRight && _x == _toX && _lift == _toLift && _body == _toBody)
        {
            CompositionTarget.Rendering -= Frame;
            _running = false;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!_placed || _right - _left < 8) return;
        double h = ActualHeight, top = h - _body;
        // The corners and flares shrink with the body, so the small notch keeps the bar's shape in little.
        double corner = Math.Min(Corner, _body / 2), flare = Math.Min(Flare, Math.Max(4, _body * 0.9));
        double Y(double x) => top - _lift * Math.Exp(-Math.Pow(x - _x, 2) / (2 * Width_ * Width_));
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(_left - flare, h), true, true);
            g.BezierTo(new Point(_left - flare * 0.45, h), new Point(_left, h - flare * 0.45), new Point(_left, Math.Max(h - flare, top + corner)), true, true);
            g.LineTo(new Point(_left, top + corner), true, true);
            g.QuadraticBezierTo(new Point(_left, Y(_left)), new Point(_left + corner, Y(_left + corner)), true, true);
            var points = new List<Point>();
            for (double x = _left + corner + 4; x < _right - corner; x += 4) points.Add(new Point(x, Y(x)));
            points.Add(new Point(_right - corner, Y(_right - corner)));
            g.PolyLineTo(points, true, true);
            g.QuadraticBezierTo(new Point(_right, Y(_right)), new Point(_right, top + corner), true, true);
            g.LineTo(new Point(_right, Math.Max(h - flare, top + corner)), true, true);
            g.BezierTo(new Point(_right, h - flare * 0.45), new Point(_right + flare * 0.45, h), new Point(_right + flare, h), true, true);
        }
        geometry.Freeze();
        if (!Glass) { dc.DrawGeometry(Fill, null, geometry); return; }
        BodyDrawn?.Invoke(new Rect(_left, top, _right - _left, _body), Columns(top, corner));
        // Glass: the window's blurred backdrop (NotchTaskbar.ApplyLook) shows through a light tint that darkens as the bar
        // closes into its notch, so the small notch stays easy to find; a soft highlight falls from the top edge, and a thin
        // bright rim runs round it.
        double open = Math.Clamp((_body - NotchHeight) / (NotchTaskbar.BodyHeight - NotchHeight), 0, 1);
        byte shade = (byte)(140 - 80 * open);
        dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(shade, 12, 12, 16)), null, geometry);
        // The flares at the bottom ends lie outside the blur (it covers the body and the swell only): they take the blur's
        // smoked tint, so the glass reads as one piece.
        var flares = new CombinedGeometry(GeometryCombineMode.Exclude, geometry, new RectangleGeometry(new Rect(_left, top - _lift - 1, _right - _left, _body + _lift + 21)));
        dc.DrawGeometry(FlareTint, null, flares);
        dc.PushClip(geometry);
        var sheen = new LinearGradientBrush(Color.FromArgb(70, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), new Point(0, 0), new Point(0, 1));
        dc.DrawRectangle(sheen, null, new Rect(_left - flare, top - _lift, _right - _left + 2 * flare, Math.Max(1, _body * 0.55 + _lift)));
        dc.Pop();
        dc.DrawGeometry(null, RimPen, geometry);
    }

    // The look (NotchTaskbar.ApplyLook): glass, or solid black.
    public bool Glass { get; set; }
    // The body (without the swell and flares) as just drawn, and the swell as columns over it (left, right, top), in this
    // element's coordinates: the glass's blur covers them (GlassBackdrop).
    public event Action<Rect, List<(double Left, double Right, double Top)>>? BodyDrawn;
    private static readonly Brush FlareTint = FrozenTint();
    private static Brush FrozenTint() { var brush = new SolidColorBrush(Color.FromArgb(110, 22, 18, 18)); brush.Freeze(); return brush; }

    // The swell above the body cut into columns: each spans a stretch of the curve that rises or falls by at most half a pixel,
    // and is as tall as the curve's lowest point there, so the blur stays inside the curve and its steps stay under the rim.
    private List<(double Left, double Right, double Top)> Columns(double top, double corner)
    {
        var columns = new List<(double, double, double)>();
        if (_lift < 0.5) return columns;
        const double Step = 1, Tolerance = 0.5;
        double Y(double x) => top - _lift * Math.Exp(-Math.Pow(x - _x, 2) / (2 * Width_ * Width_));
        double from = _left + corner, to = _right - corner;
        double start = from, low = Y(from), high = low;
        for (double x = from + Step; x <= to + Step / 2; x += Step)
        {
            double y = Y(Math.Min(x, to));
            double nextLow = Math.Max(low, y), nextHigh = Math.Min(high, y);
            if (nextLow - nextHigh > Tolerance || x >= to)
            {
                if (top - low > 0.6) columns.Add((start, Math.Min(x, to), low));
                start = x; low = high = y;
            }
            else { low = nextLow; high = nextHigh; }
        }
        return columns;
    }
    private static readonly Pen RimPen = FrozenPen();

    private static Pen FrozenPen()
    {
        var pen = new Pen(new LinearGradientBrush(Color.FromArgb(150, 255, 255, 255), Color.FromArgb(40, 255, 255, 255), new Point(0, 0), new Point(0, 1)), 1);
        pen.Freeze();
        return pen;
    }
    public void Redraw() => InvalidateVisual();
}
