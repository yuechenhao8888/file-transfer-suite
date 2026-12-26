namespace FT.Windows.Core.Transports;

public interface ITransferTransport : IAsyncDisposable
{
    TransferMode Mode { get; }
    ConnectionState State { get; }
    Notice StatusDetail { get; }
    PeerInfo? ConnectedPeer { get; }
    bool IsTransferring { get; }

    event Action<ConnectionState, Notice>? ConnectionStateChanged;
    event Action<PeerInfo?>? PeerChanged;
    event Action<TransferProgress>? ProgressChanged;
    event Action<TransferDirection, string, IReadOnlyList<TransferItemInfo>>? TransferStarted;
    event Action<TransferCompletedEvent>? TransferCompleted;
    event Action<ReceivedTextEvent>? TextReceived;
    event Action<PairConfirmationRequest>? PairConfirmationRequired;
    event Action<string>? PairConfirmationCleared;

    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync();
    Task SendFilesAsync(IReadOnlyList<string> selectedPaths, CancellationToken cancellationToken);
    Task SendTextAsync(string text, CancellationToken cancellationToken);
    Task CancelCurrentTransferAsync();
    Task RespondToPairConfirmationAsync(string requestId, bool accepted);
}
