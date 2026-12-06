using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DelkTools.Modules.Management;

internal static class ManagementFiles
{
    internal static string StatePath(string name) => Path.Combine(
        Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DelkTools"), name);

    internal static T Read<T>(string name, T fallback)
    {
        string path = StatePath(name);
        if (!File.Exists(path)) return fallback;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? fallback; }
        catch (JsonException error) { throw new InvalidDataException($"配置格式无效：{path}", error); }
    }

    internal static void Write<T>(string name, T value)
    {
        string path = StatePath(name);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static string Redact(string text)
    {
        text = Regex.Replace(text, @"(?i)(https?://)[^/@\s]+@", "$1[已隐藏]@");
        const string credential = "password|passwd|pwd|token|api[-_]?key|secret|authorization";
        text = Regex.Replace(text, $$"""(?i)((?:(?:{{credential}})["']?\s*[:=]\s*|--(?:{{credential}})\s+))(?:"[^"]*"|'[^']*'|(?:Bearer\s+)?[^\s&,;]+)""",
            "$1[已隐藏]");
        return text;
    }

    internal static async Task<CommandResult> RunAsync(string executable, IEnumerable<string> arguments,
        string? directory = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default,
        Action<string>? progress = null)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = directory ?? "",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);
        if (executable.Equals("git.exe", StringComparison.OrdinalIgnoreCase))
        {
            process.StartInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
            process.StartInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            process.StartInfo.Environment["GCM_INTERACTIVE"] = "never";
        }

        cancellationToken.ThrowIfCancellationRequested();
        process.Start();
        Task<string> output = ReadStreamAsync(process.StandardOutput, progress);
        Task<string> error = ReadStreamAsync(process.StandardError, progress);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(45));
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(output, error).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception stopError) when (stopError is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException($"命令超时：{executable}");
        }
        return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private static async Task<string> ReadStreamAsync(StreamReader reader, Action<string>? progress)
    {
        const int limit = 4 * 1024 * 1024;
        var result = new StringBuilder();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
        {
            if (line.Length > 8192) line = line[..8192];
            if (result.Length < limit) result.AppendLine(line);
            progress?.Invoke(Redact(line));
        }
        return result.ToString();
    }
}

internal sealed record CommandResult(int ExitCode, string Output, string Error)
{
    internal bool Success => ExitCode == 0;

    internal string Failure
    {
        get
        {
            string detail = ManagementFiles.Redact(string.IsNullOrWhiteSpace(Error) ? Output : Error).Trim();
            if (detail.Length > 1200) detail = detail[^1200..];
            return detail.Length == 0 ? $"退出代码 0x{ExitCode:X8}" : $"退出代码 0x{ExitCode:X8}\n{detail}";
        }
    }
}

internal sealed record WingetRow(string Name, string Id, string Version, string Available, string Source)
{
    internal bool CanUpdate => Source.Length > 0 && Available.Length > 0 && Id.Length > 0 &&
        !Id.Any(char.IsWhiteSpace) && !Id.StartsWith('-') && !Available.StartsWith('-') && !Source.StartsWith('-') &&
        Version.Length > 0 && !Version.Equals("Unknown", StringComparison.OrdinalIgnoreCase) &&
        !Id.Contains('…') && !Available.Contains('…') && !Source.Contains('…');
}

internal static class WingetTable
{
    private static readonly Regex Header = new(@"^Name[ ]+(?<id>Id)[ ]+(?<version>Version)(?:[ ]+(?<available>Available))?(?:[ ]+(?<source>Source))?[ ]*$",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex Ansi = new(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);

    internal static IReadOnlyList<WingetRow> Parse(string output)
    {
        var rows = new List<WingetRow>();
        string normalized = Ansi.Replace(output, "").ReplaceLineEndings("\n");
        Match header = Header.Match(normalized);
        if (!header.Success) return rows;
        int idColumn = header.Groups["id"].Index - header.Index;
        int versionColumn = header.Groups["version"].Index - header.Index;
        int sourceColumn = header.Groups["source"].Success ? header.Groups["source"].Index - header.Index : int.MaxValue;
        int availableColumn = header.Groups["available"].Success ? header.Groups["available"].Index - header.Index : sourceColumn;
        foreach (string line in normalized[(header.Index + header.Length)..].Split('\n'))
        {
            if (line.Length < idColumn || line[0] is '-' or ' ') continue;
            var fields = new[]
            {
                Slice(line, 0, idColumn), Slice(line, idColumn, versionColumn),
                Slice(line, versionColumn, availableColumn), Slice(line, availableColumn, sourceColumn),
                Slice(line, sourceColumn, int.MaxValue)
            };
            if (fields[0].Length > 0 && fields[1].Length > 0 && fields[2].Length > 0)
                rows.Add(new(fields[0], fields[1], fields[2], fields[3], fields[4]));
        }
        return rows;
    }

    private static string Slice(string text, int start, int end)
    {
        var result = new StringBuilder();
        int column = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (column >= end) break;
            if (column >= start) result.Append(rune.ToString());
            column += DisplayWidth(rune);
        }
        return result.ToString().Trim();
    }

    private static int DisplayWidth(Rune rune)
    {
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
            return 0;
        int value = rune.Value;
        return value is >= 0x1100 and <= 0x115F or 0x2329 or 0x232A
            or >= 0x2E80 and <= 0xA4CF and not 0x303F or >= 0xAC00 and <= 0xD7A3
            or >= 0xF900 and <= 0xFAFF or >= 0xFE10 and <= 0xFE19 or >= 0xFE30 and <= 0xFE6F
            or >= 0xFF00 and <= 0xFF60 or >= 0xFFE0 and <= 0xFFE6 or >= 0x1F300 and <= 0x1FAFF
            or >= 0x20000 and <= 0x3FFFD ? 2 : 1;
    }
}
