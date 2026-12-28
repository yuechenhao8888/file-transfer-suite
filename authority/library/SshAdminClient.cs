using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ServerTransfer.Authority;

public sealed class SshAdminClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    public async Task InitializeAsync(AuthoritySettings settings, byte[] rootPublicKey, CancellationToken cancellationToken) =>
        _ = await ExecuteAsync(settings, ["authority", "init", Binary(rootPublicKey)], cancellationToken);

    public async Task ResetAsync(AuthoritySettings settings, byte[] rootPublicKey, CancellationToken cancellationToken) =>
        _ = await ExecuteAsync(settings, ["authority", "reset", Binary(rootPublicKey)], cancellationToken);

    public async Task<IReadOnlyList<PendingEnrollment>> ListEnrollmentsAsync(AuthoritySettings settings, CancellationToken cancellationToken)
    {
        var result = await ExecuteAsync(settings, ["enrollment", "list"], cancellationToken);
        return Deserialize<List<PendingEnrollment>>(result.StandardOutput);
    }

    public async Task OpenEnrollmentAsync(AuthoritySettings settings, CancellationToken cancellationToken) =>
        _ = await ExecuteAsync(settings, ["enrollment", "open"], cancellationToken);

    public async Task CloseEnrollmentAsync(AuthoritySettings settings, CancellationToken cancellationToken) =>
        _ = await ExecuteAsync(settings, ["enrollment", "close"], cancellationToken);

    public async Task ApproveAsync(AuthoritySettings settings, string enrollmentId, SignedDeviceCertificate certificate, CancellationToken cancellationToken) =>
        _ = await ExecuteAsync(settings, ["enrollment", "approve", Token(enrollmentId), Binary(certificate.Certificate), Binary(certificate.RootSignature)], cancellationToken);

    public async Task<IReadOnlyList<AuthorizedDevice>> ListDevicesAsync(AuthoritySettings settings, CancellationToken cancellationToken)
    {
        var result = await ExecuteAsync(settings, ["device", "list"], cancellationToken);
        return Deserialize<List<AuthorizedDevice>>(result.StandardOutput);
    }

    public async Task RenameAsync(AuthoritySettings settings, string deviceId, string name, CancellationToken cancellationToken)
    {
        var encodedName = "base64:" + Base64Url.Encode(Encoding.UTF8.GetBytes(name));
        _ = await ExecuteAsync(settings, ["device", "rename", Token(deviceId), encodedName], cancellationToken);
    }

    public async Task RevokeAsync(AuthoritySettings settings, string deviceId, CancellationToken cancellationToken) =>
        _ = await ExecuteAsync(settings, ["device", "revoke", Token(deviceId)], cancellationToken);

    public async Task DeleteAsync(AuthoritySettings settings, string deviceId, CancellationToken cancellationToken) =>
        _ = await ExecuteAsync(settings, ["device", "delete", Token(deviceId)], cancellationToken);

    public async Task<ClientConnectionInfo> GetClientConnectionInfoAsync(AuthoritySettings settings, CancellationToken cancellationToken)
    {
        const string remoteCommand = "cat /etc/file-transfer/server.crt && printf '\\n---FT-UNIT---\\n' && (cat /etc/systemd/system/file-transfer.service 2>/dev/null || true)";
        var result = await ExecuteRawAsync(settings, remoteCommand, cancellationToken);
        return ParseClientConnectionInfo(result.StandardOutput, settings.SshTarget);
    }

    public static ClientConnectionInfo ParseClientConnectionInfo(string output, string sshTarget)
    {
        const string marker = "---FT-UNIT---";
        var markerIndex = output.IndexOf(marker, StringComparison.Ordinal);
        var certSection = markerIndex >= 0 ? output[..markerIndex] : output;
        var unitSection = markerIndex >= 0 ? output[(markerIndex + marker.Length)..] : "";

        const string beginTag = "-----BEGIN CERTIFICATE-----";
        const string endTag = "-----END CERTIFICATE-----";
        var beginIndex = certSection.IndexOf(beginTag, StringComparison.Ordinal);
        var endIndex = beginIndex >= 0 ? certSection.IndexOf(endTag, beginIndex, StringComparison.Ordinal) : -1;
        if (beginIndex < 0 || endIndex < 0)
            throw new AuthorityException("服务器未返回有效的 TLS 证书。", "The server did not return a valid TLS certificate.");

        var pem = certSection[beginIndex..(endIndex + endTag.Length)];
        X509Certificate2 certificate;
        try { certificate = X509Certificate2.CreateFromPem(pem); }
        catch (CryptographicException exception) { throw new AuthorityException("服务器 TLS 证书格式无效。", "The server TLS certificate is invalid.", exception); }

        using (certificate)
        {
            var spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
            var fingerprint = Convert.ToBase64String(SHA256.HashData(spki));
            var host = ExtractHost(certificate, sshTarget);
            var port = ExtractPort(unitSection);
            return new($"https://{host}:{port}", fingerprint);
        }
    }

    public static IReadOnlyList<string> BuildArguments(AuthoritySettings settings, IReadOnlyList<string> arguments)
    {
        AuthoritySettingsStore.ValidateConnection(settings.SshTarget, settings.SshPort, settings.RemoteAdminPath);
        var list = new List<string>(7 + arguments.Count)
        {
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=10",
            "-p", settings.SshPort.ToString(CultureInfo.InvariantCulture),
            "--",
            settings.SshTarget,
            settings.RemoteAdminPath
        };
        foreach (var argument in arguments) list.Add(Token(argument));
        return list;
    }

    private async Task<SshResult> ExecuteAsync(AuthoritySettings settings, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var args = BuildArguments(settings, arguments);
        return await RunSshAsync(args, arguments, cancellationToken);
    }

    private async Task<SshResult> ExecuteRawAsync(AuthoritySettings settings, string remoteCommand, CancellationToken cancellationToken)
    {
        AuthoritySettingsStore.ValidateConnection(settings.SshTarget, settings.SshPort, settings.RemoteAdminPath);
        string[] args =
        [
            "-o", "BatchMode=yes",
            "-o", "ConnectTimeout=10",
            "-p", settings.SshPort.ToString(CultureInfo.InvariantCulture),
            "--",
            settings.SshTarget,
            remoteCommand
        ];
        return await RunSshAsync(args, [], cancellationToken);
    }

    private async Task<SshResult> RunSshAsync(IReadOnlyList<string> sshArguments, IReadOnlyList<string> adminArguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            FileName = "ssh.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in sshArguments) start.ArgumentList.Add(argument);

        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        try { if (!process.Start()) throw new AuthorityException("无法启动系统 SSH。", "Cannot start Windows OpenSSH."); }
        catch (System.ComponentModel.Win32Exception exception) { throw new AuthorityException("找不到 Windows 系统 ssh.exe。", "Windows ssh.exe was not found.", exception); }

        void StopProcess()
        {
            try { process.Kill(true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
        }

        using var cancelProcess = cancellationToken.Register(StopProcess);
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = new CancellationTokenSource(_timeout);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            StopProcess();
            await process.WaitForExitAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new AuthorityException("SSH 操作超时。", "The SSH operation timed out.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        var output = (await outputTask).Trim();
        var error = (await errorTask).Trim();
        if (process.ExitCode == 64 && adminArguments.Count >= 2 && adminArguments[0] == "device" && adminArguments[1] == "delete") throw new AuthorityException("服务器管理程序尚不支持永久删除，请先更新 server-transfer-admin。", "Update server-transfer-admin to enable permanent deletion.");
        if (process.ExitCode != 0) throw MapSshError(error);
        return new(output, error, process.ExitCode);
    }

    private static string ExtractHost(X509Certificate2 certificate, string sshTarget)
    {
        var san = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (san is not null)
        {
            foreach (var dns in san.EnumerateDnsNames())
            {
                if (!string.IsNullOrWhiteSpace(dns)) return dns.Trim();
            }
            foreach (var ip in san.EnumerateIPAddresses())
            {
                return ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
            }
        }
        var at = sshTarget.LastIndexOf('@');
        var fallback = (at >= 0 ? sshTarget[(at + 1)..] : sshTarget).Trim();
        if (string.IsNullOrWhiteSpace(fallback))
            throw new AuthorityException("无法确定服务器地址。", "Cannot determine the server address.");
        return fallback;
    }

    private static int ExtractPort(string unitSection)
    {
        var match = Regex.Match(unitSection, @"ASPNETCORE_URLS=https://(?:\[[^\]]+\]|[^:\s;]+):(\d{1,5})");
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535)
            return port;
        return 8443;
    }

    private static T Deserialize<T>(string json)
    {
        try { return JsonSerializer.Deserialize<T>(json, JsonOptions) ?? throw new JsonException(); }
        catch (JsonException exception) { throw new AuthorityException("服务器管理程序返回了无效数据。", "The remote admin tool returned invalid data.", exception); }
    }

    private static string Binary(byte[] value) => "base64:" + Base64Url.Encode(value);

    private static string Token(string value)
    {
        if (string.IsNullOrEmpty(value) || value.StartsWith('-') || value.Any(character => !(char.IsLetterOrDigit(character) || character is '/' or '.' or '-' or '_' or ':' or '@')))
            throw new AuthorityException("管理命令包含无效参数。", "The admin command contains an invalid argument.");
        return value;
    }

    private static AuthorityException MapSshError(string error)
    {
        if (error.Contains("DEVICE_NOT_REVOKED", StringComparison.Ordinal)) return new("请先撤销设备，再执行永久删除。", "Revoke access before permanently deleting the device.");
        if (error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)) return new("SSH 身份验证失败。", "SSH authentication failed.");
        if (error.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase)) return new("SSH 主机密钥尚未确认或已经变化。", "The SSH host key is unverified or has changed.");
        if (error.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)) return new("服务器拒绝了 SSH 连接。", "The server refused the SSH connection.");
        if (error.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return new("无法连接服务器 SSH。", "Cannot connect to the server over SSH.");
        var firstLine = error.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrWhiteSpace(firstLine)
            ? new("服务器管理操作失败。", "Server operation failed.")
            : new($"服务器管理操作失败：{firstLine}", $"Server operation failed: {firstLine}");
    }
}
