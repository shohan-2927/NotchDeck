using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace BrimDeck.Native;

// The apps the notch taskbar shows: the ones pinned to Windows' taskbar, then the ones with a window on the taskbar, one button
// per application. A pinned app that runs keeps its pinned place.
//
// Pinned apps are read from the shortcuts Windows keeps for them (User Pinned\TaskBar). Apps pinned from the Store or as
// packaged apps have no shortcut there, so they show only while they run.
internal static class TaskbarApps
{
    internal sealed record Window(IntPtr Handle, string Title);

    // Key: what groups windows into one button (the executable path, or the window itself for a window with no readable path).
    internal sealed class App
    {
        public required string Key { get; init; }
        public required string Name { get; init; }
        public string Path { get; init; } = "";
        // The app's own identity (AppUserModelID), when it sets one: what Windows' taskbar groups windows by.
        public string AppId { get; init; } = "";
        // The pinned shortcut, launched when the app has no window.
        public string? Shortcut { get; init; }
        public List<Window> Windows { get; } = [];
        public BitmapSource? Icon { get; set; }
    }

    private static readonly string PinnedFolder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");
    private static readonly Dictionary<string, BitmapSource?> FileIcons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (DateTime Written, string Target)> Shortcuts = new(StringComparer.OrdinalIgnoreCase);

    public static List<App> Current(IntPtr own)
    {
        var apps = new List<App>();
        var byPath = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
        foreach (var (shortcut, target, appId, icon) in PinnedApps())
        {
            var app = new App
            {
                // A web app's shortcut starts its browser: it is told apart by its identity, not the browser's path.
                Key = IsWebApp(appId) ? "appid:" + appId : target.Length > 0 ? target : shortcut,
                Name = System.IO.Path.GetFileNameWithoutExtension(shortcut),
                Path = target,
                AppId = appId,
                Shortcut = shortcut,
                Icon = icon
            };
            if (byPath.TryAdd(app.Key, app)) apps.Add(app);
        }

        var seenProcesses = new HashSet<uint>();
        var seenWindows = new HashSet<IntPtr>();
        EnumWindows((window, _) =>
        {
            if (window == own || !OnTaskbar(window)) return true;
            int length = GetWindowTextLength(window);
            var title = new StringBuilder(length + 1);
            GetWindowText(window, title, title.Capacity);
            GetWindowThreadProcessId(window, out var pid);
            seenProcesses.Add(pid);
            seenWindows.Add(window);
            var (name, path) = pid == 0 ? ("", "") : ProcessOf(pid);
            // Packaged apps draw inside ApplicationFrameHost: each window is an app of its own, named by its title.
            bool frameHost = path.EndsWith("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);
            string key = path.Length > 0 && !frameHost ? path : "window:" + window;
            App? app = null;
            // Windows groups by the identity a window declares before the program it belongs to: a web app (YouTube installed
            // from Brave) runs in the browser's program but is an app of its own, with its own button, and joins its pinned
            // shortcut, which declares the same identity.
            string appId = WindowAppId(window);
            if (appId.Length > 0 && apps.FirstOrDefault(a => a.Shortcut is not null && string.Equals(a.AppId, appId, StringComparison.OrdinalIgnoreCase)) is { } pinnedApp)
                app = pinnedApp;
            else if (IsWebApp(appId))
            {
                key = "appid:" + appId;
                if (!byPath.TryGetValue(key, out app))
                {
                    app = new App { Key = key, Name = title.ToString(), AppId = appId };
                    byPath[key] = app; apps.Add(app);
                }
                // The window's own icon is the web app's; the program's would be the browser's.
                app.Icon ??= WindowIcon(window);
            }
            // A pinned app whose shortcut points elsewhere than the running program (an updater's launcher, a versioned
            // folder) is still the same app when the file or the name matches.
            if (app is null && !byPath.TryGetValue(key, out app) && !frameHost && path.Length > 0)
            {
                var file = System.IO.Path.GetFileName(path);
                var friendly = FriendlyName(path, name);
                app = apps.FirstOrDefault(a => a.Shortcut is not null && a.Windows.Count == 0 && a.Path.Length > 0
                        && !Browsers.Contains(System.IO.Path.GetFileName(a.Path))
                        && string.Equals(System.IO.Path.GetFileName(a.Path), file, StringComparison.OrdinalIgnoreCase))
                    ?? apps.FirstOrDefault(a => a.Shortcut is not null && a.Windows.Count == 0
                        && (string.Equals(a.Name, friendly, StringComparison.OrdinalIgnoreCase) || string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)));
                if (app is not null) byPath[key] = app;
            }
            if (app is null)
            {
                app = new App
                {
                    Key = key,
                    Name = frameHost || name.Length == 0 ? title.ToString() : FriendlyName(path, name),
                    Path = frameHost ? "" : path,
                };
                byPath[key] = app; apps.Add(app);
            }
            if (!FirstSeen.ContainsKey(app.Key)) FirstSeen[app.Key] = ++_seen;
            app.Windows.Add(new Window(window, title.ToString()));
            // A Store app's icon comes from its package, as Windows' taskbar and Start show it: its program file may hold no icon
            // (a generic one with a lock comes back) or a tile made for another place. Otherwise the program's icon, as
            // Windows' taskbar shows a grouped app: a window's own icon can be made for a light title bar and vanish on the bar.
            if (app.Icon is null && pid != 0 && PackageAppId(pid) is { Length: > 0 } package) app.Icon = PackageIcon(package, path);
            app.Icon ??= (app.Path.Length > 0 ? FileIcon(app.Path) : null) ?? WindowIcon(window);
            return true;
        }, IntPtr.Zero);
        // Windows come in stacking order, which changes with every switch; apps that are not pinned keep the order they
        // first appeared in, as on Windows' taskbar. Apps that closed are forgotten.
        foreach (var gone in FirstSeen.Keys.Where(key => !byPath.ContainsKey(key)).ToList()) FirstSeen.Remove(gone);
        foreach (var gone in Processes.Keys.Where(pid => !seenProcesses.Contains(pid)).ToList()) Processes.Remove(gone);
        foreach (var gone in Packages.Keys.Where(pid => !seenProcesses.Contains(pid)).ToList()) Packages.Remove(gone);
        foreach (var gone in WindowAppIds.Keys.Where(w => !seenWindows.Contains(w)).ToList()) WindowAppIds.Remove(gone);
        int pinned = apps.Count(a => a.Shortcut is not null);
        return [.. apps.Take(pinned), .. apps.Skip(pinned).OrderBy(a => FirstSeen.GetValueOrDefault(a.Key, long.MaxValue))];
    }
    private static readonly Dictionary<string, long> FirstSeen = new(StringComparer.OrdinalIgnoreCase);
    private static long _seen;

    // The package app id of a process that runs as a Store (packaged) app ("Publisher.App_hash!App"), "" for any other.
    private static readonly Dictionary<uint, string> Packages = [];
    private static string PackageAppId(uint pid)
    {
        if (Packages.TryGetValue(pid, out var known)) return known;
        string id = "";
        var process = OpenProcess(0x1000, false, pid);
        if (process != IntPtr.Zero)
        {
            try
            {
                uint length = 256;
                var text = new StringBuilder((int)length);
                if (GetApplicationUserModelId(process, ref length, text) == 0) id = text.ToString();
            }
            finally { CloseHandle(process); }
        }
        return Packages[pid] = id;
    }

    // A packaged app's icon as Windows' dark taskbar shows it: the app list logo its manifest names (Square44x44Logo) in the
    // variant made for dark surfaces ("altform-unplated"), at a size near the bar's. A package without that variant gets the
    // icon of its entry in the Apps folder, as Start shows it.
    private static BitmapSource? PackageIcon(string appId, string program)
    {
        string cacheKey = "package:" + appId;
        if (FileIcons.TryGetValue(cacheKey, out var known)) return known;
        BitmapSource? image = UnplatedLogo(appId, program);
        if (image is null && SHParseDisplayName(@"shell:AppsFolder\" + appId, IntPtr.Zero, out var item, 0, out _) == 0 && item != IntPtr.Zero)
        {
            try
            {
                const uint ShgfiIcon = 0x100, ShgfiPidl = 0x8, ShgfiLargeIcon = 0;
                var info = new SHFILEINFO();
                if (SHGetFileInfo(item, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), ShgfiIcon | ShgfiPidl | ShgfiLargeIcon) != IntPtr.Zero && info.hIcon != IntPtr.Zero)
                    image = FromIcon(info.hIcon, own: true);
            }
            finally { Marshal.FreeCoTaskMem(item); }
        }
        FileIcons[cacheKey] = image;
        return image;
    }

    private static BitmapSource? UnplatedLogo(string appId, string program)
    {
        try
        {
            // The package's folder: the one under WindowsApps that holds the program.
            int at = program.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            int end = program.IndexOf('\\', at + 13);
            if (end < 0) return null;
            string root = program[..end];
            var manifest = System.Xml.Linq.XDocument.Load(System.IO.Path.Combine(root, "AppxManifest.xml"));
            string id = appId.Contains('!') ? appId[(appId.IndexOf('!') + 1)..] : "";
            var application = manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Application" && (string?)e.Attribute("Id") == id)
                ?? manifest.Descendants().FirstOrDefault(e => e.Name.LocalName == "Application");
            var logo = application?.Descendants().FirstOrDefault(e => e.Name.LocalName == "VisualElements")?.Attribute("Square44x44Logo")?.Value;
            if (string.IsNullOrEmpty(logo)) return null;
            string folder = System.IO.Path.GetDirectoryName(System.IO.Path.Combine(root, logo))!, name = System.IO.Path.GetFileNameWithoutExtension(logo);
            if (!Directory.Exists(folder)) return null;
            // "AppList.targetsize-48_altform-unplated.png": the smallest at least 40 pixels, else the largest there is.
            var sizes = Directory.GetFiles(folder, name + ".targetsize-*_altform-unplated.png")
                .Select(file => (File: file, Size: int.TryParse(System.IO.Path.GetFileName(file)[(name.Length + 12)..].Split('_')[0], out var s) ? s : 0))
                .Where(c => c.Size > 0).OrderBy(c => c.Size).ToList();
            if (sizes.Count == 0) return null;
            var chosen = sizes.FirstOrDefault(c => c.Size >= 40);
            if (chosen.File is null) chosen = sizes[^1];
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(chosen.File);
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException or NotSupportedException or ArgumentException) { return null; }
    }

    // Chromium browsers (Chrome, Edge, Brave) give each installed web app an identity of "<browser>._crx_<app id>".
    private static bool IsWebApp(string appId) => appId.Contains("._crx_", StringComparison.OrdinalIgnoreCase);

    // A window's AppUserModelID, kept while the window lives once it has one (a browser sets it a moment after the window
    // appears, so a window without one yet is asked again).
    private static readonly Dictionary<IntPtr, string> WindowAppIds = [];
    private static string WindowAppId(IntPtr window)
    {
        if (WindowAppIds.TryGetValue(window, out var known)) return known;
        var id = "";
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(window, ref iid, out var store) == 0) { id = ReadAppId(store); Marshal.ReleaseComObject(store); }
        if (id.Length > 0) WindowAppIds[window] = id;
        return id;
    }

    private static string ShortcutAppId(string shortcut)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreFromParsingName(shortcut, IntPtr.Zero, 0, ref iid, out var store) != 0) return "";
        try { return ReadAppId(store); } finally { Marshal.ReleaseComObject(store); }
    }

    private static string ReadAppId(IPropertyStore store)
    {
        // PKEY_AppUserModel_ID; a string comes back as VT_LPWSTR (31).
        var key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
        try
        {
            store.GetValue(ref key, out var value);
            try { return value.vt == 31 && value.p != IntPtr.Zero ? Marshal.PtrToStringUni(value.p) ?? "" : ""; }
            finally { PropVariantClear(ref value); }
        }
        catch (COMException) { return ""; }
    }

    // A process's name and executable, read once while it has windows: opening the process for its path on every refresh
    // costs more than the rest of the refresh together. Forgotten when its windows are gone (its id may be reused).
    private static readonly Dictionary<uint, (string Name, string Path)> Processes = [];
    private static (string Name, string Path) ProcessOf(uint pid)
    {
        if (Processes.TryGetValue(pid, out var known)) return known;
        return Processes[pid] = AppIdentity.NameAndPath((int)pid);
    }

    // The pinned apps with their icons, read again only when the pinned folder changes (pinning or unpinning writes it) or a
    // minute has passed (the order alone may change in the registry).
    private static List<(string Shortcut, string Target, string AppId, BitmapSource? Icon)> _pinned = [];
    private static DateTime _pinnedFolderWritten, _pinnedRead;
    private static List<(string Shortcut, string Target, string AppId, BitmapSource? Icon)> PinnedApps()
    {
        DateTime written;
        try { written = Directory.Exists(PinnedFolder) ? Directory.GetLastWriteTimeUtc(PinnedFolder) : default; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { written = default; }
        if (written == _pinnedFolderWritten && DateTime.UtcNow - _pinnedRead < TimeSpan.FromMinutes(1)) return _pinned;
        _pinnedFolderWritten = written; _pinnedRead = DateTime.UtcNow;
        _pinned = [.. Pinned().Select(p =>
        {
            // The program's own icon: the shortcut's carries the shortcut arrow. A shortcut to something other than a program
            // (a web app's launcher with arguments still points at its browser) keeps the shortcut's icon, which is its own.
            bool program = p.Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(p.Target) && !Browsers.Contains(System.IO.Path.GetFileName(p.Target));
            return (p.Shortcut, p.Target, ShortcutAppId(p.Shortcut), program ? FileIcon(p.Target) ?? FileIcon(p.Shortcut) : FileIcon(p.Shortcut, noArrow: true));
        })];
        return _pinned;
    }

    // Whether Windows' taskbar would show a button for the window: visible, not cloaked (another virtual desktop, a suspended
    // packaged app), with a title, and either unowned or marked as an app window, and not a tool window.
    private static bool OnTaskbar(IntPtr window)
    {
        const int GwOwner = 4, GwlExStyle = -20;
        const long WsExToolWindow = 0x80, WsExAppWindow = 0x40000, WsExNoActivate = 0x08000000;
        if (!IsWindowVisible(window) || GetWindowTextLength(window) == 0) return false;
        long ex = GetWindowLongPtr(window, GwlExStyle).ToInt64();
        bool appWindow = (ex & WsExAppWindow) != 0;
        if (!appWindow && ((ex & WsExToolWindow) != 0 || (ex & WsExNoActivate) != 0 || GetWindow(window, GwOwner) != IntPtr.Zero)) return false;
        if (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        var name = new StringBuilder(64);
        GetClassName(window, name, name.Capacity);
        return name.ToString() is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }

    // The program's description (its version resource), read from disk once per program.
    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.OrdinalIgnoreCase);
    private static string FriendlyName(string path, string fallback)
    {
        if (!Descriptions.TryGetValue(path, out var description))
        {
            description = "";
            try { var info = FileVersionInfo.GetVersionInfo(path); if (!string.IsNullOrWhiteSpace(info.FileDescription)) description = info.FileDescription.Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            Descriptions[path] = description;
        }
        return description.Length > 0 ? description : fallback;
    }

    // The pinned shortcuts in Windows' order (the folder's order is close to it; the exact order is kept in the registry in a
    // format of its own) and the program each opens.
    private static IEnumerable<(string Shortcut, string Target)> Pinned()
    {
        string[] files;
        try { files = Directory.Exists(PinnedFolder) ? Directory.GetFiles(PinnedFolder, "*.lnk") : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { files = []; }
        var order = PinnedOrder();
        foreach (var file in files.OrderBy(f => order.AsSpan().IndexOf(Encoding.Unicode.GetBytes(System.IO.Path.GetFileName(f))) is var at and >= 0 ? at : int.MaxValue)
                     .ThenBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            // File Explorer's own window is explorer.exe, which also draws the desktop; it is matched by its path like any other.
            yield return (file, ShortcutTarget(file));
        }
    }

    // Windows keeps the pinned order in the Taskband key's Favorites value, a list of shell items that names each shortcut's
    // file in UTF-16; the place of each name in it gives the order. Empty when the value is missing.
    private static byte[] PinnedOrder()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband");
            return key?.GetValue("Favorites") as byte[] ?? [];
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return []; }
    }

    private static string ShortcutTarget(string shortcut)
    {
        DateTime written;
        try { written = File.GetLastWriteTimeUtc(shortcut); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
        if (Shortcuts.TryGetValue(shortcut, out var known) && known.Written == written) return known.Target;
        string target = "";
        try
        {
            var link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(shortcut, 0);
            var path = new StringBuilder(1024);
            link.GetPath(path, path.Capacity, IntPtr.Zero, 0);
            target = path.ToString();
            Marshal.FinalReleaseComObject(link);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException) { }
        Shortcuts[shortcut] = (written, target);
        return target;
    }

    // Brings an app's window to the front, or minimizes it when it already is (lastFront: the window in front before the
    // taskbar was clicked). An app with several windows brings the next one forward on each click.
    public static void Activate(App app, IntPtr lastFront)
    {
        if (app.Windows.Count == 0) { Launch(app); return; }
        int index = app.Windows.FindIndex(w => w.Handle == lastFront);
        if (index >= 0 && app.Windows.Count == 1 && !IsIconic(lastFront)) { ShowWindow(lastFront, 6); return; }
        var next = app.Windows[index < 0 ? 0 : (index + 1) % app.Windows.Count].Handle;
        Focus(next);
    }

    public static void Focus(IntPtr window)
    {
        if (IsIconic(window)) ShowWindow(window, 9);
        SetForegroundWindow(window);
    }

    public static void Launch(App app)
    {
        string? file = app.Shortcut ?? (app.Path.Length > 0 ? app.Path : null);
        if (file is null) return;
        try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException) { }
    }

    public static void Close(App app)
    {
        const uint WmClose = 0x0010;
        foreach (var window in app.Windows) PostMessage(window.Handle, WmClose, IntPtr.Zero, IntPtr.Zero);
    }

    public static IntPtr Foreground() => GetForegroundWindow();

    // Presses a key combination with the Windows key, as the shell's own shortcuts: Start (no key), quick settings (A), the
    // notification centre and calendar (N).
    public static void WindowsKey(ushort key = 0)
    {
        const ushort Win = 0x5B;
        var inputs = new List<INPUT> { Key(Win, false) };
        if (key != 0) { inputs.Add(Key(key, false)); inputs.Add(Key(key, true)); }
        inputs.Add(Key(Win, true));
        var array = inputs.ToArray();
        SendInput((uint)array.Length, array, Marshal.SizeOf<INPUT>());
    }

    public static void PressKey(ushort key)
    {
        var array = new[] { Key(key, false), Key(key, true) };
        SendInput((uint)array.Length, array, Marshal.SizeOf<INPUT>());
    }

    private static INPUT Key(ushort key, bool up) => new() { type = 1, ki = new KEYBDINPUT { wVk = key, dwFlags = up ? 2u : 0u } };

    private static BitmapSource? WindowIcon(IntPtr window)
    {
        const uint WmGetIcon = 0x007F, SmtoAbortIfHung = 2;
        IntPtr icon = IntPtr.Zero;
        foreach (var kind in (ReadOnlySpan<int>)[1, 2, 0])
        {
            if (SendMessageTimeout(window, WmGetIcon, (IntPtr)kind, IntPtr.Zero, SmtoAbortIfHung, 100, out icon) != IntPtr.Zero && icon != IntPtr.Zero) break;
            icon = IntPtr.Zero;
        }
        if (icon == IntPtr.Zero) icon = GetClassLongPtr(window, -14);
        if (icon == IntPtr.Zero) icon = GetClassLongPtr(window, -34);
        return icon == IntPtr.Zero ? null : FromIcon(icon, own: false);
    }

    // Browsers: a shortcut to one is usually a web app (a browser started with an app id), which is told apart by its own icon.
    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase) { "chrome_proxy.exe", "msedge_proxy.exe", "brave_proxy.exe" };

    // noArrow: a shortcut's icon read from the icon it names, without the arrow the shell lays over shortcuts.
    private static BitmapSource? FileIcon(string path, bool noArrow = false)
    {
        string cacheKey = noArrow ? "noarrow:" + path : path;
        if (FileIcons.TryGetValue(cacheKey, out var known)) return known;
        BitmapSource? image = null;
        // A program's icon is read from the file itself: the shell's adds its badges (the shortcut arrow, a lock on a protected folder).
        var source = noArrow ? ShortcutIcon(path) : path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? (path, 0) : ((string, int)?)null;
        if (source is { } from && ExtractIconEx(from.Item1, from.Item2, out var large, out var small, 1) > 0)
        {
            if (small != IntPtr.Zero) DestroyIcon(small);
            if (large != IntPtr.Zero) image = FromIcon(large, own: true);
        }
        if (image is null)
        {
            const uint ShgfiIcon = 0x100, ShgfiLargeIcon = 0;
            var info = new SHFILEINFO();
            if (SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), ShgfiIcon | ShgfiLargeIcon) != IntPtr.Zero && info.hIcon != IntPtr.Zero)
                image = FromIcon(info.hIcon, own: true);
        }
        FileIcons[cacheKey] = image;
        return image;
    }

    private static (string, int)? ShortcutIcon(string shortcut)
    {
        try
        {
            var link = (IShellLinkW)new ShellLink();
            ((IPersistFile)link).Load(shortcut, 0);
            var file = new StringBuilder(1024);
            link.GetIconLocation(file, file.Capacity, out int index);
            string location = Environment.ExpandEnvironmentVariables(file.ToString());
            if (location.Length == 0) { var target = new StringBuilder(1024); link.GetPath(target, target.Capacity, IntPtr.Zero, 0); location = target.ToString(); index = 0; }
            Marshal.FinalReleaseComObject(link);
            return location.Length > 0 && File.Exists(location) ? (location, index) : null;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException) { return null; }
    }

    private static BitmapSource? FromIcon(IntPtr icon, bool own)
    {
        try
        {
            var image = Imaging.CreateBitmapSourceFromHIcon(icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            // Some windows answer with an icon that draws nothing; the caller then looks for another.
            return Blank(image) ? null : image;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException) { return null; }
        finally { if (own) DestroyIcon(icon); }
    }

    internal static bool Blank(BitmapSource image)
    {
        var converted = new FormatConvertedBitmap(image, System.Windows.Media.PixelFormats.Bgra32, null, 0);
        int stride = converted.PixelWidth * 4;
        var pixels = new byte[stride * converted.PixelHeight];
        converted.CopyPixels(pixels, stride, 0);
        for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] > 16) return false;
        return true;
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink { }
    // IShellLinkW in its vtable order, up to GetIconLocation; the members not called are declared only to keep the order.
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr findData, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, out int index);
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct PROPERTYKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct PROPVARIANT { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr p; }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PROPERTYKEY key);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        void SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        void Commit();
    }
    [DllImport("shell32")] private static extern int SHGetPropertyStoreForWindow(IntPtr window, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindContext, int flags, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
    [DllImport("ole32")] private static extern int PropVariantClear(ref PROPVARIANT value);
    [DllImport("kernel32")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder id);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr item, uint attributes, out uint result);
    [DllImport("shell32", EntryPoint = "SHGetFileInfoW")] private static extern IntPtr SHGetFileInfo(IntPtr item, uint attributes, ref SHFILEINFO info, uint size, uint flags);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern uint ExtractIconEx(string file, int index, out IntPtr large, out IntPtr small, uint count);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon; public int iIcon; public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    // The union's largest member is MOUSEINPUT (32 bytes on x64); padding keeps INPUT its native size.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT { [FieldOffset(0)] public uint type; [FieldOffset(8)] public KEYBDINPUT ki; }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr parameter);
    [DllImport("user32")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr window, int command);
    [DllImport("user32", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [DllImport("user32", EntryPoint = "GetClassLongPtrW")] private static extern IntPtr GetClassLongPtr(IntPtr window, int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr window);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32")] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32")] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);
}
