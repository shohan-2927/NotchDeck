using System.Windows;
using System.Windows.Controls;
using BrimDeck.Core;

namespace BrimDeck;

public sealed partial class SettingsWindow
{
    internal const int TaskbarSettingsPage = 19;

    // The notch taskbar (NotchTaskbar): on or off, whether it hides Windows' taskbar, and what it shows.
    private void TaskbarSettings()
    {
        var details = new StackPanel { Visibility = S.NotchTaskbar ? Visibility.Visible : Visibility.Collapsed };
        var on = Toggle(Loc.T("刘海任务栏", "Notch taskbar"), S.NotchTaskbar, value =>
        {
            if (S.NotchTaskbar != value) Change(s => s.NotchTaskbar = value);
            details.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }, help: Loc.T("用刘海样式的任务栏完全取代 Windows 任务栏，包含开始、固定和打开的应用、正在播放的歌曲、通知区域、快速设置和时钟。开启期间 Windows 任务栏不会出现；关闭它或退出 NotchDeck 会恢复 Windows 任务栏。",
            "Replaces the Windows taskbar with a notch-style taskbar along the bottom of your main display, with Start, pinned and open apps, the song playing, the notification area, quick settings and the clock. The Windows taskbar stays hidden while it is on; turning it off or quitting NotchDeck brings it back."));
        var top = new StackPanel();
        top.Children.Add(on);
        Group(top);

        SectionTitle(Loc.T("显示", "Show"));
        details.Children.Add(Toggle(Loc.T("液态玻璃样式", "Liquid glass style"), S.NotchTaskbarGlass,
            value => Change(s => s.NotchTaskbarGlass = value), help:
            Loc.T("开启后，任务栏像玻璃一样透出模糊的桌面，边缘带有高光。关闭后使用纯黑样式。",
                "When on, the taskbar is glass: the desktop shows through it blurred, with a bright rim along its edge. When off, it's solid black.")));
        details.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
        details.Children.Add(Toggle(Loc.T("不使用时自动隐藏", "Hide automatically when not in use"), S.NotchTaskbarAutoHide,
            value => Change(s => s.NotchTaskbarAutoHide = value), help:
            Loc.T("开启后，任务栏不使用时会收起为底部的小刘海，鼠标移到屏幕底部时展开。最大化的窗口会占满整个屏幕。",
                "When on, the taskbar draws back into a small notch at the bottom of the screen while you are not using it, and opens when the pointer reaches the bottom edge. Maximized windows then use the whole screen.")));
        details.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
        details.Children.Add(Toggle(Loc.T("显示正在播放的歌曲", "Show the song playing"), S.NotchTaskbarShowsMusic,
            value => Change(s => s.NotchTaskbarShowsMusic = value), help:
            Loc.T("需要在面板中开启音乐。", "Needs music turned on in the panel.")));
        details.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
        details.Children.Add(Toggle(Loc.T("时钟显示秒", "Show seconds on the clock"), S.NotchTaskbarShowsSeconds,
            value => Change(s => s.NotchTaskbarShowsSeconds = value)));
        Group(details);
    }
}
