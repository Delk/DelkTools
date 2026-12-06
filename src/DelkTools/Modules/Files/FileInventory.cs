using System.Diagnostics;
using System.IO.Enumeration;
using System.Security.Cryptography;

namespace DelkTools.Modules.Files;

internal sealed record IndexedFile(string Path, long Bytes, DateTime CreatedUtc, DateTime ModifiedUtc)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Extension => System.IO.Path.GetExtension(Path).ToLowerInvariant();
}

internal sealed class IndexedFolder(string path)
{
    public string Path { get; } = path;
    public long Bytes { get; set; }
    public long DirectBytes { get; set; }
    public bool IsEmpty { get; set; }
    public List<IndexedFolder> Children { get; } = [];
}

internal sealed record ScanIssue(string Path, string Reason);
internal sealed record ScanProgress(int Files, int Folders, string Path, int IssueCount);
internal sealed record Inventory(IndexedFolder Root, List<IndexedFolder> Folders, List<IndexedFile> Files,
    List<ScanIssue> Issues, int IssueCount);
internal sealed record DuplicateResult(List<List<IndexedFile>> Groups, List<ScanIssue> Issues, int IssueCount);

internal static class FileInventory
{
    private sealed record Entry(string Path, bool Directory, bool Reparse, long Bytes, DateTime Created, DateTime Modified);

    public static Inventory Scan(string path, bool recursive, IProgress<ScanProgress>? progress, CancellationToken token,
        Func<string, bool>? excluded = null)
    {
        token.ThrowIfCancellationRequested();
        var root = new IndexedFolder(Path.GetFullPath(path));
        FileSafety.VerifyPath(root.Path);
        var folders = new List<IndexedFolder> { root };
        var files = new List<IndexedFile>();
        var issues = new List<ScanIssue>();
        var issueCount = 0;
        var watch = Stopwatch.StartNew();
        var pending = new Stack<IndexedFolder>();
        pending.Push(root);

        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            var isEmpty = true;
            try
            {
                if ((File.GetAttributes(folder.Path) & FileAttributes.ReparsePoint) != 0)
                {
                    RecordIssue(folder.Path, "跳过重解析点。");
                    continue;
                }
                var entries = new FileSystemEnumerable<Entry>(folder.Path,
                    (ref FileSystemEntry entry) => new Entry(entry.ToFullPath(), entry.IsDirectory,
                        (entry.Attributes & FileAttributes.ReparsePoint) != 0, entry.IsDirectory ? 0 : entry.Length,
                        entry.CreationTimeUtc.UtcDateTime, entry.LastWriteTimeUtc.UtcDateTime),
                    new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
                foreach (var item in entries)
                {
                    token.ThrowIfCancellationRequested();
                    isEmpty = false;
                    if (excluded?.Invoke(item.Path) == true)
                        continue;
                    if (item.Reparse)
                    {
                        RecordIssue(item.Path, "跳过重解析点（链接、挂载点或占位文件）。");
                        continue;
                    }

                    if (item.Directory)
                    {
                        var child = new IndexedFolder(item.Path);
                        folder.Children.Add(child);
                        folders.Add(child);
                        if (recursive)
                            pending.Push(child);
                        else
                            child.IsEmpty = TryInspectEmpty(child.Path);
                    }
                    else
                    {
                        files.Add(new IndexedFile(item.Path, item.Bytes, item.Created, item.Modified));
                        folder.DirectBytes += item.Bytes;
                    }

                    if (progress is not null && watch.ElapsedMilliseconds >= 150)
                    {
                        progress.Report(new ScanProgress(files.Count, folders.Count, folder.Path, issueCount));
                        watch.Restart();
                    }
                }

                folder.IsEmpty = isEmpty;
            }
            catch (Exception ex) when (FileSafety.IsFileError(ex))
            {
                RecordIssue(folder.Path, "无法读取文件夹。");
            }
        }

        for (var index = folders.Count - 1; index >= 0; index--)
        {
            var folder = folders[index];
            folder.Bytes = folder.DirectBytes + folder.Children.Sum(child => child.Bytes);
        }

        return new Inventory(root, folders, files, issues, issueCount);

        bool TryInspectEmpty(string folder)
        {
            try
            {
                return !Directory.EnumerateFileSystemEntries(folder).Any();
            }
            catch (Exception ex) when (FileSafety.IsFileError(ex))
            {
                RecordIssue(folder, "无法判断文件夹是否为空。");
                return false;
            }
        }

        void RecordIssue(string item, string reason)
        {
            issueCount++;
            if (issues.Count < 100)
                issues.Add(new ScanIssue(item, reason));
        }
    }

    public static DuplicateResult FindDuplicates(IReadOnlyList<IndexedFile> files, CancellationToken token,
        IProgress<int>? progress = null)
    {
        var issues = new List<ScanIssue>();
        var duplicates = new List<List<IndexedFile>>();
        var issueCount = 0;
        var processed = 0;
        var watch = Stopwatch.StartNew();
        var sizes = new Dictionary<long, List<IndexedFile>>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (!sizes.TryGetValue(file.Bytes, out var bucket))
                sizes[file.Bytes] = bucket = [];
            bucket.Add(file);
        }

        var buffer = new byte[256 * 1024];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var sameSize in sizes.Values.Where(bucket => bucket.Count > 1))
        {
            var hashes = new Dictionary<string, List<IndexedFile>>(StringComparer.Ordinal);
            foreach (var file in sameSize)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    FileSafety.VerifySnapshot(file);
                    using var stream = File.OpenRead(file.Path);
                    int read;
                    while ((read = stream.Read(buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        hash.AppendData(buffer, 0, read);
                    }

                    FileSafety.VerifySnapshot(file);
                    var digest = Convert.ToHexString(hash.GetHashAndReset());
                    if (!hashes.TryGetValue(digest, out var matches))
                        hashes[digest] = matches = [];
                    matches.Add(file);
                }
                catch (Exception ex) when (FileSafety.IsFileError(ex))
                {
                    hash.GetHashAndReset();
                    issueCount++;
                    if (issues.Count < 100)
                        issues.Add(new ScanIssue(file.Path, "无法读取文件或文件自扫描以来已更改。"));
                }
                processed++;
                if (progress is not null && watch.ElapsedMilliseconds > 150)
                {
                    progress.Report(processed);
                    watch.Restart();
                }
            }

            duplicates.AddRange(hashes.Values.Where(group => group.Count > 1));
        }

        return new DuplicateResult(duplicates, issues, issueCount);
    }

    public static bool IsTemporary(IndexedFile file)
    {
        if (file.Extension is ".tmp" or ".temp" or ".crdownload" or ".part")
            return true;

        return file.Path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).SkipLast(1)
            .Any(component => component.Equals("Temp", StringComparison.OrdinalIgnoreCase)
                || component.Equals("Cache", StringComparison.OrdinalIgnoreCase)
                || component.Equals("Code Cache", StringComparison.OrdinalIgnoreCase)
                || component.Equals("GPUCache", StringComparison.OrdinalIgnoreCase)
                || component.Equals("__pycache__", StringComparison.OrdinalIgnoreCase));
    }
}

internal static class FileSafety
{
    private static readonly string[] ProtectedFolders =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
    ];

    public static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or ArgumentException or NotSupportedException;

    public static bool IsWithin(string path, string root)
    {
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return candidate.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    public static void VerifyPath(string path, bool allowMissing = false)
    {
        for (string? item = Path.GetFullPath(path); item is not null; item = Path.GetDirectoryName(item))
        {
            try
            {
                if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("路径包含重解析点，无法安全操作。");
            }
            catch (Exception ex) when (allowMissing && ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // A missing destination is allowed. Still inspect every existing ancestor.
            }
        }
    }

    public static void VerifySnapshot(IndexedFile snapshot)
    {
        VerifyPath(snapshot.Path);
        var current = new FileInfo(snapshot.Path);
        if (current.Length != snapshot.Bytes || current.LastWriteTimeUtc != snapshot.ModifiedUtc
            || current.CreationTimeUtc != snapshot.CreatedUtc)
            throw new IOException("文件自预览以来已更改。请重新预览。");
    }

    public static bool IsSystemLocation(string path)
    {
        if (ProtectedFolders.Any(folder => folder.Length > 0 && IsWithin(path, folder)))
            return true;

        return path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
                || part.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase));
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes:N0} B";
        var value = (double)bytes;
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:N1} {units[unit]}";
    }
}
