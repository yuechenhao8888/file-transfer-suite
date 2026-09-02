using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TrustedLanTransfer.Windows;

public sealed class LanCoordinator : ILocalTransferHandler, IAsyncDisposable
{
    private readonly LanSettingsStore _settingsStore = new();
    private readonly WifiNetworkService _wifi = new();
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private LanSettings _settings;
    private TcpTransferHost? _host;
    private UdpDiscoveryService? _discovery;
    private PairSession? _pair;
    private ReceiveContext? _incoming;
    private CancellationTokenSource? _networkLifetime;
    private Task? _heartbeatTask;
    private WifiSnapshot? _activeWifi;
    private string? _discoveryId;
    private DateTimeOffset _lastPeerHeartbeat;
    private bool _disposed;
    private int _pairing;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public LanCoordinator()
    {
        _settings = _settingsStore.Load();
        _settingsStore.Save(_settings);
        _wifi.Changed += OnNetworkChanged;
    }

    public event Action<string>? StatusChanged;
    public event Action<PairSession?>? PairChanged;
    public event Action<IncomingTransferInfo>? IncomingOffered;
    public event Action<TransferProgress>? TransferProgressChanged;
    public event Action<TransferResult>? IncomingCompleted;
    public event Action? IncomingStopped;
    public event Action<string>? TextReceived;
    public IReadOnlyList<TrustedWifi> TrustedNetworks => _settings.TrustedNetworks;
    public string DeviceName => _settings.DeviceName;
    public string InboxPath => _settings.InboxPath;
    public PairSession? CurrentPair => _pair;
    public bool HasIncomingTransfer => _incoming is not null;
    public WifiSnapshot? CurrentWifi => _wifi.GetCurrent();

    public async Task StartAsync()
    {
        await Task.Run(RemoveStaleReceiveDirectories);
        await EvaluateNetworkAsync();
    }

    public async Task AddCurrentWifiAsync()
    {
        var current = _wifi.GetCurrent() ?? throw new LanException("当前没有连接 Wi-Fi。");
        if (_settings.TrustedNetworks.All(item => item.Key != current.Key))
            _settings.TrustedNetworks.Add(new(current.Key, current.DisplayName, current.Ssid, current.Bssid, current.Gateway, DateTimeOffset.Now));
        _settingsStore.Save(_settings);
        await EvaluateNetworkAsync();
    }

    public async Task RemoveTrustedWifiAsync(string key)
    {
        _settings.TrustedNetworks.RemoveAll(item => item.Key == key);
        _settingsStore.Save(_settings);
        await EvaluateNetworkAsync();
    }

    public void SaveInbox(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new LanException("请选择收件目录。");
        _settings.InboxPath = Path.GetFullPath(path);
        _settingsStore.Save(_settings);
    }

    public async Task SaveDeviceNameAsync(string name)
    {
        _settings.DeviceName = name;
        _settingsStore.Save(_settings);
        await EvaluateNetworkAsync(forceRestart: true);
    }

    public async Task<PairReply> ClaimAsync(PairRequest claim, IPAddress remoteAddress, CancellationToken cancellationToken)
    {
        if (!ValidPeer(claim)) return new(false, null, "INVALID", null);
        var session = await TrySetPairAsync(claim, NormalizeAddress(remoteAddress), cancellationToken);
        return session is null ? new(false, null, "BUSY", null) : new(true, session.PairId, null, LocalRequest());
    }

    public async Task DisconnectAsync(PairControl control)
    {
        if (_pair is not null && control.PairId == _pair.PairId && control.DeviceId == _pair.PeerDeviceId) await ReleasePairAsync("对端已断开");
    }

    public async Task<bool> OfferAsync(TransferOffer offer, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            if (!MatchesPair(offer.PairId) || _incoming is not null) return false;
            FilePlanner.Validate(offer.Manifest);
            Directory.CreateDirectory(_settings.InboxPath);
            var root = Path.Combine(_settings.InboxPath, $".trusted-lan-{offer.TransferId}.part");
            if (Directory.Exists(root)) Directory.Delete(root, true);
            Directory.CreateDirectory(root);
            foreach (var entry in offer.Manifest.Entries)
            {
                var path = FilePlanner.SafePath(root, entry.Path);
                if (entry.Type == "directory") Directory.CreateDirectory(path);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous);
                    stream.SetLength(entry.Size);
                }
            }
            _incoming = new(offer.TransferId, offer.Manifest, root);
            IncomingOffered?.Invoke(new(offer.TransferId, offer.Manifest.Entries));
            TransferProgressChanged?.Invoke(new("正在接收", 0, offer.Manifest.TotalBytes, 0, offer.Manifest.TotalChunks));
            return true;
        }
        catch { return false; }
        finally { _stateGate.Release(); }
    }

    public async Task<bool> ChunkAsync(string transferId, int index, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var context = _incoming;
        if (context is null || context.TransferId != transferId || index != context.NextChunkIndex || index < 0 || index >= context.Manifest.TotalChunks || context.Completed[index]) return false;
        var entry = context.Manifest.Entries.FirstOrDefault(item => item.Type == "file" && index >= item.FirstChunk && index < item.FirstChunk + item.ChunkCount);
        if (entry is null) return false;
        var part = index - entry.FirstChunk;
        var expectedLength = (int)Math.Min(FilePlanner.ChunkSize, entry.Size - (long)part * FilePlanner.ChunkSize);
        if (data.Length != expectedLength) return false;
        await context.Gate.WaitAsync(cancellationToken);
        try
        {
            if (context.CurrentPath != entry.Path)
            {
                context.CloseCurrentFile();
                if (part != 0) return false;
                context.CurrentPath = entry.Path;
                context.CurrentStream = new FileStream(FilePlanner.SafePath(context.Root, entry.Path), FileMode.Open, FileAccess.Write, FileShare.Read, FilePlanner.ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            await context.CurrentStream!.WriteAsync(data, cancellationToken);
            context.Checksums[entry.Path].Append(data.Span);
            context.Completed[index] = true;
            context.NextChunkIndex++;
            context.CompletedBytes += data.Length;
            TransferProgressChanged?.Invoke(new("正在接收", context.CompletedBytes, context.Manifest.TotalBytes, context.CompletedCount, context.Manifest.TotalChunks));
            return true;
        }
        finally { context.Gate.Release(); }
    }

    public async Task<bool> FileCompleteAsync(FileComplete complete, CancellationToken cancellationToken)
    {
        var context = _incoming;
        if (context is null || context.TransferId != complete.TransferId) return false;
        var entry = context.Manifest.Entries.FirstOrDefault(item => item.Type == "file" && item.Path == complete.Path);
        if (entry is null) return false;
        await context.Gate.WaitAsync(cancellationToken);
        try
        {
            for (var index = entry.FirstChunk; index < entry.FirstChunk + entry.ChunkCount; index++) if (!context.Completed[index]) return false;
            if (!context.VerifiedFiles.Add(entry.Path)) return false;
            if (context.CurrentPath == entry.Path) context.CloseCurrentFile();
            if (context.Checksums[entry.Path].GetCurrent() != complete.Crc32) context.IntegrityFailed = true;
            return true;
        }
        finally { context.Gate.Release(); }
    }

    public async Task<TransferResult?> CompleteAsync(TransferComplete complete, CancellationToken cancellationToken)
    {
        var context = _incoming;
        if (!MatchesPair(complete.PairId) || context is null || context.TransferId != complete.TransferId) return null;
        await context.Gate.WaitAsync(cancellationToken);
        try
        {
            var fileCount = context.Manifest.Entries.Count(item => item.Type == "file");
            if (context.IntegrityFailed || context.CompletedCount != context.Manifest.TotalChunks || context.VerifiedFiles.Count != fileCount)
            {
                context.CloseCurrentFile();
                Directory.Delete(context.Root, true);
                _incoming = null;
                StatusChanged?.Invoke("文件完整性校验失败");
                IncomingStopped?.Invoke();
                return null;
            }
            var results = new List<string>();
            foreach (var top in context.Manifest.TopLevel)
            {
                var source = FilePlanner.SafePath(context.Root, top);
                var destination = UniqueTopLevelPath(_settings.InboxPath, top);
                if (Directory.Exists(source)) Directory.Move(source, destination);
                else File.Move(source, destination);
                results.Add(destination);
            }
            Directory.Delete(context.Root, false);
            _incoming = null;
            var result = new TransferResult(results);
            TransferProgressChanged?.Invoke(new("接收完成", context.Manifest.TotalBytes, context.Manifest.TotalBytes, context.Manifest.TotalChunks, context.Manifest.TotalChunks));
            IncomingCompleted?.Invoke(result);
            return result;
        }
        finally { context.Gate.Release(); if (_incoming != context) context.Dispose(); }
    }

    public async Task AbortTransferAsync(string transferId)
    {
        await _stateGate.WaitAsync();
        try
        {
            var context = _incoming;
            if (context is null || context.TransferId != transferId) return;
            _incoming = null;
            await RemoveReceiveContextAsync(context);
            StatusChanged?.Invoke("接收已中断");
            IncomingStopped?.Invoke();
        }
        finally { _stateGate.Release(); }
    }

    public async Task CancelCurrentTransferAsync()
    {
        var context = _incoming;
        if (context is null) return;
        if (_host?.CancelTransfer(context.TransferId) != true) await AbortTransferAsync(context.TransferId);
    }

    public Task<bool> TextAsync(TextMessage message, CancellationToken cancellationToken)
    {
        if (!MatchesPair(message.PairId)) return Task.FromResult(false);
        try
        {
            var bytes = StrictUtf8.GetBytes(message.Text);
            if (bytes.Length is < 1 or > 64 * 1024) return Task.FromResult(false);
            var checksum = new Crc32Checksum();
            checksum.Append(bytes);
            if (checksum.GetCurrent() != message.Crc32) return Task.FromResult(false);
            TextReceived?.Invoke(message.Text);
            return Task.FromResult(true);
        }
        catch (EncoderFallbackException) { return Task.FromResult(false); }
    }

    public async Task SendTextAsync(string text, CancellationToken cancellationToken)
    {
        var pair = _pair ?? throw new LanException("尚未连接另一台设备。");
        byte[] bytes;
        try { bytes = StrictUtf8.GetBytes(text); }
        catch (EncoderFallbackException exception) { throw new LanException("文字内容编码无效。", exception); }
        if (string.IsNullOrWhiteSpace(text)) throw new LanException("请输入要发送的文字。");
        if (bytes.Length > 64 * 1024) throw new LanException("文字消息不能超过 64 KiB。");
        var checksum = new Crc32Checksum();
        checksum.Append(bytes);
        using var client = await TcpProtocol.ConnectAsync(pair.PeerHost, pair.PeerPort, cancellationToken);
        await using var stream = client.GetStream();
        await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.Text, new TextMessage(pair.PairId, text, checksum.GetCurrent()), cancellationToken);
        var reply = await ReadReplyAsync(stream, cancellationToken);
        if (!reply.Accepted) throw new LanException("对端未能接收文字。");
    }

    public async Task SendAsync(IEnumerable<string> selectedPaths, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        var pair = _pair ?? throw new LanException("尚未连接另一台设备。");
        var plan = FilePlanner.Build(selectedPaths);
        var transferId = Guid.NewGuid().ToString("N");
        using var client = await TcpProtocol.ConnectAsync(pair.PeerHost, pair.PeerPort, cancellationToken);
        await using var stream = client.GetStream();
        await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.TransferOffer, new TransferOffer(pair.PairId, transferId, plan.Manifest), cancellationToken);
        var offerReply = await ReadReplyAsync(stream, cancellationToken);
        if (!offerReply.Accepted) throw new LanException("对端当前无法接收文件。");
        long completed = 0;
        var completedChunks = 0;
        progress.Report(new("正在发送", 0, plan.Manifest.TotalBytes, 0, plan.Manifest.TotalChunks));
        foreach (var file in plan.Files)
        {
            var checksum = new Crc32Checksum();
            await using var input = new FileStream(file.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, FilePlanner.ChunkSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            foreach (var chunk in plan.Chunks.Where(item => ReferenceEquals(item.File, file)))
            {
                var data = new byte[chunk.Length];
                await input.ReadExactlyAsync(data, cancellationToken);
                checksum.Append(data);
                await TcpProtocol.WriteChunkAsync(stream, chunk.Index, data, cancellationToken);
                completed += data.Length;
                completedChunks++;
                progress.Report(new("正在发送", completed, plan.Manifest.TotalBytes, completedChunks, plan.Manifest.TotalChunks));
            }
            await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.FileComplete, new FileComplete(transferId, file.Entry.Path, checksum.GetCurrent()), cancellationToken);
        }
        await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.TransferComplete, new TransferComplete(pair.PairId, transferId), cancellationToken);
        var completeReply = await ReadReplyAsync(stream, cancellationToken);
        if (!completeReply.Accepted) throw new LanException("文件完整性校验失败。");
        progress.Report(new("传输完成", plan.Manifest.TotalBytes, plan.Manifest.TotalBytes, plan.Manifest.TotalChunks, plan.Manifest.TotalChunks));
    }

    private async Task EvaluateNetworkAsync(bool forceRestart = false)
    {
        if (_disposed) return;
        var current = _wifi.GetCurrent();
        if (!forceRestart && current is not null && _activeWifi?.Key == current.Key && _host is not null) return;
        await StopNetworkAsync();
        if (current is null) { StatusChanged?.Invoke("当前没有连接 Wi-Fi"); return; }
        if (_settings.TrustedNetworks.All(item => item.Key != current.Key)) { StatusChanged?.Invoke($"{current.DisplayName} 尚未加入可信列表"); return; }
        await StartNetworkAsync(current);
    }

    private async Task StartNetworkAsync(WifiSnapshot wifi)
    {
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        if (!await FirewallAccessService.EnsureAsync(cancellation.Token))
        {
            cancellation.Dispose();
            StatusChanged?.Invoke("Windows 防火墙未允许本软件访问专用网络");
            return;
        }
        var host = new TcpTransferHost();
        await host.StartAsync(this, cancellation.Token);
        var discoveryId = Convert.ToHexString(Guid.NewGuid().ToByteArray().AsSpan(0, 8)).ToLowerInvariant();
        var discovery = new UdpDiscoveryService();
        discovery.PeerFound += OnPeerFound;
        await discovery.StartAsync(discoveryId, _settings.DeviceId, _settings.DeviceName, host.Port);
        _activeWifi = wifi;
        _networkLifetime = cancellation;
        _host = host;
        _discovery = discovery;
        _discoveryId = discoveryId;
        _heartbeatTask = HeartbeatLoopAsync(cancellation.Token);
        StatusChanged?.Invoke($"已连接可信 Wi-Fi：{wifi.DisplayName}，正在发现设备");
    }

    private async void OnPeerFound(DiscoveryPeer peer)
    {
        if (_disposed || peer.DeviceId == _settings.DeviceId) return;
        var currentPair = _pair;
        if (currentPair is not null)
        {
            if (currentPair.PeerDeviceId == peer.DeviceId && currentPair.PeerDiscoveryId == peer.DiscoveryId) _lastPeerHeartbeat = DateTimeOffset.UtcNow;
            return;
        }
        if (_discoveryId is null || string.CompareOrdinal(_discoveryId, peer.DiscoveryId) >= 0 || Interlocked.CompareExchange(ref _pairing, 1, 0) != 0) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_networkLifetime?.Token ?? _lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var client = await TcpProtocol.ConnectAsync(peer.Host, peer.Port, timeout.Token);
            await using var stream = client.GetStream();
            await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.PairRequest, LocalRequest(), timeout.Token);
            var frame = await TcpProtocol.ReadFrameAsync(stream, timeout.Token);
            if (frame.Type != TcpFrameType.PairReply) return;
            var reply = TcpProtocol.Deserialize<PairReply>(frame.Payload);
            if (reply is not { Accepted: true, PairId: not null, Peer: not null } || !ValidPeer(reply.Peer) || reply.Peer.DeviceId != peer.DeviceId || reply.Peer.DiscoveryId != peer.DiscoveryId || reply.Peer.Port != peer.Port) return;
            var session = await TrySetPairAsync(reply.Peer, peer.Host, timeout.Token);
            if (session is not null && session.PairId != reply.PairId) await ReleasePairAsync("配对信息无效，正在重新发现");
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) when (exception is IOException or SocketException) { StatusChanged?.Invoke("发现设备失败：" + exception.Message); }
        finally { Interlocked.Exchange(ref _pairing, 0); }
    }

    private async Task<PairSession?> TrySetPairAsync(PairRequest peer, string host, CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            if (_pair is not null) return _pair.PeerDeviceId == peer.DeviceId && _pair.PeerDiscoveryId == peer.DiscoveryId ? _pair : null;
            var pairId = ComputePairId(_discoveryId!, peer.DiscoveryId);
            _pair = new(pairId, peer.DeviceId, peer.DeviceName, peer.DiscoveryId, host, peer.Port);
            _lastPeerHeartbeat = DateTimeOffset.UtcNow;
            PairChanged?.Invoke(_pair);
            return _pair;
        }
        finally { _stateGate.Release(); }
    }

    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                if (_pair is not null && DateTimeOffset.UtcNow - _lastPeerHeartbeat > TimeSpan.FromSeconds(5)) await ReleasePairAsync("连接已断开，正在重新发现");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    private async Task ReleasePairAsync(string status)
    {
        await _stateGate.WaitAsync();
        try
        {
            _pair = null;
            if (_incoming is not null)
            {
                var context = _incoming;
                _incoming = null;
                await RemoveReceiveContextAsync(context);
                IncomingStopped?.Invoke();
            }
            PairChanged?.Invoke(null);
            StatusChanged?.Invoke(status);
        }
        finally { _stateGate.Release(); }
    }

    private async Task StopNetworkAsync()
    {
        var pair = _pair;
        if (pair is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                using var client = await TcpProtocol.ConnectAsync(pair.PeerHost, pair.PeerPort, timeout.Token);
                await using var stream = client.GetStream();
                await TcpProtocol.WriteJsonAsync(stream, TcpFrameType.Disconnect, new PairControl(pair.PairId, _settings.DeviceId), timeout.Token);
            }
            catch { }
        }
        _networkLifetime?.Cancel();
        if (_heartbeatTask is not null) { try { await _heartbeatTask; } catch (OperationCanceledException) { } }
        if (_discovery is not null) { _discovery.PeerFound -= OnPeerFound; await _discovery.DisposeAsync(); }
        if (_host is not null) await _host.DisposeAsync();
        _networkLifetime?.Dispose();
        _networkLifetime = null;
        _heartbeatTask = null;
        _discovery = null;
        _host = null;
        _discoveryId = null;
        _activeWifi = null;
        if (_pair is not null) await ReleasePairAsync("已断开");
    }

    private async void OnNetworkChanged()
    {
        try { await Task.Delay(500, _lifetime.Token); await EvaluateNetworkAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { StatusChanged?.Invoke(exception.Message); }
    }

    private PairRequest LocalRequest() => new(1, "windows", _settings.DeviceId, _settings.DeviceName, _discoveryId!, _host!.Port);
    private bool ValidPeer(PairRequest peer) => peer.Version == 1 && peer.Platform is "windows" or "android" && peer.DeviceId.Length == 32 && peer.DeviceId.All(Uri.IsHexDigit) && peer.DeviceId != _settings.DeviceId && peer.DiscoveryId.Length == 16 && peer.DiscoveryId.All(Uri.IsHexDigit) && !string.IsNullOrWhiteSpace(peer.DeviceName) && peer.DeviceName.Length <= 100 && peer.Port != 0;
    private bool MatchesPair(string pairId) => _pair is not null && pairId == _pair.PairId;
    private static string NormalizeAddress(IPAddress address) => (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    private static string ComputePairId(string first, string second) => string.CompareOrdinal(first, second) < 0 ? first + "-" + second : second + "-" + first;

    private void RemoveStaleReceiveDirectories()
    {
        if (!Directory.Exists(_settings.InboxPath)) return;
        foreach (var directory in Directory.EnumerateDirectories(_settings.InboxPath, ".trusted-lan-*.part", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(directory);
            if (!name.StartsWith(".trusted-lan-", StringComparison.Ordinal) || !name.EndsWith(".part", StringComparison.Ordinal)) continue;
            var transferId = name[13..^5];
            if (transferId.Length != 32 || !transferId.All(Uri.IsHexDigit)) continue;
            try { Directory.Delete(directory, true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task RemoveReceiveContextAsync(ReceiveContext context)
    {
        await context.Gate.WaitAsync();
        try { context.CloseCurrentFile(); }
        finally { context.Gate.Release(); context.Dispose(); }
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { if (Directory.Exists(context.Root)) Directory.Delete(context.Root, true); return; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 2) return;
                await Task.Delay(100);
            }
        }
    }

    private static async Task<ProtocolReply> ReadReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var frame = await TcpProtocol.ReadFrameAsync(stream, cancellationToken);
        if (frame.Type != TcpFrameType.Reply) throw new LanException("对端返回了无效响应。");
        return TcpProtocol.Deserialize<ProtocolReply>(frame.Payload);
    }

    private static string UniqueTopLevelPath(string root, string name)
    {
        var path = Path.Combine(root, name);
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var extension = Path.GetExtension(name);
        var stem = extension.Length == 0 ? name : name[..^extension.Length];
        for (var index = 1; ; index++)
        {
            path = Path.Combine(root, $"{stem} ({index}){extension}");
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _wifi.Changed -= OnNetworkChanged;
        _lifetime.Cancel();
        await StopNetworkAsync();
        _wifi.Dispose();
        _stateGate.Dispose();
        _lifetime.Dispose();
    }

    private sealed class ReceiveContext : IDisposable
    {
        public ReceiveContext(string transferId, LanManifest manifest, string root)
        {
            TransferId = transferId;
            Manifest = manifest;
            Root = root;
            Checksums = manifest.Entries.Where(item => item.Type == "file").ToDictionary(item => item.Path, _ => new Crc32Checksum(), StringComparer.Ordinal);
            Completed = new(manifest.TotalChunks);
        }

        public string TransferId { get; }
        public LanManifest Manifest { get; }
        public string Root { get; }
        public BitArray Completed { get; }
        public Dictionary<string, Crc32Checksum> Checksums { get; }
        public HashSet<string> VerifiedFiles { get; } = new(StringComparer.Ordinal);
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public long CompletedBytes { get; set; }
        public bool IntegrityFailed { get; set; }
        public int NextChunkIndex { get; set; }
        public string? CurrentPath { get; set; }
        public FileStream? CurrentStream { get; set; }
        public int CompletedCount { get { var count = 0; foreach (bool value in Completed) if (value) count++; return count; } }
        public void CloseCurrentFile() { CurrentStream?.Dispose(); CurrentStream = null; CurrentPath = null; }
        public void Dispose() { CloseCurrentFile(); Gate.Dispose(); }
    }
}
