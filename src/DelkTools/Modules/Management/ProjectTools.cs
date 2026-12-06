namespace DelkTools.Modules.Management;

internal sealed class ProjectConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
    public string Tags { get; set; } = "";
    public string Ports { get; set; } = "";
    public string Editor { get; set; } = "";
    public bool Favorite { get; set; }
    public bool Archived { get; set; }
    public LaunchCommand Command { get; set; } = new();
}

internal sealed record ProjectInfo(string Technology, bool IsGit, string Branch, int Changes,
    string RecentCommits, string Remotes, DateTime Modified);

internal static class ProjectTools
{
    private static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".sdk", ".idea", ".vs", ".vscode", ".next", ".nuget", ".venv", "venv", "node_modules",
        "__pycache__", "bin", "obj", "target", "dist", "build", "packages", "vendor"
    };
    private static readonly (string Name, string[] Indicators)[] Stacks =
    [
        (".NET", ["*.csproj", "*.fsproj", "*.sln", "*.slnx"]),
        ("Node.js", ["package.json"]),
        ("Python", ["pyproject.toml", "requirements.txt", "Pipfile", "setup.py"]),
        ("Rust", ["Cargo.toml"]),
        ("Go", ["go.mod"]),
        ("Java / JVM", ["pom.xml", "build.gradle", "build.gradle.kts"]),
        ("C / C++", ["CMakeLists.txt", "*.vcxproj", "meson.build"]),
        ("PHP", ["composer.json"]),
        ("Ruby", ["Gemfile"]),
        ("Swift", ["Package.swift"]),
        ("Flutter / Dart", ["pubspec.yaml"]),
        ("Docker", ["Dockerfile", "compose.yaml", "docker-compose.yml"]),
        ("Unity", ["ProjectSettings/ProjectVersion.txt"])
    ];

    internal static string DetectStack(string path)
    {
        var stacks = Stacks.Where(stack => stack.Indicators.Any(marker =>
            marker.Contains('*') ? Directory.EnumerateFiles(path, marker, Entries).Any() :
            File.Exists(Path.Combine(path, marker))))
            .Select(stack => stack.Name);
        return string.Join(" / ", stacks);
    }

    internal static IReadOnlyList<ProjectConfig> Scan(string workspace, CancellationToken cancellationToken)
    {
        var result = new List<ProjectConfig>();
        var pending = new Queue<(string Path, int Depth)>();
        string root = Path.GetFullPath(workspace);
        pending.Enqueue((root, 0));
        int inspected = 0;
        while (pending.TryDequeue(out var current) && inspected++ < 3000)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool git = File.Exists(Path.Combine(current.Path, ".git")) || Directory.Exists(Path.Combine(current.Path, ".git"));
            string stack = DetectStack(current.Path);
            if (git || stack.Length > 0)
            {
                result.Add(new ProjectConfig
                {
                    Name = new DirectoryInfo(current.Path).Name,
                    Path = current.Path,
                    Command = new() { Directory = current.Path }
                });
            }
            if (current.Depth >= 4) continue;
            foreach (string child in Directory.EnumerateDirectories(current.Path, "*", Entries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Excluded.Contains(Path.GetFileName(child))) pending.Enqueue((child, current.Depth + 1));
            }
        }
        return result;
    }

    internal static async Task<ProjectInfo> InspectAsync(string directory, CancellationToken cancellationToken = default)
    {
        var local = await Task.Run(() => (DetectStack(directory), LastModified(directory, cancellationToken)), cancellationToken)
            .ConfigureAwait(false);
        CommandResult repo;
        try { repo = await GitAsync(directory, ["rev-parse", "--is-inside-work-tree"], cancellationToken).ConfigureAwait(false); }
        catch (System.ComponentModel.Win32Exception)
        {
            return new(local.Item1, false, "Git 未安装", 0, "", "", local.Item2);
        }
        if (!repo.Success || repo.Output.Trim() != "true")
            return new(local.Item1, false, "", 0, "", "", local.Item2);
        Task<CommandResult> state = GitAsync(directory,
            ["status", "--porcelain=v1", "--branch", "--untracked-files=all", "--renames"], cancellationToken);
        Task<CommandResult> recent = GitAsync(directory,
            ["log", "-8", "--format=%h  %cs  %s"], cancellationToken);
        Task<CommandResult> remote = GitAsync(directory, ["remote", "-v"], cancellationToken);
        await Task.WhenAll(state, recent, remote).ConfigureAwait(false);
        var status = await state.ConfigureAwait(false);
        if (!status.Success) throw new InvalidOperationException(status.Failure);
        string[] lines = status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string branch = lines.FirstOrDefault(line => line.StartsWith("##", StringComparison.Ordinal))?[2..].Trim() ?? "—";
        if (branch.StartsWith("No commits yet on ", StringComparison.Ordinal)) branch = branch[18..];
        if (branch == "HEAD (no branch)") branch = "游离 HEAD";
        return new(local.Item1, true, branch, lines.Count(line => !line.StartsWith("##", StringComparison.Ordinal)),
            ManagementFiles.Redact((await recent.ConfigureAwait(false)).Output).TrimEnd(),
            ManagementFiles.Redact((await remote.ConfigureAwait(false)).Output).TrimEnd(), local.Item2);
    }

    internal static string ReadReadme(string path)
    {
        string? file = Directory.EnumerateFiles(path, "readme*", Entries).FirstOrDefault(file =>
            Path.GetFileName(file).Equals("README", StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(file).ToLowerInvariant() is ".md" or ".markdown" or ".rst" or ".txt");
        if (file is null) return "未找到 README 文件";
        using var reader = File.OpenText(file);
        char[] buffer = new char[96 * 1024];
        int length = reader.ReadBlock(buffer, 0, buffer.Length);
        return new string(buffer, 0, length) + (reader.EndOfStream ? "" : "\n\n（已达到预览长度上限）");
    }

    internal static async Task<string> CheckRemoteAsync(string directory, CancellationToken cancellationToken)
    {
        CommandResult head = await GitAsync(directory, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false);
        CommandResult branch = await GitAsync(directory, ["symbolic-ref", "--quiet", "HEAD"], cancellationToken).ConfigureAwait(false);
        if (!head.Success || !branch.Success) return "当前分支没有可检查的提交或上游分支。";
        var exact = await GitAsync(directory, ["for-each-ref", "--format=%(refname)%09%(upstream:remotename)%09%(upstream:remoteref)", branch.Output.Trim()], cancellationToken)
            .ConfigureAwait(false);
        string[] fields = exact.Output.TrimEnd('\r', '\n').Split('\t');
        if (!exact.Success || fields.Length != 3 || fields[0] != branch.Output.Trim() || fields[1].Length == 0 || fields[2].Length == 0)
            return "当前分支未设置远程跟踪分支。";
        CommandResult remote = await GitAsync(directory, ["ls-remote", "--exit-code", "--refs", "--", fields[1], fields[2]], cancellationToken)
            .ConfigureAwait(false);
        if (remote.ExitCode == 2) return "远程仓库中没有找到对应分支。";
        if (!remote.Success) throw new InvalidOperationException(remote.Failure);
        string remoteHead = remote.Output.Split('\t')[0].Trim();
        string localHead = head.Output.Trim();
        if (remoteHead == localHead) return "本地与远程提交一致";
        CommandResult contains = await GitAsync(directory, ["merge-base", "--is-ancestor", remoteHead, localHead], cancellationToken)
            .ConfigureAwait(false);
        return contains.Success ? "本地提交领先于远程" :
            $"远程提交 {ShortHash(remoteHead)} 与本地 {ShortHash(localHead)} 不同";
    }

    internal static Task<CommandResult> PullAsync(string directory, CancellationToken cancellationToken) =>
        GitAsync(directory, ["pull", "--ff-only", "--no-rebase"], cancellationToken);

    internal static int[] ReadConfiguredPorts(string text)
    {
        return text.Split([',', '，', ' ', ';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => int.TryParse(part, out int value) && value is > 0 and <= 65535
                ? value : throw new FormatException($"端口“{part}”无效，请填写 1–65535 的端口号。"))
            .Distinct().ToArray();
    }

    internal static string? FindEditor()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] candidates =
        [
            Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"),
            Path.Combine(programs, "Microsoft VS Code", "Code.exe"),
            Path.Combine(local, "Programs", "cursor", "Cursor.exe"),
            Path.Combine(programs, "Cursor", "Cursor.exe"),
            Path.Combine(local, "Programs", "VSCodium", "VSCodium.exe"),
            Path.Combine(programs, "VSCodium", "VSCodium.exe")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string ShortHash(string hash) => hash[..Math.Min(hash.Length, 12)];

    private static Task<CommandResult> GitAsync(string directory, IEnumerable<string> arguments,
        CancellationToken cancellationToken) => ManagementFiles.RunAsync("git.exe",
        new[] { "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false" }.Concat(arguments),
        directory, cancellationToken: cancellationToken);

    private static DateTime LastModified(string directory, CancellationToken cancellationToken)
    {
        var pending = new Queue<string>();
        pending.Enqueue(directory);
        var latest = Directory.GetLastWriteTime(directory);
        int count = 0;
        while (count < 10000 && pending.TryDequeue(out string? current))
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(current, "*", Entries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > 10000) break;
                if (Directory.Exists(path))
                {
                    if (!Excluded.Contains(Path.GetFileName(path))) pending.Enqueue(path);
                    continue;
                }
                DateTime modified = File.GetLastWriteTime(path);
                if (modified > latest) latest = modified;
            }
        }
        return latest;
    }

    private static readonly EnumerationOptions Entries = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive
    };
}
