namespace WifiDirectTransfer.Windows;

public static class FilePlanner
{
    public const int ChunkSize = 8 * 1024 * 1024;

    public static SendPlan Build(IEnumerable<string> selectedPaths)
    {
        var selected = selectedPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new DirectTransferException("请先选择文件或文件夹。");
        var sourceEntries = new Dictionary<string, (string Type, string? Source, long Size, DateTimeOffset Modified)>(StringComparer.OrdinalIgnoreCase);
        var topLevel = new List<string>();
        foreach (var path in selected)
        {
            if (File.Exists(path))
            {
                var file = new FileInfo(path); EnsureRegular(file); topLevel.Add(file.Name); Add(sourceEntries, Normalize(file.Name), "file", file.FullName, file.Length, file.LastWriteTimeUtc);
            }
            else if (Directory.Exists(path))
            {
                var directory = new DirectoryInfo(path); EnsureRegular(directory); topLevel.Add(directory.Name); Add(sourceEntries, Normalize(directory.Name), "directory", null, 0, directory.LastWriteTimeUtc); Walk(directory, directory.Name, sourceEntries);
            }
            else throw new DirectTransferException($"找不到所选项目：{path}");
        }
        if (topLevel.Distinct(StringComparer.OrdinalIgnoreCase).Count() != topLevel.Count) throw new DirectTransferException("所选项目存在同名顶层路径。");
        long total = 0; var chunkIndex = 0; var entries = new List<DirectEntry>(); var files = new List<SendFile>(); var chunks = new List<SendChunk>();
        foreach (var item in sourceEntries.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            var value = item.Value;
            if (value.Type == "directory") { entries.Add(new(item.Key, "directory", 0, chunkIndex, 0, value.Modified)); continue; }
            checked { total += value.Size; }
            var count = value.Size == 0 ? 0 : checked((int)((value.Size + ChunkSize - 1L) / ChunkSize));
            var entry = new DirectEntry(item.Key, "file", value.Size, chunkIndex, count, value.Modified);
            var file = new SendFile(entry, value.Source!); entries.Add(entry); files.Add(file);
            for (var part = 0; part < count; part++)
            {
                var offset = (long)part * ChunkSize;
                chunks.Add(new(chunkIndex++, file, offset, (int)Math.Min(ChunkSize, value.Size - offset)));
            }
        }
        return new(new(1, topLevel, entries, total, chunkIndex), files, chunks);
    }

    public static void Validate(DirectManifest manifest)
    {
        if (manifest.Version != 1 || manifest.TopLevel.Count == 0 || manifest.TotalBytes < 0 || manifest.TotalChunks < 0) throw new DirectTransferException("文件清单无效。");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long bytes = 0; var chunks = 0;
        foreach (var entry in manifest.Entries)
        {
            if (Normalize(entry.Path) != entry.Path || !paths.Add(entry.Path) || entry.Type is not ("file" or "directory") || entry.Size < 0 || entry.FirstChunk < 0 || entry.ChunkCount < 0) throw new DirectTransferException("文件清单无效。");
            if (entry.Type == "directory" && (entry.Size != 0 || entry.ChunkCount != 0)) throw new DirectTransferException("文件清单无效。");
            if (entry.Type == "file")
            {
                if (entry.FirstChunk != chunks || entry.ChunkCount != (entry.Size == 0 ? 0 : (int)((entry.Size + ChunkSize - 1L) / ChunkSize))) throw new DirectTransferException("文件清单无效。");
                checked { bytes += entry.Size; chunks += entry.ChunkCount; }
            }
        }
        if (bytes != manifest.TotalBytes || chunks != manifest.TotalChunks || manifest.TopLevel.Any(item => Normalize(item) != item || item.Contains('/') || !paths.Contains(item))) throw new DirectTransferException("文件清单无效。");
    }

    public static string SafePath(string root, string relative)
    {
        var normalized = Normalize(relative);
        var fullRoot = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!destination.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new DirectTransferException("接收路径无效。");
        return destination;
    }

    private static void Walk(DirectoryInfo directory, string relative, Dictionary<string, (string, string?, long, DateTimeOffset)> entries)
    {
        foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            EnsureRegular(child); var childRelative = Normalize(relative + "/" + child.Name);
            if (child is DirectoryInfo childDirectory) { Add(entries, childRelative, "directory", null, 0, child.LastWriteTimeUtc); Walk(childDirectory, childRelative, entries); }
            else if (child is FileInfo file) Add(entries, childRelative, "file", file.FullName, file.Length, file.LastWriteTimeUtc);
        }
    }

    private static void Add(Dictionary<string, (string, string?, long, DateTimeOffset)> entries, string path, string type, string? source, long size, DateTimeOffset modified)
    {
        if (!entries.TryAdd(path, (type, source, size, modified))) throw new DirectTransferException($"所选项目产生了重复路径：{path}");
    }

    private static void EnsureRegular(FileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new DirectTransferException($"不允许传输链接或重解析点：{item.FullName}");
    }

    private static string Normalize(string path)
    {
        var value = path.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith('/') || value.EndsWith('/') || Path.IsPathRooted(value)) throw new DirectTransferException("文件路径无效。");
        var parts = value.Split('/');
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) throw new DirectTransferException("文件路径无效。");
        return string.Join('/', parts);
    }
}
