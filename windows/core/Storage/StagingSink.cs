using FT.Windows.Core.Transports;

namespace FT.Windows.Core.Storage;

// Manages isolated .part staging writes and atomic finalization into the user inbox with auto-renaming.
public sealed class StagingSink : IDisposable
{
    private readonly string _inboxPath;
    private readonly string _stagingRoot;
    private readonly Dictionary<string, FileStream> _openStreams = new(StringComparer.OrdinalIgnoreCase);
    private bool _finalized;
    private bool _disposed;

    public StagingSink(string inboxPath, string transferId)
    {
        if (string.IsNullOrWhiteSpace(inboxPath)) throw new InvalidOperationException("请先设置收件目录。");
        _inboxPath = Path.GetFullPath(inboxPath);
        Directory.CreateDirectory(_inboxPath);
        _stagingRoot = Path.Combine(_inboxPath, $".ft-staging-{transferId}.part");
        if (Directory.Exists(_stagingRoot)) Directory.Delete(_stagingRoot, true);
        Directory.CreateDirectory(_stagingRoot);
    }

    public string StagingRoot => _stagingRoot;

    public void PrepareDirectories(IEnumerable<ManifestEntry> entries)
    {
        foreach (var directory in entries.Where(item => item.Type == "directory").OrderBy(item => item.Path.Count(character => character == '/')))
            Directory.CreateDirectory(FilePlanner.SafeDestination(_stagingRoot, directory.Path));
    }

    public void PreallocateFiles(IEnumerable<ManifestEntry> entries)
    {
        foreach (var entry in entries)
        {
            var path = FilePlanner.SafeDestination(_stagingRoot, entry.Path);
            if (entry.Type == "directory")
            {
                Directory.CreateDirectory(path);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1);
            stream.SetLength(entry.Size);
        }
    }

    public async Task WriteFileChunkAsync(ManifestEntry entry, ReadOnlyMemory<byte> data, bool isFirstChunk, bool isLastChunk, CancellationToken cancellationToken)
    {
        var path = FilePlanner.SafeDestination(_stagingRoot, entry.Path);
        if (!_openStreams.TryGetValue(entry.Path, out var stream))
        {
            if (!isFirstChunk) throw new InvalidDataException("文件首块顺序无效。");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            stream = new FileStream(
                path,
                File.Exists(path) ? FileMode.Open : FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                131072,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            _openStreams[entry.Path] = stream;
        }
        await stream.WriteAsync(data, cancellationToken);
        if (isLastChunk)
        {
            await stream.FlushAsync(cancellationToken);
            await stream.DisposeAsync();
            _openStreams.Remove(entry.Path);
            File.SetLastWriteTimeUtc(path, entry.LastModified.UtcDateTime);
        }
    }

    public void CloseAllStreams()
    {
        foreach (var stream in _openStreams.Values)
        {
            try { stream.Dispose(); } catch { }
        }
        _openStreams.Clear();
    }

    public void CreateEmptyFile(ManifestEntry entry)
    {
        var path = FilePlanner.SafeDestination(_stagingRoot, entry.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            stream.SetLength(0);
        File.SetLastWriteTimeUtc(path, entry.LastModified.UtcDateTime);
    }

    public IReadOnlyList<FinalizedItem> FinalizeToInbox(IReadOnlyList<string> topLevel)
    {
        CloseAllStreams();
        var results = new List<FinalizedItem>(topLevel.Count);
        foreach (var name in topLevel)
        {
            var source = FilePlanner.SafeDestination(_stagingRoot, name);
            var isDirectory = Directory.Exists(source);
            if (!isDirectory && !File.Exists(source))
                throw new InvalidDataException($"接收内容不完整：{name}");
            var destination = AvailableDestination(_inboxPath, name, isDirectory);
            if (isDirectory) Directory.Move(source, destination);
            else File.Move(source, destination);
            results.Add(new FinalizedItem(name, destination, isDirectory));
        }
        _finalized = true;
        TryDeleteDirectory(_stagingRoot);
        return results;
    }

    public static string ResolveActualPath(string relativePath, IReadOnlyList<FinalizedItem> finalized)
    {
        var normalized = FilePlanner.NormalizeRelativePath(relativePath);
        var slashIndex = normalized.IndexOf('/');
        var topName = slashIndex < 0 ? normalized : normalized[..slashIndex];
        var rest = slashIndex < 0 ? "" : normalized[(slashIndex + 1)..];
        var match = finalized.FirstOrDefault(item => string.Equals(item.OriginalTopLevel, topName, StringComparison.OrdinalIgnoreCase));
        if (match is null) return relativePath;
        return rest.Length == 0 ? match.ActualPath : Path.Combine(match.ActualPath, rest.Replace('/', Path.DirectorySeparatorChar));
    }

    public static string AvailableDestination(string inboxPath, string name, bool isDirectory)
    {
        var candidate = Path.Combine(inboxPath, name);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        var stem = isDirectory ? name : Path.GetFileNameWithoutExtension(name);
        var extension = isDirectory ? "" : Path.GetExtension(name);
        for (var index = 1; ; index++)
        {
            candidate = Path.Combine(inboxPath, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    public static void CleanupStale(string inboxPath)
    {
        if (string.IsNullOrWhiteSpace(inboxPath) || !Directory.Exists(inboxPath)) return;
        string[] patterns = [".ft-staging-*.part", ".file-transfer-*.part", ".trusted-lan-*.part", ".wifi-direct-*.part"];
        foreach (var pattern in patterns)
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(inboxPath, pattern, SearchOption.TopDirectoryOnly))
                    TryDeleteDirectory(directory);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Abort()
    {
        CloseAllStreams();
        if (!_finalized) TryDeleteDirectory(_stagingRoot);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Abort();
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(path, true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 2) return;
                Thread.Sleep(80 * (attempt + 1));
            }
        }
    }
}
