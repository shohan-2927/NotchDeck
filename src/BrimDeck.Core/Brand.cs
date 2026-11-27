using System.IO;

namespace BrimDeck.Core;

// NotchDeck: this fork of BrimDeck (by MoFeng2223), with a notch taskbar and liquid glass. Its identity on Windows is its own,
// so that it and an installed BrimDeck never share a data folder, an instance lock, a startup entry, an installer entry or an
// update source. The code keeps BrimDeck's names inside (namespaces, assembly), which users never see.
public static class Brand
{
    public const string Name = "NotchDeck";
    public const string Author = "Shohan";
    public const string Repository = "https://github.com/shohan-2927/NotchDeck";
    public const string Upstream = "https://github.com/MoFeng2223/BrimDeck";
    // Must match AppId in scripts/Publish-NotchDeck.ps1; Inno Setup registers the uninstall entry as "<AppId>_is1".
    public const string InstallerAppId = "{E323E555-9BA0-443D-A858-2B622B4F4176}";
    public const string AppUserModelId = "NotchDeck.Desktop";
    // The value under HKCU\...\Run that starts it with Windows, and the prefix of its instance lock and wake-up event.
    public const string RunValue = "NotchDeck";
    public const string InstancePrefix = "NotchDeck";

    // %LOCALAPPDATA%\NotchDeck: settings, themes, caches and logs.
    public static string DataFolder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);
    // BrimDeck's own data folder, whose settings a first start of NotchDeck takes over (App.TakeOverBrimDeckData).
    public static string UpstreamDataFolder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrimDeck");
}
