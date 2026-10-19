using System.Text.Json;
using System.Text;

namespace ServerTransfer.Windows;

public static class FilePlanBuilder
{
    public const int ChunkSize = 8 * 1024 * 1024;
    public const long MaximumBytes = 20L * 1024 * 1024 * 1024;
    public const int MaximumMessageBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static SendPlan Build(IEnumerable<string> selectedPaths)
    {
        var selected = selectedPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new ClientException("请先选择文件或文件夹。");
        var entries = new Dictionary<string, (string Type, string? Source, long Size, DateTimeOffset Modified)>(StringComparer.OrdinalIgnoreCase);
        var top = new List<string>();

        foreach (var path in selected)
        {
            if (File.Exists(path))
            {
                var file = new FileInfo(path); EnsureRegular(file);
                top.Add(file.Name); Add(entries, Normalize(file.Name), "file", file.FullName, file.Length, file.LastWriteTimeUtc);
            }
            else if (Directory.Exists(path))
            {
                var root = new DirectoryInfo(path); EnsureRegular(root);
                top.Add(root.Name); Add(entries, Normalize(root.Name), "directory", null, 0, root.LastWriteTimeUtc);
                WalkDirectory(root, root.Name, entries);
            }
            else throw new ClientException($"找不到所选项目：{path}");
        }

        if (top.Distinct(StringComparer.OrdinalIgnoreCase).Count() != top.Count) throw new ClientException("所选项目存在同名顶层路径。");
        var ordered = entries.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        long total = 0; var chunkIndex = 0; var manifestEntries = new List<ManifestEntry>(); var files = new List<SendFile>(); var chunks = new List<SendChunk>();
        foreach (var item in ordered)
        {
            var value = item.Value;
            if (value.Type == "directory") { manifestEntries.Add(new(item.Key, "directory", 0, chunkIndex, 0, value.Modified)); continue; }
            checked { total += value.Size; }
            if (total > MaximumBytes) throw new ClientException("任务超过20GB");
            var count = value.Size == 0 ? 0 : checked((int)((value.Size + ChunkSize - 1) / ChunkSize));
            var entry = new ManifestEntry(item.Key, "file", value.Size, chunkIndex, count, value.Modified);
            var sendFile = new SendFile(entry, value.Source!); manifestEntries.Add(entry); files.Add(sendFile);
            for (var i = 0; i < count; i++)
            {
                var offset = (long)i * ChunkSize;
                chunks.Add(new(chunkIndex++, sendFile, offset, (int)Math.Min(ChunkSize, value.Size - offset)));
            }
        }
        var manifest = new ManifestDocument(1, top, manifestEntries);
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        if (manifestBytes.Length > 16 * 1024 * 1024 - 28) throw new ClientException("文件清单过大。");
        return new(manifest, manifestBytes, files, chunks, total);
    }

    public static SendPlan BuildMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) throw new ClientException("请输入要发送的文字。");
        var bytes = Encoding.UTF8.GetBytes(message);
        if (bytes.Length > MaximumMessageBytes) throw new ClientException("文字消息不能超过64 KiB。");
        var manifest = new ManifestDocument(2, [], []);
        return new(manifest, JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions), [], [], bytes.Length, bytes);
    }

    public static void ValidateReceivedManifest(ManifestDocument manifest, long totalBytes, int totalChunks)
    {
        if (manifest.Version == 2)
        {
            if (manifest.TopLevel.Count != 0 || manifest.Entries.Count != 0 || totalChunks != 1 || totalBytes <= 0 || totalBytes > MaximumMessageBytes)
                throw new ClientException("文字消息无效。");
            return;
        }
        if (manifest.Version != 1 || manifest.TopLevel.Count == 0) throw new ClientException("文件清单无效。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long bytes = 0; var chunks = 0;
        foreach (var entry in manifest.Entries)
        {
            var normalized = Normalize(entry.Path);
            if (normalized != entry.Path || !paths.Add(normalized) || entry.Type is not ("file" or "directory") || entry.Size < 0 || entry.FirstChunk < 0 || entry.ChunkCount < 0) throw new ClientException("文件清单无效。");
            if (entry.Type == "directory" && (entry.Size != 0 || entry.ChunkCount != 0)) throw new ClientException("文件清单无效。");
            if (entry.Type == "file") { if (entry.FirstChunk != chunks) throw new ClientException("文件清单无效。"); checked { bytes += entry.Size; chunks += entry.ChunkCount; } if (entry.ChunkCount != (entry.Size == 0 ? 0 : (int)((entry.Size + ChunkSize - 1) / ChunkSize))) throw new ClientException("文件清单无效。"); }
        }
        if (bytes != totalBytes || chunks != totalChunks || manifest.TopLevel.Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.TopLevel.Count || manifest.TopLevel.Any(item => Normalize(item) != item || item.Contains('/') || !paths.Contains(item))) throw new ClientException("文件清单无效。");
    }

    public static string SafeDestination(string root, string relative)
    {
        var normalized = Normalize(relative);
        var fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!destination.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new ClientException("接收路径无效。");
        return destination;
    }

    private static void WalkDirectory(DirectoryInfo directory, string relative, Dictionary<string, (string, string?, long, DateTimeOffset)> entries)
    {
        foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            EnsureRegular(child); var childRelative = Normalize(relative + "/" + child.Name);
            if (child is DirectoryInfo childDirectory) { Add(entries, childRelative, "directory", null, 0, child.LastWriteTimeUtc); WalkDirectory(childDirectory, childRelative, entries); }
            else if (child is FileInfo childFile) Add(entries, childRelative, "file", childFile.FullName, childFile.Length, childFile.LastWriteTimeUtc);
        }
    }

    private static void EnsureRegular(FileSystemInfo item) { if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new ClientException($"不允许传输链接或重解析点：{item.FullName}"); }
    private static void Add(Dictionary<string, (string, string?, long, DateTimeOffset)> entries, string path, string type, string? source, long size, DateTimeOffset modified) { if (!entries.TryAdd(path, (type, source, size, modified))) throw new ClientException($"所选项目产生了重复路径：{path}"); }
    private static string Normalize(string path)
    {
        var value = path.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith('/') || value.EndsWith('/') || Path.IsPathRooted(value)) throw new ClientException("文件路径无效。");
        var parts = value.Split('/');
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) throw new ClientException("文件路径无效。");
        return string.Join('/', parts);
    }
}
