using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Windows.Networking.Connectivity;

namespace TrustedLanTransfer.Windows;

public sealed class WifiNetworkService : IDisposable
{
    public event Action? Changed;

    public WifiNetworkService() => NetworkInformation.NetworkStatusChanged += OnNetworkChanged;

    public WifiSnapshot? GetCurrent()
    {
        var profile = NetworkInformation.GetInternetConnectionProfile();
        if (profile is null || !profile.IsWlanConnectionProfile || profile.NetworkAdapter is null) return null;
        var adapterId = profile.NetworkAdapter.NetworkAdapterId;
        var native = ReadWlan(adapterId);
        var network = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item => Guid.TryParse(item.Id, out var id) && id == adapterId);
        var ssid = string.IsNullOrWhiteSpace(native.Ssid) ? profile.ProfileName : native.Ssid;
        var gateway = network?.GetIPProperties().GatewayAddresses.FirstOrDefault(item => item.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address.ToString() ?? "未知";
        var source = $"{profile.ProfileName}\0{ssid}\0{native.Bssid}\0{gateway}\0{adapterId:D}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
        return new(key, profile.ProfileName, ssid, native.Bssid, gateway, adapterId);
    }

    private void OnNetworkChanged(object sender) => Changed?.Invoke();

    private static (string ProfileName, string Ssid, string Bssid) ReadWlan(Guid adapterId)
    {
        IntPtr client = IntPtr.Zero;
        IntPtr interfaces = IntPtr.Zero;
        try
        {
            var result = WlanOpenHandle(2, IntPtr.Zero, out _, out client);
            if (result != 0) return ("", "", "未知");
            result = WlanEnumInterfaces(client, IntPtr.Zero, out interfaces);
            if (result != 0) return ("", "", "未知");
            var count = Marshal.ReadInt32(interfaces);
            var offset = interfaces + 8;
            var size = Marshal.SizeOf<WlanInterfaceInfo>();
            for (var index = 0; index < count; index++)
            {
                var info = Marshal.PtrToStructure<WlanInterfaceInfo>(offset + index * size);
                if (info.InterfaceGuid != adapterId) continue;
                var query = WlanQueryInterface(client, ref info.InterfaceGuid, WlanIntfOpcode.CurrentConnection, IntPtr.Zero, out var dataSize, out var data, out _);
                if (query != 0 || data == IntPtr.Zero) return ("", "", "未知");
                try
                {
                    var connection = Marshal.PtrToStructure<WlanConnectionAttributes>(data);
                    var ssidLength = Math.Min((int)connection.AssociationAttributes.Dot11Ssid.Length, connection.AssociationAttributes.Dot11Ssid.Ssid.Length);
                    var ssid = Encoding.UTF8.GetString(connection.AssociationAttributes.Dot11Ssid.Ssid, 0, ssidLength);
                    var bssid = string.Join(":", connection.AssociationAttributes.Dot11Bssid.Select(value => value.ToString("X2")));
                    return (connection.ProfileName, ssid, bssid);
                }
                finally { WlanFreeMemory(data); }
            }
            return ("", "", "未知");
        }
        finally
        {
            if (interfaces != IntPtr.Zero) WlanFreeMemory(interfaces);
            if (client != IntPtr.Zero) WlanCloseHandle(client, IntPtr.Zero);
        }
    }

    public void Dispose() => NetworkInformation.NetworkStatusChanged -= OnNetworkChanged;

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
