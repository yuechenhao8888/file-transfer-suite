using System.Diagnostics;
using System.IO;

namespace FT.Windows;

public static class LocationService
{
    public static void Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true });
            return;
        }
        if (Directory.Exists(fullPath))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{fullPath}\"") { UseShellExecute = true });
            return;
        }
        var parent = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent)) parent = Path.GetDirectoryName(parent);
        if (!string.IsNullOrWhiteSpace(parent)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parent}\"") { UseShellExecute = true });
    }
}
