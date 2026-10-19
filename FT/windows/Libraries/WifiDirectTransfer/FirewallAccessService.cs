using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace WifiDirectTransfer.Windows;

public static class FirewallAccessService
{
    private const string HelperArgument = "--configure-wifi-direct-firewall";

    public static async Task<bool> EnsureAsync(CancellationToken cancellationToken)
    {
        var path = Environment.ProcessPath ?? throw new DirectTransferException("无法取得程序路径。");
        var rule = RuleName(path);
        if (await RuleExistsAsync(rule, cancellationToken)) return true;
        try
        {
            var process = Process.Start(new ProcessStartInfo(path, $"{HelperArgument} \"{path}\" \"{rule}\"") { UseShellExecute = true, Verb = "runas" });
            if (process is null) return false;
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode == 0 && await RuleExistsAsync(rule, cancellationToken);
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    public static bool TryHandleHelper(IReadOnlyList<string> arguments, out int exitCode)
    {
        exitCode = 0;
        if (arguments.Count == 0 || arguments[0] != HelperArgument) return false;
        if (arguments.Count != 3) { exitCode = 2; return true; }
        using var process = Process.Start(Netsh("add", "rule", $"name={arguments[2]}", "dir=in", "action=allow", $"program={arguments[1]}", "enable=yes", "profile=any"));
        process?.WaitForExit();
        exitCode = process?.ExitCode ?? 3;
        return true;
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
        var info = new ProcessStartInfo("netsh.exe") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("advfirewall"); info.ArgumentList.Add("firewall");
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    private static string RuleName(string path)
    {
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))).AsSpan(0, 6));
        return $"Wi-Fi Direct Transfer {suffix}";
    }
}
