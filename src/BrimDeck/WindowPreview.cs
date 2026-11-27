using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Native;

namespace BrimDeck;

// The cards that open above an app's button on the notch taskbar while the pointer rests on it: one per window, each with
// the app's icon, the window's title, a close button, and a live picture of the window drawn by the desktop compositor (a DWM
// thumbnail, so it costs the panel nothing to keep current). A click on a card brings its window forward.
//
// The window is an ordinary opaque one with the system's rounded corners: DWM draws thumbnails only into such windows.
internal sealed class WindowPreview : Window
{
    private const double ThumbWidth = 256, ThumbHeight = 144;
    private readonly StackPanel _cards = new()
    {
        Orientation = Orientation.Horizontal, Margin = new Thickness(8 * NotchTaskbar.Scale),
        LayoutTransform = new ScaleTransform(NotchTaskbar.Scale, NotchTaskbar.Scale)
    };
    private readonly List<(IntPtr Thumb, FrameworkElement Area, IntPtr Source)> _thumbs = [];
    private IntPtr _handle;
    public TaskbarApps.App? App { get; private set; }
    public event Action? PointerLeft, PointerEntered;

    public WindowPreview()
    {
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize; ShowInTaskbar = false; Topmost = true; ShowActivated = false;
        Background = Brushes.Black; SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;
        Resources[typeof(TextBlock)] = NotchTaskbar.SingleLine;
        Content = _cards;
        Title = "NotchDeck Preview";
        SourceInitialized += (_, _) =>
        {
            _handle = new WindowInteropHelper(this).Handle;
            const int GwlExStyle = -20;
            SetWindowLongPtr(_handle, GwlExStyle, (IntPtr)(GetWindowLongPtr(_handle, GwlExStyle).ToInt64() | 0x80 | 0x08000000));
            int round = 2; DwmSetWindowAttribute(_handle, 33, ref round, sizeof(int));
            int dark = 1; DwmSetWindowAttribute(_handle, 20, ref dark, sizeof(int));
            // No border colour: the card is black on black.
            int none = unchecked((int)0xFFFFFFFE); DwmSetWindowAttribute(_handle, 34, ref none, sizeof(int));
            HwndSource.FromHwnd(_handle)?.AddHook((IntPtr h, int m, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (m == 0x0021) { handled = true; return (IntPtr)3; }
                return IntPtr.Zero;
            });
        };
        MouseEnter += (_, _) => PointerEntered?.Invoke();
        MouseLeave += (_, _) => PointerLeft?.Invoke();
        LayoutUpdated += (_, _) => PlaceThumbs();
    }

    // Shows the cards for an app's windows centred above a point on screen (physical pixels) along the bar's top edge.
    public void ShowFor(TaskbarApps.App app, Point anchor, Brush text, Action<IntPtr> focus)
    {
        App = app;
        ClearThumbs();
        _cards.Children.Clear();
        foreach (var window in app.Windows.Take(6)) _cards.Children.Add(Card(app, window, text, focus));
        if (!IsVisible) { Opacity = 0; Show(); }
        UpdateLayout();
        double scale = _handle != IntPtr.Zero ? GetDpiForWindow(_handle) / 96.0 : 1;
        Left = anchor.X / scale - ActualWidth / 2;
        Top = anchor.Y / scale - ActualHeight - 10;
        Opacity = 1;
        foreach (var child in _cards.Children.OfType<FrameworkElement>())
            if (child.Tag is (IntPtr source, FrameworkElement area) && DwmRegisterThumbnail(_handle, source, out var thumb) == 0)
                _thumbs.Add((thumb, area, source));
        PlaceThumbs();
    }

    public void HideNow()
    {
        ClearThumbs();
        App = null;
        if (IsVisible) Hide();
    }

    private FrameworkElement Card(TaskbarApps.App app, TaskbarApps.Window window, Brush text, Action<IntPtr> focus)
    {
        var header = new DockPanel { Margin = new Thickness(4, 0, 0, 10), LastChildFill = true };
        var close = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Cursor = Cursors.Arrow,
            Child = new TextBlock { Text = "", FontFamily = TaskbarGlyphs.Font, FontSize = 10, Foreground = text, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        close.MouseEnter += (_, _) => close.Background = new SolidColorBrush(Color.FromRgb(0xC4, 0x2B, 0x1C));
        close.MouseLeave += (_, _) => close.Background = Brushes.Transparent;
        close.MouseLeftButtonUp += (_, e) => { e.Handled = true; PostMessage(window.Handle, 0x0010, IntPtr.Zero, IntPtr.Zero); HideNow(); };
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        if (app.Icon is { } icon)
        {
            var image = new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            DockPanel.SetDock(image, Dock.Left);
            header.Children.Add(image);
        }
        header.Children.Add(new TextBlock
        {
            Text = window.Title, Foreground = text, FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center, Width = ThumbWidth - 56
        });
        // Under the live picture: the app's icon, which shows where the window has no picture (minimized, or not drawn yet).
        var area = new Border
        {
            Width = ThumbWidth, Height = ThumbHeight, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.FromRgb(0x2B, 0x2B, 0x2B)),
            Child = app.Icon is { } big ? new Image { Source = big, Width = 40, Height = 40, Opacity = 0.9 } : null
        };
        var panel = new StackPanel();
        panel.Children.Add(header);
        panel.Children.Add(area);
        var card = new Border { Child = panel, Padding = new Thickness(12), CornerRadius = new CornerRadius(12), Background = Brushes.Transparent, Tag = (window.Handle, (FrameworkElement)area) };
        card.MouseEnter += (_, _) => card.Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F));
        card.MouseLeave += (_, _) => card.Background = Brushes.Transparent;
        card.MouseLeftButtonUp += (_, _) => { HideNow(); focus(window.Handle); };
        return card;
    }

    // Fits each window's picture into its card, keeping its proportions, in the window's physical pixels.
    private void PlaceThumbs()
    {
        if (_handle == IntPtr.Zero || _thumbs.Count == 0) return;
        double scale = GetDpiForWindow(_handle) / 96.0;
        foreach (var (thumb, area, _) in _thumbs)
        {
            if (!area.IsLoaded || PresentationSource.FromVisual(area) is null) continue;
            // The card's area as drawn in the window, after the cards' scale.
            var bounds = area.TransformToAncestor(this).TransformBounds(new Rect(0, 0, ThumbWidth, ThumbHeight));
            DwmQueryThumbnailSourceSize(thumb, out var size);
            double w = bounds.Width, h = bounds.Height;
            if (size.cx > 0 && size.cy > 0)
            {
                double fit = Math.Min(bounds.Width / size.cx, bounds.Height / size.cy);
                w = size.cx * fit; h = size.cy * fit;
            }
            double x = bounds.X + (bounds.Width - w) / 2, y = bounds.Y + (bounds.Height - h) / 2;
            var props = new DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = 0x1 | 0x4 | 0x8 | 0x10,
                rcDestination = new RECT { Left = (int)(x * scale), Top = (int)(y * scale), Right = (int)((x + w) * scale), Bottom = (int)((y + h) * scale) },
                opacity = 255, fVisible = true, fSourceClientAreaOnly = false
            };
            DwmUpdateThumbnailProperties(thumb, ref props);
        }
    }

    private void ClearThumbs()
    {
        foreach (var (thumb, _, _) in _thumbs) DwmUnregisterThumbnail(thumb);
        _thumbs.Clear();
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_THUMBNAIL_PROPERTIES
    {
        public int dwFlags; public RECT rcDestination; public RECT rcSource; public byte opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
    }
    [DllImport("dwmapi")] private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumb);
    [DllImport("dwmapi")] private static extern int DwmUnregisterThumbnail(IntPtr thumb);
    [DllImport("dwmapi")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES props);
    [DllImport("dwmapi")] private static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SIZE size);
    [DllImport("dwmapi")] private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("user32")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);
}

// Windows 11's own icon font for the system glyphs the bar draws, with the Windows 10 one behind it.
internal static class TaskbarGlyphs
{
    public static readonly FontFamily Font = new("Segoe Fluent Icons, Segoe MDL2 Assets");
}
