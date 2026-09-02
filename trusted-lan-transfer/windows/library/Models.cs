namespace TrustedLanTransfer.Windows;

public sealed record WifiSnapshot(string Key, string ProfileName, string Ssid, string Bssid, string Gateway, Guid AdapterId)
{
    public string DisplayName => string.IsNullOrWhiteSpace(Ssid) ? ProfileName : Ssid;
    public string Details => $"网关 {Gateway}  ·  接入点 {Bssid}";
}

public sealed record TrustedWifi(string Key, string Name, string Ssid, string Bssid, string Gateway, DateTimeOffset AddedAt);
public sealed record DiscoveryPeer(string Host, ushort Port, string DiscoveryId, string DeviceId, string DeviceName);
public sealed record PairRequest(int Version, string Platform, string DeviceId, string DeviceName, string DiscoveryId, ushort Port);
public sealed record PairReply(bool Accepted, string? PairId, string? Reason, PairRequest? Peer);
public sealed record PairSession(string PairId, string PeerDeviceId, string PeerName, string PeerDiscoveryId, string PeerHost, ushort PeerPort);
public sealed record LanManifest(int Version, IReadOnlyList<string> TopLevel, IReadOnlyList<LanEntry> Entries, long TotalBytes, int TotalChunks);
public sealed record LanEntry(string Path, string Type, long Size, int FirstChunk, int ChunkCount, DateTimeOffset LastModified);
public sealed record SendFile(LanEntry Entry, string SourcePath);
public sealed record SendChunk(int Index, SendFile File, long Offset, int Length);
public sealed record SendPlan(LanManifest Manifest, IReadOnlyList<SendFile> Files, IReadOnlyList<SendChunk> Chunks);
public sealed record TransferOffer(string PairId, string TransferId, LanManifest Manifest);
public sealed record TransferComplete(string PairId, string TransferId);
public sealed record FileComplete(string TransferId, string Path, uint Crc32);
public sealed record PairControl(string PairId, string DeviceId);
public sealed record TextMessage(string PairId, string Text, uint Crc32);
public sealed record ProtocolReply(bool Accepted, string? Error = null);
public sealed record TransferProgress(string Stage, long CompletedBytes, long TotalBytes, int CompletedChunks, int TotalChunks);
public sealed record IncomingTransferInfo(string TransferId, IReadOnlyList<LanEntry> Entries);
public sealed record TransferResult(IReadOnlyList<string> Paths);

public sealed class LanException(string message, Exception? inner = null) : Exception(message, inner);
