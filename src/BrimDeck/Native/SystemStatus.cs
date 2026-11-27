using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace BrimDeck.Native;

// What the notch taskbar's status button shows, as Windows' own taskbar does: the network, the volume and the battery, and
// which app is using the microphone. Read on the UI thread once a second; each read is cheap.
internal sealed class SystemStatus : IDisposable
{
    internal enum Network { None, Ethernet, WiFi }

    public Network Connection { get; private set; }
    public bool Internet { get; private set; }
    public int Volume { get; private set; } = -1;
    public bool Muted { get; private set; }
    public int? Battery { get; private set; }
    public bool PluggedIn { get; private set; } = true;
    // The apps using the microphone now, by display name.
    public IReadOnlyList<string> Microphone { get; private set; } = [];

    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _device;
    private DateTime _deviceOpened;
    private DateTime _networkRead, _microphoneRead;

    // The network is read again when Windows reports a change of address or availability, and once a minute besides.
    private volatile bool _networkChanged = true;
    public SystemStatus()
    {
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkChanged;
    }
    private void OnNetworkChanged(object? sender, EventArgs e) => _networkChanged = true;

    public void Refresh()
    {
        var now = DateTime.UtcNow;
        if (_networkChanged || now - _networkRead > TimeSpan.FromMinutes(1)) { _networkChanged = false; _networkRead = now; ReadNetwork(); }
        if (now - _microphoneRead > TimeSpan.FromSeconds(3)) { _microphoneRead = now; Microphone = ReadMicrophone(); }
        ReadVolume(now);
        ReadPower();
    }

    private void ReadNetwork()
    {
        try
        {
            var up = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    && n.GetIPProperties().GatewayAddresses.Count > 0)
                .ToList();
            Connection = up.Any(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT)
                ? Network.Ethernet : up.Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) ? Network.WiFi : up.Count > 0 ? Network.Ethernet : Network.None;
            Internet = Connection != Network.None && NetworkInterface.GetIsNetworkAvailable();
        }
        catch (NetworkInformationException) { Connection = Network.None; Internet = false; }
    }

    private void ReadVolume(DateTime now)
    {
        try
        {
            // The default device can change (headphones plugged in): it is looked up again every few seconds.
            if (_device is null || now - _deviceOpened > TimeSpan.FromSeconds(30))
            {
                _enumerator ??= new MMDeviceEnumerator();
                _device?.Dispose();
                _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _deviceOpened = now;
            }
            var endpoint = _device.AudioEndpointVolume;
            Volume = (int)Math.Round(endpoint.MasterVolumeLevelScalar * 100);
            Muted = endpoint.Mute;
        }
        catch (Exception) { Volume = -1; _device = null; }
    }

    private void ReadPower()
    {
        if (!GetSystemPowerStatus(out var status)) return;
        PluggedIn = status.ACLineStatus != 0;
        // 128: no system battery; 255: unknown.
        Battery = (status.BatteryFlag & 128) != 0 || status.BatteryLifePercent > 100 ? null : status.BatteryLifePercent;
    }

    // Windows records each app's use of the microphone under the consent store; an app using it now has a start time and no
    // stop time yet.
    private static List<string> ReadMicrophone()
    {
        var apps = new List<string>();
        try
        {
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone");
            if (root is null) return apps;
            void Read(Microsoft.Win32.RegistryKey parent, bool packaged)
            {
                foreach (var name in parent.GetSubKeyNames())
                {
                    if (!packaged && name == "NonPackaged") continue;
                    using var entry = parent.OpenSubKey(name);
                    if (entry?.GetValue("LastUsedTimeStop") is not long stop || stop != 0 || entry.GetValue("LastUsedTimeStart") is not long start || start == 0) continue;
                    apps.Add(packaged ? Packaged(name) : Path.GetFileNameWithoutExtension(name.Replace('#', '\\')));
                }
            }
            Read(root, packaged: true);
            using (var nonPackaged = root.OpenSubKey("NonPackaged")) if (nonPackaged is not null) Read(nonPackaged, packaged: false);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return apps;
    }

    // "Microsoft.ScreenSketch_8wekyb3d8bbwe" -> the package's display name where Windows knows it, else its readable part.
    private static string Packaged(string family)
    {
        if (AppIdentity.RegisteredName(family + "!App") is { Length: > 0 } registered) return registered;
        var name = family.Split('_')[0];
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkChanged;
        _device?.Dispose(); _enumerator?.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [DllImport("kernel32")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
}
