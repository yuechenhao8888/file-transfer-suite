using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Transports;
using FT.Windows.Core;
using FT.Windows.Infrastructure;
using FT.Windows.Localization;

namespace FT.Windows.ViewModels;

public sealed class ModeCardViewModel : ObservableObject
{
    private bool _available;
    private Notice _status;

    public ModeCardViewModel(TransferMode mode, Action<TransferMode> enterAction, Action openSettingsAction)
    {
        Mode = mode;
        EnterCommand = new RelayCommand(() => enterAction(mode), () => Available);
        OpenSettingsCommand = new RelayCommand(openSettingsAction);
    }

    public TransferMode Mode { get; }
    public string Title => Loc.Current.ModeName(Mode);
    public string Subtitle => Loc.Current.Subtitle(Mode);
    public string Badge => Loc.Current.Backup;
    public bool HasBadge => Mode == TransferMode.WifiDirect;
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

    public bool NeedsSetup => !Available && _status.Code != NoticeCode.None;
    public string StatusText => _status.Code == NoticeCode.None ? Loc.Current.Checking : Loc.Current.Describe(_status);
    public string ActionHint => Loc.Current.Hint(_status.Code);

    public void Apply(ModeAvailability result)
    {
        _status = result.Status;
        Available = result.Available;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ActionHint));
        OnPropertyChanged(nameof(NeedsSetup));
    }

    public void RefreshLanguage()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Badge));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ActionHint));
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
            new ModeCardViewModel(TransferMode.Server, enterMode, openSettings),
            new ModeCardViewModel(TransferMode.TrustedLan, enterMode, openSettings),
            new ModeCardViewModel(TransferMode.WifiDirect, enterMode, openSettings)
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
