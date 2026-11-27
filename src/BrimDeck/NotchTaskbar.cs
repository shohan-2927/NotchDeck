using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// A taskbar drawn as a notch along the bottom edge of the primary screen (DeckSettings.NotchTaskbar), in the panel's own
// surface: the island's outline turned upside down, so its shoulders flare into the screen's bottom edge.
//
// From left to right: Start, the pinned and open apps (TaskbarApps), the song playing with its play/pause button, the
// notification area's hidden icons, quick settings, and the clock with the date, which opens the notification centre.
//
// The window is registered as an application desktop toolbar (SHAppBarMessage) along the bottom edge: Windows keeps the
// strip out of the work area, so maximized windows stop above the bar as they do above Windows' taskbar, and it tells the
// bar when an app goes full screen on its monitor, where the bar steps aside. The window never takes the focus
// (WS_EX_NOACTIVATE): a click on an app still knows which window was in front, and the app it brings forward gets the focus.
internal sealed class NotchTaskbar : Window
{
    private const double BarHeight = 48, Shoulder = 12, IconSize = 24, ButtonSize = 40;
    private const int AbmNew = 0, AbmRemove = 1, AbmQueryPos = 2, AbmSetPos = 3, AbeBottom = 3;
    private const int AbnPosChanged = 1, AbnFullScreenApp = 2;

    private readonly App _app;
    private readonly IslandBorder _island = new() { ShoulderRadius = Shoulder, CornerRadius = new CornerRadius(14) };
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _apps = new() { Orientation = Orientation.Horizontal };
    private readonly StackPanel _music = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _time = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly TextBlock _date = new() { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private IntPtr _handle;
    private uint _callback;
    private bool _registered, _fullscreen;
    private IntPtr _lastFront;
    private string _appsSignature = "";
    private Brush _text = Brushes.White, _muted = Brushes.Gray, _accent = Brushes.DodgerBlue, _hover = Brushes.Transparent;

    public NotchTaskbar(App app)
    {
        _app = app;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; AllowsTransparency = true;
        Background = Brushes.Transparent; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        Title = "BrimDeck Taskbar";
        UseLayoutRounding = true; SnapsToDevicePixels = true;
        Fonts.Publish(Resources);
        FontFamily = Fonts.Of(UiFontRole.Text);

        // The island's outline is drawn for a notch hanging from the top edge; turned over, it rises from the bottom edge.
        _island.RenderTransformOrigin = new Point(0.5, 0.5);
        _island.RenderTransform = new ScaleTransform(1, -1);
        var notch = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        notch.Children.Add(_island);
        _row.Margin = new Thickness(Shoulder + 10, 0, Shoulder + 10, 0);
        notch.Children.Add(_row);
        Content = notch;

        _tick.Tick += (_, _) => Tick();
        SourceInitialized += (_, _) => Initialize();
        Closed += (_, _) => Shutdown();
        app.MediaChanged += UpdateMusic;
        ApplyTheme();
    }

    // The panel's theme changed (App.ApplyPanelTheme), or the settings did.
    public void ApplyTheme()
    {
        double scale = _handle != IntPtr.Zero ? GetDpiForWindow(_handle) / 96.0 : 1;
        _island.Background = UI.Brush(PanelTheme.Hex("surface"));
        PanelTheme.Dress(_island, null, scale);
        PanelTheme.Main.Text(this);
        _text = UI.Brush(PanelTheme.Hex("textPrimary"));
        _muted = UI.Brush(PanelTheme.Hex("textSecondary"));
        _accent = UI.Brush(PanelTheme.Hex("accent"));
        var hover = PanelTheme.ColorOf("textPrimary"); hover.A = 0x22;
        _hover = new SolidColorBrush(hover); _hover.Freeze();
        _time.Foreground = _text; _date.Foreground = _muted;
        Build();
    }

    private void Initialize()
    {
        _handle = new WindowInteropHelper(this).Handle;
        const int GwlExStyle = -20;
        const long WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;
        SetWindowLongPtr(_handle, GwlExStyle, (IntPtr)(GetWindowLongPtr(_handle, GwlExStyle).ToInt64() | WsExToolWindow | WsExNoActivate));
        HwndSource.FromHwnd(_handle)?.AddHook(Hook);
        _callback = RegisterWindowMessage("BrimDeck.NotchTaskbar");
        var data = Data(); data.uCallbackMessage = _callback;
        _registered = SHAppBarMessage(AbmNew, ref data) != UIntPtr.Zero;
        Place();
        if (_app.Settings.NotchTaskbarHidesWindowsTaskbar) WindowsTaskbar.Hide();
        ApplyTheme();
        Tick();
        _tick.Start();
    }

    private void Shutdown()
    {
        _tick.Stop();
        _app.MediaChanged -= UpdateMusic;
        if (_registered) { var data = Data(); SHAppBarMessage(AbmRemove, ref data); _registered = false; }
        WindowsTaskbar.Restore();
    }

    // Takes the strip along the bottom of the primary screen, in physical pixels, and moves the window onto it.
    private void Place()
    {
        if (_handle == IntPtr.Zero) return;
        var screen = Displays.Current().FirstOrDefault(d => d.Primary) ?? Displays.Current().FirstOrDefault();
        if (screen is null) return;
        double scale = GetDpiForWindow(_handle) / 96.0;
        int height = (int)Math.Ceiling(BarHeight * scale);
        var b = screen.Bounds;
        var data = Data();
        data.uEdge = AbeBottom;
        data.rc = new WindowsTaskbar.RECT { Left = (int)b.Left, Right = (int)b.Right, Top = (int)b.Bottom - height, Bottom = (int)b.Bottom };
        if (_registered)
        {
            SHAppBarMessage(AbmQueryPos, ref data);
            // Another bar along the edge may have moved the bottom up: the bar keeps its own height above it.
            data.rc.Top = data.rc.Bottom - height;
            SHAppBarMessage(AbmSetPos, ref data);
        }
        const uint SwpNoActivate = 0x10;
        SetWindowPos(_handle, new IntPtr(-1), data.rc.Left, data.rc.Top, data.rc.Right - data.rc.Left, data.rc.Bottom - data.rc.Top, SwpNoActivate);
    }

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        const int WmDisplayChange = 0x007E, WmDpiChanged = 0x02E0, WmMouseActivate = 0x0021, MaNoActivate = 3;
        if (_callback != 0 && message == _callback)
        {
            switch ((int)w)
            {
                case AbnPosChanged: Place(); break;
                case AbnFullScreenApp:
                    _fullscreen = l != IntPtr.Zero;
                    Visibility = _fullscreen ? Visibility.Hidden : Visibility.Visible;
                    break;
            }
            handled = true;
        }
        else if (message is WmDisplayChange) Dispatcher.BeginInvoke(Place, DispatcherPriority.Background);
        else if (message is WmDpiChanged) Dispatcher.BeginInvoke(() => { Place(); ApplyTheme(); }, DispatcherPriority.Background);
        else if (message == WmMouseActivate) { handled = true; return (IntPtr)MaNoActivate; }
        return IntPtr.Zero;
    }

    private WindowsTaskbar.APPBARDATA Data() => new() { cbSize = Marshal.SizeOf<WindowsTaskbar.APPBARDATA>(), hWnd = _handle };

    private void Tick()
    {
        var front = TaskbarApps.Foreground();
        if (front != _handle && front != IntPtr.Zero) _lastFront = front;
        WindowsTaskbar.Keep();
        var now = DateTime.Now;
        _time.Text = now.ToString(_app.Settings.NotchTaskbarShowsSeconds ? "T" : "t");
        _date.Text = now.ToString("d");
        RefreshApps();
    }

    private void RefreshApps()
    {
        var apps = TaskbarApps.Current(_handle);
        var signature = string.Join("|", apps.Select(a => a.Key + ":" + string.Join(",", a.Windows.Select(w => w.Handle))))
            + "#" + _lastFront;
        if (signature == _appsSignature) return;
        _appsSignature = signature;
        _apps.Children.Clear();
        foreach (var app in apps) _apps.Children.Add(AppButton(app));
    }

    private void Build()
    {
        _row.Children.Clear();
        _row.Children.Add(Clickable(StartGlyph(), () => TaskbarApps.WindowsKey(), Loc.T("开始", "Start")));
        _row.Children.Add(Divider());
        _row.Children.Add(_apps);
        _row.Children.Add(_music);
        _row.Children.Add(Divider());
        _row.Children.Add(Clickable(Glyph("M 3,10 L 8,5 L 13,10", 16), WindowsTaskbar.ShowHiddenIcons, Loc.T("显示隐藏的图标", "Show hidden icons")));
        _row.Children.Add(Clickable(QuickSettingsGlyph(), () => TaskbarApps.WindowsKey(0x41), Loc.T("快速设置", "Quick settings")));
        // The time and date are kept across rebuilds (Tick writes them), so they leave the clock they were in first.
        (_time.Parent as Panel)?.Children.Clear();
        var clock = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 6, 0) };
        clock.Children.Add(_time); clock.Children.Add(_date);
        _row.Children.Add(Clickable(clock, () => TaskbarApps.WindowsKey(0x4E), Loc.T("通知和日历", "Notifications and calendar"), width: double.NaN));
        _appsSignature = "";
        RefreshApps();
        UpdateMusic();
    }

    private FrameworkElement AppButton(TaskbarApps.App app)
    {
        bool running = app.Windows.Count > 0;
        bool front = app.Windows.Any(w => w.Handle == _lastFront);
        var face = new Grid { Width = ButtonSize, Height = ButtonSize };
        face.Children.Add(app.Icon is { } icon
            ? new Image { Source = icon, Width = IconSize, Height = IconSize, Stretch = Stretch.Uniform }
            : new TextBlock { Text = app.Name.Length > 0 ? app.Name[..1].ToUpperInvariant() : "?", Foreground = _text, FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        RenderOptions.SetBitmapScalingMode(face, BitmapScalingMode.HighQuality);
        if (running)
            face.Children.Add(new Border
            {
                Height = 3, Width = front ? 16 : 6, CornerRadius = new CornerRadius(1.5),
                Background = front ? _accent : _muted, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 2)
            });
        string tip = running && app.Windows.Count == 1 ? app.Windows[0].Title : app.Name;
        var button = Clickable(face, () => TaskbarApps.Activate(app, _lastFront), tip, width: ButtonSize);
        button.MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) TaskbarApps.Launch(app); };
        var menu = new ContextMenu();
        if (app.Shortcut is not null || app.Path.Length > 0) menu.Items.Add(MenuItem(running ? Loc.T("新窗口", "New window") : Loc.T("打开", "Open"), () => TaskbarApps.Launch(app)));
        if (running) menu.Items.Add(MenuItem(app.Windows.Count > 1 ? Loc.T("关闭所有窗口", "Close all windows") : Loc.T("关闭窗口", "Close window"), () => TaskbarApps.Close(app)));
        if (menu.Items.Count > 0) button.ContextMenu = menu;
        return button;
    }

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
        var glyph = playing ? Glyph("M 5,3 V 13 M 11,3 V 13", 14, thickness: 2.2) : Filled("M 4,2.5 L 13,8 L 4,13.5 Z", 14);
        string id = track.Id;
        _music.Children.Add(Clickable(glyph, () => { if (_app.Media is { } media) _ = media.CommandAsync(id, MediaCommand.PlayPause); },
            playing ? Loc.T("暂停", "Pause") : Loc.T("播放", "Play"), width: 32));
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 200, Margin = new Thickness(2, 0, 8, 0) };
        text.Children.Add(new TextBlock { Text = track.Title, Foreground = _text, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
        if (track.Artist.Length > 0)
            text.Children.Add(new TextBlock { Text = track.Artist, Foreground = _muted, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis });
        _music.Children.Add(text);
    }

    // A face that reacts to the pointer like the taskbar's buttons: a soft fill on hover, and the action on a left click.
    private Border Clickable(UIElement content, Action click, string tip, double width = ButtonSize)
    {
        var border = new Border
        {
            Child = content, Height = ButtonSize, MinWidth = double.IsNaN(width) ? 0 : width, CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent, Margin = new Thickness(1, 0, 1, 0), ToolTip = tip, Cursor = Cursors.Arrow,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!double.IsNaN(width)) border.Width = width;
        System.Windows.Automation.AutomationProperties.SetName(border, tip);
        border.MouseEnter += (_, _) => border.Background = _hover;
        border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
        border.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return border;
    }

    private Border Divider() => new() { Width = 1, Height = 22, Background = _muted, Opacity = 0.35, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };

    private UIElement StartGlyph()
    {
        var grid = new Grid { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var (x, y) in new[] { (0, 0), (10, 0), (0, 10), (10, 10) })
            grid.Children.Add(new Rectangle { Width = 8, Height = 8, RadiusX = 1, RadiusY = 1, Fill = _accent, HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(x, y, 0, 0) });
        return grid;
    }

    // Wi-Fi arcs and a speaker, as Windows' quick settings button shows them.
    private UIElement QuickSettingsGlyph()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(Glyph("M 1,6 A 10,10 0 0 1 15,6 M 3.5,8.5 A 6.5,6.5 0 0 1 12.5,8.5 M 6,11 A 3,3 0 0 1 10,11 M 8,13.5 V 13.6", 16));
        row.Children.Add(new Border { Width = 4 });
        row.Children.Add(Glyph("M 1.5,6 H 4.5 L 8.5,2.5 V 13.5 L 4.5,10 H 1.5 Z M 11,5.5 A 3.5,3.5 0 0 1 11,10.5 M 13,3.5 A 6,6 0 0 1 13,12.5", 16));
        return row;
    }

    private Path Glyph(string data, double size, double thickness = 1.5) => new()
    {
        Data = Geometry.Parse(data), Stroke = _text, StrokeThickness = thickness, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round, Width = size, Height = size, Stretch = Stretch.None,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    private Path Filled(string data, double size) => new()
    {
        Data = Geometry.Parse(data), Fill = _text, Width = size, Height = size, Stretch = Stretch.None,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };

    [DllImport("shell32")] private static extern UIntPtr SHAppBarMessage(int message, ref WindowsTaskbar.APPBARDATA data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}
