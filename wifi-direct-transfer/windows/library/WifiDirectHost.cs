using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Windows.Devices.WiFiDirect;
using Windows.Foundation;

namespace WifiDirectTransfer.Windows;

public sealed class WifiDirectHost : IAsyncDisposable
{
    private Process? _agent;
    private NamedPipeServerStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    public async Task StartAsync(WifiProfile profile, CancellationToken cancellationToken)
    {
        if (_agent is not null) throw new InvalidOperationException("临时网络已经启动。");
        var executable = Environment.ProcessPath ?? throw new DirectTransferException("无法取得当前程序路径。");
        var pipeName = $"wifi-direct-host-{Guid.NewGuid():N}";
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
        start.ArgumentList.Add(WifiDirectHostAgent.Command);
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        start.ArgumentList.Add(pipeName);
        var agent = Process.Start(start) ?? throw new DirectTransferException("无法启动热点守护进程。");
        _agent = agent;
        _pipe = pipe;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            await pipe.WaitForConnectionAsync(timeout.Token);
            _reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
            _writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
            await _writer.WriteLineAsync(JsonSerializer.Serialize(profile).AsMemory(), timeout.Token);
            var response = await _reader.ReadLineAsync(timeout.Token);
            if (response != "STARTED")
            {
                if (response is null)
                {
                    try { await agent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken); } catch (Exception) { }
                    var exit = agent.HasExited ? agent.ExitCode.ToString() : "未知";
                    throw new DirectTransferException($"热点守护进程提前退出，代码 {exit}。");
                }
                throw new DirectTransferException($"无法创建 Wi-Fi Direct 网络：{response}");
            }
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        var agent = _agent;
        _agent = null;
        try { if (_writer is not null) await _writer.WriteLineAsync("STOP"); } catch (Exception) { }
        _writer?.Dispose();
        _reader?.Dispose();
        _pipe?.Dispose();
        _writer = null;
        _reader = null;
        _pipe = null;
        if (agent is null) return;
        try
        {
            if (!agent.HasExited) await agent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            try { agent.Kill(); } catch (Exception) { }
        }
        finally { agent.Dispose(); }
    }
}

public static class WifiDirectHostAgent
{
    public const string Command = "--wifi-direct-host-agent";

    public static bool CanHandle(string[] args) => args.Length == 3 && args[0] == Command && int.TryParse(args[1], out _) && !string.IsNullOrWhiteSpace(args[2]);

    public static async Task<int> RunAsync(string[] args)
    {
        if (!CanHandle(args) || !int.TryParse(args[1], out var parentId)) return 2;
        WiFiDirectAdvertisementPublisher? publisher = null;
        TypedEventHandler<WiFiDirectAdvertisementPublisher, WiFiDirectAdvertisementPublisherStatusChangedEventArgs>? handler = null;
        try
        {
            using var parent = Process.GetProcessById(parentId);
            await using var pipe = new NamedPipeClientStream(".", args[2], PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await pipe.ConnectAsync(connectTimeout.Token);
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
            try
            {
                var profileJson = await reader.ReadLineAsync(connectTimeout.Token);
                var profile = profileJson is null ? null : JsonSerializer.Deserialize<WifiProfile>(profileJson);
                if (profile is null) { await writer.WriteLineAsync("INVALID_PROFILE"); return 3; }
                publisher = new WiFiDirectAdvertisementPublisher();
                publisher.Advertisement.IsAutonomousGroupOwnerEnabled = true;
                publisher.Advertisement.LegacySettings.IsEnabled = true;
                publisher.Advertisement.LegacySettings.Ssid = profile.Ssid;
                publisher.Advertisement.LegacySettings.Passphrase.Password = profile.Password;
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                handler = (_, eventArgs) =>
                {
                    if (eventArgs.Status == WiFiDirectAdvertisementPublisherStatus.Started) started.TrySetResult();
                    else if (eventArgs.Status == WiFiDirectAdvertisementPublisherStatus.Aborted)
                    {
                        var exception = new DirectTransferException(eventArgs.Error.ToString());
                        started.TrySetException(exception);
                        aborted.TrySetResult();
                    }
                };
                publisher.StatusChanged += handler;
                publisher.Start();
                await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await writer.WriteLineAsync("STARTED");
                var command = reader.ReadLineAsync();
                await Task.WhenAny(command, parent.WaitForExitAsync(), aborted.Task);
                return 0;
            }
            catch (Exception exception)
            {
                try { await writer.WriteLineAsync($"{exception.GetType().Name}: {exception.Message}"); } catch (Exception) { }
                return 4;
            }
        }
        catch (Exception) { return 5; }
        finally
        {
            if (publisher is not null)
            {
                publisher.Stop();
                if (handler is not null) publisher.StatusChanged -= handler;
                await Task.Delay(300);
            }
        }
    }
}
