using System.Windows.Input;
using FT.Windows.Core.Transports;
using FT.Windows.Infrastructure;

namespace FT.Windows.ViewModels;

public sealed class PairConfirmationViewModel(PairConfirmationRequest request, Func<bool, Task> respond) : ObservableObject
{
    public string RequestId => request.RequestId;
    public string ModeLabel => request.Mode == TransferMode.TrustedLan ? "可信局域网 v2" : "Wi-Fi Direct";
    public string PeerDeviceName => request.PeerDeviceName;
    public string PeerDeviceId => request.PeerDeviceId;
    public string ShortFingerprint => request.ShortFingerprint;
    public string ConfirmationCode => request.ConfirmationCode;
    public string ExpiresAtText => request.ExpiresAt.ToString("HH:mm:ss");

    public ICommand AcceptCommand { get; } = new AsyncRelayCommand(() => respond(true));
    public ICommand RejectCommand { get; } = new AsyncRelayCommand(() => respond(false));
}
