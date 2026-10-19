using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace WifiDirectTransfer.Windows;

public sealed class DirectCoordinator : IDirectTransferHandler, IAsyncDisposable
{
    private readonly SettingsStore _settingsStore = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _ignoredPeers = new(StringComparer.Ordinal);
    private DirectSettings _settings;
    private TransferServer? _server;
    private WifiDirectHost? _wifiHost;
    private NativeWifiClient? _wifiClient;
    private PairSession? _pair;
    private ReceiveContext? _incoming;
    private CancellationTokenSource? _discoveryLifetime;
    private CancellationTokenSource? _linkLifetime;
    private Task? _electionTask;
    private Task? _heartbeatTask;
    private TaskCompletionSource<PairSession>? _pairReady;
    private string? _activeLinkId;
    private string? _hostSession;
    private PendingPair? _pendingPair;
    private bool _disposed;
    private int _outgoing;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public DirectCoordinator()
    {
        _settings = _settingsStore.Load();
        _settingsStore.Save(_settings);
    }

    public event Action<string>? StatusChanged;
    public event Action<string>? NetworkStatusChanged;
    public event Action<PairSession?>? PairChanged;
    public event Action<IncomingTransferInfo>? IncomingOffered;
    public event Action<TransferProgress>? TransferProgressChanged;
    public event Action<TransferResult>? IncomingCompleted;
    public event Action<string>? TextReceived;
    public event Action<bool>? IncomingTransferStateChanged;
    public event Action<string, string>? PairConfirmationRequired;
    public string DeviceName => _settings.DeviceName;
    public string InboxPath => _settings.InboxPath;
    public IReadOnlyList<KnownDevice> KnownDevices => _settings.KnownDevices;
    public PairSession? CurrentPair => _pair;

    public async Task StartAsync()
    {
        if (!await FirewallAccessService.EnsureAsync(_lifetime.Token)) throw new DirectTransferException("Windows 防火墙未允许本软件接收连接。");
        var server = new TransferServer();
        await server.StartAsync(this);
        _server = server;
        await StartDiscoveryAsync();
    }

    public async Task SaveSettingsAsync(string deviceName, string inboxPath)
    {
        _settings.DeviceName = deviceName;
        _settings.InboxPath = inboxPath;
        _settingsStore.Save(_settings);
        await RestartDiscoveryAsync("设置已保存，正在重新发现设备");
    }

    public async Task RemoveKnownDeviceAsync(string deviceId)
    {
        _settings.KnownDevices.RemoveAll(item => string.Equals(item.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        _settingsStore.Save(_settings);
        if (_pair?.PeerDeviceId == deviceId) await ReleaseLinkAsync("已删除当前设备");
    }

    public async Task<PairWelcome> PairAsync(PairHello hello, IPAddress remoteAddress, CancellationToken cancellationToken)
    {
        if (_wifiHost is null || _hostSession is null || _pair is not null || _pendingPair is not null || hello.Version != 1 || hello.DeviceToken == LocalToken() || hello.ExpectedPeerToken != LocalToken()) return new(false, "BUSY", null, null, null, null, null);
        if (PairAuthentication.DeviceToken(hello.DeviceId) != hello.DeviceToken) return new(false, "INVALID", null, null, null, null, null);
        if (!PairAuthentication.Verify(PairAuthentication.SharedSecret, hello.AuthenticationTag, "hello", hello.DeviceId, hello.DeviceName, hello.DeviceToken, hello.ExpectedPeerToken)) return new(false, "AUTH", null, null, null, null, null);
        var linkId = PairAuthentication.DiscoveryLinkId(hello.DeviceToken, LocalToken(), _hostSession);
        _activeLinkId = linkId;
        BeginPendingPair(CreateSession(hello.DeviceId, hello.DeviceName, hello.DeviceToken, remoteAddress, linkId));
        var tag = PairAuthentication.Tag(PairAuthentication.SharedSecret, "welcome", _settings.DeviceId, _settings.DeviceName, LocalToken(), hello.DeviceToken, linkId);
        return new(true, null, _settings.DeviceId, _settings.DeviceName, LocalToken(), linkId, tag);
    }

    public Task<PairConfirmationResult> ConfirmPairAsync(PairConfirmation confirmation)
    {
        var pending = _pendingPair;
        if (pending is null || confirmation.DeviceId != pending.Session.PeerDeviceId || confirmation.LinkId != pending.Session.LinkId || !PairAuthentication.Verify(PairAuthentication.SharedSecret, confirmation.AuthenticationTag, "confirm-pair", confirmation.DeviceId, confirmation.LinkId)) return Task.FromResult(new PairConfirmationResult(false, false));
        pending.RemoteConfirmed = true;
        var localConfirmed = pending.LocalConfirmed;
        CompletePendingPair();
        return Task.FromResult(new PairConfirmationResult(true, localConfirmed));
    }

    public Task<bool> PingAsync(PairControl control) => Task.FromResult(ValidControl(control));

    public async Task DisconnectAsync(PairControl control)
    {
        if (ValidControl(control)) await ReleaseLinkAsync("对端已断开");
    }

    public async Task<bool> OfferAsync(TransferOffer offer, CancellationToken cancellationToken)
    {
        if (!ValidTransfer(offer.PairId, offer.LinkId, offer.TransferId, offer.AuthenticationTag, "offer") || Interlocked.CompareExchange(ref _outgoing, 0, 0) != 0) return false;
        await _stateGate.WaitAsync(cancellationToken);
        try
        {
            if (_incoming is not null) return false;
            FilePlanner.Validate(offer.Manifest);
            Directory.CreateDirectory(_settings.InboxPath);
            var root = Path.Combine(_settings.InboxPath, $".wifi-direct-{offer.TransferId}.part");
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
            IncomingTransferStateChanged?.Invoke(true);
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
        if (!ValidTransfer(complete.PairId, complete.LinkId, complete.TransferId, complete.AuthenticationTag, "complete") || context is null || context.TransferId != complete.TransferId) return null;
        await context.Gate.WaitAsync(cancellationToken);
        try
        {
            var fileCount = context.Manifest.Entries.Count(item => item.Type == "file");
            if (context.IntegrityFailed || context.CompletedCount != context.Manifest.TotalChunks || context.VerifiedFiles.Count != fileCount)
            {
                Directory.Delete(context.Root, true);
                _incoming = null;
                StatusChanged?.Invoke("文件 CRC32 完整性校验失败");
                return null;
            }
            var results = new List<string>();
            foreach (var top in context.Manifest.TopLevel)
            {
                var source = FilePlanner.SafePath(context.Root, top);
                var destination = UniqueTopLevelPath(_settings.InboxPath, top);
                if (Directory.Exists(source)) Directory.Move(source, destination); else File.Move(source, destination);
                results.Add(destination);
            }
            _incoming = null;
            var result = new TransferResult(results);
            TransferProgressChanged?.Invoke(new("接收完成", context.Manifest.TotalBytes, context.Manifest.TotalBytes, context.Manifest.TotalChunks, context.Manifest.TotalChunks));
            IncomingCompleted?.Invoke(result);
            return result;
        }
        finally
        {
            context.Gate.Release();
            if (_incoming != context) { context.Dispose(); IncomingTransferStateChanged?.Invoke(false); }
        }
    }

    public async Task AbortTransferAsync(string transferId)
    {
        await _stateGate.WaitAsync();
        try
        {
            var context = _incoming;
            if (context is null || context.TransferId != transferId) return;
            _incoming = null;
            try { if (Directory.Exists(context.Root)) Directory.Delete(context.Root, true); } catch (IOException) { }
            context.Dispose();
            IncomingTransferStateChanged?.Invoke(false);
            StatusChanged?.Invoke("接收已中断");
        }
        finally { _stateGate.Release(); }
    }

    public Task CancelIncomingTransferAsync()
    {
        var transferId = _incoming?.TransferId;
        return transferId is null ? Task.CompletedTask : AbortTransferAsync(transferId);
    }

    public Task<bool> TextAsync(TextMessage message, CancellationToken cancellationToken)
    {
        var pair = _pair;
        if (pair is null || message.PairId != pair.PairId || message.LinkId != pair.LinkId || !PairAuthentication.Verify(PairAuthentication.SharedSecret, message.AuthenticationTag, "text", message.PairId, message.LinkId, message.Text, message.Crc32.ToString())) return Task.FromResult(false);
        try
        {
            var bytes = StrictUtf8.GetBytes(message.Text);
            if (bytes.Length is < 1 or > 64 * 1024) return Task.FromResult(false);
            var checksum = new Crc32Checksum(); checksum.Append(bytes);
            if (checksum.GetCurrent() != message.Crc32) return Task.FromResult(false);
            TextReceived?.Invoke(message.Text);
            return Task.FromResult(true);
        }
        catch (EncoderFallbackException) { return Task.FromResult(false); }
    }

    public async Task SendTextAsync(string text, CancellationToken cancellationToken)
    {
        var pair = _pair ?? throw new DirectTransferException("尚未连接另一台设备。");
        byte[] bytes;
        try { bytes = StrictUtf8.GetBytes(text); }
        catch (EncoderFallbackException exception) { throw new DirectTransferException("文字内容编码无效。", exception); }
        if (string.IsNullOrWhiteSpace(text)) throw new DirectTransferException("请输入要发送的文字。");
        if (bytes.Length > 64 * 1024) throw new DirectTransferException("文字消息不能超过 64 KiB。");
        var checksum = new Crc32Checksum(); checksum.Append(bytes);
        var crc = checksum.GetCurrent();
        var tag = PairAuthentication.Tag(PairAuthentication.SharedSecret, "text", pair.PairId, pair.LinkId, text, crc.ToString());
        using var client = await DirectProtocol.ConnectAsync(pair.PeerAddress, pair.PeerPort, cancellationToken);
        await using var stream = client.GetStream();
        await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Text, new TextMessage(pair.PairId, pair.LinkId, text, crc, tag), cancellationToken);
        var reply = await ReadReplyAsync(stream, cancellationToken);
        if (!reply.Accepted) throw new DirectTransferException("对端未能接收文字。");
    }

    public async Task SendAsync(IEnumerable<string> selectedPaths, IProgress<TransferProgress> progress, CancellationToken cancellationToken)
    {
        var pair = _pair ?? throw new DirectTransferException("尚未连接另一台设备。");
        if (Interlocked.CompareExchange(ref _outgoing, 1, 0) != 0 || _incoming is not null) throw new DirectTransferException("当前正在传输其他任务。");
        try
        {
            var plan = FilePlanner.Build(selectedPaths);
            var transferId = Guid.NewGuid().ToString("N");
            using var client = await DirectProtocol.ConnectAsync(pair.PeerAddress, pair.PeerPort, cancellationToken);
            await using var stream = client.GetStream();
            var offerTag = PairAuthentication.Tag(PairAuthentication.SharedSecret, "offer", pair.PairId, pair.LinkId, transferId);
            await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.TransferOffer, new TransferOffer(pair.PairId, pair.LinkId, transferId, plan.Manifest, offerTag), cancellationToken);
            var offerReply = await ReadReplyAsync(stream, cancellationToken);
            if (!offerReply.Accepted) throw new DirectTransferException("对端当前无法接收文件。");
            long completed = 0; var completedChunks = 0;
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
                    await DirectProtocol.WriteChunkAsync(stream, chunk.Index, data, cancellationToken);
                    completed += data.Length; completedChunks++;
                    progress.Report(new("正在发送", completed, plan.Manifest.TotalBytes, completedChunks, plan.Manifest.TotalChunks));
                }
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.FileComplete, new FileComplete(transferId, file.Entry.Path, checksum.GetCurrent()), cancellationToken);
            }
            var completeTag = PairAuthentication.Tag(PairAuthentication.SharedSecret, "complete", pair.PairId, pair.LinkId, transferId);
            await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.TransferComplete, new TransferComplete(pair.PairId, pair.LinkId, transferId, completeTag), cancellationToken);
            var completeReply = await ReadReplyAsync(stream, cancellationToken);
            if (!completeReply.Accepted) throw new DirectTransferException("文件 CRC32 完整性校验失败。");
            progress.Report(new("传输完成", plan.Manifest.TotalBytes, plan.Manifest.TotalBytes, plan.Manifest.TotalChunks, plan.Manifest.TotalChunks));
        }
        finally { Interlocked.Exchange(ref _outgoing, 0); }
    }

    private Task StartDiscoveryAsync()
    {
        _discoveryLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _electionTask = DiscoveryLoopAsync(_discoveryLifetime.Token);
        NetworkStatusChanged?.Invoke("Wi-Fi 自动发现已启动");
        return Task.CompletedTask;
    }

    private async Task DiscoveryLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_pair is not null) { await Task.Delay(1000, cancellationToken); continue; }
                await CleanupWifiAsync();
                await NativeWifiClient.RemoveDiscoveryProfilesAsync();
                _pendingPair = null;
                _activeLinkId = null;
                _hostSession = null;
                _linkLifetime?.Cancel();
                _linkLifetime?.Dispose();
                _linkLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                NetworkStatusChanged?.Invoke("正在扫描附近设备");
                var peer = await NativeWifiClient.FindDiscoveryPeerAsync(LocalToken(), _linkLifetime.Token);
                foreach (var expired in _ignoredPeers.Where(item => item.Value <= DateTimeOffset.UtcNow).Select(item => item.Key).ToArray()) _ignoredPeers.Remove(expired);
                if (peer is not null && !_ignoredPeers.ContainsKey(peer.Token))
                {
                    NetworkStatusChanged?.Invoke("正在确认对端仍然存在");
                    var confirmed = await NativeWifiClient.FindDiscoveryPeerAsync(LocalToken(), _linkLifetime.Token);
                    if (confirmed?.Token == peer.Token)
                    {
                        try { await RunDiscoveryJoinerAsync(confirmed, _linkLifetime.Token); }
                        catch { _ignoredPeers[peer.Token] = DateTimeOffset.UtcNow.AddSeconds(30); throw; }
                    }
                    else await RunDiscoveryHostAsync(_linkLifetime.Token);
                }
                else await RunDiscoveryHostAsync(_linkLifetime.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (Exception exception) { StatusChanged?.Invoke($"自动发现暂未成功：{exception.Message}"); }
            if (_pair is null) await Task.Delay(Random.Shared.Next(700, 2600), cancellationToken);
        }
    }

    private async Task RunDiscoveryHostAsync(CancellationToken cancellationToken)
    {
        _hostSession = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var profile = PairAuthentication.DiscoveryProfile(LocalToken());
        var host = new WifiDirectHost();
        _wifiHost = host;
        NetworkStatusChanged?.Invoke("未发现设备，正在创建临时 Wi-Fi");
        await host.StartAsync(profile, cancellationToken);
        _pairReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        NetworkStatusChanged?.Invoke($"正在等待设备加入：{profile.Ssid}");
        var completed = await Task.WhenAny(_pairReady.Task, Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(12, 23)), cancellationToken));
        if (completed == _pairReady.Task) await _pairReady.Task;
        else if (_pendingPair is not null) await _pairReady.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
    }

    private async Task RunDiscoveryJoinerAsync(WifiDiscoveryPeer peer, CancellationToken cancellationToken)
    {
        var profile = peer.Profile;
        var client = new NativeWifiClient();
        _wifiClient = client;
        NetworkStatusChanged?.Invoke($"正在自动加入：{profile.Ssid}");
        var hostAddress = await client.ConnectAsync(profile, cancellationToken);
        var hello = new PairHello(1, _settings.DeviceId, _settings.DeviceName, LocalToken(), peer.Token, "", PairAuthentication.Tag(PairAuthentication.SharedSecret, "hello", _settings.DeviceId, _settings.DeviceName, LocalToken(), peer.Token));
        using var connection = await DirectProtocol.ConnectAsync(hostAddress, TransferServer.Port, cancellationToken);
        await using var stream = connection.GetStream();
        await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.PairHello, hello, cancellationToken);
        var frame = await DirectProtocol.ReadFrameAsync(stream, cancellationToken);
        if (frame.Type != DirectFrameType.PairWelcome) throw new DirectTransferException("建网端没有返回配对结果。");
        var welcome = DirectProtocol.Deserialize<PairWelcome>(frame.Payload);
        if (!welcome.Accepted || welcome.DeviceId is null || welcome.DeviceName is null || welcome.DeviceToken != peer.Token || welcome.LinkId is null || welcome.AuthenticationTag is null) throw new DirectTransferException("建网端拒绝了配对。");
        if (PairAuthentication.DeviceToken(welcome.DeviceId) != welcome.DeviceToken || !PairAuthentication.Verify(PairAuthentication.SharedSecret, welcome.AuthenticationTag, "welcome", welcome.DeviceId, welcome.DeviceName, welcome.DeviceToken, LocalToken(), welcome.LinkId)) throw new DirectTransferException("建网端身份验证失败。");
        _activeLinkId = welcome.LinkId;
        _pairReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginPendingPair(CreateSession(welcome.DeviceId, welcome.DeviceName, welcome.DeviceToken, hostAddress, welcome.LinkId));
        await _pairReady.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
    }

    private PairSession CreateSession(string peerDeviceId, string peerName, string peerToken, IPAddress address, string linkId)
    {
        var pairId = PairAuthentication.PairId(PairAuthentication.SharedSecret, _settings.DeviceId, peerDeviceId);
        return new(pairId, linkId, peerDeviceId, peerName, peerToken, address, TransferServer.Port);
    }

    public async Task ConfirmPendingPairAsync(string confirmationCode)
    {
        var pending = _pendingPair ?? throw new DirectTransferException("当前没有等待确认的设备。");
        if (PairAuthentication.ConfirmationCode(pending.Session.LinkId, _settings.DeviceId, pending.Session.PeerDeviceId) != confirmationCode) throw new DirectTransferException("本次配对已失效，请重新核对配对码。");
        pending.LocalConfirmed = true;
        await SendPairConfirmationAsync(pending, _linkLifetime?.Token ?? _lifetime.Token);
        CompletePendingPair();
    }

    public void CancelPendingPair(string confirmationCode)
    {
        var pending = _pendingPair;
        if (pending is null || PairAuthentication.ConfirmationCode(pending.Session.LinkId, _settings.DeviceId, pending.Session.PeerDeviceId) != confirmationCode) return;
        _ignoredPeers[pending.Session.PeerToken] = DateTimeOffset.UtcNow.AddSeconds(30);
        _pendingPair = null;
        _pairReady?.TrySetCanceled();
        _linkLifetime?.Cancel();
        StatusChanged?.Invoke("已取消首次配对");
    }

    private void BeginPendingPair(PairSession session)
    {
        if (_pair is not null) return;
        var trusted = _settings.KnownDevices.Any(item => string.Equals(item.DeviceId, session.PeerDeviceId, StringComparison.OrdinalIgnoreCase));
        var pending = new PendingPair(session) { LocalConfirmed = trusted };
        _pendingPair = pending;
        NetworkStatusChanged?.Invoke(trusted ? "正在恢复可信设备连接" : "等待双方确认配对");
        if (trusted) _ = SendPairConfirmationAsync(pending, _linkLifetime?.Token ?? _lifetime.Token);
        else PairConfirmationRequired?.Invoke(session.PeerName, PairAuthentication.ConfirmationCode(session.LinkId, _settings.DeviceId, session.PeerDeviceId));
    }

    private async Task SendPairConfirmationAsync(PendingPair pending, CancellationToken cancellationToken)
    {
        var confirmation = new PairConfirmation(_settings.DeviceId, pending.Session.LinkId, PairAuthentication.Tag(PairAuthentication.SharedSecret, "confirm-pair", _settings.DeviceId, pending.Session.LinkId));
        for (var attempt = 0; attempt < 30 && ReferenceEquals(_pendingPair, pending) && _pair is null; attempt++)
        {
            try
            {
                using var client = await DirectProtocol.ConnectAsync(pending.Session.PeerAddress, pending.Session.PeerPort, cancellationToken);
                await using var stream = client.GetStream();
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.PairConfirm, confirmation, cancellationToken);
                var reply = await ReadReplyAsync(stream, cancellationToken);
                if (reply.Accepted)
                {
                    if (reply.Confirmed) { pending.RemoteConfirmed = true; CompletePendingPair(); }
                    return;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            await Task.Delay(500, cancellationToken);
        }
    }

    private void CompletePendingPair()
    {
        var pending = _pendingPair;
        if (pending is not { LocalConfirmed: true, RemoteConfirmed: true }) return;
        _pendingPair = null;
        SetPair(pending.Session);
    }

    private void SetPair(PairSession session)
    {
        if (_pair is not null) return;
        _pair = session;
        SaveKnownDevice(session.PeerDeviceId, session.PeerName);
        _pairReady?.TrySetResult(session);
        NetworkStatusChanged?.Invoke("Wi-Fi Direct 已连接");
        StatusChanged?.Invoke("可以发送文件或文字");
        PairChanged?.Invoke(session);
        _heartbeatTask = HeartbeatLoopAsync(session, _linkLifetime?.Token ?? _lifetime.Token);
    }

    private async Task HeartbeatLoopAsync(PairSession session, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested && ReferenceEquals(_pair, session))
        {
            try
            {
                await Task.Delay(2000, cancellationToken);
                using var client = await DirectProtocol.ConnectAsync(session.PeerAddress, session.PeerPort, cancellationToken);
                await using var stream = client.GetStream();
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Ping, Control(session), cancellationToken);
                var reply = await ReadReplyAsync(stream, cancellationToken);
                failures = reply.Accepted ? 0 : failures + 1;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception) { failures++; }
            if (failures >= 3) { await ReleaseLinkAsync("对端连接已断开"); break; }
        }
    }

    private PairControl Control(PairSession pair) => new(pair.PairId, pair.LinkId, _settings.DeviceId, PairAuthentication.Tag(PairAuthentication.SharedSecret, "control", pair.PairId, pair.LinkId, _settings.DeviceId));
    private bool ValidControl(PairControl control) => _pair is { } pair && control.PairId == pair.PairId && control.LinkId == pair.LinkId && control.DeviceId == pair.PeerDeviceId && PairAuthentication.Verify(PairAuthentication.SharedSecret, control.AuthenticationTag, "control", control.PairId, control.LinkId, control.DeviceId);
    private bool ValidTransfer(string pairId, string linkId, string transferId, string tag, string action) => _pair is { } pair && pairId == pair.PairId && linkId == pair.LinkId && PairAuthentication.Verify(PairAuthentication.SharedSecret, tag, action, pairId, linkId, transferId);

    private async Task RestartDiscoveryAsync(string status)
    {
        await ReleaseLinkAsync(status);
        _discoveryLifetime?.Cancel();
        if (_electionTask is not null) { try { await _electionTask; } catch (OperationCanceledException) { } }
        _discoveryLifetime?.Dispose();
        _discoveryLifetime = null;
        await StartDiscoveryAsync();
        StatusChanged?.Invoke(status);
    }

    private async Task ReleaseLinkAsync(string status)
    {
        var pair = _pair;
        _pair = null;
        _linkLifetime?.Cancel();
        if (pair is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var client = await DirectProtocol.ConnectAsync(pair.PeerAddress, pair.PeerPort, timeout.Token);
                await using var stream = client.GetStream();
                await DirectProtocol.WriteJsonAsync(stream, DirectFrameType.Disconnect, Control(pair), timeout.Token);
            }
            catch (Exception) { }
        }
        await CleanupWifiAsync();
        _activeLinkId = null;
        _hostSession = null;
        _pendingPair = null;
        PairChanged?.Invoke(null);
        NetworkStatusChanged?.Invoke("Wi-Fi 自动发现已启动");
        StatusChanged?.Invoke(status);
    }

    private async Task CleanupWifiAsync()
    {
        if (_wifiClient is not null) { await _wifiClient.DisposeAsync(); _wifiClient = null; }
        if (_wifiHost is not null) { await _wifiHost.DisposeAsync(); _wifiHost = null; }
    }

    private void SaveKnownDevice(string deviceId, string deviceName)
    {
        _settings.KnownDevices.RemoveAll(item => string.Equals(item.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        _settings.KnownDevices.Add(new(deviceId, deviceName, DateTimeOffset.Now));
        _settingsStore.Save(_settings);
    }

    private string LocalToken() => PairAuthentication.DeviceToken(_settings.DeviceId);

    private static string UniqueTopLevelPath(string inbox, string name)
    {
        var candidate = Path.Combine(inbox, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        var extension = Path.GetExtension(name); var stem = Path.GetFileNameWithoutExtension(name);
        for (var number = 1; ; number++)
        {
            candidate = Path.Combine(inbox, $"{stem} ({number}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    private static async Task<ProtocolReply> ReadReplyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var frame = await DirectProtocol.ReadFrameAsync(stream, cancellationToken);
        if (frame.Type != DirectFrameType.Reply) throw new DirectTransferException("对端返回了无效响应。");
        return DirectProtocol.Deserialize<ProtocolReply>(frame.Payload);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _discoveryLifetime?.Cancel();
        if (_pair is not null) await ReleaseLinkAsync("软件已关闭");
        if (_server is not null) await _server.DisposeAsync();
        await CleanupWifiAsync();
        if (_electionTask is not null) { try { await _electionTask; } catch (OperationCanceledException) { } }
        _discoveryLifetime?.Dispose();
        _linkLifetime?.Dispose();
        _stateGate.Dispose();
        _lifetime.Dispose();
    }

    private sealed class PendingPair(PairSession session)
    {
        public PairSession Session { get; } = session;
        public bool LocalConfirmed { get; set; }
        public bool RemoteConfirmed { get; set; }
    }

    private sealed class ReceiveContext : IDisposable
    {
        public ReceiveContext(string transferId, DirectManifest manifest, string root)
        {
            TransferId = transferId; Manifest = manifest; Root = root; Completed = new BitArray(manifest.TotalChunks);
            Checksums = manifest.Entries.Where(item => item.Type == "file").ToDictionary(item => item.Path, _ => new Crc32Checksum(), StringComparer.Ordinal);
        }
        public string TransferId { get; }
        public DirectManifest Manifest { get; }
        public string Root { get; }
        public BitArray Completed { get; }
        public Dictionary<string, Crc32Checksum> Checksums { get; }
        public HashSet<string> VerifiedFiles { get; } = new(StringComparer.Ordinal);
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string? CurrentPath { get; set; }
        public FileStream? CurrentStream { get; set; }
        public int NextChunkIndex { get; set; }
        public long CompletedBytes { get; set; }
        public bool IntegrityFailed { get; set; }
        public int CompletedCount { get { var count = 0; foreach (bool value in Completed) if (value) count++; return count; } }
        public void CloseCurrentFile() { CurrentStream?.Dispose(); CurrentStream = null; CurrentPath = null; }
        public void Dispose() { CloseCurrentFile(); Gate.Dispose(); }
    }
}
