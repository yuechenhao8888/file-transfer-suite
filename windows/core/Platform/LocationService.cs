using System.Diagnostics;

namespace FT.Windows.Core.Platform;

public static class LocationService
{
    public static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var fullPath = Path.GetFullPath(path);
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (File.Exists(fullPath))
        {
            Process.Start(new ProcessStartInfo(explorer, $"/select,\"{fullPath}\"") { UseShellExecute = false });
            return;
        }
        if (Directory.Exists(fullPath))
        {
            Process.Start(new ProcessStartInfo(explorer, $"\"{fullPath}\"") { UseShellExecute = false });
            return;
        }
        var parent = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
            parent = Path.GetDirectoryName(parent);
        if (!string.IsNullOrWhiteSpace(parent))
            Process.Start(new ProcessStartInfo(explorer, $"\"{parent}\"") { UseShellExecute = false });
    }
}
