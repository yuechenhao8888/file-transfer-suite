using System.Net;

namespace WifiDirectTransfer.Windows;

public sealed record KnownDevice(string DeviceId, string DeviceName, DateTimeOffset LastSeen);
public sealed record WifiDiscoveryPeer(string Token, WifiProfile Profile);
public sealed record PairHello(int Version, string DeviceId, string DeviceName, string DeviceToken, string ExpectedPeerToken, string LinkId, string AuthenticationTag);
public sealed record PairWelcome(bool Accepted, string? Error, string? DeviceId, string? DeviceName, string? DeviceToken, string? LinkId, string? AuthenticationTag);
public sealed record PairConfirmation(string DeviceId, string LinkId, string AuthenticationTag);
public sealed record PairSession(string PairId, string LinkId, string PeerDeviceId, string PeerName, string PeerToken, IPAddress PeerAddress, ushort PeerPort);
public sealed record DirectManifest(int Version, IReadOnlyList<string> TopLevel, IReadOnlyList<DirectEntry> Entries, long TotalBytes, int TotalChunks);
public sealed record DirectEntry(string Path, string Type, long Size, int FirstChunk, int ChunkCount, DateTimeOffset LastModified);
public sealed record SendFile(DirectEntry Entry, string SourcePath);
public sealed record SendChunk(int Index, SendFile File, long Offset, int Length);
public sealed record SendPlan(DirectManifest Manifest, IReadOnlyList<SendFile> Files, IReadOnlyList<SendChunk> Chunks);
public sealed record TransferOffer(string PairId, string LinkId, string TransferId, DirectManifest Manifest, string AuthenticationTag);
public sealed record TransferComplete(string PairId, string LinkId, string TransferId, string AuthenticationTag);
public sealed record FileComplete(string TransferId, string Path, uint Crc32);
public sealed record PairControl(string PairId, string LinkId, string DeviceId, string AuthenticationTag);
public sealed record TextMessage(string PairId, string LinkId, string Text, uint Crc32, string AuthenticationTag);
public sealed record ProtocolReply(bool Accepted, string? Error = null, bool Confirmed = false);
public sealed record PairConfirmationResult(bool Accepted, bool LocalConfirmed);
public sealed record TransferProgress(string Stage, long CompletedBytes, long TotalBytes, int CompletedChunks, int TotalChunks);
public sealed record IncomingTransferInfo(string TransferId, IReadOnlyList<DirectEntry> Entries);
public sealed record TransferResult(IReadOnlyList<string> Paths);
public sealed record WifiProfile(string ProfileName, string Ssid, string Password);

public sealed class DirectTransferException(string message, Exception? inner = null) : Exception(message, inner);
