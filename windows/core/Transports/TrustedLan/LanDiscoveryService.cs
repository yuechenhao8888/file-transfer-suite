using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace FT.Windows.Core.Transports.TrustedLan;

internal sealed class LanDiscoveryService(TrustedLanOptions options) : IAsyncDisposable
{
    private const string Magic = "trusted-lan/v2";
    private readonly CancellationTokenSource _lifetime = new();
    private Socket? _socket;
    private Task? _receiveTask;
    private Task? _announceTask;
    private string _discoveryId = "";
    private string _deviceId = "";
    private string _deviceName = "";
    private ushort _servicePort;

    public event Action<LanDiscoveryPeer>? PeerFound;

    public Task StartAsync(string discoveryId, string deviceId, string deviceName, ushort servicePort)
    {
        _discoveryId = discoveryId;
        _deviceId = deviceId;
        _deviceName = deviceName;
        _servicePort = servicePort;

        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket = socket;
        if (options.UseLoopbackDiscovery)
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, options.DiscoveryPort));
        }
        else
        {
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Broadcast, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, options.DiscoveryPort));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(IPAddress.Parse(options.MulticastAddress)));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
        }

        _receiveTask = ReceiveLoopAsync(socket, _lifetime.Token);
        _announceTask = AnnounceLoopAsync(socket, _lifetime.Token);
        return Task.CompletedTask;
    }

    private async Task AnnounceLoopAsync(Socket socket, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Beacon(Magic, _discoveryId, _deviceId, _deviceName, _servicePort));
        var multicast = new IPEndPoint(IPAddress.Parse(options.MulticastAddress), options.DiscoveryPort);
        var broadcast = new IPEndPoint(IPAddress.Broadcast, options.DiscoveryPort);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (options.UseLoopbackDiscovery)
                {
                    foreach (var port in options.LoopbackDiscoveryPorts)
                    {
                        if (port == options.DiscoveryPort) continue;
                        await socket.SendToAsync(payload, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port), cancellationToken);
                    }
                }
                else
                {
                    await socket.SendToAsync(payload, SocketFlags.None, multicast, cancellationToken);
                    await socket.SendToAsync(payload, SocketFlags.None, broadcast, cancellationToken);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (SocketException) { await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken); }
        }
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, remote, cancellationToken);
                var beacon = JsonSerializer.Deserialize<Beacon>(buffer.AsSpan(0, result.ReceivedBytes));
                if (beacon is null ||
                    beacon.Magic != Magic ||
                    beacon.DiscoveryId == _discoveryId ||
                    beacon.DiscoveryId.Length != 16 ||
                    beacon.DeviceId.Length != 32 ||
                    string.IsNullOrWhiteSpace(beacon.DeviceName) ||
                    beacon.ServicePort == 0 ||
                    result.RemoteEndPoint is not IPEndPoint endpoint)
                {
                    continue;
                }
                var host = LanProtocol.NormalizeIp(endpoint.Address);
                PeerFound?.Invoke(new LanDiscoveryPeer(host, beacon.ServicePort, beacon.DiscoveryId, beacon.DeviceId, beacon.DeviceName));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _socket?.Dispose();
        if (_receiveTask is not null) { try { await _receiveTask; } catch (OperationCanceledException) { } }
        if (_announceTask is not null) { try { await _announceTask; } catch (OperationCanceledException) { } }
        _lifetime.Dispose();
    }

    private sealed record Beacon(string Magic, string DiscoveryId, string DeviceId, string DeviceName, ushort ServicePort);
}
