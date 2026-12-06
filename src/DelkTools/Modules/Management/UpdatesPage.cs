using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DelkTools.Modules.Management;

public sealed class UpdatesPage : UserControl
{
    private const string SettingsFile = "software-updates.json";
    private readonly TextBlock status = ManagementUi.Status("可扫描本机清单，并通过 WinGet 检查更新。");
    private readonly TextBlock available = ManagementUi.Status();
    private readonly TextBox search = ManagementUi.Input("按软件名、发布者、包 ID 搜索", 168);
    private readonly TextBox historyDetails = ManagementUi.Readout(wrap: true);
    private readonly CheckBox updatesOnly = new() { Content = "仅可更新", Margin = new Thickness(0, 0, 6, 0) };
    private readonly ComboBox schedule = new() { Width = 117, Margin = new Thickness(0, 0, 5, 5) };
    private readonly ProgressBar progress = new() { Height = 5, Margin = new Thickness(0, 0, 0, 6), Maximum = 100, Visibility = Visibility.Collapsed };
    private readonly DataGrid table = ManagementUi.Table(("软件", "Name", 3), ("当前版本", "DisplayVersion", 1.1),
        ("可更新版本", "Available", 1.1), ("发布者", "Publisher", 2), ("来源", "Source", .9), ("状态", "UpdateState", 1));
    private readonly DataGrid history = ManagementUi.Table(("时间", "When", 2), ("软件", "Name", 2.3),
        ("升级版本", "Version", 1), ("结果", "State", 1));
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(5) };
    private List<SoftwareRow> inventory = [];
    private UpdateOptions options = new();
    private DateTime lastCheck = DateTime.MinValue;
    private CancellationTokenSource? scan;
    private Task? initialScan;
    private bool busy;
    private bool initialRead;
    private bool upgrading;
    private bool stopBatch;
    private bool settingsValid = true;
    internal bool IsBusy => busy;

    public UpdatesPage()
    {
        table.SelectionMode = DataGridSelectionMode.Extended;
        var icon = new FrameworkElementFactory(typeof(Image));
        icon.SetValue(FrameworkElement.WidthProperty, 16d);
        icon.SetValue(FrameworkElement.HeightProperty, 16d);
        icon.SetBinding(Image.SourceProperty, new Binding("Icon"));
        table.Columns.Insert(0, new DataGridTemplateColumn
        {
            Header = "图标", Width = 48, CellTemplate = new DataTemplate { VisualTree = icon }
        });

        schedule.ItemsSource = new[] { "定期检查：关闭", "每 4 小时检查", "每天检查" };
        try { options = ManagementFiles.Read(SettingsFile, new UpdateOptions()); }
        catch (Exception error)
        {
            settingsValid = false;
            status.Text = "读取设置失败 · " + ManagementFiles.Redact(error.Message);
        }
        schedule.SelectedIndex = options.Schedule switch { 4 => 1, 24 => 2, _ => 0 };
        schedule.IsEnabled = settingsValid;
        schedule.SelectionChanged += (_, _) => SetSchedule();
        TabControl tabs = new();
        tabs.Items.Add(new TabItem
        {
            Header = "软件清单",
            Content = ManagementUi.DockTop(table,
                ManagementUi.Toolbar(ManagementUi.Action("扫描清单", async (_, _) => await ScanAsync(false)),
                    ManagementUi.Action("检查更新", async (_, _) => await ScanAsync(true)),
                    ManagementUi.Action("取消检查", (_, _) => scan?.Cancel()),
                    ManagementUi.Action("导出 CSV", (_, _) => Export()), schedule),
                ManagementUi.Toolbar(ManagementUi.Action("更新所选", async (_, _) => await UpgradeAsync(batch: false)),
                    ManagementUi.Action("批量更新", async (_, _) => await UpgradeAsync(batch: true)),
                    ManagementUi.Action("停止后续更新", (_, _) => StopBatch()),
                    ManagementUi.Action("忽略 / 恢复", (_, _) => ToggleIgnored()), ManagementUi.Search(search, "搜索软件 / 发布者"), updatesOnly),
                available, status, progress)
        });
        tabs.Items.Add(new TabItem { Header = "更新历史", Content = ManagementUi.Split(history, historyDetails, 57) });
        Content = ManagementUi.Panel("软件更新", tabs);
        search.TextChanged += (_, _) => RefreshRows();
        updatesOnly.Checked += (_, _) => RefreshRows();
        updatesOnly.Unchecked += (_, _) => RefreshRows();
        history.SelectionChanged += (_, _) =>
        {
            historyDetails.Text = history.SelectedItem is UpgradeRecord row
                ? $"{row.Name} · {row.Version}\n{row.When}\n{row.State}\n\n{row.Details}" : "";
        };
        RefreshHistory();
        Loaded += async (_, _) =>
        {
            if (initialRead || busy) return;
            initialRead = true;
            initialScan = ScanAsync(false);
            await initialScan;
        };
        timer.Tick += async (_, _) => await CheckScheduleAsync();
        if (options.Schedule > 0) timer.Start();
    }

    internal Task VerifyInventoryAsync()
    {
        if (Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") is null)
            throw new InvalidOperationException("仅支持在隔离测试会话中读取验证清单。");
        return initialScan ?? ScanAsync(false);
    }

    private async Task CheckScheduleAsync()
    {
        if (!busy && options.Schedule > 0 && DateTime.UtcNow - lastCheck >= TimeSpan.FromHours(options.Schedule))
            await ScanAsync(true);
    }

    private void SetSchedule()
    {
        int old = options.Schedule;
        int next = schedule.SelectedIndex switch { 1 => 4, 2 => 24, _ => 0 };
        if (old == next) return;
        _ = ManagementUi.GuardAsync(status, () =>
        {
            options.Schedule = next;
            try { SaveOptions(); }
            catch
            {
                options.Schedule = old;
                schedule.SelectedIndex = old switch { 4 => 1, 24 => 2, _ => 0 };
                throw;
            }
            if (next == 0) timer.Stop();
            else timer.Start();
            status.Text = next == 0 ? "定期检查已关闭。" : $"应用运行时每 {next} 小时检查更新。";
            return Task.CompletedTask;
        });
    }

    private async Task ScanAsync(bool checkWinget)
    {
        if (busy) return;
        using var token = new CancellationTokenSource();
        scan = token;
        busy = true;
        progress.Visibility = Visibility.Visible;
        progress.IsIndeterminate = true;
        progress.Value = 0;
        status.Text = checkWinget ? "正在检查 WinGet 更新…" : "正在读取本机已安装软件…";
        try
        {
            await ManagementUi.GuardAsync(status, async () =>
            {
                Task<IReadOnlyList<InstalledSoftware>> registry = Task.Run(() => SoftwareInventory.ReadRegistry(token.Token), token.Token);
                IReadOnlyList<WingetRow> packages = [];
                IReadOnlyDictionary<string, string> publishers = new Dictionary<string, string>();
                string? scanMessage = null;
                if (checkWinget)
                {
                    lastCheck = DateTime.UtcNow;
                    var appx = SoftwareInventory.ReadPackagedPublishersAsync(token.Token);
                    try
                    {
                        var result = await ManagementFiles.RunAsync("winget.exe",
                            ["list", "--disable-interactivity", "--output-locale", "en-US"],
                            timeout: TimeSpan.FromMinutes(3), cancellationToken: token.Token);
                        if (!result.Success) scanMessage = "WinGet 检查失败 · " + result.Failure;
                        else
                        {
                            packages = WingetTable.Parse(result.Output);
                            if (packages.Count == 0) scanMessage = "WinGet 未返回可读取的软件清单。";
                            else if ((result.Output + result.Error).Contains("Failed in attempting to update the source", StringComparison.OrdinalIgnoreCase))
                                scanMessage = "部分 WinGet 来源刷新失败，已保留可读取的缓存结果。";
                        }
                    }
                    catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException)
                    {
                        scanMessage = "WinGet 不可用 · " + ManagementFiles.Redact(error.Message);
                    }
                    finally { publishers = await appx; }
                }
                else packages = inventory.Where(row => row.Package is not null).Select(row => row.Package!).ToArray();
                var installed = await registry;
                var ignored = new HashSet<string>(options.Ignored, StringComparer.OrdinalIgnoreCase);
                bool updateChecked = lastCheck != DateTime.MinValue;
                var merged = await Task.Run(() => SoftwareInventory.Merge(installed, packages, publishers, ignored, updateChecked, token.Token), token.Token);
                token.Token.ThrowIfCancellationRequested();
                inventory = merged;
                RefreshRows();
                status.Text = scanMessage ?? (checkWinget
                    ? $"WinGet 检查完成 · {lastCheck.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                    : "本机清单读取完成。");
            });
        }
        finally
        {
            busy = false;
            scan = null;
            progress.IsIndeterminate = false;
            progress.Visibility = Visibility.Collapsed;
        }
    }

    private async Task UpgradeAsync(bool batch)
    {
        if (busy) return;
        var candidates = (batch ? inventory : table.SelectedItems.Cast<SoftwareRow>())
            .Where(row => !row.Ignored && row.Package?.CanUpdate == true)
            .DistinctBy(row => row.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (candidates.Length == 0)
        {
            status.Text = "没有可更新的所选软件。请先检查更新。";
            return;
        }
        if (!ConfirmUpgrades(candidates)) return;
        busy = upgrading = true;
        progress.Visibility = Visibility.Visible;
        stopBatch = false;
        progress.Value = 0;
        int completed = 0;
        int succeeded = 0;
        try
        {
            await ManagementUi.GuardAsync(status, async () =>
            {
                foreach (var item in candidates)
                {
                    if (stopBatch) break;
                    WingetRow package = item.Package!;
                    int index = completed;
                    string prefix = $"更新 {index + 1}/{candidates.Length} · {item.Name}";
                    status.Text = prefix;
                    string state;
                    string details;
                    try
                    {
                        var result = await ManagementFiles.RunAsync("winget.exe",
                            ["upgrade", "--id", package.Id, "--exact", "--version", package.Available,
                                "--source", package.Source, "--disable-interactivity", "--output-locale", "en-US"],
                            timeout: TimeSpan.FromHours(4), progress: line => ReportProgress(prefix, index, candidates.Length, line));
                        state = result.Success ? "成功" : "失败";
                        details = result.Success ? ManagementFiles.Redact(result.Output).Trim() : result.Failure;
                        if (result.Success)
                        {
                            succeeded++;
                            int rowIndex = inventory.IndexOf(item);
                            if (rowIndex >= 0)
                                inventory[rowIndex] = item with { Version = package.Available, Package = package with { Version = package.Available, Available = "" } };
                        }
                    }
                    catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException or IOException)
                    {
                        state = "失败";
                        details = ManagementFiles.Redact(error.Message);
                    }
                    completed++;
                    progress.Value = completed * 100d / candidates.Length;
                    if (details.Length > 3000) details = details[^3000..];
                    options.History.Insert(0, new(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), item.Name,
                        package.Available, state, details));
                    if (options.History.Count > 200) options.History.RemoveRange(200, options.History.Count - 200);
                    SaveOptions();
                    RefreshHistory();
                }
                status.Text = $"{(stopBatch ? "已停止后续更新" : "更新任务完成")} · 处理 {completed}/{candidates.Length} 项，成功 {succeeded} 项";
                RefreshRows();
            });
        }
        finally
        {
            busy = upgrading = false;
            progress.Visibility = Visibility.Collapsed;
        }
    }

    private bool ConfirmUpgrades(IReadOnlyCollection<SoftwareRow> rows)
    {
        var confirmation = new Window
        {
            Owner = Window.GetWindow(this), Title = "确认软件升级",
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Width = 660, Height = Math.Min(480, 186 + rows.Count * 26)
        };
        confirmation.SetResourceReference(BackgroundProperty, "BackgroundBrush");
        confirmation.SetResourceReference(ForegroundProperty, "TextBrush");
        var list = ManagementUi.Readout();
        list.Text = string.Join(Environment.NewLine, rows.Select(row =>
            $"{row.Name}  |  {row.Package!.Id}  |  {row.Version} → {row.Available}  |  {row.Source}"));
        var yes = ManagementUi.Action("确认升级", (_, _) => confirmation.DialogResult = true);
        var no = ManagementUi.Action("取消", (_, _) => confirmation.DialogResult = false);
        no.IsCancel = no.IsDefault = true;
        var buttons = ManagementUi.Toolbar(yes, no);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(buttons, Dock.Bottom);
        var panel = new DockPanel { Margin = new Thickness(12) };
        panel.Children.Add(buttons);
        panel.Children.Add(ManagementUi.DockTop(list, ManagementUi.Status($"WinGet 将依次升级下面的 {rows.Count} 项软件。安装程序可能需要管理员授权。")));
        confirmation.Content = panel;
        return confirmation.ShowDialog() == true;
    }

    private void ReportProgress(string prefix, int index, int total, string line)
    {
        if (line.Length == 0) return;
        var match = Regex.Match(line, @"(?<!\d)(\d{1,3})\s*%");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int percent) || percent > 100) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!upgrading) return;
            progress.Value = Math.Max(progress.Value, (index + percent / 100d) * 100 / total);
            status.Text = $"{prefix} · {percent}%";
        });
    }

    private void StopBatch()
    {
        if (!upgrading) return;
        stopBatch = true;
        status.Text = "当前安装程序将继续运行。完成后停止后续升级。";
    }

    private void ToggleIgnored()
    {
        if (busy || table.SelectedItem is not SoftwareRow row || row.Key is not { } key) return;
        _ = ManagementUi.GuardAsync(status, () =>
        {
            var previous = options.Ignored;
            var next = new HashSet<string>(previous, StringComparer.OrdinalIgnoreCase);
            if (row.Ignored) next.Remove(key);
            else next.Add(key);
            options.Ignored = next.ToList();
            try { SaveOptions(); }
            catch { options.Ignored = previous; throw; }
            inventory = inventory.Select(item => key.Equals(item.Key, StringComparison.OrdinalIgnoreCase)
                ? item with { Ignored = !row.Ignored } : item).ToList();
            RefreshRows();
            return Task.CompletedTask;
        });
    }

    private void Export()
    {
        if (inventory.Count == 0) { status.Text = "清单为空，请先扫描。"; return; }
        var dialog = new SaveFileDialog { Title = "导出已安装软件清单", Filter = "CSV 文件 (*.csv)|*.csv",
            FileName = $"DelkTools-软件清单-{DateTime.Now:yyyyMMdd}.csv", AddExtension = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        _ = ManagementUi.GuardAsync(status, async () =>
        {
            var text = new StringBuilder("软件名称,安装版本,发布者,WinGet 包 ID,可更新版本,来源,更新状态\r\n");
            foreach (var row in inventory)
                text.AppendJoin(',', Csv(row.Name), Csv(row.DisplayVersion), Csv(row.Publisher), Csv(row.Package?.Id ?? ""),
                    Csv(row.Available), Csv(row.Source), Csv(row.UpdateState)).Append("\r\n");
            await File.WriteAllTextAsync(dialog.FileName, text.ToString(), new UTF8Encoding(true));
            status.Text = $"已导出 {inventory.Count} 项软件 · {dialog.FileName}";
        });
    }

    private static string Csv(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private void RefreshRows()
    {
        string query = search.Text.Trim();
        int count = inventory.Count(row => row.Package?.CanUpdate == true && !row.Ignored);
        available.Text = lastCheck == DateTime.MinValue
            ? $"安装软件 {inventory.Count} 项  ｜  尚未检查更新"
            : $"安装软件 {inventory.Count} 项  ｜  可更新 {count} 项  ｜  已忽略 {inventory.Count(row => row.Ignored)} 项";
        table.ItemsSource = inventory.Where(row => (updatesOnly.IsChecked != true || row.UpdateState == "可更新") &&
            (row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.Publisher.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.Package?.Id.Contains(query, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
    }

    private void RefreshHistory() => history.ItemsSource = options.History.ToArray();

    private void SaveOptions()
    {
        if (!settingsValid) throw new InvalidOperationException("请先修复无法读取的软件更新设置文件。");
        ManagementFiles.Write(SettingsFile, options);
    }

    private sealed class UpdateOptions
    {
        public int Schedule { get; set; }
        public List<string> Ignored { get; set; } = [];
        public List<UpgradeRecord> History { get; set; } = [];
    }

    private sealed record UpgradeRecord(string When, string Name, string Version, string State, string Details);
}
