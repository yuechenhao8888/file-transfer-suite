using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Windows.Input;

namespace FT.Windows;

public sealed class ShellViewModel : ViewModelBase, IAsyncDisposable
{
    private string _page = "home";
    private bool _checking;
    private TransferSessionViewModel? _activeSession;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _monitorTask;
    private int _networkRefreshPending;

    public ShellViewModel()
    {
        Settings = new(RefreshEligibilityAsync);
        Modes =
        [
            new(TransferMode.Server, "服务器", "通过已授权服务器加密中转，适合远距离传输。"),
            new(TransferMode.TrustedLan, "可信局域网", "在已信任的家庭 Wi-Fi 中直接发现并传输。"),
            new(TransferMode.WifiDirect, "Wi-Fi Direct", "大文件备用高速模式；稳定性较弱，加入端会临时占用 WLAN 网卡。")
        ];
        foreach (var option in Modes) option.EnterCommand = new(() => EnterModeAsync(option), () => option.Available && ActiveSession is null);
        ShowHomeCommand = new(ShowHomeAsync);
        ShowSettingsCommand = new(() => { Settings.Reload(); Page = "settings"; return Task.CompletedTask; }, () => ActiveSession is null);
        RefreshCommand = new(RefreshEligibilityAsync, () => !Checking && ActiveSession is null);
        OpenLocationCommand = new RelayCommand<string>(LocationService.Open);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _monitorTask = MonitorAsync();
    }

    public ObservableCollection<ModeOption> Modes { get; }
    public SettingsViewModel Settings { get; }
    public AsyncCommand ShowHomeCommand { get; }
    public AsyncCommand ShowSettingsCommand { get; }
    public AsyncCommand RefreshCommand { get; }
    public ICommand OpenLocationCommand { get; }
    public string Page { get => _page; private set { if (Set(ref _page, value)) { Changed(nameof(IsHome)); Changed(nameof(IsSettings)); Changed(nameof(IsTransfer)); } } }
    public bool IsHome => Page == "home";
    public bool IsSettings => Page == "settings";
    public bool IsTransfer => Page == "transfer";
    public bool Checking { get => _checking; private set { if (Set(ref _checking, value)) RefreshCommand.RaiseCanExecuteChanged(); } }
    public TransferSessionViewModel? ActiveSession { get => _activeSession; private set { if (Set(ref _activeSession, value)) { ShowSettingsCommand.RaiseCanExecuteChanged(); foreach (var mode in Modes) mode.EnterCommand?.RaiseCanExecuteChanged(); } } }

    public async Task InitializeAsync() => await RefreshEligibilityAsync();

    private async Task RefreshEligibilityAsync()
    {
        if (Checking || ActiveSession is not null) return;
        Checking = true;
        try
        {
            var serverTask = NetworkEligibilityService.ServerAsync(_lifetime.Token);
            var lan = NetworkEligibilityService.TrustedLan();
            var direct = NetworkEligibilityService.WifiDirect();
            Apply(Modes[1], lan);
            Apply(Modes[2], direct);
            Apply(Modes[0], await serverTask);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { Checking = false; }
    }

    private async Task MonitorAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), _lifetime.Token);
                if (Page == "home" && ActiveSession is null) await System.Windows.Application.Current.Dispatcher.InvokeAsync(RefreshEligibilityAsync).Task.Unwrap();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async void OnNetworkChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _networkRefreshPending, 1) != 0) return;
        try
        {
            await Task.Delay(800, _lifetime.Token);
            if (Page == "home" && ActiveSession is null) await System.Windows.Application.Current.Dispatcher.InvokeAsync(RefreshEligibilityAsync).Task.Unwrap();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally { Interlocked.Exchange(ref _networkRefreshPending, 0); }
    }

    private async Task EnterModeAsync(ModeOption option)
    {
        if (!option.Available || ActiveSession is not null) return;
        var session = new TransferSessionViewModel(option.Mode);
        ActiveSession = session;
        Page = "transfer";
        await session.StartAsync();
    }

    private async Task ShowHomeAsync()
    {
        if (ActiveSession?.Busy == true) return;
        var session = ActiveSession;
        ActiveSession = null;
        if (session is not null) await session.DisposeAsync();
        Page = "home";
        await RefreshEligibilityAsync();
    }

    private static void Apply(ModeOption option, (bool Available, string Text) result)
    {
        option.Available = result.Available;
        option.Condition = result.Text;
        option.EnterCommand?.RaiseCanExecuteChanged();
    }

    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _lifetime.Cancel();
        var session = ActiveSession;
        ActiveSession = null;
        if (session is not null) await session.DisposeAsync();
        try { await _monitorTask; } catch (OperationCanceledException) { }
        _lifetime.Dispose();
    }
}
