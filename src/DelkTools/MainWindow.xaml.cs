using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DelkTools.Modules.Network;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DelkTools;

public partial class MainWindow : Window
{
    private static readonly string[] Names = ["系统监控", "磁盘分析", "网络监控", "文件整理", "剪贴板", "服务管理", "Codex 项目", "软件更新"];
    private static readonly string[] Slugs = ["system", "disk", "network", "organizer", "clipboard", "services", "projects", "updates"];
    private static readonly string[] Glyphs = ["\uE9D9", "\uEDA2", "\uE701", "\uE8B7", "\uE77F", "\uE7C4", "\uE943", "\uE895"];
    private readonly Func<UserControl>?[] _factories = new Func<UserControl>?[8];
    private readonly UserControl?[] _pages = new UserControl?[8];
    private readonly Button[] _tabs = new Button[8];
    private readonly Queue<string> _notifications = new();
    private readonly DashboardSettings _settings;
    private readonly NetworkPage _network;
    private readonly DispatcherTimer _clock;
    private readonly bool _administrator = DetectAdministrator();
    private Forms.NotifyIcon? _tray;
    private int _current = 2;
    private bool _paused;
    private bool _full;
    private WindowState _previousState;
    private DateTime? _lastSample;

    public MainWindow()
    {
        InitializeComponent();
        _settings = ReadSettings();
        _network = new NetworkPage(_administrator);
        _network.Sampled += time => _lastSample = time;
        _network.Alert += Notify;
        _network.IntervalSeconds = _settings.Interval;
        _network.AlertThreshold = _settings.Threshold;
        _network.WatchedIp = _settings.WatchAddress;
        _factories[2] = () => _network;
        RegisterTools();
        for (var index = 0; index < Names.Length; index++)
        {
            var captured = index;
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            var icon = new TextBlock { Text = Glyphs[index], FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Margin = new Thickness(0, 1, 8, 0),
                                       VerticalAlignment = VerticalAlignment.Center, FontSize = 14 };
            content.Children.Add(icon);
            content.Children.Add(new AccessText { Text = Names[index], VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold });
            var tab = new Button { Content = content, Margin = new Thickness(2, 3, 2, 0), Height = 39, Padding = new Thickness(6, 4, 6, 4),
                                   IsEnabled = _factories[index] != null };
            icon.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Foreground)) { Source = tab });
            tab.Click += (_, _) => Select(captured);
            System.Windows.Automation.AutomationProperties.SetName(tab, Names[index]);
            _tabs[index] = tab;
            Navigation.Children.Add(tab);
        }
        var height = SystemParameters.WorkArea.Height;
        var width = SystemParameters.WorkArea.Width;
        Height = Math.Max(MinHeight, Math.Min(Height, height - 32));
        Width = Math.Max(MinWidth, Math.Min(Width, width - 24));
        Select(2);
        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => UpdateStatus();
        _clock.Start();
        SourceInitialized += (_, _) =>
        {
            ApplyDarkTitleBar();
            if (!App.VerificationMode) { CreateTray(); AttachTools(); }
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized && _settings.ToTray && _tray != null)
            {
                Hide();
                UpdateCollection();
            }
        };
        IsVisibleChanged += (_, _) => UpdateCollection();
        Closed += (_, _) => { _clock.Stop(); _network.Dispose(); ReleaseTray(); ReleaseTools(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F11 || (e.Key == Key.Escape && _full)) { ToggleFullscreen(); e.Handled = true; }
            else if (e.Key == Key.F5) { Refresh(); e.Handled = true; }
        };
        UpdateStatus();
        if (App.VerificationMode) Loaded += VerifyRun;
        else if (App.Arguments.Contains("--tray") || App.Arguments.Contains("--service-autostart")) Loaded += (_, _) => Hide();
    }

    partial void RegisterTools();
    partial void AttachTools();
    partial void ReleaseTools();
    partial void SyncSystem();

    private void Select(int index)
    {
        if (_factories[index] == null) return;
        try
        {
            var page = _pages[index] ??= _factories[index]!();
            _current = index;
            Workspace.Content = page;
            for (var i = 0; i < _tabs.Length; i++)
            {
                _tabs[i].Foreground = Brush(i == index ? "AccentTextBrush" : "MutedBrush");
                _tabs[i].Background = Brush(i == index ? "RaisedBrush" : "PanelBrush");
                _tabs[i].BorderBrush = Brush(i == index ? "AccentBrush" : "BorderBrush");
                _tabs[i].BorderThickness = new Thickness(1, 1, 1, i == index ? 2 : 1);
            }
            UpdateCollection();
            UpdateStatus();
        }
        catch (Exception error)
        {
            if (App.VerificationMode) throw;
            Notify($"无法打开{Names[index]}（{error.GetType().Name}）");
            MessageBox.Show(this, _notifications.Last(), "模块加载失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private Brush Brush(string key) => (Brush)FindResource(key);

    private void UpdateCollection()
    {
        _network.IsPaused = _paused;
        SyncSystem();
    }

    private void UpdateStatus()
    {
        var last = _lastSample?.ToString("HH:mm:ss") ?? "—";
        var state = _paused ? "已暂停" : _lastSample.HasValue ? "采集中" : "等待采样";
        StatusLine.Text = $"v{App.Version}   │   {Names[_current]}   │   {(_administrator ? "管理员" : "普通权限")}   │   {state}   │   后台任务 {BackgroundJobs + (_network.IsBusy ? 1 : 0)}   │   最近采样 {last}";
    }

    private void Home_Click(object sender, RoutedEventArgs e) => Select(2);
    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        PauseButton.Content = _paused ? "恢复采集" : "暂停采集";
        UpdateCollection();
        UpdateStatus();
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();
    private void Refresh()
    {
        if (Workspace.Content is Modules.SystemTools.SystemPage system) system.Refresh();
        else _network.Refresh();
        UpdateStatus();
    }
    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (!_full)
        {
            _previousState = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = _previousState;
            ApplyDarkTitleBar();
        }
        _full = !_full;
        FullButton.Content = _full ? "退出全屏" : "全屏";
    }

    private void CreateTray()
    {
        using var resource = Application.GetResourceStream(new Uri("Assets/DelkTools.ico", UriKind.Relative)).Stream;
        using var icon = new System.Drawing.Icon(resource);
        _trayIcon = (System.Drawing.Icon)icon.Clone();
        _tray = new Forms.NotifyIcon { Text = "DelkTools", Icon = _trayIcon, Visible = true };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("显示主窗口", null, (_, _) => ShowPage(_current));
        menu.Items.Add("剪贴板", null, (_, _) => ShowPage(4));
        menu.Items.Add("退出 DelkTools", null, (_, _) => Close());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowPage(_current);
    }

    private System.Drawing.Icon? _trayIcon;

    private void ReleaseTray()
    {
        if (_tray == null) return;
        _tray.Visible = false;
        _tray.ContextMenuStrip?.Dispose();
        _tray.Dispose();
        _trayIcon?.Dispose();
    }

    internal void ShowPage(int index)
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Select(index);
    }

    internal void RestoreWindow() => ShowPage(_current);

    private void Notify(string message)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(() => Notify(message)); return; }
        _notifications.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}");
        while (_notifications.Count > 80) _notifications.Dequeue();
        if (_tray != null) _tray.ShowBalloonTip(4000, "DelkTools", message, Forms.ToolTipIcon.Warning);
    }

    private void Notifications_Click(object sender, RoutedEventArgs e)
    {
        var list = new ListBox { ItemsSource = _notifications.Count == 0 ? ["暂无通知"] : _notifications.Reverse().ToArray() };
        OpenDialog("通知", list, 580, 330).ShowDialog();
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var layout = new StackPanel { Margin = new Thickness(18) };
        layout.Children.Add(new TextBlock { Text = "监控刷新间隔（秒）", Margin = new Thickness(0,0,0,6) });
        var interval = new ComboBox { ItemsSource = new[] { 1, 2, 3, 5, 10, 15, 30 }, SelectedItem = _settings.Interval };
        layout.Children.Add(interval);
        var tray = new CheckBox { Content = "最小化到系统托盘", IsChecked = _settings.ToTray, Margin = new Thickness(0,14,0,10) };
        layout.Children.Add(tray);
        var loginWasSet = StartupEnabled();
        var launch = new CheckBox { Content = "随 Windows 登录启动到托盘", IsChecked = loginWasSet, Margin = new Thickness(0,0,0,10) };
        layout.Children.Add(launch);
        var thresholdText = new TextBlock { Text = "网卡流量提醒阈值（MiB/s，0 关闭）", Margin = new Thickness(0,0,0,6) };
        var threshold = new TextBox { Text = _network.AlertThreshold.ToString("0.##") };
        layout.Children.Add(thresholdText);
        layout.Children.Add(threshold);
        layout.Children.Add(new TextBlock { Text = "关注 IP（发现 TCP 远程端点时提醒）", Margin = new Thickness(0,10,0,6) });
        var watch = new TextBox { Text = _network.WatchedIp, MaxLength = 64, ToolTip = "留空关闭" };
        layout.Children.Add(watch);
        var save = new Button { Content = "保存", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,14,0,0) };
        layout.Children.Add(save);
        var dialog = OpenDialog("DelkTools 设置", layout, 420, 367);
        save.Click += (_, _) =>
        {
            if (!double.TryParse(threshold.Text, out var value) || !double.IsFinite(value) || value < 0)
            {
                MessageBox.Show(dialog, "请输入大于或等于 0 的数字。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var watchText = watch.Text.Trim();
            var ip = "";
            if (watchText.Length != 0)
            {
                if (!System.Net.IPAddress.TryParse(watchText, out var address))
                {
                    MessageBox.Show(dialog, "请输入有效的 IPv4/IPv6 地址，或留空关闭提醒。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                ip = address.ToString();
            }
            var login = launch.IsChecked == true;
            if (login != loginWasSet)
            {
                var message = login ? "允许 Windows 登录后启动 DelkTools 并显示托盘图标？" : "移除 DelkTools 的 Windows 登录启动项？";
                if (MessageBox.Show(dialog, message, "确认登录启动设置", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
                try { SetStartup(login); }
                catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException)
                {
                    MessageBox.Show(dialog, "Windows 未能保存登录启动设置。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            _settings.Interval = interval.SelectedItem is int selected ? selected : 1;
            _settings.ToTray = tray.IsChecked == true;
            _settings.Threshold = value;
            _settings.WatchAddress = ip;
            _network.IntervalSeconds = _settings.Interval;
            _network.AlertThreshold = value;
            _network.WatchedIp = ip;
            SyncSystem();
            try
            {
                Directory.CreateDirectory(App.DataFolder);
                File.WriteAllText(SettingsFile + ".tmp", JsonSerializer.Serialize(_settings));
                File.Move(SettingsFile + ".tmp", SettingsFile, true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Notify("本次设置已生效，无法将设置保存到磁盘");
            }
            dialog.Close();
        };
        dialog.ShowDialog();
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var text = new TextBlock { Margin = new Thickness(20), TextWrapping = TextWrapping.Wrap, LineHeight = 23,
            Text = $"DelkTools {App.Version}\nWindows 系统监控与管理工具\n\nF5 刷新网络采样，F11 切换全屏。网络监控页可以查看端点明细、导出 CSV 和启用 ETW。\n\n配置目录\n{App.DataFolder}" };
        OpenDialog("帮助与关于", text, 550, 275).ShowDialog();
    }

    private Window OpenDialog(string title, object content, double width, double height) => new()
    {
        Title = title, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = width, Height = height,
        Background = Brush("BackgroundBrush"), Foreground = Brush("TextBrush"), FontFamily = FontFamily, FontSize = FontSize, Content = content
    };

    private static string SettingsFile => Path.Combine(App.DataFolder, "dashboard.json");
    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "DelkTools";

    private static bool StartupEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunPath);
            return key?.GetValue(RunName) is string;
        }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException) { return false; }
    }

    private static void SetStartup(bool enabled)
    {
        if (enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunPath);
            key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray", RegistryValueKind.String);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunPath, writable: true);
            key?.DeleteValue(RunName, throwOnMissingValue: false);
        }
    }
    private static DashboardSettings ReadSettings()
    {
        if (App.VerificationMode) return new();
        try { return JsonSerializer.Deserialize<DashboardSettings>(File.ReadAllText(SettingsFile)) ?? new(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }
    public sealed class DashboardSettings
    {
        public int Interval { get; set; } = 1;
        public bool ToTray { get; set; } = true;
        public double Threshold { get; set; }
        public string WatchAddress { get; set; } = "";
    }

    private static bool DetectAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private void ApplyDarkTitleBar()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var enabled = 1;
        DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int));
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    private async void VerifyRun(object sender, RoutedEventArgs e)
    {
        var captureAt = Array.IndexOf(App.Arguments, "--capture");
        var smokeAt = Array.IndexOf(App.Arguments, "--smoke");
        var at = captureAt >= 0 ? captureAt : smokeAt;
        var folder = Path.GetFullPath(App.Arguments.ElementAtOrDefault(at + 1) ?? AppContext.BaseDirectory);
        Directory.CreateDirectory(folder);
        var report = new List<string> { $"系统 {Environment.OSVersion.Version}  管理员 {_administrator}  DPI {VisualTreeHelper.GetDpi(this).PixelsPerInchX:F0}" };
        try
        {
            await Task.Delay(3200);
            var targetWidth = App.Arguments.Contains("--compact") ? MinWidth : Width;
            var targetHeight = App.Arguments.Contains("--compact") ? MinHeight : Height;
            Width = targetWidth;
            Height = targetHeight;
            for (var i = 0; i < Names.Length; i++)
            {
                if (_factories[i] == null) throw new InvalidOperationException($"模块未注册：{Names[i]}");
                Select(i);
                if (Workspace.Content is UserControl active) await PrepareVerificationPage(active);
                await Task.Delay(i == 0 ? 2000 : 430);
                UpdateLayout();
                if (Workspace.Content is not UserControl page || page.ActualWidth < 900 || page.ActualHeight < 465)
                    throw new InvalidOperationException($"布局异常：{Names[i]}");
                report.Add($"通过 {Names[i]} {page.ActualWidth:F0}×{page.ActualHeight:F0}");
                if (captureAt >= 0) CaptureSurface(Path.Combine(folder, $"{i + 1:D2}-{Slugs[i]}.png"));
            }
            if (!_lastSample.HasValue) throw new InvalidOperationException("没有收到真实网卡采样。");
            Select(2);
            Pause_Click(this, new RoutedEventArgs());
            var pausedTime = _lastSample;
            await Task.Delay(1550);
            if (pausedTime != _lastSample) throw new InvalidOperationException("暂停期间仍在采样。");
            Pause_Click(this, new RoutedEventArgs());
            await Task.Delay(1550);
            if (pausedTime == _lastSample) throw new InvalidOperationException("恢复后没有收到样本。");
            report.Add("通过 网络暂停、恢复");
            using var process = Process.GetCurrentProcess();
            var cpuStart = process.TotalProcessorTime;
            var watching = Stopwatch.StartNew();
            await Task.Delay(10000);
            process.Refresh();
            var cpu = (process.TotalProcessorTime - cpuStart).TotalMilliseconds / watching.Elapsed.TotalMilliseconds * 100 / Environment.ProcessorCount;
            report.Add($"网络页 10 秒观察 平均 CPU {cpu:F2}%  工作集 {process.WorkingSet64 / 1048576d:F1} MiB  专用内存 {process.PrivateMemorySize64 / 1048576d:F1} MiB");
            if (captureAt >= 0)
            {
                await Task.Delay(12000);
                UpdateLayout();
                CaptureSurface(Path.Combine(folder, "03-network.png"));
            }
            var soakArg = Array.IndexOf(App.Arguments, "--soak-seconds");
            if (soakArg >= 0 && int.TryParse(App.Arguments.ElementAtOrDefault(soakArg + 1), out var seconds) && seconds > 0)
            {
                var begin = process.PrivateMemorySize64;
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 7200)));
                process.Refresh();
                report.Add($"网络页额外观察 {seconds} 秒  专用内存 {begin / 1048576d:F1} → {process.PrivateMemorySize64 / 1048576d:F1} MiB");
            }
            File.WriteAllLines(Path.Combine(folder, "smoke.txt"), report);
            Application.Current.Shutdown(0);
        }
        catch (Exception error)
        {
            report.Add(error.ToString());
            File.WriteAllLines(Path.Combine(folder, "smoke.txt"), report);
            Application.Current.Shutdown(1);
        }
    }

    private void CaptureSurface(string path)
    {
        var dpi = VisualTreeHelper.GetDpi(AppSurface);
        var image = new RenderTargetBitmap((int)Math.Ceiling(AppSurface.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(AppSurface.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        image.Render(AppSurface);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
