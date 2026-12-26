using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace FT.Windows.Core.Transports.WifiDirect;

internal sealed class DirectHostProcess : IAsyncDisposable
{
    private const string HostScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $publisher = $null
        try {
            $profileJson = [Console]::In.ReadLine()
            if ([string]::IsNullOrWhiteSpace($profileJson)) { throw 'INVALID_PROFILE' }
            $profile = $profileJson | ConvertFrom-Json
            $publisher = [Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisher,Windows.Devices.WiFiDirect,ContentType=WindowsRuntime]::new()
            $publisher.Advertisement.IsAutonomousGroupOwnerEnabled = $true
            $publisher.Advertisement.LegacySettings.IsEnabled = $true
            $publisher.Advertisement.LegacySettings.Ssid = [string]$profile.ssid
            $publisher.Advertisement.LegacySettings.Passphrase.Password = [string]$profile.password
            $publisher.Start()
            $deadline = [DateTime]::UtcNow.AddSeconds(30)
            while ($publisher.Status.ToString() -eq 'Created' -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
            if ($publisher.Status.ToString() -ne 'Started') { throw ('STATUS_' + $publisher.Status.ToString()) }
            [Console]::Out.WriteLine('STARTED')
            [Console]::Out.Flush()
            $stop = [Console]::In.ReadLineAsync()
            while (-not $stop.IsCompleted -and $publisher.Status.ToString() -ne 'Aborted') { Start-Sleep -Milliseconds 200 }
        }
        catch {
            [Console]::Out.WriteLine('ERROR:' + $_.Exception.Message)
            [Console]::Out.Flush()
            exit 4
        }
        finally {
            if ($null -ne $publisher) {
                try { $publisher.Stop() } catch {}
                Start-Sleep -Milliseconds 300
            }
        }
        """;

    private Process? _process;

    public async Task StartAsync(DirectWifiProfile profile, CancellationToken cancellationToken)
    {
        if (_process is not null) throw new InvalidOperationException("临时网络已经启动。");
        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(executable)) throw new TransportException(NoticeCode.MissingPowershell);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(HostScript)));
        var process = Process.Start(start) ?? throw new TransportException(NoticeCode.HostFailed);
        _process = process;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(profile).AsMemory(), timeout.Token);
            await process.StandardInput.FlushAsync(timeout.Token);
            var response = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (response != "STARTED")
            {
                if (response?.StartsWith("ERROR:", StringComparison.Ordinal) != true) throw new TransportException(NoticeCode.NoHostStatus);
                throw new TransportException(new Notice(NoticeCode.CreateFailed, response[6..]));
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
        var process = _process;
        _process = null;
        if (process is null) return;
        try
        {
            if (!process.HasExited)
            {
                await process.StandardInput.WriteLineAsync("STOP");
                await process.StandardInput.FlushAsync();
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
        }
        finally { process.Dispose(); }
    }
}
