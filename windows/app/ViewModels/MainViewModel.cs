using System.Windows.Input;
using System.Windows;
using FT.Windows.Core.Identity;
using FT.Windows.Core.Platform;
using FT.Windows.Core.Storage;
using FT.Windows.Core.Transports.Server;
using FT.Windows.Core.Transports.TrustedLan;
using FT.Windows.Core.Transports.WifiDirect;
using FT.Windows.Core.Transports;
using FT.Windows.Core;
using FT.Windows.Infrastructure;
using FT.Windows.Localization;

namespace FT.Windows.ViewModels;

public enum AppPage
{
    Home,
    Transfer,
    Settings
}

// Coordinates single-page navigation, strict transport mutual exclusion, and modal pairing prompts.
public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly UnifiedSettingsStore _settingsStore = new();
    private readonly IIdentityKeyProvider _identityProvider = new CngIdentityKeyProvider();
    private readonly IWifiNetworkProvider _wifiProvider = new WifiNetworkService();
    private readonly ModeEligibilityService _eligibility;

    private AppPage _currentPage = AppPage.Home;
    private ITransferTransport? _activeTransport;
    private TransferViewModel? _activeTransferViewModel;
    private PairConfirmationViewModel? _pendingPairConfirmation;
    private CancellationTokenSource? _startCts;
    private CancellationTokenSource? _networkRefreshCts;
    private Notice _globalError;

    public MainViewModel()
    {
        _eligibility = new ModeEligibilityService(_settingsStore, _identityProvider, _wifiProvider);
        Home = new HomeViewModel(_eligibility, mode => _ = EnterModeAsync(mode), ShowSettings);
        Settings = new SettingsViewModel(_settingsStore, _identityProvider, _wifiProvider);
        _wifiProvider.Changed += OnWifiChanged;

        ShowHomeCommand = new AsyncRelayCommand(ShowHomeAsync);
        ShowSettingsCommand = new RelayCommand(ShowSettings);
        DismissErrorCommand = new RelayCommand(() => SetError(default));
    }

    public HomeViewModel Home { get; }
    public SettingsViewModel Settings { get; }
    public ICommand ShowHomeCommand { get; }
    public ICommand ShowSettingsCommand { get; }
    public ICommand DismissErrorCommand { get; }

    public AppPage CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    public TransferViewModel? ActiveTransfer
    {
        get => _activeTransferViewModel;
        private set => SetProperty(ref _activeTransferViewModel, value);
    }

    public PairConfirmationViewModel? PendingPairConfirmation
    {
        get => _pendingPairConfirmation;
        private set => SetProperty(ref _pendingPairConfirmation, value);
    }

    public void ToggleLanguage()
    {
        Loc.Current.Toggle();
        foreach (var card in Home.Modes) card.RefreshLanguage();
        Settings.RefreshLanguage();
        ActiveTransfer?.RefreshLanguage();
        PendingPairConfirmation?.RefreshLanguage();
        OnPropertyChanged(nameof(GlobalError));
    }

    public string GlobalError => Loc.Current.Describe(_globalError);

    private void SetError(Notice value) => SetProperty(ref _globalError, value, nameof(GlobalError));

    public async Task InitializeAsync()
    {
        var settings = _settingsStore.Load();
        _ = Task.Run(() => StagingSink.CleanupStale(settings.InboxPath));
        await Home.RefreshAsync();
    }

    public async Task ShowHomeAsync()
    {
        await TearDownTransportAsync();
        CurrentPage = AppPage.Home;
        await Home.RefreshAsync();
    }

    public async void ShowSettings()
    {
        await TearDownTransportAsync();
        Settings.Reload();
        CurrentPage = AppPage.Settings;
    }

    private async Task EnterModeAsync(TransferMode mode)
    {
        SetError(default);
        await TearDownTransportAsync();

        ITransferTransport transport = mode switch
        {
            TransferMode.Server => new ServerTransport(_settingsStore, _identityProvider),
            TransferMode.TrustedLan => new TrustedLanTransport(_settingsStore, _identityProvider, _wifiProvider),
            TransferMode.WifiDirect => new WifiDirectTransport(_settingsStore),
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        transport.PairConfirmationRequired += OnPairConfirmationRequired;
        transport.PairConfirmationCleared += OnPairConfirmationCleared;

        var viewModel = new TransferViewModel(transport, _settingsStore);
        _activeTransport = transport;
        ActiveTransfer = viewModel;
        CurrentPage = AppPage.Transfer;

        _startCts = new CancellationTokenSource();
        try
        {
            await transport.StartAsync(_startCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            SetError(Notice.FromError(exception));
            await TearDownTransportAsync();
            CurrentPage = AppPage.Home;
            await Home.RefreshAsync();
        }
    }

    private async Task TearDownTransportAsync()
    {
        _startCts?.Cancel();
        _startCts?.Dispose();
        _startCts = null;

        PendingPairConfirmation = null;
        var vm = ActiveTransfer;
        ActiveTransfer = null;
        vm?.Detach();

        var transport = _activeTransport;
        _activeTransport = null;
        if (transport is not null)
        {
            transport.PairConfirmationRequired -= OnPairConfirmationRequired;
            transport.PairConfirmationCleared -= OnPairConfirmationCleared;
            await transport.DisposeAsync();
        }
    }

    private void OnPairConfirmationRequired(PairConfirmationRequest request) => RunOnUi(() =>
    {
        PendingPairConfirmation = new PairConfirmationViewModel(request, async accepted =>
        {
            var transport = _activeTransport;
            PendingPairConfirmation = null;
            if (transport is not null)
                await transport.RespondToPairConfirmationAsync(request.RequestId, accepted);
        });
    });

    private void OnPairConfirmationCleared(string requestId) => RunOnUi(() =>
    {
        if (PendingPairConfirmation?.RequestId == requestId)
            PendingPairConfirmation = null;
    });

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    private async void OnWifiChanged()
    {
        CancellationTokenSource? previous;
        CancellationTokenSource current;
        previous = _networkRefreshCts;
        current = new CancellationTokenSource();
        _networkRefreshCts = current;
        previous?.Cancel();
        previous?.Dispose();
        try
        {
            await Task.Delay(600, current.Token);
            if (current.IsCancellationRequested) return;
            RunOnUi(() =>
            {
                if (CurrentPage == AppPage.Home) _ = Home.RefreshAsync();
                else if (CurrentPage == AppPage.Settings) Settings.RefreshCurrentWifi();
            });
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _wifiProvider.Changed -= OnWifiChanged;
        _networkRefreshCts?.Cancel();
        _networkRefreshCts?.Dispose();
        _networkRefreshCts = null;
        await TearDownTransportAsync();
        _wifiProvider.Dispose();
    }
}
