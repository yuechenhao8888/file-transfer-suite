using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FT.Windows.Core.Storage;

namespace FT.Windows.Core.Platform;

public interface IWifiNetworkProvider : IDisposable
{
    event Action? Changed;
    WifiSnapshot? GetCurrent();
    bool HasWifiAdapter();
}

public sealed class WifiNetworkService : IWifiNetworkProvider
{
    public event Action? Changed;

    public WifiNetworkService() => NetworkChange.NetworkAddressChanged += OnNetworkChanged;

    public WifiSnapshot? GetCurrent()
    {
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 ||
                network.OperationalStatus != OperationalStatus.Up ||
                !Guid.TryParse(network.Id, out var adapterId))
            {
                continue;
            }
            var native = ReadWlan(adapterId);
            if (string.IsNullOrWhiteSpace(native.ProfileName)) continue;
            var ssid = string.IsNullOrWhiteSpace(native.Ssid) ? native.ProfileName : native.Ssid;
            var gateway = network.GetIPProperties().GatewayAddresses
                .FirstOrDefault(item => item.Address.AddressFamily == AddressFamily.InterNetwork)?.Address.ToString() ?? "未知";
            var fingerprintSource = $"{native.ProfileName}\0{ssid}\0{native.Bssid}\0{gateway}\0{adapterId:D}";
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintSource))).ToLowerInvariant();
            return new WifiSnapshot(key, native.ProfileName, ssid, native.Bssid, gateway, adapterId);
        }
        return null;
    }

    public bool HasWifiAdapter()
    {
        var result = WlanOpenHandle(2, IntPtr.Zero, out _, out var client);
        if (result != 0) return false;
        try
        {
            result = WlanEnumInterfaces(client, IntPtr.Zero, out var list);
            if (result != 0 || list == IntPtr.Zero) return false;
            try { return Marshal.ReadInt32(list) > 0; }
            finally { WlanFreeMemory(list); }
        }
        finally
        {
            WlanCloseHandle(client, IntPtr.Zero);
        }
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => Changed?.Invoke();

    private static (string ProfileName, string Ssid, string Bssid) ReadWlan(Guid adapterId)
    {
        var client = IntPtr.Zero;
        var interfaces = IntPtr.Zero;
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out client) != 0) return ("", "", "未知");
            if (WlanEnumInterfaces(client, IntPtr.Zero, out interfaces) != 0 || interfaces == IntPtr.Zero) return ("", "", "未知");
            var count = Marshal.ReadInt32(interfaces);
            var offset = interfaces + 8;
            var size = Marshal.SizeOf<WlanInterfaceInfo>();
            for (var index = 0; index < count; index++)
            {
                var info = Marshal.PtrToStructure<WlanInterfaceInfo>(offset + index * size);
                if (info.InterfaceGuid != adapterId) continue;
                var query = WlanQueryInterface(client, ref info.InterfaceGuid, WlanIntfOpcode.CurrentConnection, IntPtr.Zero, out _, out var data, out _);
                if (query != 0 || data == IntPtr.Zero) return ("", "", "未知");
                try
                {
                    var connection = Marshal.PtrToStructure<WlanConnectionAttributes>(data);
                    var ssidLength = Math.Min((int)connection.AssociationAttributes.Dot11Ssid.Length, connection.AssociationAttributes.Dot11Ssid.Ssid.Length);
                    var ssid = Encoding.UTF8.GetString(connection.AssociationAttributes.Dot11Ssid.Ssid, 0, ssidLength);
                    var bssid = string.Join(":", connection.AssociationAttributes.Dot11Bssid.Select(value => value.ToString("X2")));
                    return (connection.ProfileName, ssid, bssid);
                }
                finally
                {
                    WlanFreeMemory(data);
                }
            }
            return ("", "", "未知");
        }
        finally
        {
            if (interfaces != IntPtr.Zero) WlanFreeMemory(interfaces);
            if (client != IntPtr.Zero) WlanCloseHandle(client, IntPtr.Zero);
        }
    }

    public void Dispose() => NetworkChange.NetworkAddressChanged -= OnNetworkChanged;

    private enum WlanIntfOpcode { CurrentConnection = 7 }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo { public Guid InterfaceGuid; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description; public int State; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dot11Ssid { public uint Length; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Ssid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanAssociationAttributes
    {
        public Dot11Ssid Dot11Ssid;
        public int BssType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public byte[] Dot11Bssid;
        public int PhyType;
        public uint PhyIndex;
        public uint SignalQuality;
        public uint RxRate;
        public uint TxRate;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionAttributes
    {
        public int State;
        public int ConnectionMode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProfileName;
        public WlanAssociationAttributes AssociationAttributes;
        public int SecurityEnabled;
        public int OneXEnabled;
        public int AuthAlgorithm;
        public int CipherAlgorithm;
    }

    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr interfaceList);
    [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr clientHandle, ref Guid interfaceGuid, WlanIntfOpcode opcode, IntPtr reserved, out uint dataSize, out IntPtr data, out int opcodeValueType);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr memory);
}
