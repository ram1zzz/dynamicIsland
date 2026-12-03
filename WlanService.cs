using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading.Tasks;

namespace DynamicIsland;

public record WifiNetworkItem(
    string Ssid,
    string? ProfileName,
    int? SignalQuality,
    bool IsConnected,
    bool IsSaved,
    bool IsSecured,
    int AuthAlgorithm,
    int CipherAlgorithm);

// Работа с Wi-Fi через встроенный Windows Native Wifi API (wlanapi.dll):
// список доступных и сохранённых сетей, сканирование, подключение и отключение.
public static class WlanService
{
    private const uint FlagConnected = 0x00000001;
    private const uint FlagHasProfile = 0x00000002;
    private const int InterfaceStateConnected = 1;
    private const int ConnectionModeProfile = 0;
    private const int BssTypeInfrastructure = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_INTERFACE_INFO
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strInterfaceDescription;
        public int isState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DOT11_SSID
    {
        public uint uSSIDLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] ucSSID;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_AVAILABLE_NETWORK
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strProfileName;
        public DOT11_SSID dot11Ssid;
        public int dot11BssType;
        public uint uNumberOfBssids;
        public int bNetworkConnectable;
        public uint wlanNotConnectableReason;
        public uint uNumberOfPhyTypes;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public int[] dot11PhyTypes;
        public int bMorePhyTypes;
        public uint wlanSignalQuality;
        public int bSecurityEnabled;
        public int dot11DefaultAuthAlgorithm;
        public int dot11DefaultCipherAlgorithm;
        public uint dwFlags;
        public uint dwReserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_PROFILE_INFO
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strProfileName;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_CONNECTION_PARAMETERS
    {
        public int wlanConnectionMode;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string strProfile;
        public IntPtr pDot11Ssid;
        public IntPtr pDesiredBssidList;
        public int dot11BssType;
        public uint dwFlags;
    }

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(
        uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(
        IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanScan(
        IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pDot11Ssid, IntPtr pIeData, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanGetAvailableNetworkList(
        IntPtr hClientHandle, ref Guid pInterfaceGuid, uint dwFlags, IntPtr pReserved, out IntPtr ppAvailableNetworkList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanGetProfileList(
        IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pReserved, out IntPtr ppProfileList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanSetProfile(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        uint dwFlags,
        [MarshalAs(UnmanagedType.LPWStr)] string strProfileXml,
        [MarshalAs(UnmanagedType.LPWStr)] string? strAllUserProfileSecurity,
        bool bOverwrite,
        IntPtr pReserved,
        out uint pdwReasonCode);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanConnect(
        IntPtr hClientHandle,
        ref Guid pInterfaceGuid,
        ref WLAN_CONNECTION_PARAMETERS pConnectionParameters,
        IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanDisconnect(
        IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pReserved);

    public static Task<(bool HasAdapter, List<WifiNetworkItem> Networks)> GetNetworksAsync(bool triggerScan = false) =>
        Task.Run(() => GetNetworks(triggerScan));

    public static Task<(bool Ok, string? Error)> ConnectAsync(WifiNetworkItem network, string? password = null) =>
        Task.Run(() => Connect(network, password));

    public static Task<bool> DisconnectAsync() =>
        Task.Run(Disconnect);

    private static (bool HasAdapter, List<WifiNetworkItem> Networks) GetNetworks(bool triggerScan)
    {
        if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0)
            return (false, new List<WifiNetworkItem>());

        try
        {
            var iface = FindPrimaryInterface(handle);
            if (iface == null) return (false, new List<WifiNetworkItem>());

            Guid guid = iface.Value.InterfaceGuid;
            if (triggerScan)
                WlanScan(handle, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

            var bySsid = new Dictionary<string, WifiNetworkItem>(StringComparer.OrdinalIgnoreCase);

            if (WlanGetAvailableNetworkList(handle, ref guid, 0, IntPtr.Zero, out var netListPtr) == 0)
            {
                try
                {
                    int count = Marshal.ReadInt32(netListPtr);
                    int stride = Marshal.SizeOf<WLAN_AVAILABLE_NETWORK>();

                    for (int i = 0; i < count; i++)
                    {
                        var net = Marshal.PtrToStructure<WLAN_AVAILABLE_NETWORK>(
                            IntPtr.Add(netListPtr, 8 + i * stride));

                        string ssid = DecodeSsid(net.dot11Ssid);
                        if (string.IsNullOrWhiteSpace(ssid)) continue;

                        bool connected = (net.dwFlags & FlagConnected) != 0;
                        bool hasProfile = (net.dwFlags & FlagHasProfile) != 0 ||
                                          !string.IsNullOrWhiteSpace(net.strProfileName);
                        string? profile = string.IsNullOrWhiteSpace(net.strProfileName) ? null : net.strProfileName;
                        int signal = Math.Clamp((int)net.wlanSignalQuality, 0, 100);

                        var candidate = new WifiNetworkItem(
                            ssid,
                            profile,
                            signal,
                            connected,
                            hasProfile,
                            net.bSecurityEnabled != 0,
                            net.dot11DefaultAuthAlgorithm,
                            net.dot11DefaultCipherAlgorithm);

                        if (!bySsid.TryGetValue(ssid, out var existing) || IsBetterEntry(candidate, existing))
                            bySsid[ssid] = candidate;
                    }
                }
                finally
                {
                    WlanFreeMemory(netListPtr);
                }
            }

            // Добавляем сохранённые профили, которых не было в текущем скане
            // (Windows 11 может скрывать неактивные сети при выключенном доступе к расположению)
            if (WlanGetProfileList(handle, ref guid, IntPtr.Zero, out var profListPtr) == 0)
            {
                try
                {
                    int count = Marshal.ReadInt32(profListPtr);
                    int stride = Marshal.SizeOf<WLAN_PROFILE_INFO>();

                    for (int i = 0; i < count; i++)
                    {
                        var prof = Marshal.PtrToStructure<WLAN_PROFILE_INFO>(
                            IntPtr.Add(profListPtr, 8 + i * stride));

                        string name = prof.strProfileName?.Trim() ?? "";
                        if (name.Length == 0) continue;

                        if (!bySsid.Values.Any(n =>
                                string.Equals(n.ProfileName, name, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(n.Ssid, name, StringComparison.OrdinalIgnoreCase)))
                        {
                            bySsid[name] = new WifiNetworkItem(
                                name, name, null, false, true, true, 7, 4);
                        }
                    }
                }
                finally
                {
                    WlanFreeMemory(profListPtr);
                }
            }

            var ordered = bySsid.Values
                .OrderByDescending(n => n.IsConnected)
                .ThenByDescending(n => n.SignalQuality.HasValue)
                .ThenByDescending(n => n.IsSaved)
                .ThenByDescending(n => n.SignalQuality ?? -1)
                .ThenBy(n => n.Ssid, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            return (true, ordered);
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    private static (bool Ok, string? Error) Connect(WifiNetworkItem network, string? password)
    {
        if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0)
            return (false, "Не удалось открыть службу Wi-Fi.");

        try
        {
            var iface = FindPrimaryInterface(handle);
            if (iface == null) return (false, "Wi-Fi адаптер не найден.");

            Guid guid = iface.Value.InterfaceGuid;
            string profileName = network.ProfileName ?? network.Ssid;

            // Если профиль ещё не сохранён или введён новый пароль — создаём/обновляем профиль
            if (!network.IsSaved || password != null)
            {
                if (network.IsSecured && string.IsNullOrEmpty(password))
                    return (false, "Введите пароль для этой сети.");

                string xml = BuildProfileXml(network, password);
                uint setRc = WlanSetProfile(
                    handle, ref guid, 0, xml, null, true, IntPtr.Zero, out _);
                if (setRc != 0)
                    return (false, $"Не удалось сохранить профиль сети (код {setRc}).");

                profileName = network.Ssid;
            }

            var parameters = new WLAN_CONNECTION_PARAMETERS
            {
                wlanConnectionMode = ConnectionModeProfile,
                strProfile = profileName,
                pDot11Ssid = IntPtr.Zero,
                pDesiredBssidList = IntPtr.Zero,
                dot11BssType = BssTypeInfrastructure,
                dwFlags = 0
            };

            uint rc = WlanConnect(handle, ref guid, ref parameters, IntPtr.Zero);
            return rc == 0 ? (true, null) : (false, $"Не удалось подключиться (код {rc}).");
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    private static bool Disconnect()
    {
        if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0)
            return false;

        try
        {
            var iface = FindPrimaryInterface(handle);
            if (iface == null) return false;

            Guid guid = iface.Value.InterfaceGuid;
            return WlanDisconnect(handle, ref guid, IntPtr.Zero) == 0;
        }
        finally
        {
            WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    private static WLAN_INTERFACE_INFO? FindPrimaryInterface(IntPtr handle)
    {
        if (WlanEnumInterfaces(handle, IntPtr.Zero, out var listPtr) != 0)
            return null;

        try
        {
            int count = Marshal.ReadInt32(listPtr);
            if (count <= 0) return null;

            int stride = Marshal.SizeOf<WLAN_INTERFACE_INFO>();
            WLAN_INTERFACE_INFO? first = null;

            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(
                    IntPtr.Add(listPtr, 8 + i * stride));
                first ??= info;
                if (info.isState == InterfaceStateConnected) return info;
            }

            return first;
        }
        finally
        {
            WlanFreeMemory(listPtr);
        }
    }

    private static bool IsBetterEntry(WifiNetworkItem candidate, WifiNetworkItem existing)
    {
        if (candidate.IsConnected != existing.IsConnected) return candidate.IsConnected;
        if (candidate.IsSaved != existing.IsSaved) return candidate.IsSaved;
        return (candidate.SignalQuality ?? -1) > (existing.SignalQuality ?? -1);
    }

    private static string DecodeSsid(DOT11_SSID ssid)
    {
        if (ssid.ucSSID == null || ssid.uSSIDLength == 0) return "";
        int len = (int)Math.Min(ssid.uSSIDLength, (uint)ssid.ucSSID.Length);
        return Encoding.UTF8.GetString(ssid.ucSSID, 0, len).TrimEnd('\0');
    }

    private static string BuildProfileXml(WifiNetworkItem network, string? password)
    {
        string ssidEscaped = SecurityElement.Escape(network.Ssid) ?? network.Ssid;

        if (!network.IsSecured)
        {
            return $"""
                <?xml version="1.0"?>
                <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
                    <name>{ssidEscaped}</name>
                    <SSIDConfig>
                        <SSID>
                            <name>{ssidEscaped}</name>
                        </SSID>
                    </SSIDConfig>
                    <connectionType>ESS</connectionType>
                    <connectionMode>manual</connectionMode>
                    <MSM>
                        <security>
                            <authEncryption>
                                <authentication>open</authentication>
                                <encryption>none</encryption>
                                <useOneX>false</useOneX>
                            </authEncryption>
                        </security>
                    </MSM>
                </WLANProfile>
                """;
        }

        string auth = network.AuthAlgorithm switch
        {
            9 => "WPA3SAE",
            4 => "WPAPSK",
            _ => "WPA2PSK"
        };
        string encryption = network.AuthAlgorithm == 4 && network.CipherAlgorithm == 2 ? "TKIP" : "AES";
        string keyEscaped = SecurityElement.Escape(password ?? "") ?? "";

        return $"""
            <?xml version="1.0"?>
            <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
                <name>{ssidEscaped}</name>
                <SSIDConfig>
                    <SSID>
                        <name>{ssidEscaped}</name>
                    </SSID>
                </SSIDConfig>
                <connectionType>ESS</connectionType>
                <connectionMode>auto</connectionMode>
                <MSM>
                    <security>
                        <authEncryption>
                            <authentication>{auth}</authentication>
                            <encryption>{encryption}</encryption>
                            <useOneX>false</useOneX>
                        </authEncryption>
                        <sharedKey>
                            <keyType>passPhrase</keyType>
                            <protected>false</protected>
                            <keyMaterial>{keyEscaped}</keyMaterial>
                        </sharedKey>
                    </security>
                </MSM>
            </WLANProfile>
            """;
    }
}
