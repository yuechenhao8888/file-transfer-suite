using System.Text;
using System.Text.Json;
using FT.Windows.Core.Transports;

namespace FT.Windows.Core.Storage;

public sealed record ManifestEntry(
    string Path,
    string Type,
    long Size,
    int FirstChunk,
    int ChunkCount,
    DateTimeOffset LastModified);

public sealed record TransferManifest(
    int Version,
    IReadOnlyList<string> TopLevel,
    IReadOnlyList<ManifestEntry> Entries,
    long TotalBytes,
    int TotalChunks);

public sealed record PlannedFile(ManifestEntry Entry, string SourcePath);
public sealed record PlannedChunk(int Index, PlannedFile File, long Offset, int Length);
public sealed record TransferPlan(
    TransferManifest Manifest,
    IReadOnlyList<PlannedFile> Files,
    IReadOnlyList<PlannedChunk> Chunks,
    byte[]? MessageBytes = null);

// Plans file/folder/text transfers with strict path safety, reparse point rejection, and 8 MiB chunking.
public static class FilePlanner
{
    public const int ChunkSize = 8 * 1024 * 1024;
    public const long MaxTransferBytes = 20L * 1024 * 1024 * 1024;
    public const int MaxMessageBytes = 2 * 1024 * 1024;
    public const int MaxManifestBytes = 16 * 1024 * 1024 - 28;
    public static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static TransferPlan BuildFiles(IEnumerable<string> selectedPaths, TransferMode mode = TransferMode.Server)
    {
        var selected = selectedPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new InvalidOperationException("请先选择文件或文件夹。");

        var entries = new Dictionary<string, (string Type, string? Source, long Size, DateTimeOffset Modified)>(StringComparer.OrdinalIgnoreCase);
        var topLevel = new List<string>();
        foreach (var path in selected)
        {
            if (File.Exists(path))
            {
                var file = new FileInfo(path);
                EnsureRegular(file);
                topLevel.Add(file.Name);
                AddEntry(entries, NormalizeRelativePath(file.Name), "file", file.FullName, file.Length, file.LastWriteTimeUtc);
            }
            else if (Directory.Exists(path))
            {
                var directory = new DirectoryInfo(path);
                EnsureRegular(directory);
                topLevel.Add(directory.Name);
                AddEntry(entries, NormalizeRelativePath(directory.Name), "directory", null, 0, directory.LastWriteTimeUtc);
                WalkDirectory(directory, directory.Name, entries);
            }
            else
            {
                throw new FileNotFoundException($"找不到所选项目：{path}", path) { Data = { [typeof(Notice)] = new Notice(NoticeCode.MissingItem, path) } };
            }
        }

        if (topLevel.Distinct(StringComparer.OrdinalIgnoreCase).Count() != topLevel.Count)
            throw new InvalidOperationException("所选项目存在同名顶层路径。");

        var ordered = entries.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        long totalBytes = 0;
        var chunkIndex = 0;
        var manifestEntries = new List<ManifestEntry>(ordered.Length);
        var files = new List<PlannedFile>();
        var chunks = new List<PlannedChunk>();

        foreach (var item in ordered)
        {
            var value = item.Value;
            if (value.Type == "directory")
            {
                manifestEntries.Add(new(item.Key, "directory", 0, chunkIndex, 0, value.Modified));
                continue;
            }
            checked { totalBytes += value.Size; }
            if (mode == TransferMode.Server && totalBytes > MaxTransferBytes) throw new InvalidOperationException("单次传输任务不能超过 20 GiB。");
            var count = value.Size == 0 ? 0 : checked((int)((value.Size + ChunkSize - 1) / ChunkSize));
            var entry = new ManifestEntry(item.Key, "file", value.Size, chunkIndex, count, value.Modified);
            var plannedFile = new PlannedFile(entry, value.Source!);
            manifestEntries.Add(entry);
            files.Add(plannedFile);
            for (var part = 0; part < count; part++)
            {
                var offset = (long)part * ChunkSize;
                chunks.Add(new(chunkIndex++, plannedFile, offset, (int)Math.Min(ChunkSize, value.Size - offset)));
            }
        }

        var manifest = new TransferManifest(1, topLevel, manifestEntries, totalBytes, chunkIndex);
        var encodedLength = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions).Length;
        if (encodedLength > MaxManifestBytes) throw new InvalidOperationException("文件清单过大。");
        return new(manifest, files, chunks);
    }

    public static TransferPlan BuildText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("请输入要发送的文字。");
        byte[] bytes;
        try { bytes = StrictUtf8.GetBytes(text); }
        catch (EncoderFallbackException exception)
        {
            throw new InvalidOperationException("文字消息包含无效字符。", exception);
        }
        if (bytes.Length is < 1 or > MaxMessageBytes)
            throw new InvalidOperationException("文字消息长度不能超过 2 MiB。");
        var manifest = new TransferManifest(2, [], [], bytes.Length, 1);
        return new(manifest, [], [], bytes);
    }

    public static string DecodeStrictUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaxMessageBytes)
            throw new InvalidDataException("文字消息长度无效（上限 2 MiB）。");
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("文字消息编码无效。", exception);
        }
    }

    public static void ValidateManifest(TransferManifest manifest, TransferMode mode = TransferMode.Server)
    {
        if (manifest.Version == 2)
        {
            if (manifest.TopLevel.Count != 0 ||
                manifest.Entries.Count != 0 ||
                manifest.TotalChunks != 1 ||
                manifest.TotalBytes is <= 0 or > MaxMessageBytes)
            {
                throw new InvalidDataException("文字消息清单无效。");
            }
            return;
        }

        if (manifest.Version != 1 || manifest.TopLevel.Count == 0)
            throw new InvalidDataException("文件清单无效。");

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        var chunks = 0;
        foreach (var entry in manifest.Entries)
        {
            var normalized = NormalizeRelativePath(entry.Path);
            if (normalized != entry.Path ||
                !seenPaths.Add(normalized) ||
                entry.Type is not ("file" or "directory") ||
                entry.Size < 0 ||
                entry.FirstChunk < 0 ||
                entry.ChunkCount < 0)
            {
                throw new InvalidDataException("文件清单条目无效。");
            }
            if (entry.Type == "directory" && (entry.Size != 0 || entry.ChunkCount != 0))
                throw new InvalidDataException("目录清单条目无效。");
            if (entry.Type == "file")
            {
                var expectedChunks = entry.Size == 0 ? 0 : checked((int)((entry.Size + ChunkSize - 1) / ChunkSize));
                if (entry.FirstChunk != chunks || entry.ChunkCount != expectedChunks)
                    throw new InvalidDataException("文件分块索引无效。");
                checked
                {
                    bytes += entry.Size;
                    chunks += entry.ChunkCount;
                }
            }
        }

        if (bytes != manifest.TotalBytes ||
            chunks != manifest.TotalChunks ||
            (mode == TransferMode.Server && manifest.TotalBytes > MaxTransferBytes) ||
            manifest.TopLevel.Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.TopLevel.Count ||
            manifest.TopLevel.Any(item => NormalizeRelativePath(item) != item || item.Contains('/') || !seenPaths.Contains(item)))
        {
            throw new InvalidDataException("文件清单汇总信息无效。");
        }
    }

    public static string SafeDestination(string root, string relative)
    {
        var normalized = NormalizeRelativePath(relative);
        var fullRoot = Path.GetFullPath(root);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar)) fullRoot += Path.DirectorySeparatorChar;
        var destination = Path.GetFullPath(Path.Combine(fullRoot, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!destination.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("检测到非法越界路径。");
        return destination;
    }

    public static string NormalizeRelativePath(string path)
    {
        var value = path.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith('/') || value.EndsWith('/') || Path.IsPathRooted(value))
            throw new InvalidDataException($"文件路径无效：{path}") { Data = { [typeof(Notice)] = new Notice(NoticeCode.InvalidPath, path) } };
        var parts = value.Split('/');
        var invalidChars = Path.GetInvalidFileNameChars();
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.IndexOfAny(invalidChars) >= 0))
            throw new InvalidDataException($"文件路径包含非法段：{path}") { Data = { [typeof(Notice)] = new Notice(NoticeCode.InvalidSegment, path) } };
        return string.Join('/', parts);
    }

    public static void VerifySourceUnchanged(FileStream stream, long expectedSize)
    {
        if (stream.Position != stream.Length || stream.Length != expectedSize)
            throw new IOException("发送过程中源文件发生了变化，传输已中止。");
    }

    private static void WalkDirectory(DirectoryInfo directory, string relative, Dictionary<string, (string Type, string? Source, long Size, DateTimeOffset Modified)> entries)
    {
        foreach (var child in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            EnsureRegular(child);
            var childRelative = NormalizeRelativePath(relative + "/" + child.Name);
            if (child is DirectoryInfo childDirectory)
            {
                AddEntry(entries, childRelative, "directory", null, 0, child.LastWriteTimeUtc);
                WalkDirectory(childDirectory, childRelative, entries);
            }
            else if (child is FileInfo childFile)
            {
                AddEntry(entries, childRelative, "file", childFile.FullName, childFile.Length, childFile.LastWriteTimeUtc);
            }
        }
    }

    private static void EnsureRegular(FileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"不允许传输符号链接或重解析点：{item.FullName}") { Data = { [typeof(Notice)] = new Notice(NoticeCode.ReparsePoint, item.FullName) } };
    }

    private static void AddEntry(
        Dictionary<string, (string Type, string? Source, long Size, DateTimeOffset Modified)> entries,
        string path,
        string type,
        string? source,
        long size,
        DateTimeOffset modified)
    {
        if (!entries.TryAdd(path, (type, source, size, modified)))
            throw new InvalidOperationException($"所选项目产生了重复路径：{path}") { Data = { [typeof(Notice)] = new Notice(NoticeCode.DuplicatePath, path) } };
    }
}
