using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Transports;
using FT.Windows.Infrastructure;

namespace FT.Windows.ViewModels;

public sealed class ModeCardViewModel : ObservableObject
{
    private bool _available;
    private string _statusText = "检测中…";
    private string _actionHint = "";

    public ModeCardViewModel(TransferMode mode, string title, string subtitle, string badge, bool isFallback, Action<TransferMode> enterAction, Action openSettingsAction)
    {
        Mode = mode;
        Title = title;
        Subtitle = subtitle;
        Badge = badge;
        IsFallback = isFallback;
        EnterCommand = new RelayCommand(() => enterAction(mode), () => Available);
        OpenSettingsCommand = new RelayCommand(openSettingsAction);
    }

    public TransferMode Mode { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string Badge { get; }
    public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);
    public bool IsFallback { get; }
    public ICommand EnterCommand { get; }
    public ICommand OpenSettingsCommand { get; }

    public bool Available
    {
        get => _available;
        set
        {
            if (SetProperty(ref _available, value))
            {
                OnPropertyChanged(nameof(NeedsSetup));
                RaiseEnterCanExecuteChanged();
            }
        }
    }

    public bool NeedsSetup => !Available && !string.IsNullOrWhiteSpace(ActionHint);

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
    }

    public string ActionHint
    {
        get => _actionHint;
        set
        {
            if (SetProperty(ref _actionHint, value))
                OnPropertyChanged(nameof(NeedsSetup));
        }
    }

    public void Apply(ModeAvailability result)
    {
        Available = result.Available;
        StatusText = result.StatusText;
        ActionHint = result.ActionHint ?? "";
    }

    private void RaiseEnterCanExecuteChanged()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            ((RelayCommand)EnterCommand).RaiseCanExecuteChanged();
        else
            dispatcher.BeginInvoke(() => ((RelayCommand)EnterCommand).RaiseCanExecuteChanged());
    }
}

public sealed class HomeViewModel : ObservableObject
{
    private readonly ModeEligibilityService _eligibility;
    private bool _isRefreshing;

    public HomeViewModel(ModeEligibilityService eligibility, Action<TransferMode> enterMode, Action openSettings)
    {
        _eligibility = eligibility;
        Modes =
        [
            new ModeCardViewModel(
                TransferMode.Server,
                "服务器传输",
                "跨网络加密传输",
                "",
                false,
                enterMode,
                openSettings),
            new ModeCardViewModel(
                TransferMode.TrustedLan,
                "可信局域网",
                "同一 Wi-Fi 下高速直传",
                "",
                false,
                enterMode,
                openSettings),
            new ModeCardViewModel(
                TransferMode.WifiDirect,
                "Wi-Fi Direct",
                "无网络时的临时直连",
                "备用",
                true,
                enterMode,
                openSettings)
        ];
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
    }

    public ObservableCollection<ModeCardViewModel> Modes { get; }
    public ICommand RefreshCommand { get; }

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set => SetProperty(ref _isRefreshing, value);
    }

    public async Task RefreshAsync()
    {
        if (IsRefreshing) return;
        IsRefreshing = true;
        try
        {
            Modes[1].Apply(_eligibility.CheckTrustedLan());
            Modes[2].Apply(_eligibility.CheckWifiDirect());
            var server = await _eligibility.CheckServerAsync(CancellationToken.None);
            Modes[0].Apply(server);
        }
        finally
        {
            IsRefreshing = false;
        }
    }
}
