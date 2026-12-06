using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DelkTools.Modules.Files;

public sealed class OrganizerPage : UserControl
{
    private readonly TextBox _source = FileUi.Input(FileSettings.Downloads, "待整理的文件夹");
    private readonly ComboBox _mode = new();
    private readonly ComboBox _conflicts = new();
    private readonly CheckBox _recursive = new() { Content = "包含子目录", IsChecked = false };
    private readonly TextBox _output = FileUi.Input("整理结果", "整理结果保存到源目录下的相对文件夹");
    private readonly TextBox _extensions = FileUi.Input("", "留空包含全部扩展名，可输入 .jpg, .pdf");
    private readonly TextBox _rules = Multiline("每行一条，如 *.pdf = 文档/资料");
    private readonly TextBox _exclusions = Multiline("每行一条相对路径，如 项目/归档");
    private readonly TextBox _whitelist = Multiline("每行一个文件名或匹配式，如 personal-*");
    private readonly TextBox _rename = FileUi.Input("{name}-{n}{ext}", "{name} 原名 · {n} 序号 · {date} 修改日期 · {ext} 扩展名");
    private readonly TextBox _minutes = FileUi.Input("60", "定时预览间隔，单位为分钟", 63);
    private readonly TextBlock _scheduleStatus = FileUi.Text("定时预览已关闭。", "MutedBrush");
    private readonly TextBlock _status = FileUi.Text("选择目录并生成预览。", "MutedBrush");
    private readonly TextBlock _previewSource = FileUi.Text("尚未生成预览。", "MutedBrush");
    private readonly TextBlock _summary = FileUi.Text("等待预览", "MutedBrush");
    private readonly ProgressBar _progress = new() { Height = 3, IsIndeterminate = true, Visibility = Visibility.Collapsed };
    private readonly TabControl _tabs = new();
    private readonly DataGrid _planTable = FileUi.Table(("源文件", "Source", -1.1, null), ("目标路径", "Destination", -1.4, null),
        ("大小", "Size", 84, "Bytes"), ("状态", "Status", 76, null));
    private readonly DataGrid _stats = FileUi.Table(("分类", "Category", -1, null), ("项", "Count", 50, "Count"));
    private readonly DataGrid _duplicates = FileUi.Table(("组", "Group", 53, "Group"), ("文件", "Path", -1, null),
        ("大小", "Size", 90, "Bytes"));
    private readonly DataGrid _empty = FileUi.Table(("空文件夹", "Path", -1, null));
    private readonly DataGrid _history = FileUi.Table(("整理批次", "Label", -1, null));
    private readonly DataGrid _issues = FileUi.IssueTable();
    private readonly MoveJournal _journal = new(Path.Combine(FileSettings.StorageRoot, "移动记录"));
    private readonly DispatcherTimer _scheduleTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly Button _previewButton, _apply, _cancel, _duplicatesButton, _undo, _scheduleButton;
    private CancellationTokenSource? _operation;
    private OrganizerSchedule? _schedule;
    private OrganizerPreview? _preview;
    private string? _previewRoot;

    private sealed record MoveRow(string Source, string Destination, string FullSource, long Bytes, string Status)
    {
        public string Size => FileSafety.FormatBytes(Bytes);
    }
    private sealed record CategoryRow(string Category, int Count);
    private sealed record DuplicateRow(string Path, int Group, long Bytes)
    {
        public string Size => FileSafety.FormatBytes(Bytes);
    }
    private sealed record HistoryRow(string Path, string Label);

    public OrganizerPage()
    {
        _previewButton = FileUi.Button("生成预览", async (_, _) => await PreviewAsync(CurrentOptions(), false));
        _apply = FileUi.Button("确认执行", async (_, _) => await ApplyAsync());
        _cancel = FileUi.Button("取消任务", (_, _) => _operation?.Cancel());
        _duplicatesButton = FileUi.Button("检测重复", async (_, _) => await DuplicateAsync());
        _undo = FileUi.Button("撤销所选批次", async (_, _) => await UndoAsync());
        _scheduleButton = FileUi.Button("启用", (_, _) => ToggleSchedule());
        Content = Layout();

        try
        {
            if (FileSettings.Load() is { LastOptions: { } prior } settings)
            {
                SetOptions(prior);
                _schedule = settings.Schedule;
                if (_schedule is { Minutes: >= 5 and <= 10080 })
                    _minutes.Text = _schedule.Minutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        catch (Exception error) when (FileSafety.IsFileError(error) || error is JsonException)
        {
            _status.Text = "无法读取已保存的整理规则。";
        }

        _scheduleTimer.Tick += async (_, _) => await OnScheduleAsync();
        RefreshSchedule();
        Loaded += async (_, _) => await RefreshHistoryAsync();
        _history.SelectionChanged += (_, _) => UpdateButtons();
        _empty.MouseDoubleClick += (_, _) =>
        {
            if (_empty.SelectedItem is IndexedFolder folder)
                Explore(folder.Path);
        };
        _duplicates.MouseDoubleClick += (_, _) =>
        {
            if (_duplicates.SelectedItem is DuplicateRow row)
                Explore(row.Path);
        };
        _planTable.MouseDoubleClick += (_, _) =>
        {
            if (_planTable.SelectedItem is MoveRow row)
                Explore(row.FullSource);
        };
        UpdateButtons();
    }

    internal bool IsBusy => _operation is not null;

    internal Task PreviewFolderAsync(string path)
    {
        _source.Text = path;
        _recursive.IsChecked = true;
        return PreviewAsync(CurrentOptions(), false);
    }

    internal void Stop()
    {
        _scheduleTimer.Stop();
        _operation?.Cancel();
    }

    private UIElement Layout()
    {
        var root = new DockPanel();
        var top = new DockPanel { LastChildFill = true };
        top.Children.Add(FileUi.Button("桌面", (_, _) => _source.Text = FileSettings.Desktop));
        top.Children.Add(FileUi.Button("下载", (_, _) => _source.Text = FileSettings.Downloads));
        top.Children.Add(FileUi.Button("选择文件夹", (_, _) =>
        {
            if (FileUi.PickFolder(_source.Text) is { } path)
                _source.Text = path;
        }));
        top.Children.Add(_previewButton);
        top.Children.Add(_cancel);
        top.Children.Add(_source);
        FileUi.AddTop(root, FileUi.Panel(top, new Thickness(0, 0, 0, 8)));

        var bottom = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
        FileUi.AddBottom(bottom, _progress);
        bottom.Children.Add(_status);
        FileUi.AddBottom(root, bottom);

        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230), MinWidth = 190 });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 360 });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(177), MinWidth = 148 });

        columns.Children.Add(FileUi.Panel(FileUi.Section("整理规则", RulesPane()), new Thickness(0, 0, 8, 0)));
        var work = new DockPanel();
        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        actions.Children.Add(_apply);
        actions.Children.Add(_duplicatesButton);
        actions.Children.Add(_undo);
        FileUi.AddTop(work, actions);
        _previewSource.Margin = new Thickness(0, 0, 0, 6);
        FileUi.AddTop(work, _previewSource);
        FileUi.AddTab(_tabs, "整理预览", _planTable);
        FileUi.AddTab(_tabs, "重复文件", _duplicates);
        FileUi.AddTab(_tabs, "空文件夹", _empty);
        var historyPanel = new DockPanel();
        var detail = FileUi.Button("查看批次明细", async (_, _) => await HistoryDetailsAsync());
        detail.HorizontalAlignment = HorizontalAlignment.Left;
        detail.Margin = new Thickness(0, 0, 0, 5);
        FileUi.AddTop(historyPanel, detail);
        historyPanel.Children.Add(_history);
        FileUi.AddTab(_tabs, "移动记录", historyPanel);
        FileUi.AddTab(_tabs, "操作异常", _issues);
        work.Children.Add(_tabs);
        var center = FileUi.Panel(work);
        Grid.SetColumn(center, 1);
        columns.Children.Add(center);

        var summary = new DockPanel();
        _summary.Margin = new Thickness(0, 0, 0, 7);
        _summary.TextWrapping = TextWrapping.Wrap;
        FileUi.AddTop(summary, _summary);
        summary.Children.Add(_stats);
        var right = FileUi.Panel(FileUi.Section("分类统计", summary), new Thickness(8, 0, 0, 0));
        Grid.SetColumn(right, 2);
        columns.Children.Add(right);
        root.Children.Add(columns);
        return root;
    }

    private UIElement RulesPane()
    {
        foreach (var label in new[] { "文件类型", "创建月份", "修改月份", "文件大小", "扩展名", "批量重命名" })
            _mode.Items.Add(label);
        _mode.SelectedIndex = 0;
        _conflicts.Items.Add("跳过已存在的目标");
        _conflicts.Items.Add("添加编号后缀");
        _conflicts.SelectedIndex = 0;
        var form = new StackPanel();
        Add("分类方式", _mode);
        Add("输出子目录", _output);
        Add("扩展名筛选", _extensions);
        Add("文件冲突", _conflicts);
        _recursive.Margin = new Thickness(0, 7, 0, 1);
        form.Children.Add(_recursive);
        Add("重命名模板", _rename);
        Add("自定义规则 · *.pdf = 文档", _rules);
        Add("排除子目录 · 每行一条", _exclusions);
        Add("文件白名单 · 每行一条", _whitelist);

        var scheduleControls = new StackPanel { Orientation = Orientation.Horizontal };
        scheduleControls.Children.Add(_minutes);
        scheduleControls.Children.Add(_scheduleButton);
        Add("定时预览（分钟）", scheduleControls);
        _scheduleStatus.TextWrapping = TextWrapping.Wrap;
        _scheduleStatus.Margin = new Thickness(0, 6, 0, 6);
        form.Children.Add(_scheduleStatus);
        var save = FileUi.Button("保存规则", (_, _) => Persist(CurrentOptions()));
        save.HorizontalAlignment = HorizontalAlignment.Left;
        form.Children.Add(save);
        return new ScrollViewer
        {
            Content = form,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        void Add(string label, FrameworkElement input)
        {
            var title = FileUi.Text(label, "MutedBrush");
            title.Margin = new Thickness(0, 5, 0, 2);
            form.Children.Add(title);
            form.Children.Add(input);
        }
    }

    private async Task PreviewAsync(OrganizeOptions options, bool scheduled)
    {
        if (_operation is not null)
            return;

        await ExecuteAsync(scheduled ? "正在生成定时预览…" : "正在扫描待整理文件…", async token =>
        {
            var progress = new Progress<ScanProgress>(value =>
                _status.Text = $"正在读取 {value.Files:N0} 个文件 · {value.Folders:N0} 个文件夹　{value.Path}");
            var result = await Task.Run(() =>
            {
                var preview = OrganizeOperations.Preview(options, progress, token);
                var rows = preview.Moves.Select(move => Row(move, preview.Inventory.Root.Path)).ToArray();
                var stats = preview.Moves.Where(move => move.IsActionable).GroupBy(move => move.Category)
                    .Select(group => new CategoryRow(group.Key, group.Count())).OrderByDescending(row => row.Count).ToArray();
                var empty = preview.Inventory.Folders.Skip(1).Where(folder => folder.IsEmpty).ToArray();
                return (preview, rows, stats, empty);
            }, token);
            _preview = result.preview;
            _previewRoot = _preview.Inventory.Root.Path;
            _planTable.ItemsSource = result.rows;
            _stats.ItemsSource = result.stats;
            _empty.ItemsSource = result.empty;
            _issues.ItemsSource = result.preview.Inventory.Issues;
            _duplicates.ItemsSource = null;
            _tabs.SelectedIndex = 0;
            var actionable = result.stats.Sum(row => row.Count);
            _previewSource.Text = $"预览来源：{_previewRoot}";
            _previewSource.ToolTip = _previewRoot;
            _summary.Text = $"可执行  {actionable:N0} 项\n已跳过  {result.rows.Length - actionable:N0} 项\n空目录  {result.empty.Length:N0} 项";
            _status.Text = $"{(scheduled ? "定时预览已就绪" : "预览已就绪")} · 扫描 {result.preview.Inventory.Files.Count:N0} 个文件 · 跳过 {result.preview.Inventory.IssueCount:N0} 项";
        });
    }

    private async Task ApplyAsync()
    {
        if (_preview is not { } snapshot || _previewRoot is not { } root || _operation is not null)
            return;
        var pending = snapshot.Moves.Where(move => move.IsActionable).ToArray();
        if (pending.Length == 0 || !ShowMoves($"确认执行整理 · {pending.Length:N0} 项",
                $"来源：{root}。目标冲突会保留现有文件，操作后可在移动记录中撤销。",
                pending.Select(move => Row(move)).ToArray(), "确认执行"))
            return;

        await ExecuteAsync("正在执行整理…", async token =>
        {
            var result = await Task.Run(() => _journal.Execute(pending, root, token));
            _preview = null;
            _planTable.ItemsSource = null;
            _previewSource.Text = "重新生成预览可检查剩余文件。";
            _stats.ItemsSource = null;
            _summary.Text = $"已执行  {result.Success:N0} 项\n失败  {result.Failed:N0} 项";
            _issues.ItemsSource = result.Issues;
            await RefreshHistoryAsync();
            _tabs.SelectedIndex = result.Failed > 0 ? 4 : 3;
            _status.Text = $"完成 {result.Success:N0} 项 · 失败 {result.Failed:N0} 项{(token.IsCancellationRequested ? " · 已停止" : "")}";
        });
    }

    private async Task DuplicateAsync()
    {
        if (_preview is not { } snapshot || _operation is not null)
            return;
        await ExecuteAsync("正在按大小和 SHA-256 比较内容…", async token =>
        {
            var progress = new Progress<int>(count => _status.Text = $"正在计算 SHA-256 · 已比对 {count:N0} 个文件");
            var (found, rows) = await Task.Run(() =>
            {
                var result = FileInventory.FindDuplicates(snapshot.Inventory.Files, token, progress);
                var list = result.Groups.SelectMany((group, index) =>
                    group.Select(file => new DuplicateRow(file.Path, index + 1, file.Bytes))).ToArray();
                return (result, list);
            }, token);
            _duplicates.ItemsSource = rows;
            _issues.ItemsSource = snapshot.Inventory.Issues.Concat(found.Issues).ToArray();
            _tabs.SelectedIndex = 1;
            _status.Text = $"找到 {found.Groups.Count:N0} 组重复文件 · 跳过 {found.IssueCount:N0} 项";
        });
    }

    private async Task UndoAsync()
    {
        if (_history.SelectedItem is not HistoryRow batch || _operation is not null)
            return;
        await ExecuteAsync("正在读取撤销记录…", async token =>
        {
            var rows = await Task.Run(() => _journal.Describe(batch.Path), token);
            if (!ShowIssues("确认撤销", "将符合条件的文件移回原路径。原位置已有文件时会保留该文件。", rows, "确认撤销"))
            {
                _status.Text = "已取消撤销。";
                return;
            }
            var result = await Task.Run(() => _journal.Undo(batch.Path, token));
            _issues.ItemsSource = result.Issues;
            if (result.Failed > 0)
                _tabs.SelectedIndex = 4;
            _status.Text = $"已恢复 {result.Success:N0} 项 · 失败 {result.Failed:N0} 项{(token.IsCancellationRequested ? " · 已停止" : "")}";
        });
    }

    private async Task HistoryDetailsAsync()
    {
        if (_history.SelectedItem is not HistoryRow batch || _operation is not null)
        {
            _status.Text = "请先选择一个整理批次。";
            return;
        }
        await ExecuteAsync("正在读取记录…", async token =>
        {
            var rows = await Task.Run(() => _journal.Describe(batch.Path), token);
            ShowIssues("移动记录明细", batch.Label, rows, null);
            _status.Text = $"批次包含 {rows.Count:N0} 条移动记录。";
        });
    }

    private bool ShowMoves(string title, string message, IReadOnlyList<MoveRow> rows, string action)
    {
        var table = FileUi.Table(("源文件", "Source", -1, null), ("目标路径", "Destination", -1, null), ("大小", "Size", 94, "Bytes"));
        table.ItemsSource = rows;
        return ShowDialog(title, message, table, action);
    }

    private bool ShowIssues(string title, string message, IReadOnlyList<ScanIssue> rows, string? action)
    {
        var table = FileUi.IssueTable();
        table.ItemsSource = rows;
        return ShowDialog(title, message, table, action);
    }

    private bool ShowDialog(string title, string message, DataGrid rows, string? action)
    {
        var dialog = FileUi.Dialog(this, title, 880, 510);
        var panel = new DockPanel { Margin = new Thickness(12) };
        var note = FileUi.Text(message, "MutedBrush");
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(0, 0, 0, 8);
        FileUi.AddTop(panel, note);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        var close = FileUi.Button(action is null ? "关闭" : "取消", (_, _) => dialog.DialogResult = false);
        close.IsCancel = true;
        buttons.Children.Add(close);
        if (action is not null)
            buttons.Children.Add(FileUi.Button(action, (_, _) => dialog.DialogResult = true));
        FileUi.AddBottom(panel, buttons);
        panel.Children.Add(FileUi.Panel(rows));
        dialog.Content = panel;
        return dialog.ShowDialog() == true;
    }

    private async Task RefreshHistoryAsync()
    {
        try
        {
            var rows = await Task.Run(() => _journal.History().Select(path =>
            {
                var name = Path.GetFileName(path);
                var label = name.Length < 26 ? name
                    : $"{name[..4]}-{name[4..6]}-{name[6..8]}  {name[9..11]}:{name[11..13]}:{name[13..15]}  ·  {name[20..26]}";
                return new HistoryRow(path, label);
            }).ToArray());
            _history.ItemsSource = rows;
        }
        catch (Exception error) when (FileSafety.IsFileError(error))
        {
            _status.Text = FileUi.ErrorText(error);
        }
    }

    private async Task ExecuteAsync(string status, Func<CancellationToken, Task> execute)
    {
        using var source = new CancellationTokenSource();
        _operation = source;
        _status.Text = status;
        _progress.Visibility = Visibility.Visible;
        UpdateButtons();
        try
        {
            await execute(source.Token);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "操作已取消。";
        }
        catch (Exception error) when (FileSafety.IsFileError(error) || error is JsonException or System.ComponentModel.Win32Exception)
        {
            _status.Text = FileUi.ErrorText(error);
        }
        finally
        {
            _progress.Visibility = Visibility.Collapsed;
            _operation = null;
            UpdateButtons();
        }
    }

    private void ToggleSchedule()
    {
        var prior = _schedule;
        var options = CurrentOptions();
        try
        {
            if (_schedule is { Enabled: true })
                _schedule = null;
            else
            {
                if (!int.TryParse(_minutes.Text, out var minutes) || minutes is < 5 or > 10080)
                    throw new ArgumentException("定时间隔请输入 5 至 10080 分钟。");
                OrganizeOperations.VerifyRoot(Path.GetFullPath(options.Root));
                _schedule = new OrganizerSchedule(true, minutes, DateTime.UtcNow.AddMinutes(minutes), options);
            }
            FileSettings.Save(new OrganizerSettings(options, _schedule));
        }
        catch (Exception error) when (FileSafety.IsFileError(error))
        {
            _schedule = prior;
            _status.Text = FileUi.ErrorText(error);
        }
        RefreshSchedule();
    }

    private async Task OnScheduleAsync()
    {
        if (_operation is not null || _schedule is not { Enabled: true } active || active.NextRunUtc > DateTime.UtcNow)
            return;

        _schedule = active with { NextRunUtc = DateTime.UtcNow.AddMinutes(active.Minutes) };
        Persist(CurrentOptions(), showSuccess: false);
        RefreshSchedule();
        await PreviewAsync(active.Options, true);
    }

    private void RefreshSchedule()
    {
        var enabled = _schedule is { Enabled: true, Minutes: >= 5 and <= 10080, Options: not null };
        _scheduleButton.Content = enabled ? "停用" : "启用";
        _minutes.IsEnabled = !enabled;
        _scheduleStatus.Text = enabled && _schedule is { Options: { } options } cfg
            ? $"下次 {cfg.NextRunUtc.ToLocalTime():MM-dd HH:mm}\n{options.Root}"
            : "定时预览已关闭。";
        if (enabled)
            _scheduleTimer.Start();
        else
            _scheduleTimer.Stop();
    }

    private void Persist(OrganizeOptions options, bool showSuccess = true)
    {
        try
        {
            FileSettings.Save(new OrganizerSettings(options, _schedule));
            if (showSuccess)
                _status.Text = "已保存整理规则。";
        }
        catch (Exception error) when (FileSafety.IsFileError(error))
        {
            _status.Text = FileUi.ErrorText(error);
        }
    }

    private OrganizeOptions CurrentOptions() => new(_source.Text.Trim(), _output.Text.Trim(),
        (OrganizeMode)Math.Max(0, _mode.SelectedIndex), _recursive.IsChecked == true,
        _conflicts.SelectedIndex == 1, _rules.Text, _rename.Text, _exclusions.Text, _whitelist.Text, _extensions.Text);

    private void SetOptions(OrganizeOptions options)
    {
        _source.Text = options.Root;
        _output.Text = options.Output;
        _mode.SelectedIndex = (int)options.Mode;
        _recursive.IsChecked = options.Recursive;
        _conflicts.SelectedIndex = options.RenameConflicts ? 1 : 0;
        _rules.Text = options.CustomRules;
        _rename.Text = options.RenameTemplate;
        _exclusions.Text = options.ExcludedDirectories;
        _whitelist.Text = options.Whitelist;
        _extensions.Text = options.IncludedExtensions;
    }

    private void UpdateButtons()
    {
        var busy = _operation is not null;
        _cancel.IsEnabled = busy;
        _previewButton.IsEnabled = !busy;
        _apply.IsEnabled = !busy && _preview?.Moves.Any(move => move.IsActionable) == true;
        _duplicatesButton.IsEnabled = !busy && _preview?.Inventory.Files.Count > 1;
        _undo.IsEnabled = !busy && _history.SelectedItem is HistoryRow;
    }

    private void Explore(string path) => FileUi.Explore(path, text => _status.Text = text);

    private static MoveRow Row(PlannedMove move, string? root = null) => new(
        root is null ? move.Source.Path : Path.GetRelativePath(root, move.Source.Path),
        root is null ? move.Destination : Path.GetRelativePath(root, move.Destination),
        move.Source.Path, move.Source.Bytes, move.IsActionable ? "待确认" : move.Status);

    private static TextBox Multiline(string tooltip)
    {
        var input = FileUi.Input("", tooltip);
        input.Height = 49;
        input.AcceptsReturn = true;
        input.TextWrapping = TextWrapping.NoWrap;
        input.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        return input;
    }
}
