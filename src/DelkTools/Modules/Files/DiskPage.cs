using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace DelkTools.Modules.Files;

public sealed class DiskPage : UserControl
{
    private const int VisibleLimit = 5000;
    private readonly ComboBox _drives = new() { Width = 206, Margin = new Thickness(0, 0, 6, 0), DisplayMemberPath = "Label" };
    private readonly TextBox _path = FileUi.Input("", "扫描路径");
    private readonly TextBox _search = FileUi.Input("", "搜索名称和完整路径", 195);
    private readonly ComboBox _sizeFilter = new() { Width = 116, SelectedIndex = 0, Margin = new Thickness(0, 0, 6, 0) };
    private readonly TabControl _tabs = new();
    private readonly DataGrid _folders = FileUi.Table(("文件夹", "Name", -1, null), ("大小", "Size", 112, "Bytes"), ("路径", "Path", -2, null));
    private readonly DataGrid _files = FileUi.Table(("文件名", "Name", -1, null), ("大小", "Size", 112, "Bytes"), ("路径", "Path", -2, null));
    private readonly DataGrid _types = FileUi.Table(("扩展名", "Name", -1, null), ("文件数", "Count", 102, "Count"), ("总大小", "Size", 120, "Bytes"));
    private readonly DataGrid _duplicates = FileUi.Table(("组", "Count", 55, "Count"), ("文件名", "Name", -1, null), ("大小", "Size", 100, "Bytes"), ("路径", "Path", -2, null));
    private readonly DataGrid _temporary = FileUi.Table(("文件名", "Name", -1, null), ("大小", "Size", 100, "Bytes"), ("路径", "Path", -2, null));
    private readonly DataGrid _issues = FileUi.IssueTable();
    private readonly TextBlock _capacity = FileUi.Text("容量 —", "MutedBrush");
    private readonly TextBlock _usage = FileUi.Text("已使用 —", "AccentBrush");
    private readonly TextBlock _free = FileUi.Text("剩余 —", "CyanBrush");
    private readonly TextBlock _status = FileUi.Text("选择分区或文件夹后开始扫描。", "MutedBrush");
    private readonly TextBlock _resultCount = FileUi.Text("", "MutedBrush");
    private readonly ProgressBar _progress = new() { Height = 3, Visibility = Visibility.Collapsed, IsIndeterminate = true };
    private readonly TreemapView _treemap = new();
    private readonly DispatcherTimer _filterDelay = new() { Interval = TimeSpan.FromMilliseconds(280) };
    private readonly Button _scan, _cancel, _findDuplicates, _recycle;
    private CancellationTokenSource? _operation, _filter;
    private Inventory? _inventory;
    private List<DiskRow> _typeRows = [];
    private List<DiskRow> _duplicateRows = [];
    private TabItem? _duplicateTab;
    private bool _driveDataLoaded;

    private sealed record Partition(string Root, string Label, long? Total, long? Free);
    private sealed record DiskRow(string Name, string Path, long Bytes, int Count = 0, IndexedFile? File = null)
    {
        public string Size => FileSafety.FormatBytes(Bytes);
    }

    public DiskPage()
    {
        _scan = FileUi.Button("扫描", async (_, _) => await ScanAsync());
        _cancel = FileUi.Button("取消任务", (_, _) => _operation?.Cancel());
        _cancel.IsEnabled = false;
        _findDuplicates = FileUi.Button("检测重复文件", async (_, _) => await DuplicateAsync());
        _findDuplicates.IsEnabled = false;
        _recycle = FileUi.Button("预览回收", async (_, _) => await RecycleAsync());
        _recycle.IsEnabled = false;
        Content = Layout();
        Loaded += async (_, _) =>
        {
            if (!_driveDataLoaded)
            {
                _driveDataLoaded = true;
                await RefreshDisksAsync();
            }
        };
        _drives.SelectionChanged += (_, _) =>
        {
            if (_drives.SelectedItem is not Partition drive)
                return;
            _path.Text = drive.Root;
            UpdateCapacity(drive);
        };
        _path.TextChanged += (_, _) =>
        {
            var selected = (_drives.ItemsSource as IEnumerable<Partition>)?.FirstOrDefault(drive =>
                _path.Text.Trim().StartsWith(drive.Root, StringComparison.OrdinalIgnoreCase));
            UpdateCapacity(selected);
        };
        _search.TextChanged += (_, _) => ScheduleFilter();
        _sizeFilter.SelectionChanged += (_, _) => ScheduleFilter();
        _tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source == _tabs)
            {
                ScheduleFilter();
                UpdateButtons();
            }
        };
        _filterDelay.Tick += async (_, _) =>
        {
            _filterDelay.Stop();
            await FilterAsync();
        };
        foreach (var table in new[] { _folders, _files, _duplicates, _temporary, _types })
        {
            table.SelectionChanged += (_, _) => UpdateButtons();
            table.MouseDoubleClick += (_, _) => ExploreSelection();
        }
        _issues.MouseDoubleClick += (_, _) => ExploreSelection();
        UpdateButtons();
    }

    internal bool IsBusy => _operation is not null;

    internal Task ScanFolderAsync(string path)
    {
        _path.Text = path;
        return ScanAsync();
    }

    private UIElement Layout()
    {
        var root = new DockPanel();
        var controls = new DockPanel();
        var pathRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 7) };
        pathRow.Children.Add(_drives);
        pathRow.Children.Add(FileUi.Button("刷新", async (_, _) => await RefreshDisksAsync()));
        pathRow.Children.Add(FileUi.Button("选择文件夹", (_, _) =>
        {
            if (FileUi.PickFolder(_path.Text) is { } choice)
                _path.Text = choice;
        }));
        pathRow.Children.Add(_scan);
        pathRow.Children.Add(_cancel);
        pathRow.Children.Add(_path);
        FileUi.AddTop(controls, pathRow);

        var stats = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
        stats.Children.Add(_capacity);
        stats.Children.Add(_usage);
        stats.Children.Add(_free);
        FileUi.AddTop(controls, stats);
        FileUi.AddTop(root, FileUi.Panel(controls, new Thickness(0, 0, 0, 8)));

        var search = new WrapPanel { Margin = new Thickness(0, 0, 0, 7) };
        search.Children.Add(FileUi.Text("搜索  "));
        search.Children.Add(_search);
        foreach (var label in new[] { "全部大小", "≥ 1 MiB", "≥ 100 MiB", "≥ 1 GiB" })
            _sizeFilter.Items.Add(label);
        _sizeFilter.SelectedIndex = 0;
        search.Children.Add(_sizeFilter);
        search.Children.Add(_findDuplicates);
        search.Children.Add(FileUi.Button("在资源管理器中打开", (_, _) => ExploreSelection()));
        search.Children.Add(_recycle);

        var section = new DockPanel();
        FileUi.AddTop(section, search);
        FileUi.AddTop(section, _resultCount);
        FileUi.AddTab(_tabs, "文件夹排行", _folders);
        FileUi.AddTab(_tabs, "大文件排行", _files);
        FileUi.AddTab(_tabs, "文件类型", _types);
        _duplicateTab = FileUi.AddTab(_tabs, "重复文件", _duplicates);
        FileUi.AddTab(_tabs, "临时与缓存", _temporary);
        FileUi.AddTab(_tabs, "扫描和操作记录", _issues);
        section.Children.Add(_tabs);

        var footer = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
        FileUi.AddBottom(footer, _progress);
        footer.Children.Add(_status);
        FileUi.AddBottom(root, footer);
        var body = new Grid();
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 115 });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 210 });
        body.Children.Add(FileUi.Panel(_treemap, new Thickness(0, 0, 0, 8)));
        var tablePanel = FileUi.Panel(section);
        Grid.SetRow(tablePanel, 1);
        body.Children.Add(tablePanel);
        root.Children.Add(body);
        return root;
    }

    private async Task RefreshDisksAsync()
    {
        var selected = (_drives.SelectedItem as Partition)?.Root;
        try
        {
            var drives = await Task.Run(() => DriveInfo.GetDrives().Select(drive =>
            {
                try
                {
                    if (drive.IsReady)
                        return new Partition(drive.Name,
                            $"{drive.Name}  {(drive.VolumeLabel.Length == 0 ? "本地卷" : drive.VolumeLabel)}",
                            drive.TotalSize, drive.TotalFreeSpace);
                }
                catch (Exception ex) when (FileSafety.IsFileError(ex)) { }
                return new Partition(drive.Name, $"{drive.Name}  未就绪", null, null);
            }).ToArray());

            var originalPath = _path.Text;
            _drives.ItemsSource = drives;
            _drives.SelectedItem = drives.FirstOrDefault(drive => drive.Root == selected)
                ?? drives.FirstOrDefault(drive => drive.Root.Equals(Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
                ?? drives.FirstOrDefault();
            if (originalPath.Length > 0)
                _path.Text = originalPath;
        }
        catch (Exception ex) when (FileSafety.IsFileError(ex))
        {
            _status.Text = FileUi.ErrorText(ex);
        }
    }

    private void UpdateCapacity(Partition? drive)
    {
        var total = drive?.Total;
        var free = drive?.Free;
        _capacity.Text = total is not null ? $"总容量  {FileSafety.FormatBytes(total.Value)}" : "总容量  —";
        _usage.Text = total is not null && free is not null ? $"已使用  {FileSafety.FormatBytes(total.Value - free.Value)}" : "已使用  —";
        _free.Text = free is not null ? $"剩余  {FileSafety.FormatBytes(free.Value)}" : "剩余  —";
    }

    private async Task ScanAsync()
    {
        var path = _path.Text.Trim();
        if (path.Length == 0 || _operation is not null)
            return;
        await ExecuteAsync("正在扫描文件系统…", async token =>
        {
            var progress = new Progress<ScanProgress>(value =>
                _status.Text = $"已读取 {value.Files:N0} 个文件 · {value.Folders:N0} 个文件夹 · 跳过 {value.IssueCount:N0} 项　{value.Path}");
            var (data, types) = await Task.Run(() =>
            {
                var inventory = FileInventory.Scan(path, true, progress, token);
                var rows = inventory.Files.GroupBy(file => file.Extension)
                    .Select(group => new DiskRow(group.Key.Length > 0 ? group.Key : "无扩展名", "", group.Sum(file => file.Bytes), group.Count()))
                    .ToList();
                return (inventory, rows);
            }, token);
            _inventory = data;
            _typeRows = types;
            _duplicateRows = [];
            _issues.ItemsSource = data.Issues;
            _treemap.Show(data.Root);
            _tabs.SelectedIndex = 0;
            _status.Text = $"已扫描 {data.Files.Count:N0} 个文件 · {data.Folders.Count:N0} 个文件夹 · {FileSafety.FormatBytes(data.Root.Bytes)} · 跳过 {data.IssueCount:N0} 项";
            await FilterAsync();
        });
    }

    private async Task DuplicateAsync()
    {
        if (_inventory is not { } snapshot || _operation is not null)
            return;
        await ExecuteAsync("正在按大小和 SHA-256 比对内容…", async token =>
        {
            var progress = new Progress<int>(count => _status.Text = $"正在计算 SHA-256 · 已比对 {count:N0} 个文件");
            var (result, rows) = await Task.Run(() =>
            {
                var found = FileInventory.FindDuplicates(snapshot.Files, token, progress);
                var grouped = found.Groups
                    .OrderByDescending(group => group[0].Bytes * (group.Count - 1))
                    .SelectMany((group, index) => group.Select(file => Row(file, index + 1))).ToList();
                return (found, grouped);
            }, token);
            _duplicateRows = rows;
            _issues.ItemsSource = snapshot.Issues.Concat(result.Issues).ToArray();
            _tabs.SelectedItem = _duplicateTab;
            _status.Text = $"找到 {result.Groups.Count:N0} 组重复文件 · {rows.Count:N0} 个文件 · 跳过 {result.IssueCount:N0} 项";
            await FilterAsync();
        });
    }

    private async Task RecycleAsync()
    {
        if (_operation is not null || CurrentTable()?.SelectedItems is not { } selected)
            return;
        var files = selected.OfType<DiskRow>().Where(row => row.File is not null).Select(row => row.File!).ToArray();
        if (files.Length == 0)
            return;

        var danger = files.Any(file => FileSafety.IsSystemLocation(file.Path));
        var dialog = FileUi.Dialog(this, "确认移至回收站", 860, 520);
        var panel = new DockPanel { Margin = new Thickness(12) };
        FileUi.AddTop(panel, FileUi.Heading($"{files.Length:N0} 个文件 · 预计可释放最多 {FileSafety.FormatBytes(files.Sum(file => file.Bytes))}"));
        FileUi.AddTop(panel, new TextBlock
        {
            Text = danger
                ? "清单包含系统目录。移动文件可能导致 Windows 或应用程序故障。确认前请逐项查看。"
                : "以下为本次操作的完整清单。回收站仍会占用磁盘空间，清空后才可能释放容量。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = (Brush)FindResource(danger ? "RedBrush" : "MutedBrush")
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 9, 0, 0) };
        var dismiss = FileUi.Button("取消", (_, _) => dialog.DialogResult = false);
        dismiss.IsCancel = true;
        buttons.Children.Add(dismiss);
        buttons.Children.Add(FileUi.Button("确认移至回收站", (_, _) => dialog.DialogResult = true));
        FileUi.AddBottom(panel, buttons);
        var table = FileUi.Table(("大小", "Size", 105, "Bytes"), ("完整路径", "Path", -1, null));
        table.ItemsSource = files.Select(file => Row(file)).ToArray();
        panel.Children.Add(FileUi.Panel(table));
        dialog.Content = panel;
        if (dialog.ShowDialog() != true)
            return;

        var window = Window.GetWindow(this);
        var owner = window is null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
        await ExecuteAsync("正在移至回收站…", async token =>
        {
            var result = await RecycleOperations.RecycleAsync(files, owner, token);
            var remaining = files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_inventory is { } data)
            {
                var removed = await Task.Run(() => data.Files.Where(file => remaining.Contains(file.Path) && !File.Exists(file.Path))
                    .Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase));
                if (removed.Count > 0)
                {
                    // A rescan recalculates folder sizes and duplicate groups after the filesystem changes.
                    _inventory = null;
                    _typeRows = [];
                    _duplicateRows = [];
                    _treemap.Show(null);
                    foreach (var grid in new[] { _files, _folders, _types, _duplicates, _temporary })
                        grid.ItemsSource = null;
                    _resultCount.Text = "";
                }
            }
            _issues.ItemsSource = result.Issues;
            _tabs.SelectedIndex = 5;
            _status.Text = $"已移至回收站 {result.Success:N0} 项 · 失败 {result.Failed:N0} 项{(token.IsCancellationRequested ? " · 已停止" : "")} · 重新扫描可更新统计";
        });
    }

    private async Task ExecuteAsync(string description, Func<CancellationToken, Task> execute)
    {
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        _status.Text = description;
        _progress.Visibility = Visibility.Visible;
        UpdateButtons();
        try
        {
            await execute(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "已取消。";
        }
        catch (Exception error) when (FileSafety.IsFileError(error) || error is System.Runtime.InteropServices.COMException)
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

    private void ScheduleFilter()
    {
        _filterDelay.Stop();
        _filterDelay.Start();
    }

    private async Task FilterAsync()
    {
        _filter?.Cancel();
        if (_inventory is not { } snapshot || CurrentTable() is not { } target || target == _issues)
        {
            _resultCount.Text = "";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _filter = cancellation;
        var token = cancellation.Token;
        var search = _search.Text.Trim();
        var threshold = _sizeFilter.SelectedIndex switch { 1 => 1L << 20, 2 => 100L << 20, 3 => 1L << 30, _ => 0 };
        var isDuplicate = target == _duplicates;
        var rows = ReferenceEquals(target, _folders)
            ? snapshot.Folders.Skip(1).Select(folder => new DiskRow(Path.GetFileName(folder.Path), folder.Path, folder.Bytes))
            : ReferenceEquals(target, _types) ? _typeRows
            : isDuplicate ? _duplicateRows
            : ReferenceEquals(target, _temporary) ? snapshot.Files.Where(FileInventory.IsTemporary).Select(file => Row(file))
            : snapshot.Files.Select(file => Row(file));
        try
        {
            var (displayed, count) = await Task.Run(() =>
            {
                var matches = rows.Where(row =>
                {
                    token.ThrowIfCancellationRequested();
                    return row.Bytes >= threshold && (search.Length == 0
                        || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || row.Path.Contains(search, StringComparison.OrdinalIgnoreCase));
                }).ToList();
                IEnumerable<DiskRow> ordered = isDuplicate ? matches : matches.OrderByDescending(row => row.Bytes);
                var shown = ordered.Take(VisibleLimit).ToArray();
                return (shown, matches.Count);
            }, token);
            if (!token.IsCancellationRequested && _inventory == snapshot && CurrentTable() == target)
            {
                target.ItemsSource = displayed;
                _resultCount.Text = count == 0 ? "没有匹配项。"
                    : count > VisibleLimit ? $"显示前 {VisibleLimit:N0} 项 · 共匹配 {count:N0} 项 · 可通过搜索缩小范围"
                    : $"匹配 {count:N0} 项";
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (_filter == cancellation)
                _filter = null;
        }
    }

    private void UpdateButtons()
    {
        var busy = _operation is not null;
        _scan.IsEnabled = !busy;
        _cancel.IsEnabled = busy;
        _findDuplicates.IsEnabled = !busy && _inventory?.Files.Count > 1;
        _recycle.IsEnabled = !busy && _inventory is not null
            && CurrentTable()?.SelectedItems.OfType<DiskRow>().Any(row => row.File is not null) == true;
    }

    private DataGrid? CurrentTable() => (_tabs.SelectedItem as TabItem)?.Content as DataGrid;

    private void ExploreSelection()
    {
        var path = CurrentTable()?.SelectedItem switch { DiskRow row => row.Path, ScanIssue issue => issue.Path, _ => "" };
        if (path.Length > 0)
            FileUi.Explore(path, text => _status.Text = text);
    }

    private static DiskRow Row(IndexedFile file, int group = 0) => new(file.Name, file.Path, file.Bytes, group, file);
}
