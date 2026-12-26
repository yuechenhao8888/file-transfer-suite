using System.Windows.Input;
using FT.Windows.Core.Transports;
using FT.Windows.Infrastructure;
using FT.Windows.Localization;

namespace FT.Windows.ViewModels;

public sealed class PairConfirmationViewModel(PairConfirmationRequest request, Func<bool, Task> respond) : ObservableObject
{
    public string RequestId => request.RequestId;
    public string ModeLabel => request.Mode == TransferMode.TrustedLan ? Loc.Current.LanMode + " v2" : "Wi-Fi Direct";
    public string PeerDeviceName => request.PeerDeviceName;
    public string FingerprintLabel => Loc.Current.Pick($"公钥指纹：{request.ShortFingerprint}", $"Public key fingerprint: {request.ShortFingerprint}");
    public string ConfirmationCode => request.ConfirmationCode;
    public string ExpiresAtText => Loc.Current.Pick($"请在 {request.ExpiresAt:HH:mm:ss} 前确认", $"Confirm by {request.ExpiresAt:HH:mm:ss}");

    public void RefreshLanguage()
    {
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(FingerprintLabel));
        OnPropertyChanged(nameof(ExpiresAtText));
    }

    public ICommand AcceptCommand { get; } = new AsyncRelayCommand(() => respond(true));
    public ICommand RejectCommand { get; } = new AsyncRelayCommand(() => respond(false));
}
