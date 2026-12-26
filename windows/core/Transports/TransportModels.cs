namespace FT.Windows.Core.Transports;

public enum TransferMode
{
    Server,
    TrustedLan,
    WifiDirect
}

public enum ConnectionState
{
    Disconnected,
    Connecting,
    WaitingForPeer,
    AwaitingPairConfirmation,
    Connected,
    Transferring,
    Error
}

public enum TransferDirection
{
    Send,
    Receive
}

public enum TransferItemState
{
    Pending,
    Active,
    Completed,
    Failed,
    Cancelled
}

public sealed record PeerInfo(string DeviceId, string DeviceName, string? Fingerprint = null);

public sealed record TransferProgress(
    TransferDirection Direction,
    Notice Stage,
    long CompletedBytes,
    long TotalBytes,
    int CompletedChunks,
    int TotalChunks);

public sealed record TransferItemInfo(string Name, string RelativePath, string Type, long Size);

public sealed record FinalizedItem(string OriginalTopLevel, string ActualPath, bool IsDirectory);

public sealed record TransferCompletedEvent(
    TransferDirection Direction,
    string TransferId,
    bool Succeeded,
    Notice Message,
    IReadOnlyList<FinalizedItem> FinalizedItems,
    IReadOnlyList<TransferItemInfo> Entries)
{
    public TransferItemState State => Succeeded ? TransferItemState.Completed :
        Message.Code is NoticeCode.SendCancelled or NoticeCode.ReceiveCancelled or NoticeCode.TransferCancelled
            ? TransferItemState.Cancelled : TransferItemState.Failed;
}

public sealed record ReceivedTextEvent(string Text, DateTimeOffset ReceivedAt, string SenderName);

public sealed record PairConfirmationRequest(
    string RequestId,
    TransferMode Mode,
    string PeerDeviceId,
    string PeerDeviceName,
    string ShortFingerprint,
    string ConfirmationCode,
    DateTimeOffset ExpiresAt);

public class TransportException(Notice notice, Exception? inner = null) : Exception(notice.ToString(), inner)
{
    public Notice Notice { get; } = notice;
}
