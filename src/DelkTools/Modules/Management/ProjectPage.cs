using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DelkTools.Modules.Management;

public sealed class ProjectPage : UserControl
{
    private const string ConfigFile = "projects.json";
    private readonly TextBlock status = ManagementUi.Status("添加项目目录，或扫描你指定的工作区。");
    private readonly TextBlock runtime = ManagementUi.Status();
    private readonly TextBox filter = ManagementUi.Input("按名称、路径、标签搜索", 145);
    private readonly TextBox information = ManagementUi.Readout(wrap: true);
    private readonly TextBox readme = ManagementUi.Readout(wrap: true);
    private readonly TextBox log = ManagementUi.Readout();
    private readonly CheckBox archived = new() { Content = "显示归档" };
    private readonly CheckBox favorites = new() { Content = "仅收藏", Margin = new Thickness(0, 0, 8, 0) };
    private readonly DataGrid table = ManagementUi.Table(("项目", "Name", 2.1), ("路径", "Path", 3), ("标签", "Tags", 1.4));
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly Dictionary<Guid, ProcessSupervisor> supervisors = new();
    private List<ProjectConfig> items = [];
    private CancellationTokenSource? inspection;
    private CancellationTokenSource? operation;
    private bool rebuilding;
    private bool renderingRuntime;
    private bool verificationFixture;
    internal bool IsBusy => operation is not null;
    internal int RunningCount => supervisors.Values.Count(supervisor => supervisor.Snapshot().ProcessId > 0);

    public ProjectPage()
    {
        var catalog = ManagementUi.Panel("项目目录", ManagementUi.DockTop(table,
            ManagementUi.Toolbar(ManagementUi.Action("添加目录", (_, _) => AddDirectory()),
                ManagementUi.Action("扫描工作区", async (_, _) => await ScanAsync()),
                ManagementUi.Action("取消任务", (_, _) => operation?.Cancel()),
                ManagementUi.Action("编辑", (_, _) => { if (Selected is { } item) Edit(item, true); })),
            ManagementUi.Toolbar(ManagementUi.Search(filter, "搜索项目 / 标签"), favorites, archived), status));
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "概览", Content = information });
        tabs.Items.Add(new TabItem { Header = "README", Content = readme });
        tabs.Items.Add(new TabItem { Header = "运行日志", Content = log });
        var details = ManagementUi.Panel("项目详情", ManagementUi.DockTop(tabs,
            ManagementUi.Toolbar(
                ManagementUi.Action("打开目录", (_, _) => OpenFolder()),
                ManagementUi.Action("打开终端", (_, _) => OpenTerminal()),
                ManagementUi.Action("用开发工具打开", (_, _) => OpenEditor()),
                ManagementUi.Action("刷新详情", async (_, _) => await InspectAsync())),
            ManagementUi.Toolbar(
                ManagementUi.Action("启动", async (_, _) => await RunAsync(false)),
                ManagementUi.Action("停止", async (_, _) => await RunAsync(true)),
                ManagementUi.Action("检查 Git 更新", async (_, _) => await GitOperationAsync(false)),
                ManagementUi.Action("Git Pull", async (_, _) => await GitOperationAsync(true))),
            runtime));
        Content = ManagementUi.Split(catalog, details, 49);
        filter.TextChanged += (_, _) => RefreshRows();
        favorites.Checked += (_, _) => RefreshRows();
        favorites.Unchecked += (_, _) => RefreshRows();
        archived.Checked += (_, _) => RefreshRows();
        archived.Unchecked += (_, _) => RefreshRows();
        table.SelectionChanged += async (_, _) => { if (!rebuilding) await InspectAsync(); };
        refresh.Tick += async (_, _) => await RenderRuntimeAsync();
        Loaded += async (_, _) =>
        {
            await ManagementUi.GuardAsync(status, async () =>
            {
                if (!verificationFixture) items = ManagementFiles.Read(ConfigFile, new List<ProjectConfig>());
                RefreshRows();
                await InspectAsync();
            });
            RefreshActivity();
        };
        Unloaded += (_, _) => { refresh.Stop(); inspection?.Cancel(); };
        IsVisibleChanged += (_, _) => RefreshActivity();
    }

    private ProjectConfig? Selected => (table.SelectedItem as ProjectRow)?.Item;

    internal async Task VerifyPopulateAsync(string workspace)
    {
        if (Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") is null)
            throw new InvalidOperationException("仅支持在隔离测试会话中填充验证数据。");
        verificationFixture = true;
        items = (await Task.Run(() => ProjectTools.Scan(workspace, CancellationToken.None))).ToList();
        RefreshRows();
        await InspectAsync();
        status.Text = $"验证工作区 · 识别 {items.Count} 个项目";
    }

    private ProcessSupervisor Supervisor(ProjectConfig item)
    {
        if (!supervisors.TryGetValue(item.Id, out var supervisor))
        {
            supervisor = new ProcessSupervisor();
            supervisors[item.Id] = supervisor;
        }
        return supervisor;
    }

    private void RefreshActivity()
    {
        if (IsLoaded && IsVisible) refresh.Start();
        else refresh.Stop();
    }

    private void RefreshRows(Guid? selection = null)
    {
        Guid? id = selection ?? Selected?.Id;
        string query = filter.Text.Trim();
        var rows = items.Where(item => (archived.IsChecked == true || !item.Archived)
                && (favorites.IsChecked != true || item.Favorite)
                && (item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || item.Path.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || item.Tags.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(item => item.Favorite).ThenBy(item => item.Name).Select(item => new ProjectRow(item)).ToArray();
        rebuilding = true;
        try
        {
            table.ItemsSource = rows;
            table.SelectedItem = rows.FirstOrDefault(row => row.Item.Id == id) ?? rows.FirstOrDefault();
        }
        finally { rebuilding = false; }
        if (IsLoaded && Selected?.Id != id) _ = InspectAsync();
    }

    private async Task InspectAsync()
    {
        inspection?.Cancel();
        using var deadline = new CancellationTokenSource();
        inspection = deadline;
        try
        {
            readme.Clear();
            if (Selected is not { } item)
            {
                information.Text = "未选择项目";
                runtime.Text = "";
                log.Clear();
                return;
            }
            var renderRuntime = RenderRuntimeAsync();
            string basic = $"{item.Name}\n{item.Path}\n{item.Description}\n";
            information.Text = basic + "\n正在读取项目详情…";
            Task<string> read = Task.Run(() => ProjectTools.ReadReadme(item.Path), deadline.Token);
            Task<ProjectInfo> inspect = ProjectTools.InspectAsync(item.Path, deadline.Token);
            await Task.WhenAll(read, inspect, renderRuntime);
            if (deadline.IsCancellationRequested || Selected?.Id != item.Id) return;
            var detail = await inspect;
            string git = detail.IsGit
                ? $"分支 · {detail.Branch}\n未提交文件 · {detail.Changes}\n\n最近提交\n{Value(detail.RecentCommits, "暂无提交")}\n\n远程仓库\n{Value(detail.Remotes, "未配置远程仓库")}"
                : Value(detail.Branch, "未检测到 Git 仓库");
            information.Text = basic + $"\n技术栈 · {Value(detail.Technology, "未识别")}\n最近修改 · {detail.Modified:yyyy-MM-dd HH:mm:ss}\n标签 · {Value(item.Tags, "—")}\n\n{git}";
            readme.Text = await read;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (!deadline.IsCancellationRequested)
        {
            information.Text = "读取项目详情失败 · " + ManagementFiles.Redact(error.Message);
        }
        catch (Exception) when (deadline.IsCancellationRequested) { }
        finally { if (inspection == deadline) inspection = null; }
    }

    private async Task RenderRuntimeAsync()
    {
        if (renderingRuntime || Selected is not { } item) return;
        renderingRuntime = true;
        try
        {
            ProcessSnapshot snapshot = Supervisor(item).Snapshot();
            runtime.Text = snapshot.Display;
            string lines = Supervisor(item).GetLog();
            if (log.Text != lines)
            {
                log.Text = lines;
                log.ScrollToEnd();
            }
            int[] configuredPorts = ProjectTools.ReadConfiguredPorts(item.Ports);
            if (snapshot.ProcessId == 0 && configuredPorts.Length == 0) return;
            string ports = await Task.Run(() =>
            {
                var active = PortTable.Read();
                string own = snapshot.ProcessId > 0
                    ? "\n受管进程端口 · " + PortTable.Format(snapshot.ProcessId, active, PortTable.ReadParents()) : "";
                string configured = configuredPorts.Length == 0 ? "" : "\n指定端口 · " + string.Join("，", configuredPorts.Select(port =>
                {
                    string[] owners = active.Where(row => row.Port == port).Select(row => $"{row.Protocol} PID {row.ProcessId}").ToArray();
                    return owners.Length == 0 ? $"{port} 空闲" : $"{port} {string.Join(" / ", owners)}";
                }));
                return own + configured;
            });
            if (Selected?.Id == item.Id) runtime.Text = snapshot.Display + ports;
        }
        catch (Exception error) { runtime.Text = "读取运行状态失败 · " + ManagementFiles.Redact(error.Message); }
        finally { renderingRuntime = false; }
    }

    private void AddDirectory()
    {
        if (operation is not null) return;
        string? path = ManagementUi.SelectFolder(this, "选择项目目录");
        if (path is null) return;
        ProjectConfig? existing = items.Find(item => item.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            Edit(existing, true);
            return;
        }
        Edit(new ProjectConfig { Name = new DirectoryInfo(path).Name, Path = path, Command = new() { Directory = path } }, false);
    }

    private void Edit(ProjectConfig previous, bool existing)
    {
        if (operation is not null) return;
        var form = new ManagementForm(this, existing ? "编辑项目与启动命令" : "添加项目");
        var name = form.Field("项目名称", previous.Name);
        var directory = form.Field("项目目录", previous.Path, folder: true);
        var description = form.Field("描述", previous.Description, 3);
        var tags = form.Field("标签（用逗号或空格分隔）", previous.Tags);
        var ports = form.Field("需检查的本机端口（可选，以逗号分隔）", previous.Ports);
        var command = form.Field("启动程序或脚本", previous.Command.File);
        var arguments = form.Field("启动参数", previous.Command.Arguments);
        var workDir = form.Field("启动命令工作目录（留空则使用项目目录）", previous.Command.Directory, folder: true);
        var editor = form.Field("开发工具可执行文件（留空则自动检测）", previous.Editor);
        var favorite = form.Flag("收藏项目", previous.Favorite);
        var archive = form.Flag("归档项目", previous.Archived);
        if (form.ShowDialog() != true) return;
        _ = ManagementUi.GuardAsync(status, async () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) throw new ArgumentException("项目名称不能为空。");
            if (!Directory.Exists(directory.Text.Trim())) throw new DirectoryNotFoundException("项目目录不存在。");
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory.Text.Trim()));
            if (items.Any(item => item.Id != previous.Id && item.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("项目目录已存在于清单。");
            int[] configuredPorts = ProjectTools.ReadConfiguredPorts(ports.Text);
            string editorPath = editor.Text.Trim().Trim('"');
            if (editorPath.Length > 0 && (!Path.IsPathFullyQualified(editorPath) || !File.Exists(editorPath)
                || !Path.GetExtension(editorPath).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("请填写已安装开发工具的 EXE 完整路径。");
            var next = new ProjectConfig
            {
                Id = previous.Id, Name = name.Text.Trim(), Path = path, Description = description.Text,
                Tags = tags.Text.Trim(), Favorite = favorite.IsChecked == true, Archived = archive.IsChecked == true,
                Ports = string.Join(",", configuredPorts), Editor = editorPath,
                Command = new()
                {
                    File = command.Text.Trim(), Arguments = arguments.Text,
                    Directory = string.IsNullOrWhiteSpace(workDir.Text) ? path : workDir.Text.Trim()
                }
            };
            if (next.Command.File.Length > 0) _ = next.Command.CreateStartInfo();
            Save([.. items.Where(item => item.Id != next.Id), next]);
            filter.Clear();
            RefreshRows(next.Id);
            status.Text = next.Archived ? "项目已归档。" : "项目配置已保存。";
            await InspectAsync();
        });
    }

    private async Task ScanAsync()
    {
        if (operation is not null) return;
        string? directory = ManagementUi.SelectFolder(this, "选择要扫描的工作区");
        if (directory is null) return;
        await RunOperationAsync(async token =>
        {
            status.Text = "正在扫描项目目录…";
            var matches = await Task.Run(() => ProjectTools.Scan(directory, token), token);
            var paths = new HashSet<string>(items.Select(item => item.Path), StringComparer.OrdinalIgnoreCase);
            var additions = matches.Where(item => paths.Add(item.Path)).ToArray();
            token.ThrowIfCancellationRequested();
            Save([.. items, .. additions]);
            RefreshRows();
            status.Text = $"扫描完成 · 发现 {matches.Count} 项，添加 {additions.Length} 项";
        });
    }

    private async Task GitOperationAsync(bool pull)
    {
        if (operation is not null || Selected is not { } item) return;
        if (pull && !ManagementUi.Confirm(this,
            $"对项目“{item.Name}”运行 git pull --ff-only？Git 可能更新工作区文件。", "确认 Git Pull")) return;
        await RunOperationAsync(async token =>
        {
            status.Text = pull ? "正在执行 Git Pull…" : "正在检查远程 Git 分支…";
            if (pull)
            {
                var result = await ProjectTools.PullAsync(item.Path, token);
                status.Text = result.Success ? "Git Pull 完成。" : "Git Pull 失败 · " + result.Failure;
                if (Selected?.Id == item.Id) await InspectAsync();
            }
            else status.Text = await ProjectTools.CheckRemoteAsync(item.Path, token);
        });
    }

    private async Task RunOperationAsync(Func<CancellationToken, Task> action)
    {
        using var token = new CancellationTokenSource();
        operation = token;
        try { await ManagementUi.GuardAsync(status, () => action(token.Token)); }
        finally { operation = null; }
    }

    private async Task RunAsync(bool stop)
    {
        if (operation is not null || Selected is not { } item) return;
        if (stop && !ManagementUi.Confirm(this, $"终止由本工具为“{item.Name}”启动的进程树？", "停止项目")) return;
        await RunOperationAsync(async _ =>
        {
            var supervisor = Supervisor(item);
            if (stop) await supervisor.StopAsync();
            else supervisor.Start(item.Command);
            status.Text = $"项目“{item.Name}” · {supervisor.Snapshot().Status}";
            await RenderRuntimeAsync();
        });
    }

    private void Save(List<ProjectConfig> next)
    {
        ManagementFiles.Write(ConfigFile, next);
        items = next;
    }

    private void OpenFolder() => OpenPath((path) => ManagementUi.Open(path, path));

    private void OpenTerminal() => OpenPath((path) =>
    {
        string terminal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        if (File.Exists(terminal)) ManagementUi.Open(terminal, path, "-d", path);
        else ManagementUi.Open(Path.Combine(Environment.SystemDirectory, "cmd.exe"), path);
    });

    private void OpenEditor() => OpenPath(path =>
    {
        string? editor = Selected is { Editor.Length: > 0 } item ? item.Editor : ProjectTools.FindEditor();
        if (editor is not null)
        {
            ManagementUi.Open(editor, path, path);
            return;
        }
        var dialog = new OpenFileDialog
        {
            Title = "选择已安装的开发工具", Filter = "开发工具可执行文件 (*.exe)|*.exe", CheckFileExists = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) ManagementUi.Open(dialog.FileName, path, path);
    });

    private void OpenPath(Action<string> opener)
    {
        if (Selected is not { } item) return;
        _ = ManagementUi.GuardAsync(status, () => { opener(item.Path); return Task.CompletedTask; });
    }

    private static string Value(string value, string fallback) => value.Length == 0 ? fallback : value;

    private sealed record ProjectRow(ProjectConfig Item)
    {
        public string Name => Item.Favorite ? $"[收藏] {Item.Name}" : Item.Name;
        public string Path => Item.Path;
        public string Tags => Item.Archived ? $"[已归档] {Item.Tags}" : Item.Tags;
    }
}
