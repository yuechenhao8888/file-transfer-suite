using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Storage;
using FT.Windows.Core.Transports;
using FT.Windows.Infrastructure;

namespace FT.Windows.ViewModels;

public sealed class TransferQueueItemViewModel : ObservableObject
{
    private string _locationPath;
    private TransferItemState _state;
    private bool _canReveal;

    public TransferQueueItemViewModel(string name, string relativeKey, string locationPath, string type, long size, TransferItemState state, bool canReveal)
    {
        Name = name;
        RelativeKey = relativeKey;
        _locationPath = locationPath;
        Type = type;
        Size = size;
        _state = state;
        _canReveal = canReveal;
    }

    public string Name { get; }
    public string RelativeKey { get; }
    public string Type { get; }
    public long Size { get; }
    public string SizeText => Type == "directory" ? "文件夹" : SizeFormatter.FormatBytes(Size);

    public string LocationPath
    {
        get => _locationPath;
        set => SetProperty(ref _locationPath, value);
    }

    public TransferItemState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
                OnPropertyChanged(nameof(StateText));
        }
    }

    public bool CanReveal
    {
        get => _canReveal;
        set => SetProperty(ref _canReveal, value);
    }

    public string StateText => State switch
    {
        TransferItemState.Pending => "待发送",
        TransferItemState.Active => "传输中",
        TransferItemState.Completed => "已完成",
        TransferItemState.Cancelled => "已取消",
        TransferItemState.Failed => "失败",
        _ => ""
    };
}

public sealed class ReceivedTextItemViewModel(string text, DateTimeOffset receivedAt, string senderName)
{
    public string Text { get; } = text;
    public string SenderName { get; } = senderName;
    public string TimeText => receivedAt.ToString("HH:mm:ss");
}

// Binds transfer UI directly to strongly-typed ITransferTransport events without parsing status text.
public sealed class TransferViewModel : ObservableObject
{
    private readonly ITransferTransport _transport;
    private readonly UnifiedSettingsStore _settingsStore;
    private readonly List<string> _queuedPaths = [];
    private CancellationTokenSource? _sendCts;
    private DateTimeOffset _progressStartTime;
    private long _lastSpeedBytes;
    private DateTimeOffset _lastSpeedTime;
    private double _smoothedSpeed;

    private ConnectionState _connectionState = ConnectionState.Disconnected;
    private string _statusDetail = "正在初始化…";
    private PeerInfo? _peer;
    private double _progressPercent;
    private string _progressStage = "";
    private string _speedText = "";
    private string _progressBytesText = "";
    private string _messageText = "";
    private bool _isTransferring;
    private string _feedbackMessage = "";

    public TransferViewModel(ITransferTransport transport, UnifiedSettingsStore settingsStore)
    {
        _transport = transport;
        _settingsStore = settingsStore;
        var settings = settingsStore.Load();
        LocalDeviceName = settings.DeviceName;
        InboxPath = settings.InboxPath;

        _transport.ConnectionStateChanged += OnConnectionStateChanged;
        _transport.PeerChanged += OnPeerChanged;
        _transport.ProgressChanged += OnProgressChanged;
        _transport.TransferStarted += OnTransferStarted;
        _transport.TransferCompleted += OnTransferCompleted;
        _transport.TextReceived += OnTextReceived;

        SendCommand = new AsyncRelayCommand(SendQueuedAsync, () => CanSend);
        CancelCommand = new AsyncRelayCommand(CancelAsync, () => IsTransferring);
        SendTextCommand = new AsyncRelayCommand(SendTextAsync, () => CanSendText);
        ClearQueueCommand = new RelayCommand(ClearQueue, () => CanEditQueue && Items.Count > 0);
        OpenInboxCommand = new RelayCommand(() => LocationService.RevealInExplorer(InboxPath));
        RevealItemCommand = new RelayCommand<TransferQueueItemViewModel>(item =>
        {
            if (item is not null && !string.IsNullOrWhiteSpace(item.LocationPath))
                LocationService.RevealInExplorer(item.LocationPath);
        });
        CopyTextCommand = new RelayCommand<string>(text =>
        {
            if (string.IsNullOrEmpty(text)) return;
            Clipboard.SetText(text);
            FeedbackMessage = "已复制到剪贴板";
        });
    }

    public TransferMode Mode => _transport.Mode;
    public string ModeTitle => Mode switch
    {
        TransferMode.Server => "服务器传输",
        TransferMode.TrustedLan => "可信局域网",
        TransferMode.WifiDirect => "Wi-Fi Direct",
        _ => "文件传输"
    };

    public string LocalDeviceName { get; }
    public string InboxPath { get; }
    public ObservableCollection<TransferQueueItemViewModel> Items { get; } = [];
    public ObservableCollection<ReceivedTextItemViewModel> ReceivedTexts { get; } = [];

    public ICommand SendCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand SendTextCommand { get; }
    public ICommand ClearQueueCommand { get; }
    public ICommand OpenInboxCommand { get; }
    public ICommand RevealItemCommand { get; }
    public ICommand CopyTextCommand { get; }

    public ConnectionState ConnectionState
    {
        get => _connectionState;
        private set
        {
            if (SetProperty(ref _connectionState, value))
            {
                OnPropertyChanged(nameof(UnifiedStatusText));
                OnPropertyChanged(nameof(ShowErrorDetail));
                OnPropertyChanged(nameof(IsConnectedOrBusy));
                OnPropertyChanged(nameof(CanSend));
                OnPropertyChanged(nameof(CanSendText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool ShowErrorDetail => ConnectionState == ConnectionState.Error && !string.IsNullOrWhiteSpace(StatusDetail);

    public string UnifiedStatusText => ConnectionState switch
    {
        ConnectionState.Connected => _peer is null ? "已连接" : $"已连接 · {_peer.DeviceName}",
        ConnectionState.Transferring => _peer is null ? "传输中" : $"传输中 · {_peer.DeviceName}",
        ConnectionState.WaitingForPeer => "等待对端",
        ConnectionState.Connecting => "连接中",
        ConnectionState.AwaitingPairConfirmation => "等待确认",
        ConnectionState.Error => "未就绪",
        _ => "已断开"
    };

    public bool IsConnectedOrBusy => ConnectionState is ConnectionState.Connected or ConnectionState.Transferring;
    public bool CanEditQueue => !IsTransferring;
    public bool CanSend => !IsTransferring && _queuedPaths.Count > 0 && ConnectionState == ConnectionState.Connected;
    public bool CanSendText => !IsTransferring && !string.IsNullOrWhiteSpace(MessageText) && ConnectionState == ConnectionState.Connected;
    public bool HasItems => Items.Count > 0;
    public bool HasReceivedTexts => ReceivedTexts.Count > 0;

    public string BottomStatusText =>
        IsTransferring
            ? ProgressStage
            : !string.IsNullOrWhiteSpace(FeedbackMessage) ? FeedbackMessage : ProgressStage;

    public string StatusDetail
    {
        get => _statusDetail;
        private set
        {
            if (SetProperty(ref _statusDetail, value))
                OnPropertyChanged(nameof(ShowErrorDetail));
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public string ProgressStage
    {
        get => _progressStage;
        private set
        {
            if (SetProperty(ref _progressStage, value))
                OnPropertyChanged(nameof(BottomStatusText));
        }
    }

    public string SpeedText
    {
        get => _speedText;
        private set => SetProperty(ref _speedText, value);
    }

    public string ProgressBytesText
    {
        get => _progressBytesText;
        private set => SetProperty(ref _progressBytesText, value);
    }

    public string MessageText
    {
        get => _messageText;
        set
        {
            if (SetProperty(ref _messageText, value))
            {
                OnPropertyChanged(nameof(CanSendText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsTransferring
    {
        get => _isTransferring;
        private set
        {
            if (SetProperty(ref _isTransferring, value))
            {
                OnPropertyChanged(nameof(CanEditQueue));
                OnPropertyChanged(nameof(CanSend));
                OnPropertyChanged(nameof(CanSendText));
                OnPropertyChanged(nameof(BottomStatusText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string FeedbackMessage
    {
        get => _feedbackMessage;
        private set
        {
            if (SetProperty(ref _feedbackMessage, value))
                OnPropertyChanged(nameof(BottomStatusText));
        }
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        if (!CanEditQueue) return;
        var added = 0;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var full = Path.GetFullPath(raw);
            if (_queuedPaths.Contains(full, StringComparer.OrdinalIgnoreCase)) continue;
            if (File.Exists(full))
            {
                var info = new FileInfo(full);
                _queuedPaths.Add(full);
                Items.Add(new TransferQueueItemViewModel(info.Name, full, full, "file", info.Length, TransferItemState.Pending, true));
                added++;
            }
            else if (Directory.Exists(full))
            {
                var info = new DirectoryInfo(full);
                _queuedPaths.Add(full);
                Items.Add(new TransferQueueItemViewModel(info.Name, full, full, "directory", 0, TransferItemState.Pending, true));
                added++;
            }
        }
        if (added > 0)
        {
            FeedbackMessage = $"已添加 {added} 个项目";
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(CanSend));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void ClearQueue()
    {
        if (!CanEditQueue) return;
        _queuedPaths.Clear();
        Items.Clear();
        ProgressPercent = 0;
        SpeedText = "";
        ProgressBytesText = "";
        ProgressStage = "";
        FeedbackMessage = "";
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(CanSend));
        CommandManager.InvalidateRequerySuggested();
    }

    public void Detach()
    {
        _transport.ConnectionStateChanged -= OnConnectionStateChanged;
        _transport.PeerChanged -= OnPeerChanged;
        _transport.ProgressChanged -= OnProgressChanged;
        _transport.TransferStarted -= OnTransferStarted;
        _transport.TransferCompleted -= OnTransferCompleted;
        _transport.TextReceived -= OnTextReceived;
        _sendCts?.Cancel();
        _sendCts?.Dispose();
        _sendCts = null;
    }

    private async Task SendQueuedAsync()
    {
        if (!CanSend) return;
        var paths = _queuedPaths.ToArray();
        _sendCts = new CancellationTokenSource();
        ResetSpeedTracker();
        try
        {
            await _transport.SendFilesAsync(paths, _sendCts.Token);
            FeedbackMessage = "发送成功";
            _queuedPaths.Clear();
        }
        catch (OperationCanceledException)
        {
            FeedbackMessage = "已取消发送";
        }
        catch (Exception exception)
        {
            FeedbackMessage = exception.Message;
        }
        finally
        {
            _sendCts?.Dispose();
            _sendCts = null;
        }
    }

    private async Task SendTextAsync()
    {
        if (!CanSendText) return;
        var text = MessageText;
        try
        {
            await _transport.SendTextAsync(text, CancellationToken.None);
            if (string.Equals(MessageText, text, StringComparison.Ordinal)) MessageText = "";
            FeedbackMessage = "文字已发送";
        }
        catch (Exception exception)
        {
            FeedbackMessage = exception.Message;
        }
    }

    private async Task CancelAsync()
    {
        _sendCts?.Cancel();
        await _transport.CancelCurrentTransferAsync();
    }

    private void OnConnectionStateChanged(ConnectionState state, string detail) => RunOnUi(() =>
    {
        ConnectionState = state;
        StatusDetail = detail;
        IsTransferring = state == ConnectionState.Transferring;
    });

    private void OnPeerChanged(PeerInfo? peer) => RunOnUi(() =>
    {
        _peer = peer;
        OnPropertyChanged(nameof(UnifiedStatusText));
        CommandManager.InvalidateRequerySuggested();
    });

    private void OnProgressChanged(TransferProgress progress) => RunOnUi(() =>
    {
        ProgressStage = progress.Stage;
        ProgressPercent = progress.TotalBytes <= 0 ? 100 : Math.Clamp(progress.CompletedBytes * 100.0 / progress.TotalBytes, 0, 100);
        ProgressBytesText = $"{SizeFormatter.FormatBytes(progress.CompletedBytes)} / {SizeFormatter.FormatBytes(progress.TotalBytes)}";

        var now = DateTimeOffset.UtcNow;
        if (_lastSpeedTime == default)
        {
            _progressStartTime = now;
            _lastSpeedTime = now;
            _lastSpeedBytes = progress.CompletedBytes;
        }
        var dt = (now - _lastSpeedTime).TotalSeconds;
        if (dt >= 0.25)
        {
            var instant = (progress.CompletedBytes - _lastSpeedBytes) / dt;
            if (instant >= 0) _smoothedSpeed = _smoothedSpeed <= 0 ? instant : _smoothedSpeed * 0.65 + instant * 0.35;
            _lastSpeedTime = now;
            _lastSpeedBytes = progress.CompletedBytes;
            SpeedText = SizeFormatter.FormatSpeed(_smoothedSpeed);
        }
        else if (progress.CompletedBytes == progress.TotalBytes && progress.TotalBytes > 0)
        {
            var totalDt = Math.Max(0.05, (now - _progressStartTime).TotalSeconds);
            SpeedText = SizeFormatter.FormatSpeed(progress.TotalBytes / totalDt);
        }
    });

    private void OnTransferStarted(TransferDirection direction, string transferId, IReadOnlyList<TransferItemInfo> entries) => RunOnUi(() =>
    {
        ResetSpeedTracker();
        IsTransferring = true;
        if (direction == TransferDirection.Receive)
        {
            foreach (var entry in entries)
            {
                Items.Insert(0, new TransferQueueItemViewModel(entry.Name, entry.RelativePath, InboxPath, entry.Type, entry.Size, TransferItemState.Active, false));
            }
            OnPropertyChanged(nameof(HasItems));
        }
        else
        {
            foreach (var item in Items.Where(i => i.State is TransferItemState.Pending or TransferItemState.Failed or TransferItemState.Cancelled &&
                                                  _queuedPaths.Contains(i.RelativeKey, StringComparer.OrdinalIgnoreCase)))
            {
                item.State = TransferItemState.Active;
            }
        }
    });

    private void OnTransferCompleted(TransferCompletedEvent completed) => RunOnUi(() =>
    {
        IsTransferring = false;
        FeedbackMessage = completed.Message;
        ProgressStage = completed.Message;
        var targetState = completed.Succeeded ? TransferItemState.Completed : (completed.Message.Contains("取消") ? TransferItemState.Cancelled : TransferItemState.Failed);

        if (completed.Direction == TransferDirection.Receive)
        {
            foreach (var entry in completed.Entries)
            {
                var item = Items.FirstOrDefault(i => string.Equals(i.RelativeKey, entry.RelativePath, StringComparison.OrdinalIgnoreCase) && i.State == TransferItemState.Active);
                if (item is null) continue;
                item.State = targetState;
                if (completed.Succeeded && completed.FinalizedItems.Count > 0)
                {
                    var actualPath = StagingSink.ResolveActualPath(entry.RelativePath, completed.FinalizedItems);
                    item.LocationPath = actualPath;
                    item.CanReveal = true;
                }
            }
        }
        else
        {
            foreach (var item in Items.Where(i => i.State == TransferItemState.Active))
                item.State = targetState;
        }
    });

    private void OnTextReceived(ReceivedTextEvent received) => RunOnUi(() =>
    {
        ReceivedTexts.Insert(0, new ReceivedTextItemViewModel(received.Text, received.ReceivedAt, received.SenderName));
        OnPropertyChanged(nameof(HasReceivedTexts));
        FeedbackMessage = $"收到来自 {received.SenderName} 的文字";
    });

    private void ResetSpeedTracker()
    {
        _progressStartTime = default;
        _lastSpeedTime = default;
        _lastSpeedBytes = 0;
        _smoothedSpeed = 0;
        SpeedText = "";
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}
