using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DelkTools.Modules.Network;

public partial class NetworkPage : UserControl, IDisposable
{
    private readonly bool _administrator;
    private readonly DispatcherTimer _timer;
    private readonly TrafficEvents _trace = new();
    private readonly RateHistory _rates = new();
    private readonly Dictionary<Connection, EndpointRow> _history = new();
    private readonly Dictionary<string, ImageSource?> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _favorites;
    private readonly Task<IpLocationIndex> _locations;
    private readonly string _favoritesFile = Path.Combine(Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") ?? App.DataFolder, "network-favorites.json");
    private NetworkSample? _latest;
    private EndpointRow[] _rows = [];
    private DateTime _lastAlert;
    private bool _watchedPresent;
    private string _watchedIp = "";
    private string? _adapter;
    private int _mode;
    private bool _initialized;
    private bool _disposed;
    private bool _paused;
    private bool _traceOperation;
    private bool _reloadingAdapters;
    private int _generation;

    public NetworkPage(bool administrator)
    {
        _administrator = administrator;
        _favorites = ReadFavorites();
        _locations = Task.Run(() => IpLocationIndex.Read(Path.Combine(Path.GetDirectoryName(_favoritesFile)!, "ip-locations.tsv")));
        InitializeComponent();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += async (_, _) => await CaptureAsync();
        _initialized = true;
        Loaded += (_, _) => Render();
        Refresh();
        _timer.Start();
    }

    public event Action<DateTime>? Sampled;
    public event Action<string>? Alert;
    public bool IsBusy { get; private set; }
    public double AlertThreshold { get; set; }
    public string WatchedIp
    {
        get => _watchedIp;
        set
        {
            if (_watchedIp == value) return;
            _watchedIp = value;
            _watchedPresent = false;
        }
    }

    public int IntervalSeconds
    {
        get => (int)_timer.Interval.TotalSeconds;
        set => _timer.Interval = TimeSpan.FromSeconds(Math.Clamp(value, 1, 30));
    }

    public bool IsPaused
    {
        set
        {
            if (_paused == value) return;
            _paused = value;
            _generation++;
            _trace.Pause(value);
            _rates.Break();
            if (value) _timer.Stop();
            else { _timer.Start(); Refresh(); }
            Render();
        }
    }

    public async void Refresh() => await CaptureAsync();

    private async Task CaptureAsync()
    {
        if (_disposed || IsBusy || _paused) return;
        IsBusy = true;
        var generation = _generation;
        var previous = _latest;
        try
        {
            var sample = await Task.Run(() =>
            {
                Connection[] connections;
                string? endpointError = null;
                try { connections = NetworkReader.ReadConnections(); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
                {
                    connections = [];
                    endpointError = "读取连接表失败";
                }
                var adapters = NetworkReader.ReadAdapters();
                var now = DateTime.Now;
                var nowClock = Stopwatch.GetTimestamp();
                var pids = connections.Select(row => row.Pid).Distinct();
                var reuse = previous != null && (now - _identityRefresh).TotalSeconds < 6;
                var names = pids.Take(4096).ToDictionary(pid => pid, pid => reuse && previous!.Processes.TryGetValue(pid, out var cached)
                    ? cached : NetworkReader.ResolveProcess(pid));
                if (!reuse) _identityRefresh = now;
                return new NetworkSample(now, nowClock, adapters, connections, names, endpointError);
            });
            if (_disposed || generation != _generation) return;
            _latest = sample;
            if (_adapter != null && !sample.Adapters.Any(adapter => adapter.Id == _adapter))
            {
                _adapter = null;
                _rates.Clear();
            }
            _rates.Add(sample.Timestamp, sample.Clock, sample.Adapters, _adapter);
            foreach (var endpoint in sample.Connections.Take(8192))
            {
                var info = Identity(endpoint.Pid, sample);
                if (!_history.TryGetValue(endpoint, out var existing) || info.Name != existing.Process || info.Path != existing.Path)
                    _history[endpoint] = MakeRow(endpoint, sample);
                else existing.Seen = sample.Timestamp;
            }
            if (_history.Count > 8192)
                foreach (var oldest in _history.OrderBy(entry => entry.Value.Seen).Take(_history.Count - 8192).ToArray())
                    _history.Remove(oldest.Key);
            Sampled?.Invoke(sample.Timestamp);
            CheckWatchedIp(sample);
            CheckThreshold(sample);
            if (IsVisible) Render();
        }
        catch (Exception error) when (error is System.Net.NetworkInformation.NetworkInformationException or System.ComponentModel.Win32Exception or IOException)
        {
            AdapterState.Text = "采样失败";
            AdapterInfo.Text = "无法读到 Windows 网卡数据，请稍后重试。";
            _rates.Break();
        }
        finally { IsBusy = false; }
    }

    private DateTime _identityRefresh;

    private void CheckThreshold(NetworkSample sample)
    {
        var rate = _rates.Latest;
        if (rate.Time != sample.Timestamp || AlertThreshold <= 0 || (sample.Timestamp - _lastAlert).TotalSeconds < 60 ||
            rate.Received + rate.Sent < AlertThreshold * 1048576) return;
        _lastAlert = sample.Timestamp;
        Alert?.Invoke($"网卡总速率达到 {NetworkFormat.Quantity(rate.Received + rate.Sent, "B")}/s，超过设定阈值。");
    }

    private void CheckWatchedIp(NetworkSample sample)
    {
        if (_watchedIp.Length == 0 || sample.EndpointError != null) return;
        var present = sample.Connections.Any(row => row.Remote.Port > 0 && row.Remote.Address.ToString() == _watchedIp);
        if (present && !_watchedPresent) Alert?.Invoke($"已观测到与关注地址 {_watchedIp} 的连接。");
        _watchedPresent = present;
    }

    private void Render()
    {
        if (!_initialized || _disposed) return;
        var unit = (UnitSelect.SelectedItem as ComboBoxItem)?.Tag as string ?? "B";
        var seconds = int.TryParse((RangeSelect.SelectedItem as ComboBoxItem)?.Tag as string, out var period) ? period : 30;
        var sample = _latest;
        if (sample != null) UpdateAdapterList(sample.Adapters);
        var factor = unit == "bit" ? 8 : 1;
        var incoming = unit == "包" ? _rates.TotalReceivedPackets : _rates.TotalReceived * (double)factor;
        var outgoing = unit == "包" ? _rates.TotalSentPackets : _rates.TotalSent * (double)factor;
        var rate = _rates.Latest;
        Ring.SetData(incoming, outgoing, unit);
        InTotals.Text = NetworkFormat.Quantity(incoming, unit);
        OutTotals.Text = NetworkFormat.Quantity(outgoing, unit);
        InRate.Text = rate.Time == default ? "—" : NetworkFormat.Quantity(unit == "包" ? rate.ReceivedPackets : rate.Received * factor, unit) + "/s";
        OutRate.Text = rate.Time == default ? "—" : NetworkFormat.Quantity(unit == "包" ? rate.SentPackets : rate.Sent * factor, unit) + "/s";
        Chart.SetData(_rates.Snapshot(), seconds, unit);
        AdapterState.Text = _paused ? "已暂停" : sample == null ? "等待采样" : sample.Adapters.Length == 0 ? "无网卡" : "计数器在线";
        if (sample != null)
        {
            var adapter = sample.Adapters.FirstOrDefault(x => x.Id == _adapter);
            AdapterInfo.Text = adapter == null ? $"{sample.Adapters.Count(x => x.Up)} 个网卡在线 · Windows 网卡计数器" : adapter.Addresses;
            AdapterInfo.ToolTip = adapter == null ? "合计各在线接口的报文计数，虚拟网卡与物理网卡可能同时记录同一数据。" : $"{adapter.Description}\n{adapter.Addresses}";
            RenderGroups(sample);
        }
        TraceButton.Content = _trace.Running ? "停止 ETW" : "启用 ETW";
        TraceButton.IsEnabled = !_traceOperation;
        TraceButton.ToolTip = $"ETW：{_trace.State}。按主机、端口和进程记录传输大小，需要管理员权限。";
    }

    private void UpdateAdapterList(AdapterCounters[] adapters)
    {
        var choices = new[] { new AdapterChoice(null, "所有在线适配器") }.Concat(adapters.OrderByDescending(x => x.Up)
            .ThenBy(x => x.Name).Select(x => new AdapterChoice(x.Id, x.Name + (x.Up ? "" : "（未连接）")))).ToArray();
        if (AdapterSelect.ItemsSource is AdapterChoice[] existing && existing.SequenceEqual(choices)) return;
        _reloadingAdapters = true;
        AdapterSelect.ItemsSource = choices;
        AdapterSelect.SelectedItem = choices.FirstOrDefault(x => x.Id == _adapter) ?? choices[0];
        _reloadingAdapters = false;
    }

    private void RenderGroups(NetworkSample sample)
    {
        var filter = Filter.Text.Trim();
        var protocol = (ProtocolSelect.SelectedItem as ComboBoxItem)?.Content as string ?? "全部";
        var matching = sample.Connections.Where(connection => (protocol == "全部" || connection.Transport == protocol) &&
            (_adapter == null || BelongsToAdapter(connection, sample)) && Matches(connection, Identity(connection.Pid, sample), filter)).ToArray();
        var (traffic, skipped) = _trace.Snapshot();
        if (_mode != 0)
        {
            var source = _mode == 1 ? matching.Select(x => _history.GetValueOrDefault(x) ?? MakeRow(x, sample)) : _history
                .Where(x => (protocol == "全部" || x.Key.Transport == protocol) && (_adapter == null || BelongsToAdapter(x.Key, sample)) &&
                            Matches(x.Key, new ProcessIdentity(x.Value.Process, x.Value.Path), filter))
                .Select(x => x.Value).OrderByDescending(x => x.Seen);
            _rows = source.ToArray();
            // Keep the current view and its sort/scroll state when rows do not change.
            if (ConnectionsGrid.ItemsSource is not EndpointRow[] previous || !previous.SequenceEqual(_rows))
            {
                var sort = previousSort();
                var selected = ConnectionsGrid.SelectedItem;
                ConnectionsGrid.ItemsSource = _rows;
                var view = CollectionViewSource.GetDefaultView(_rows);
                using (view.DeferRefresh())
                    foreach (var entry in sort) view.SortDescriptions.Add(entry);
                if (selected is EndpointRow endpoint && _rows.Contains(endpoint)) ConnectionsGrid.SelectedItem = endpoint;
            }
            DetailTitle.Text = _mode == 1 ? "TCP / UDP 端点明细" : "本次连接观测历史";
            DetailStatus.Text = _mode == 1 && sample.EndpointError != null ? sample.EndpointError :
                _mode == 1 ? $"{_rows.Length:N0} 条 · UDP 只显示本地端点" : $"{_rows.Length:N0} 条 · 最多保留 8,192 条";
            return;
        }
        if (_trace.Running || traffic.Length > 0)
        {
            var measured = traffic.Where(x => (protocol == "全部" || x.Key.Service.StartsWith(protocol, StringComparison.Ordinal)) &&
                (Contains(x.Key.Host, filter) || Contains(x.Key.Service, filter) || Contains(x.Key.Identity.Name, filter) ||
                 Contains(x.Key.Identity.Path, filter) || Contains(x.Key.Pid.ToString(), filter))).ToArray();
            var status = $"ETW · 全系统观测 · {(_trace.Running ? "采集中" : "已停止")}" + (skipped > 0 ? $" · 容量限制 {skipped:N0} 条" : "");
            SetGroups(measured.Select(x => HostEntry(x.Key.Host, x.Value.Received, x.Value.Sent)),
                      measured.Select(x => new Entry("service|" + x.Key.Service, ServiceName(x.Key.Service), x.Key.Service, "", x.Value.Received, x.Value.Sent)),
                      measured.Select(x => ProgramEntry(x.Key.Identity, x.Value.Received, x.Value.Sent)), true, status);
        }
        else
        {
            var status = sample.EndpointError ?? $"IP Helper · {matching.Length:N0} 个端点 · ETW {_trace.State}";
            SetGroups(matching.Where(x => x.Remote.Port > 0).Select(x => HostEntry(x.Remote.Address.ToString(), 1, 0)),
                      matching.Select(x => new Entry("service|" + x.Service, ServiceName(x.Service), x.Service, "", 1, 0)),
                      matching.Select(x => ProgramEntry(Identity(x.Pid, sample), 1, 0)), false, status);
        }

        SortDescription[] previousSort() => ConnectionsGrid.ItemsSource == null ? [] :
            CollectionViewSource.GetDefaultView(ConnectionsGrid.ItemsSource).SortDescriptions.ToArray();
    }

    private bool BelongsToAdapter(Connection connection, NetworkSample sample)
    {
        // The IP Helper rows expose a local endpoint, not an adapter index.
        var address = connection.Local.Address.ToString();
        return sample.Adapters.Any(adapter => adapter.Id == _adapter && adapter.Addresses.Split("  ·  ").Contains(address));
    }

    private void SetGroups(IEnumerable<Entry> hosts, IEnumerable<Entry> services, IEnumerable<Entry> programs, bool measured, string status)
    {
        var quantity = measured ? "接收 + 发送" : "端点数";
        Hosts.SetRows(Collapse(hosts, measured), quantity, status);
        Services.SetRows(Collapse(services, measured), quantity, status);
        Programs.SetRows(Collapse(programs, measured), quantity, status);
    }

    private GroupRow[] Collapse(IEnumerable<Entry> entries, bool measured)
    {
        var joined = entries.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First() with { Incoming = group.Sum(x => x.Incoming), Outgoing = group.Sum(x => x.Outgoing) }).ToArray();
        var ceiling = joined.Select(x => x.Incoming + x.Outgoing).DefaultIfEmpty(1).Max();
        var accent = (Brush)FindResource("AccentBrush");
        var muted = (Brush)FindResource("MutedBrush");
        return joined.Select(x =>
        {
            var total = x.Incoming + x.Outgoing;
            var favorite = _favorites.Contains(x.Key);
            var amount = measured ? NetworkFormat.Quantity(total, "B") : total.ToString("N0");
            var tooltip = measured ? $"{x.Hint}\n接收 {NetworkFormat.Quantity(x.Incoming, "B")}  ·  发送 {NetworkFormat.Quantity(x.Outgoing, "B")}" : x.Hint;
            return new GroupRow(x.Key, x.Name, amount, tooltip, total, x.Incoming / (double)Math.Max(1, ceiling),
                x.Outgoing / (double)Math.Max(1, ceiling), measured, favorite, favorite ? accent : muted, ProgramIcon(x.Path));
        }).ToArray();
    }

    private ImageSource? ProgramIcon(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        if (_icons.TryGetValue(path, out var icon)) return icon;
        if (_icons.Count >= 256) return null;
        try
        {
            using var native = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (native != null)
            {
                icon = Imaging.CreateBitmapSourceFromHIcon(native.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromWidthAndHeight(18, 18));
                icon.Freeze();
            }
        }
        catch (Exception error) when (error is ArgumentException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
        _icons[path] = icon;
        return icon;
    }

    private static Entry ProgramEntry(ProcessIdentity info, long incoming, long outgoing) =>
        new("app|" + (info.Path.Length == 0 ? info.Name : info.Path), info.Name, info.Path.Length == 0 ? info.Name : info.Path, info.Path, incoming, outgoing);

    private Entry HostEntry(string host, long received, long sent)
    {
        var geo = _locations.IsCompletedSuccessfully && IPAddress.TryParse(host, out var address) ? _locations.Result.Find(address) : null;
        var display = geo == null ? host : $"{host} · {geo}";
        return new Entry("host|" + host, display, display, "", received, sent);
    }

    private static ProcessIdentity Identity(int pid, NetworkSample sample) =>
        sample.Processes.GetValueOrDefault(pid) ?? new ProcessIdentity($"PID {pid}", "");

    private static EndpointRow MakeRow(Connection endpoint, NetworkSample sample)
    {
        var identity = Identity(endpoint.Pid, sample);
        return new EndpointRow(endpoint.Transport, endpoint.Local.ToString(), endpoint.Remote.Port == 0 ? "—" : endpoint.Remote.ToString(),
            endpoint.State, endpoint.Pid, identity.Name, identity.Path, sample.Timestamp);
    }

    private static bool Matches(Connection endpoint, ProcessIdentity identity, string query) => query.Length == 0 ||
        Contains(endpoint.Local.ToString(), query) || Contains(endpoint.Remote.ToString(), query) || Contains(endpoint.Service, query) ||
        Contains(identity.Name, query) || Contains(identity.Path, query) || Contains(endpoint.Pid.ToString(), query) || Contains(endpoint.State, query);

    private static bool Contains(string value, string query) => value.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string ServiceName(string group) => group switch
    {
        "TCP 443" => "HTTPS · TCP 443", "TCP 80" => "HTTP · TCP 80", "UDP 443" => "UDP 443",
        "UDP 53" => "DNS · UDP 53", "TCP 53" => "DNS · TCP 53", "UDP 5353" => "mDNS · UDP 5353",
        "TCP 22" => "SSH · TCP 22", "TCP 445" => "SMB · TCP 445", "UDP 123" => "NTP · UDP 123", _ => group
    };

    private void AdapterChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_initialized || _reloadingAdapters || AdapterSelect.SelectedItem is not AdapterChoice choice || choice.Id == _adapter) return;
        _adapter = choice.Id;
        _rates.Clear();
        Render();
        Refresh();
    }

    private void DisplayChanged(object sender, SelectionChangedEventArgs args) => Render();
    private void FilterChanged(object sender, TextChangedEventArgs args) => Render();
    private void ToggleDetails(object sender, RoutedEventArgs args) => SetMode(_mode == 1 ? 0 : 1);
    private void ToggleHistory(object sender, RoutedEventArgs args) => SetMode(_mode == 2 ? 0 : 2);

    private void SetMode(int mode)
    {
        _mode = mode;
        Details.Visibility = mode == 0 ? Visibility.Collapsed : Visibility.Visible;
        Groups.Visibility = mode == 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailsButton.Content = mode == 1 ? "返回分组" : "端点明细";
        HistoryButton.Content = mode == 2 ? "返回分组" : "历史";
        Render();
    }

    private async void ToggleTrace(object sender, RoutedEventArgs args)
    {
        if (_traceOperation) return;
        if (!_administrator && !_trace.Running)
        {
            MessageBox.Show(Window.GetWindow(this), "ETW 的主机、服务和进程流量统计需要以管理员身份启动 DelkTools。当前权限可查看网卡流量、TCP/UDP 端点和进程信息。",
                "启用 ETW", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _traceOperation = true;
        try
        {
            Render();
            if (_trace.Running) await Task.Run(_trace.Stop);
            else await Task.Run(_trace.Start);
            if (_trace.State == "启动失败") Alert?.Invoke("无法启动 ETW 会话。请检查权限和正在运行的系统跟踪。");
        }
        finally { _traceOperation = false; Render(); }
    }

    private void ClearClicked(object sender, RoutedEventArgs args)
    {
        if (MessageBox.Show(Window.GetWindow(this), "清空本次网卡流量、ETW 统计和连接历史？", "清空网络统计",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _generation++;
        _rates.Clear();
        _trace.Clear();
        _history.Clear();
        Render();
    }

    private async void ExportClicked(object sender, RoutedEventArgs args)
    {
        var dialog = new SaveFileDialog { Title = "导出网络数据", Filter = "CSV 文件|*.csv", DefaultExt = ".csv",
            FileName = $"DelkTools-网络-{DateTime.Now:yyyyMMdd-HHmmss}.csv" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var lines = new List<string>();
        if (_mode == 0)
        {
            lines.Add("采样时间,接收字节每秒,发送字节每秒,接收包每秒,发送包每秒");
            foreach (var rate in _rates.Snapshot())
                lines.Add(FormattableString.Invariant($"{rate.Time:O},{rate.Received:F2},{rate.Sent:F2},{rate.ReceivedPackets:F2},{rate.SentPackets:F2}"));
        }
        else
        {
            lines.Add("协议,本地端点,远程端点,状态,PID,进程,可执行文件,最近观测");
            lines.AddRange(_rows.Select(row => string.Join(',', Csv(row.Protocol), Csv(row.Local), Csv(row.Remote), Csv(row.Status),
                row.Pid.ToString(CultureInfo.InvariantCulture), Csv(row.Process), Csv(row.Path), row.Seen.ToString("O"))));
        }
        try { await File.WriteAllLinesAsync(dialog.FileName, lines, new UTF8Encoding(true)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(Window.GetWindow(this), "写入失败。请检查目标目录权限或文件是否被占用。", "导出网络数据", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string Csv(string value)
    {
        if (value.TrimStart() is { Length: > 0 } trimmed && "=+-@\t\r".Contains(trimmed[0])) value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    private void FavoriteClicked(object sender, RoutedEventArgs args)
    {
        if (sender is not GroupRow row) return;
        if (!_favorites.Remove(row.Key)) _favorites.Add(row.Key);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_favoritesFile)!);
            File.WriteAllText(_favoritesFile + ".tmp", JsonSerializer.Serialize(_favorites));
            File.Move(_favoritesFile + ".tmp", _favoritesFile, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Alert?.Invoke("无法保存网络收藏。"); }
        Render();
    }

    private HashSet<string> ReadFavorites()
    {
        try { return new HashSet<string>(JsonSerializer.Deserialize<string[]>(File.ReadAllText(_favoritesFile)) ?? [], StringComparer.OrdinalIgnoreCase); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _trace.Dispose();
    }

    private sealed record AdapterChoice(string? Id, string Label)
    {
        public override string ToString() => Label;
    }
    private sealed record Entry(string Key, string Name, string Hint, string Path, long Incoming, long Outgoing);
    public sealed class EndpointRow(string protocol, string local, string remote, string status, int pid, string process, string path, DateTime initialSeen)
        : INotifyPropertyChanged
    {
        private DateTime _seen = initialSeen;
        public string Protocol { get; } = protocol;
        public string Local { get; } = local;
        public string Remote { get; } = remote;
        public string Status { get; } = status;
        public int Pid { get; } = pid;
        public string Process { get; } = process;
        public string Path { get; } = path;
        public DateTime Seen
        {
            get => _seen;
            set
            {
                if (_seen == value) return;
                _seen = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Timestamp)));
            }
        }
        public string Timestamp => Seen.ToString("HH:mm:ss");
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
