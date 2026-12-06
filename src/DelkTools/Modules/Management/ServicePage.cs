using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DelkTools.Modules.Management;

internal sealed class ServiceConfig
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string HealthEndpoint { get; set; } = "";
    public bool AutoRestart { get; set; }
    public bool StartAtLogon { get; set; }
    public LaunchCommand Command { get; set; } = new();
}

internal sealed class ManagedServices
{
    private const string ConfigFile = "services.json";
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "DelkTools.Services";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, ProcessSupervisor> supervisors = new();

    internal static ManagedServices Instance { get; } = new();
    internal event Action<string>? UnexpectedExit;
    internal int RunningCount => supervisors.Values.Count(s => s.Snapshot().ProcessId > 0);
    internal Task StopAllAsync() => Task.WhenAll(supervisors.Values.Select(s => s.StopAsync()));
    internal List<ServiceConfig> Read() => ManagementFiles.Read(ConfigFile, new List<ServiceConfig>());

    internal ProcessSupervisor Supervisor(ServiceConfig service) => supervisors.GetOrAdd(service.Id, _ =>
    {
        var supervisor = new ProcessSupervisor();
        supervisor.UnexpectedExit += state =>
        {
            string name = ReadServiceName(service.Id) ?? service.Name;
            UnexpectedExit?.Invoke($"{name} · {state}");
        };
        return supervisor;
    });

    internal void Save(List<ServiceConfig> old, List<ServiceConfig> updated)
    {
        bool hadLogon = old.Any(item => item.StartAtLogon);
        bool hasLogon = updated.Any(item => item.StartAtLogon);
        if (hadLogon != hasLogon && Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") is not null)
            throw new InvalidOperationException("测试会话无法修改 Windows 登录启动项。");
        ManagementFiles.Write(ConfigFile, updated);
        if (hadLogon == hasLogon) return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunPath);
            if (hasLogon)
            {
                string executable = Environment.ProcessPath ?? throw new InvalidOperationException("找不到 DelkTools 的可执行文件路径。");
                key.SetValue(RunName, $"\"{executable}\" --service-autostart", RegistryValueKind.String);
            }
            else key.DeleteValue(RunName, throwOnMissingValue: false);
        }
        catch
        {
            ManagementFiles.Write(ConfigFile, old);
            throw;
        }
    }

    internal void StartConfiguredServices()
    {
        try
        {
            foreach (var item in Read().Where(item => item.StartAtLogon))
            {
                try { Supervisor(item).Start(item.Command, item.AutoRestart); }
                catch (Exception error) { UnexpectedExit?.Invoke($"{item.Name} · 启动失败 · {ManagementFiles.Redact(error.Message)}"); }
            }
        }
        catch (Exception error) { UnexpectedExit?.Invoke("读取登录启动配置失败 · " + ManagementFiles.Redact(error.Message)); }
    }

    private string? ReadServiceName(Guid id)
    {
        try { return Read().Find(item => item.Id == id)?.Name; }
        catch (Exception) { return null; }
    }

    internal void Forget(Guid id)
    {
        if (supervisors.TryRemove(id, out var supervisor)) supervisor.Dispose();
    }
}

public sealed class ServicePage : UserControl
{
    private readonly ManagedServices services = ManagedServices.Instance;
    private readonly TextBlock status = ManagementUi.Status("添加或选择一项本地服务。");
    private readonly TextBlock runtime = ManagementUi.Status();
    private readonly TextBlock health = ManagementUi.Status();
    private readonly TextBox search = ManagementUi.Input("按服务名、分组搜索", 150);
    private readonly TextBox logSearch = ManagementUi.Input("搜索日志", 125);
    private readonly TextBox log = ManagementUi.Readout();
    private readonly DataGrid table = ManagementUi.Table(("服务", "Name", 3), ("分组", "Group", 2),
        ("运行状态", "Status", 3), ("PID", "Pid", 1.5), ("登录启动", "StartAtLogon", 1.5));
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private List<ServiceConfig> items = [];
    private ServiceRow[] rows = [];
    private bool busy;
    private bool updating;
    private bool rebuilding;
    private bool healthBusy;
    private bool verificationFixture;
    private DateTime lastHealth;

    public ServicePage()
    {
        var catalog = ManagementUi.Panel("本地服务", ManagementUi.DockTop(table,
            ManagementUi.Toolbar(
                ManagementUi.Action("添加服务", (_, _) => Edit(null)),
                ManagementUi.Action("编辑", (_, _) => { if (Selected is { } item) Edit(item); }),
                ManagementUi.Action("移除", async (_, _) => await RemoveAsync()), ManagementUi.Search(search, "搜索服务 / 分组")), status));
        var details = ManagementUi.Panel("运行与日志", ManagementUi.DockTop(log,
            ManagementUi.Toolbar(
                ManagementUi.Action("启动", async (_, _) => await ExecuteAsync("启动", restart: false, stop: false)),
                ManagementUi.Action("停止", async (_, _) => await ExecuteAsync("停止", restart: false, stop: true)),
                ManagementUi.Action("重启", async (_, _) => await ExecuteAsync("重启", restart: true, stop: false)),
                ManagementUi.Action("检查健康", async (_, _) => await CheckSelectedHealthAsync(force: true)), ManagementUi.Search(logSearch, "搜索日志")),
            runtime, health));
        Content = ManagementUi.Split(catalog, details, 51);
        search.TextChanged += (_, _) => RefreshRows();
        logSearch.TextChanged += (_, _) => ShowLog();
        table.SelectionChanged += (_, _) =>
        {
            if (rebuilding) return;
            lastHealth = DateTime.MinValue;
            health.Text = "";
            _ = RefreshAsync();
        };
        refresh.Tick += async (_, _) => await RefreshAsync();
        Loaded += async (_, _) =>
        {
            services.UnexpectedExit += OnUnexpectedExit;
            if (!verificationFixture)
                await ManagementUi.GuardAsync(status, () => { items = services.Read(); RefreshRows(); return Task.CompletedTask; });
            RefreshActivity();
        };
        Unloaded += (_, _) => { refresh.Stop(); services.UnexpectedExit -= OnUnexpectedExit; };
        IsVisibleChanged += (_, _) => RefreshActivity();
    }

    private ServiceConfig? Selected => (table.SelectedItem as ServiceRow)?.Config;

    internal async Task VerifyFixtureAsync()
    {
        string data = Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") ??
            throw new InvalidOperationException("仅支持在隔离测试会话中启动验证服务。");
        if (items.Count > 0) return;
        verificationFixture = true;
        string workingDirectory = Path.Combine(data, "服务验证");
        Directory.CreateDirectory(workingDirectory);
        const string script = """
            $ProgressPreference = 'SilentlyContinue';
            $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0);
            try {
                $listener.Start();
                Write-Output ('TCP_PORT=' + $listener.LocalEndpoint.Port);
                Write-Output 'DelkTools verification service listening on localhost.';
                1..15 | ForEach-Object {
                    Write-Output ('Service heartbeat #' + $_);
                    Start-Sleep -Seconds 3;
                }
            } finally { $listener.Stop(); }
            """;
        var item = new ServiceConfig
        {
            Name = "本地监听自测", Group = "验证工作区",
            Command = new LaunchCommand
            {
                File = "powershell.exe", Directory = workingDirectory,
                Arguments = "-NoProfile -NonInteractive -OutputFormat Text -EncodedCommand " +
                    Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script))
            }
        };
        items = [item];
        var supervisor = services.Supervisor(item);
        supervisor.Start(item.Command);
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            string output = supervisor.GetLog("TCP_PORT=");
            int start = output.IndexOf("TCP_PORT=", StringComparison.Ordinal);
            if (start >= 0 && int.TryParse(output[(start + 9)..], out int port))
            {
                item.HealthEndpoint = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
                break;
            }
            await Task.Delay(100);
        }
        RefreshRows();
        await RefreshAsync();
        await CheckSelectedHealthAsync(force: true);
        status.Text = "验证服务使用系统分配的回环端口。";
    }

    private void RefreshActivity()
    {
        if (IsLoaded && IsVisible)
        {
            refresh.Start();
            _ = RefreshAsync();
        }
        else refresh.Stop();
    }

    private void OnUnexpectedExit(string text) => _ = Dispatcher.InvokeAsync(() =>
    {
        status.Text = text;
        _ = RefreshAsync();
    });

    private void RefreshRows()
    {
        string query = search.Text.Trim();
        Guid? selected = Selected?.Id;
        ServiceRow[] nextRows = items.OrderBy(item => item.Group).ThenBy(item => item.Name)
            .Where(item => query.Length == 0 || item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.Group.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(item =>
            {
                var snapshot = services.Supervisor(item).Snapshot();
                return new ServiceRow(item, snapshot.Status, snapshot.ProcessId);
            }).ToArray();
        if (rows.SequenceEqual(nextRows)) return;
        rows = nextRows;
        rebuilding = true;
        try
        {
            table.ItemsSource = rows;
            table.SelectedItem = selected is null ? rows.FirstOrDefault() : rows.FirstOrDefault(row => row.Config.Id == selected);
        }
        finally { rebuilding = false; }
    }

    private async Task RefreshAsync()
    {
        if (updating) return;
        updating = true;
        try
        {
            RefreshRows();
            if (Selected is not { } item)
            {
                runtime.Text = "未选择服务";
                health.Text = "";
                log.Clear();
                return;
            }
            var snapshot = services.Supervisor(item).Snapshot();
            runtime.Text = snapshot.Display;
            ShowLog();
            if (snapshot.ProcessId > 0)
            {
                string listening = await Task.Run(() => PortTable.Format(snapshot.ProcessId, PortTable.Read(), PortTable.ReadParents()));
                if (Selected?.Id == item.Id) runtime.Text = $"{snapshot.Display}\n端口 · {listening}";
                if (DateTime.UtcNow - lastHealth > TimeSpan.FromSeconds(15))
                    await CheckSelectedHealthAsync(force: false);
            }
            else if (!healthBusy) health.Text = item.HealthEndpoint.Length == 0 ? "未配置健康检查" : "服务停止，未执行健康检查。";
        }
        catch (Exception error) { status.Text = "读取运行状态失败 · " + ManagementFiles.Redact(error.Message); }
        finally { updating = false; }
    }

    private void ShowLog()
    {
        string text = Selected is { } item ? services.Supervisor(item).GetLog(logSearch.Text.Trim()) : "";
        if (log.Text == text) return;
        log.Text = text;
        log.ScrollToEnd();
    }

    private async Task CheckSelectedHealthAsync(bool force)
    {
        if (healthBusy || Selected is not { } item) return;
        if (!force && item.HealthEndpoint.Length == 0)
        {
            health.Text = "未配置健康检查";
            lastHealth = DateTime.UtcNow;
            return;
        }
        healthBusy = true;
        health.Text = "正在检查健康状态…";
        try
        {
            string result = await ProcessSupervisor.CheckHealthAsync(item.HealthEndpoint);
            if (Selected?.Id == item.Id)
            {
                health.Text = result;
                lastHealth = DateTime.UtcNow;
            }
        }
        finally { healthBusy = false; }
    }

    private void Edit(ServiceConfig? old)
    {
        if (busy) return;
        old ??= new ServiceConfig();
        var form = new ManagementForm(this, items.Any(item => item.Id == old.Id) ? "编辑服务" : "添加服务");
        var name = form.Field("服务名称", old.Name);
        var group = form.Field("分组", old.Group);
        var file = form.Field("程序或脚本（EXE、BAT、CMD、PS1、PY、JS）", old.Command.File);
        var args = form.Field("启动参数", old.Command.Arguments);
        var directory = form.Field("工作目录", old.Command.Directory, folder: true);
        var variables = form.Field("环境变量（每行一个“名称=值”，保存在本机配置中）", old.Command.EnvironmentVariables, 3);
        var endpoint = form.Field("健康检查（本地 TCP 端口或回环 HTTP / HTTPS 地址）", old.HealthEndpoint);
        var restart = form.Flag("异常退出后自动重启（连续最多 3 次）", old.AutoRestart);
        var logon = form.Flag("登录 Windows 后自动启动", old.StartAtLogon);
        if (form.ShowDialog() != true) return;
        _ = ManagementUi.GuardAsync(status, () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) throw new InvalidOperationException("服务名称不能为空。");
            var data = new ServiceConfig
            {
                Id = old.Id, Name = name.Text.Trim(), Group = group.Text.Trim(), HealthEndpoint = endpoint.Text.Trim(),
                AutoRestart = restart.IsChecked == true, StartAtLogon = logon.IsChecked == true,
                Command = new LaunchCommand
                {
                    File = file.Text.Trim(), Arguments = args.Text, Directory = directory.Text.Trim(), EnvironmentVariables = variables.Text
                }
            };
            _ = data.Command.CreateStartInfo();
            if ((old.StartAtLogon || data.StartAtLogon) && !ManagementUi.Confirm(this,
                $"保存服务“{data.Name}”的登录启动配置？系统将按保存后的设置处理 Windows 当前用户启动项。", "确认登录启动配置"))
                return Task.CompletedTask;
            List<ServiceConfig> updated = [.. items.Where(item => item.Id != data.Id), data];
            services.Save(items, updated);
            items = updated;
            search.Clear();
            RefreshRows();
            table.SelectedItem = rows.FirstOrDefault(row => row.Config.Id == data.Id);
            status.Text = "服务配置已保存。";
            return Task.CompletedTask;
        });
    }

    private async Task RemoveAsync()
    {
        if (busy || Selected is not { } item) return;
        string startup = item.StartAtLogon ? " 此服务的 Windows 登录启动配置也将移除。" : "";
        if (!ManagementUi.Confirm(this, $"移除服务“{item.Name}”的管理配置？运行中的服务将先停止。{startup}", "移除服务")) return;
        busy = true;
        try
        {
            await ManagementUi.GuardAsync(status, async () =>
            {
                await services.Supervisor(item).StopAsync();
                var updated = items.Where(other => other.Id != item.Id).ToList();
                services.Save(items, updated);
                items = updated;
                services.Forget(item.Id);
                status.Text = "已移除服务配置。";
                await RefreshAsync();
            });
        }
        finally { busy = false; }
    }

    private async Task ExecuteAsync(string action, bool restart, bool stop)
    {
        if (busy || Selected is not { } item) return;
        var supervisor = services.Supervisor(item);
        if ((stop || restart) && supervisor.Snapshot().ProcessId > 0 &&
            !ManagementUi.Confirm(this, $"确认{action}“{item.Name}”？当前受管进程树将被终止。", "确认服务操作")) return;
        busy = true;
        try
        {
            await ManagementUi.GuardAsync(status, async () =>
            {
                if (stop || restart) await supervisor.StopAsync();
                if (!stop) supervisor.Start(item.Command, item.AutoRestart);
                status.Text = $"服务“{item.Name}” · {supervisor.Snapshot().Status}";
                await RefreshAsync();
            });
        }
        finally { busy = false; }
    }

    private sealed record ServiceRow(ServiceConfig Config, string Status, int ProcessId)
    {
        public string Name => Config.Name;
        public string Group => Config.Group.Length == 0 ? "未分组" : Config.Group;
        public string Pid => ProcessId == 0 ? "—" : ProcessId.ToString();
        public string StartAtLogon => Config.StartAtLogon ? "启用" : "关闭";
    }
}
