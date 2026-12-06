using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace DelkTools.Modules.Files;

internal enum OrganizeMode { Type, Created, Modified, Size, Extension, Rename }

internal sealed record OrganizeOptions(string Root, string Output, OrganizeMode Mode, bool Recursive,
    bool RenameConflicts, string CustomRules, string RenameTemplate, string ExcludedDirectories,
    string Whitelist, string IncludedExtensions);
internal sealed record PlannedMove(IndexedFile Source, string Destination, string Category, string Status)
{
    public bool IsActionable => Status.Length == 0;
}
internal sealed record OrganizerPreview(Inventory Inventory, List<PlannedMove> Moves);
internal sealed record MoveResult(int Success, int Failed, string? Batch, List<ScanIssue> Issues);

internal static class OrganizeOperations
{
    private static readonly Dictionary<string, string> TypeCategories = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "COM1", "COM2", "COM3", "COM4", "COM5",
        "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³", "LPT1", "LPT2", "LPT3", "LPT4",
        "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
    };

    static OrganizeOperations()
    {
        AddTypes("图像", ".png .jpg .jpeg .webp .heic .gif .svg .bmp .avif .tiff .psd .ico");
        AddTypes("视频", ".mp4 .mkv .avi .mov .wmv .webm .flv .m4v");
        AddTypes("音频", ".mp3 .wav .m4a .flac .ogg .aac .opus .wma");
        AddTypes("文档", ".pdf .txt .md .rtf .doc .docx .xls .xlsx .csv .ppt .pptx .epub .odt");
        AddTypes("归档", ".zip .rar .7z .tar .gz .bz2 .xz");
        AddTypes("安装包", ".exe .msi .msix .appx");
        AddTypes("代码", ".cs .py .js .ts .json .html .css .xml .yaml .yml .rs .java .cpp .ps1 .sql");
    }

    public static OrganizerPreview Preview(OrganizeOptions options, IProgress<ScanProgress>? progress,
        CancellationToken token)
    {
        var root = Path.GetFullPath(options.Root);
        VerifyRoot(root);
        var output = options.Mode == OrganizeMode.Rename && string.IsNullOrWhiteSpace(options.Output)
            ? null : RelativeFolder(root, options.Output);
        var rules = Lines(options.CustomRules).Select(line =>
        {
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || pair[0].Length == 0)
                throw new ArgumentException("自定义规则格式为「匹配模式 = 目标子目录」。");
            return (Pattern: pair[0], Category: Path.GetRelativePath(root, RelativeFolder(root, pair[1])));
        }).ToArray();
        var exclusions = Lines(options.ExcludedDirectories).Select(line => RelativeFolder(root, line)).ToArray();
        var whitelist = Lines(options.Whitelist).ToArray();
        var extensions = options.IncludedExtensions.Split([' ', ',', ';', '，', '；', '\n', '\r', '\t'],
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(extension => extension.StartsWith('.') ? extension : "." + extension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (options.Mode == OrganizeMode.Rename && string.IsNullOrWhiteSpace(options.RenameTemplate))
            throw new ArgumentException("请输入批量重命名模板。");

        var data = FileInventory.Scan(root, options.Recursive, progress, token,
            path => (output is not null && FileSafety.IsWithin(path, output))
                || exclusions.Any(exclusion => FileSafety.IsWithin(path, exclusion))
                || FileSafety.IsSystemLocation(path));
        var files = data.Files.Where(file =>
        {
            var relative = Path.GetRelativePath(root, file.Path);
            return !whitelist.Any(pattern => Matches(pattern, file.Name) || Matches(pattern, relative));
        }).ToArray();
        var moves = new List<PlannedMove>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sequence = 0;
        foreach (var file in files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            if (extensions.Count > 0 && !extensions.Contains(file.Extension))
                continue;

            sequence++;
            string category;
            string destination;
            if (options.Mode == OrganizeMode.Rename)
            {
                category = "批量重命名";
                var renamed = options.RenameTemplate
                    .Replace("{name}", Path.GetFileNameWithoutExtension(file.Name), StringComparison.Ordinal)
                    .Replace("{ext}", Path.GetExtension(file.Name), StringComparison.Ordinal)
                    .Replace("{date}", file.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd"), StringComparison.Ordinal)
                    .Replace("{n}", sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
                VerifySegment(renamed);
                destination = Path.Combine(Path.GetDirectoryName(file.Path)!, renamed);
            }
            else
            {
                category = rules.FirstOrDefault(rule => Matches(rule.Pattern, file.Name)
                    || Matches(rule.Pattern, Path.GetRelativePath(root, file.Path))).Category ?? Classify(file, options.Mode);
                destination = Path.Combine(RelativeFolder(output!, category), file.Name);
            }

            if (string.Equals(file.Path, destination, StringComparison.OrdinalIgnoreCase))
            {
                moves.Add(new PlannedMove(file, destination, category, "名称相同"));
                continue;
            }

            var destinationFolder = Path.GetDirectoryName(destination)!;
            if (checkedFolders.Add(destinationFolder))
                FileSafety.VerifyPath(destinationFolder, allowMissing: true);
            if (IsOccupied(destination, reserved))
            {
                if (!options.RenameConflicts)
                {
                    moves.Add(new PlannedMove(file, destination, category, "目标已存在"));
                    continue;
                }

                destination = AvailableName(destination, reserved);
            }

            reserved.Add(destination);
            moves.Add(new PlannedMove(file, destination, category, ""));
        }

        return new OrganizerPreview(data, moves);
    }

    public static void VerifyRoot(string root)
    {
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root)) is null || FileSafety.IsSystemLocation(root))
            throw new ArgumentException("请选择用户文件夹。磁盘根目录和系统目录无法用于整理。");
        FileSafety.VerifyPath(root);
    }

    private static bool Matches(string wildcard, string value) =>
        FileSystemName.MatchesSimpleExpression(wildcard.Replace('/', Path.DirectorySeparatorChar), value, ignoreCase: true);

    private static string Classify(IndexedFile file, OrganizeMode mode) => mode switch
    {
        OrganizeMode.Created => file.CreatedUtc.ToLocalTime().ToString("yyyy-MM"),
        OrganizeMode.Modified => file.ModifiedUtc.ToLocalTime().ToString("yyyy-MM"),
        OrganizeMode.Size => file.Bytes switch
        {
            < 1024 * 1024 => "小于 1 MiB",
            < 100 * 1024 * 1024 => "1–100 MiB",
            < 1024 * 1024 * 1024 => "100 MiB–1 GiB",
            _ => "至少 1 GiB"
        },
        OrganizeMode.Extension => file.Extension.Length == 0 ? "无扩展名" : file.Extension[1..],
        _ => TypeCategories.GetValueOrDefault(file.Extension, "其他")
    };

    private static bool IsOccupied(string path, HashSet<string> reserved) =>
        reserved.Contains(path) || File.Exists(path) || Directory.Exists(path);

    private static string AvailableName(string path, HashSet<string> reserved)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var folder = Path.GetDirectoryName(path)!;
        var number = 2;
        string candidate;
        do
            candidate = Path.Combine(folder, $"{stem} ({number++}){extension}");
        while (IsOccupied(candidate, reserved));
        return candidate;
    }

    private static IEnumerable<string> Lines(string input) =>
        input.Split(["\r\n", "\n", "\r"], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static string RelativeFolder(string root, string relative)
    {
        var pieces = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var piece in pieces)
            VerifySegment(piece);
        return Path.Combine(root, Path.Combine(pieces));
    }

    private static void VerifySegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment) || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || segment.EndsWith('.') || segment.EndsWith(' ') || ReservedNames.Contains(segment.Split('.')[0].TrimEnd(' ')))
            throw new ArgumentException($"目录或文件名称无效：{segment}");
    }

    private static void AddTypes(string group, string extensions)
    {
        foreach (var extension in extensions.Split(' '))
            TypeCategories.Add(extension, group);
    }
}

internal sealed class MoveJournal(string store)
{
    internal sealed record MoveIdentity(uint Volume, ulong Index, long Bytes, long WriteTime);
    private sealed record JournalEntry(string Root, string Source, string Destination, MoveIdentity Identity);

    public List<string> History() => !Directory.Exists(store) ? [] :
        Directory.EnumerateFiles(store, "*.jsonl").OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToList();

    public MoveResult Execute(IEnumerable<PlannedMove> preview, string root, CancellationToken token)
    {
        root = Path.GetFullPath(root);
        OrganizeOperations.VerifyRoot(root);
        Directory.CreateDirectory(store);
        var batch = Path.Combine(store, $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.jsonl");
        var successes = 0;
        var failures = 0;
        var issues = new List<ScanIssue>();
        using var stream = new FileStream(batch, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
        foreach (var move in preview.Where(move => move.IsActionable))
        {
            if (token.IsCancellationRequested)
                break;
            try
            {
                VerifyMovePaths(root, move.Source.Path, move.Destination);
                FileSafety.VerifySnapshot(move.Source);
                var journalEntry = new JournalEntry(root, move.Source.Path, move.Destination, Identify(move.Source.Path));
                WriteEntry(stream, journalEntry);

                Directory.CreateDirectory(Path.GetDirectoryName(move.Destination)!);
                FileSafety.VerifyPath(move.Destination, allowMissing: true);
                if (Identify(move.Source.Path) != journalEntry.Identity)
                    throw new IOException("文件自预览以来已更改。");
                File.Move(move.Source.Path, move.Destination, overwrite: false);
                successes++;
            }
            catch (Exception ex) when (FileSafety.IsFileError(ex) || ex is Win32Exception)
            {
                failures++;
                if (issues.Count < 100)
                    issues.Add(new ScanIssue(move.Source.Path, FriendlyError(ex)));
            }
        }

        return new MoveResult(successes, failures, batch, issues);
    }

    public MoveResult Undo(string batch, CancellationToken token)
    {
        var fullPath = Path.GetFullPath(batch);
        if (!FileSafety.IsWithin(fullPath, store) || !Path.GetExtension(fullPath).Equals(".jsonl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请选择有效的整理记录。");
        var successes = 0;
        var failures = 0;
        var issues = new List<ScanIssue>();
        foreach (var entry in ReadEntries(fullPath).AsEnumerable().Reverse())
        {
            if (token.IsCancellationRequested)
                break;
            try
            {
                if (!File.Exists(entry.Destination))
                    continue;

                VerifyMovePaths(entry.Root, entry.Source, entry.Destination);
                if (Identify(entry.Destination) != entry.Identity)
                    throw new IOException("目标文件已更改，无法安全撤销。");

                Directory.CreateDirectory(Path.GetDirectoryName(entry.Source)!);
                FileSafety.VerifyPath(entry.Source, allowMissing: true);
                File.Move(entry.Destination, entry.Source, overwrite: false);
                successes++;
            }
            catch (Exception ex) when (FileSafety.IsFileError(ex) || ex is Win32Exception)
            {
                failures++;
                if (issues.Count < 100)
                    issues.Add(new ScanIssue(entry.Destination, FriendlyError(ex)));
            }
        }

        return new MoveResult(successes, failures, fullPath, issues);
    }

    public IReadOnlyList<ScanIssue> Describe(string batch) => ReadEntries(batch).Select(entry =>
    {
        var state = "已更改";
        if (File.Exists(entry.Destination))
        {
            try
            {
                FileSafety.VerifyPath(entry.Destination);
                if (Identify(entry.Destination) == entry.Identity)
                    state = "可撤销";
            }
            catch (Exception ex) when (FileSafety.IsFileError(ex) || ex is Win32Exception) { }
        }
        else if (File.Exists(entry.Source))
            state = "已恢复或未执行";
        return new ScanIssue(entry.Source, $"{state}  →  {entry.Destination}");
    }).ToArray();

    private static string FriendlyError(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "没有访问权限。",
        FileNotFoundException or DirectoryNotFoundException => "文件或文件夹不存在。",
        Win32Exception => "无法读取文件标识。",
        IOException io when io.HResult == unchecked((int)0x800700B7) || io.HResult == unchecked((int)0x80070050)
            => "目标已存在，已保留原文件。",
        _ => $"操作失败（0x{ex.HResult:X8}）。{(ex is IOException { HResult: unchecked((int)0x80131620) } ? ex.Message : "")}"
    };

    private static void VerifyMovePaths(string root, string source, string destination)
    {
        if (!FileSafety.IsWithin(source, root) || !FileSafety.IsWithin(destination, root)
            || FileSafety.IsSystemLocation(source) || FileSafety.IsSystemLocation(destination)
            || string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new IOException("源路径或目标路径不在允许的范围内。");

        OrganizeOperations.VerifyRoot(root);
        FileSafety.VerifyPath(source, allowMissing: true);
        FileSafety.VerifyPath(destination, allowMissing: true);
    }

    private static void WriteEntry(FileStream stream, JournalEntry entry)
    {
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry) + "\n");
        stream.Write(payload);
        stream.Flush(flushToDisk: true);
    }

    private static List<JournalEntry> ReadEntries(string batch)
    {
        var entries = new List<JournalEntry>();
        foreach (var line in File.ReadLines(batch))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<JournalEntry>(line);
                if (entry is { Root.Length: > 0, Source.Length: > 0, Destination.Length: > 0, Identity: not null })
                    entries.Add(entry);
            }
            catch (JsonException)
            {
                // A process interruption can leave a truncated last line.
            }
        }
        return entries;
    }

    private static MoveIdentity Identify(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (info.FileIndexHigh == 0 && info.FileIndexLow == 0)
            throw new IOException("此文件系统无法提供稳定的文件标识。");
        return new MoveIdentity(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow,
            ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            ((long)info.LastWriteHigh << 32) | info.LastWriteLow);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInformation
    {
        public uint Attributes, CreationLow, CreationHigh, LastAccessLow, LastAccessHigh,
            LastWriteLow, LastWriteHigh, VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks,
            FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation information);
}
