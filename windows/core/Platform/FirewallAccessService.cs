using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using FT.Windows.Core.Transports.WifiDirect;

namespace FT.Windows.Core.Platform;

// Unified Windows Firewall helper strictly bound to Environment.ProcessPath to block UAC allow-list injection.
public static class FirewallAccessService
{
    public const string HelperArgument = "--configure-firewall";

    public static async Task<bool> EnsureAsync(CancellationToken cancellationToken, bool wifiDirect = false)
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("无法取得当前程序路径。");
        var fullPath = Path.GetFullPath(path);
        var rule = RuleName(fullPath, wifiDirect);
        if (await RuleExistsAsync(rule, cancellationToken)) return true;
        try
        {
            var start = new ProcessStartInfo(fullPath)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = $"{HelperArgument} \"{fullPath}\" \"{rule}\""
            };
            using var process = Process.Start(start);
            if (process is null) return false;
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode == 0 && await RuleExistsAsync(rule, cancellationToken);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static bool TryHandleHelper(IReadOnlyList<string> arguments, out int exitCode)
    {
        exitCode = 0;
        if (arguments.Count == 0 || !string.Equals(arguments[0], HelperArgument, StringComparison.Ordinal))
            return false;
        if (!ValidateHelperArguments(arguments, Environment.ProcessPath, out var programPath, out var ruleName))
        {
            exitCode = 5;
            return true;
        }

        var direct = ruleName == RuleName(programPath, wifiDirect: true);
        var info = Netsh("add", "rule", $"name={ruleName}", "dir=in", "action=allow", $"program={programPath}", "enable=yes",
            direct ? "profile=any" : "profile=private");
        if (direct)
        {
            info.ArgumentList.Add("protocol=TCP");
            info.ArgumentList.Add($"localport={DirectProtocol.Port}");
        }
        using var process = Process.Start(info);
        process?.WaitForExit();
        exitCode = process?.ExitCode ?? 3;
        return true;
    }

    public static bool ValidateHelperArguments(IReadOnlyList<string> arguments, string? currentProcessPath, out string programPath, out string ruleName)
    {
        programPath = "";
        ruleName = "";
        if (arguments.Count != 3 || !string.Equals(arguments[0], HelperArgument, StringComparison.Ordinal))
            return false;
        if (string.IsNullOrWhiteSpace(currentProcessPath))
            return false;

        string expectedPath;
        string requestedPath;
        try
        {
            expectedPath = Path.GetFullPath(currentProcessPath);
            requestedPath = Path.GetFullPath(arguments[1]);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!string.Equals(requestedPath, expectedPath, StringComparison.OrdinalIgnoreCase))
            return false;
        if (arguments[2] != RuleName(expectedPath) && arguments[2] != RuleName(expectedPath, wifiDirect: true))
            return false;

        programPath = expectedPath;
        ruleName = arguments[2];
        return true;
    }

    public static string RuleName(string processPath, bool wifiDirect = false)
    {
        var normalized = Path.GetFullPath(processPath);
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)).AsSpan(0, 6));
        return wifiDirect ? $"FT Wi-Fi Direct {suffix}" : $"FT Windows Transfer {suffix}";
    }

    private static async Task<bool> RuleExistsAsync(string rule, CancellationToken cancellationToken)
    {
        using var process = Process.Start(Netsh("show", "rule", $"name={rule}"));
        if (process is null) return false;
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode == 0;
    }

    private static ProcessStartInfo Netsh(params string[] arguments)
    {
        var netshPath = Path.Combine(Environment.SystemDirectory, "netsh.exe");
        var info = new ProcessStartInfo(netshPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("advfirewall");
        info.ArgumentList.Add("firewall");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }
}
