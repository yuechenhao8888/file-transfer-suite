using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace FT.Windows.Core.Transports.WifiDirect;

internal sealed record DirectDiscoveryPeer(string Token, DirectWifiProfile Profile);

internal sealed class NativeWifiDirectClient : IAsyncDisposable
{
    private const string ProfilePrefix = "WifiDirectFileTransfer-";
    private const string SsidPrefix = "DIRECT-FT-";
    private IntPtr _client;
    private Guid _interfaceId;
    private string? _profileName;
    private readonly HashSet<Guid> _profileInterfaces = [];

    public static async Task<DirectDiscoveryPeer?> FindDiscoveryPeerAsync(string localToken, CancellationToken cancellationToken)
    {
        var result = WlanOpenHandle(2, IntPtr.Zero, out _, out var client);
        if (result != 0) throw new TransportException(new Notice(NoticeCode.WifiService, result.ToString()));
        try
        {
            var interfaces = EnumerateInterfaces(client);
            if (interfaces.Count == 0) return null;
            var pending = interfaces.Select(item => item.InterfaceGuid).ToHashSet();
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new object();
            WlanNotificationCallback callback = (ref WlanNotificationData data, IntPtr _) =>
            {
                if (data.NotificationSource != WlanNotificationSourceAcm || data.NotificationCode is not (ScanComplete or ScanFail)) return;
                lock (gate) { pending.Remove(data.InterfaceGuid); if (pending.Count == 0) completed.TrySetResult(); }
            };
            var registered = WlanRegisterNotification(client, WlanNotificationSourceAcm, true, callback, IntPtr.Zero, IntPtr.Zero, out _);
            if (registered != 0) throw new TransportException(new Notice(NoticeCode.ScanFailed, registered.ToString()));
            foreach (var item in interfaces)
            {
                var interfaceId = item.InterfaceGuid;
                if (WlanScan(client, ref interfaceId, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                {
                    lock (gate) { pending.Remove(interfaceId); if (pending.Count == 0) completed.TrySetResult(); }
                }
            }
            try { await completed.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken); }
            catch (TimeoutException) { return null; }
            finally { _ = WlanRegisterNotification(client, 0, true, null, IntPtr.Zero, IntPtr.Zero, out _); }
            var peers = new List<DirectDiscoveryPeer>();
            foreach (var item in interfaces)
            {
                foreach (var ssid in AvailableSsids(client, item.InterfaceGuid))
                {
                    if (!TryGetHostToken(ssid, out var token) || token == localToken) continue;
                    peers.Add(new(token, DirectPairAuthentication.DiscoveryProfile(token)));
                }
            }
            return peers.OrderBy(item => item.Token, StringComparer.Ordinal).FirstOrDefault();
        }
        finally { WlanCloseHandle(client, IntPtr.Zero); }
    }

    public static Task RemoveDiscoveryProfilesAsync()
    {
        var result = WlanOpenHandle(2, IntPtr.Zero, out _, out var client);
        if (result != 0) return Task.CompletedTask;
        try
        {
            foreach (var item in EnumerateInterfaces(client))
            {
                var interfaceId = item.InterfaceGuid;
                var currentProfile = CurrentProfileName(client, interfaceId);
                if (currentProfile is not null && IsDiscoveryProfile(currentProfile)) _ = WlanDisconnect(client, ref interfaceId, IntPtr.Zero);
                foreach (var profileName in ProfileNames(client, interfaceId))
                {
                    if (IsDiscoveryProfile(profileName)) _ = WlanDeleteProfile(client, ref interfaceId, profileName, IntPtr.Zero);
                }
            }
        }
        finally { WlanCloseHandle(client, IntPtr.Zero); }
        return Task.CompletedTask;
    }

    public async Task<IPAddress> ConnectAsync(DirectWifiProfile profile, CancellationToken cancellationToken)
    {
        if (_client != IntPtr.Zero) throw new InvalidOperationException("Wi-Fi 客户端已经启动。");
        var result = WlanOpenHandle(2, IntPtr.Zero, out _, out _client);
        if (result != 0) throw new TransportException(new Notice(NoticeCode.WifiService, result.ToString()));
        try
        {
            var interfaces = EnumerateInterfaces(_client);
            if (interfaces.Count == 0) throw new TransportException(NoticeCode.NoWindowsAdapter);
            var xml = BuildProfileXml(profile);
            _profileName = profile.ProfileName;
            foreach (var item in interfaces)
            {
                var interfaceId = item.InterfaceGuid;
                if (WlanSetProfile(_client, ref interfaceId, 2, xml, null, true, IntPtr.Zero, out _) != 0) continue;
                _profileInterfaces.Add(interfaceId);
                var parameters = new WlanConnectionParameters { ConnectionMode = WlanConnectionMode.Profile, Profile = profile.ProfileName, Dot11BssType = Dot11BssType.Any };
                _ = WlanConnect(_client, ref interfaceId, ref parameters, IntPtr.Zero);
            }
            var deadline = DateTimeOffset.UtcNow.AddSeconds(18);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(500, cancellationToken);
                foreach (var item in interfaces)
                {
                    if (!IsConnected(_client, item.InterfaceGuid, profile.ProfileName)) continue;
                    _interfaceId = item.InterfaceGuid;
                    return await WaitForGatewayAsync(_interfaceId, cancellationToken);
                }
            }
            throw new TransportException(new Notice(NoticeCode.JoinFailed, profile.Ssid));
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private static async Task<IPAddress> WaitForGatewayAsync(Guid interfaceId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var network = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item => Guid.TryParse(item.Id, out var id) && id == interfaceId);
            var gateway = network?.GetIPProperties().GatewayAddresses.FirstOrDefault(item => item.Address.AddressFamily == AddressFamily.InterNetwork)?.Address;
            if (gateway is not null && !gateway.Equals(IPAddress.Any)) return gateway;
            await Task.Delay(500, cancellationToken);
        }
        throw new TransportException(NoticeCode.NoHostAddress);
    }

    private static string BuildProfileXml(DirectWifiProfile profile)
    {
        var name = SecurityElement.Escape(profile.ProfileName);
        var ssid = SecurityElement.Escape(profile.Ssid);
        var password = SecurityElement.Escape(profile.Password);
        return $"""
            <?xml version="1.0"?>
            <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
              <name>{name}</name>
              <SSIDConfig><SSID><name>{ssid}</name></SSID></SSIDConfig>
              <connectionType>ESS</connectionType>
              <connectionMode>manual</connectionMode>
              <MSM><security>
                <authEncryption><authentication>WPA2PSK</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>
                <sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{password}</keyMaterial></sharedKey>
              </security></MSM>
            </WLANProfile>
            """;
    }

    private static List<WlanInterfaceInfo> EnumerateInterfaces(IntPtr client)
    {
        var result = WlanEnumInterfaces(client, IntPtr.Zero, out var pointer);
        if (result != 0) throw new TransportException(new Notice(NoticeCode.AdapterListFailed, result.ToString()));
        try
        {
            var count = Marshal.ReadInt32(pointer);
            var offset = pointer + 8;
            var size = Marshal.SizeOf<WlanInterfaceInfo>();
            var values = new List<WlanInterfaceInfo>(count);
            for (var index = 0; index < count; index++) values.Add(Marshal.PtrToStructure<WlanInterfaceInfo>(offset + index * size));
            return values;
        }
        finally { WlanFreeMemory(pointer); }
    }

    private static IReadOnlyList<string> AvailableSsids(IntPtr client, Guid interfaceId)
    {
        if (WlanGetAvailableNetworkList(client, ref interfaceId, 0, IntPtr.Zero, out var pointer) != 0 || pointer == IntPtr.Zero) return [];
        try
        {
            var count = Marshal.ReadInt32(pointer);
            var offset = pointer + 8;
            var size = Marshal.SizeOf<WlanAvailableNetwork>();
            var values = new List<string>(count);
            for (var index = 0; index < count; index++)
            {
                var network = Marshal.PtrToStructure<WlanAvailableNetwork>(offset + index * size);
                var length = (int)Math.Min(network.Ssid.Length, network.Ssid.Bytes?.Length ?? 0);
                if (length > 0) values.Add(Encoding.UTF8.GetString(network.Ssid.Bytes!, 0, length));
            }
            return values;
        }
        finally { WlanFreeMemory(pointer); }
    }

    private static IReadOnlyList<string> ProfileNames(IntPtr client, Guid interfaceId)
    {
        if (WlanGetProfileList(client, ref interfaceId, IntPtr.Zero, out var pointer) != 0 || pointer == IntPtr.Zero) return [];
        try
        {
            var count = Marshal.ReadInt32(pointer);
            var offset = pointer + 8;
            var size = Marshal.SizeOf<WlanProfileInfo>();
            var values = new List<string>(count);
            for (var index = 0; index < count; index++) values.Add(Marshal.PtrToStructure<WlanProfileInfo>(offset + index * size).ProfileName);
            return values;
        }
        finally { WlanFreeMemory(pointer); }
    }

    private static bool TryGetHostToken(string ssid, out string token)
    {
        token = "";
        if (!ssid.StartsWith(SsidPrefix, StringComparison.Ordinal) || ssid.Length != SsidPrefix.Length + 12) return false;
        var candidate = ssid[SsidPrefix.Length..];
        if (!candidate.All(Uri.IsHexDigit)) return false;
        token = candidate.ToLowerInvariant();
        return true;
    }

    private static bool IsConnected(IntPtr client, Guid interfaceId, string profileName)
    {
        if (WlanQueryInterface(client, ref interfaceId, WlanIntfOpcode.CurrentConnection, IntPtr.Zero, out _, out var data, out _) != 0 || data == IntPtr.Zero) return false;
        try
        {
            var current = Marshal.PtrToStructure<WlanConnectionAttributes>(data);
            return current.State == 1 && string.Equals(current.ProfileName, profileName, StringComparison.Ordinal);
        }
        finally { WlanFreeMemory(data); }
    }

    private static string? CurrentProfileName(IntPtr client, Guid interfaceId)
    {
        if (WlanQueryInterface(client, ref interfaceId, WlanIntfOpcode.CurrentConnection, IntPtr.Zero, out _, out var data, out _) != 0 || data == IntPtr.Zero) return null;
        try
        {
            var current = Marshal.PtrToStructure<WlanConnectionAttributes>(data);
            return current.State == 1 ? current.ProfileName : null;
        }
        finally { WlanFreeMemory(data); }
    }

    private static bool IsDiscoveryProfile(string profileName) =>
        profileName == "WifiDirectFileTransfer" || profileName.StartsWith(ProfilePrefix, StringComparison.Ordinal);

    public ValueTask DisposeAsync()
    {
        if (_client == IntPtr.Zero) return ValueTask.CompletedTask;
        if (_interfaceId != Guid.Empty) _ = WlanDisconnect(_client, ref _interfaceId, IntPtr.Zero);
        if (_profileName is not null)
        {
            foreach (var interfaceIdValue in _profileInterfaces)
            {
                var interfaceId = interfaceIdValue;
                _ = WlanDeleteProfile(_client, ref interfaceId, _profileName, IntPtr.Zero);
            }
        }
        WlanCloseHandle(_client, IntPtr.Zero);
        _client = IntPtr.Zero;
        _interfaceId = Guid.Empty;
        _profileName = null;
        _profileInterfaces.Clear();
        return ValueTask.CompletedTask;
    }

    private enum WlanConnectionMode { Profile = 0 }
    private enum Dot11BssType { Infrastructure = 1, Independent = 2, Any = 3 }
    private enum WlanIntfOpcode { CurrentConnection = 7 }
    private const uint WlanNotificationSourceAcm = 0x00000008;
    private const uint ScanComplete = 7;
    private const uint ScanFail = 8;

    private delegate void WlanNotificationCallback(ref WlanNotificationData notificationData, IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanNotificationData { public uint NotificationSource; public uint NotificationCode; public Guid InterfaceGuid; public uint DataSize; public IntPtr DataPointer; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo { public Guid InterfaceGuid; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Description; public int State; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionParameters
    {
        public WlanConnectionMode ConnectionMode;
        [MarshalAs(UnmanagedType.LPWStr)] public string Profile;
        public IntPtr Dot11Ssid;
        public IntPtr DesiredBssidList;
        public Dot11BssType Dot11BssType;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dot11Ssid { public uint Length; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Ssid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanAssociationAttributes
    {
        public Dot11Ssid Dot11Ssid;
        public Dot11BssType BssType;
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
        public WlanConnectionMode ConnectionMode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProfileName;
        public WlanAssociationAttributes AssociationAttributes;
        public int SecurityEnabled;
        public int OneXEnabled;
        public int AuthAlgorithm;
        public int CipherAlgorithm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanSsid { public uint Length; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Bytes; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanAvailableNetwork
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProfileName;
        public WlanSsid Ssid;
        public int BssType;
        public uint BssidCount;
        [MarshalAs(UnmanagedType.Bool)] public bool Connectable;
        public uint NotConnectableReason;
        public uint PhyTypeCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public int[] PhyTypes;
        [MarshalAs(UnmanagedType.Bool)] public bool MorePhyTypes;
        public uint SignalQuality;
        [MarshalAs(UnmanagedType.Bool)] public bool SecurityEnabled;
        public int DefaultAuthAlgorithm;
        public int DefaultCipherAlgorithm;
        public uint Flags;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanProfileInfo { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string ProfileName; public uint Flags; }

    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr interfaceList);
    [DllImport("wlanapi.dll")] private static extern uint WlanGetAvailableNetworkList(IntPtr clientHandle, ref Guid interfaceGuid, uint flags, IntPtr reserved, out IntPtr availableNetworkList);
    [DllImport("wlanapi.dll")] private static extern uint WlanGetProfileList(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr reserved, out IntPtr profileList);
    [DllImport("wlanapi.dll")] private static extern uint WlanRegisterNotification(IntPtr clientHandle, uint notificationSource, [MarshalAs(UnmanagedType.Bool)] bool ignoreDuplicate, WlanNotificationCallback? callback, IntPtr callbackContext, IntPtr reserved, out uint previousNotificationSource);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern uint WlanSetProfile(IntPtr clientHandle, ref Guid interfaceGuid, uint flags, string profileXml, string? allUserProfileSecurity, bool overwrite, IntPtr reserved, out uint reasonCode);
    [DllImport("wlanapi.dll")] private static extern uint WlanScan(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr dot11Ssid, IntPtr ieData, IntPtr reserved);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern uint WlanConnect(IntPtr clientHandle, ref Guid interfaceGuid, ref WlanConnectionParameters connectionParameters, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanDisconnect(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr reserved);
    [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)] private static extern uint WlanDeleteProfile(IntPtr clientHandle, ref Guid interfaceGuid, string profileName, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr clientHandle, ref Guid interfaceGuid, WlanIntfOpcode opcode, IntPtr reserved, out uint dataSize, out IntPtr data, out int opcodeValueType);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr memory);
}
