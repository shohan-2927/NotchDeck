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
        }, help: Loc.T("在主显示器底部显示一个刘海样式的任务栏，包含开始、固定和打开的应用、正在播放的歌曲、通知区域、快速设置和时钟。关闭它或退出 BrimDeck 会恢复 Windows 任务栏。",
            "Shows a notch-style taskbar along the bottom of your main display, with Start, pinned and open apps, the song playing, the notification area, quick settings and the clock. Turning it off or quitting BrimDeck brings back the Windows taskbar."));
        var top = new StackPanel();
        top.Children.Add(on);
        Group(top);

        SectionTitle(Loc.T("显示", "Show"));
        details.Children.Add(Toggle(Loc.T("隐藏 Windows 任务栏", "Hide the Windows taskbar"), S.NotchTaskbarHidesWindowsTaskbar,
            value => Change(s => s.NotchTaskbarHidesWindowsTaskbar = value), help:
            Loc.T("开启后，刘海任务栏显示时会隐藏 Windows 自带的任务栏。按 Windows 键仍可打开开始菜单。",
                "When on, the Windows taskbar is hidden while the notch taskbar is shown. The Windows key still opens Start.")));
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
