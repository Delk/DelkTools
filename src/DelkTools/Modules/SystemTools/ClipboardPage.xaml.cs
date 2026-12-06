using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DelkTools.Modules.SystemTools;

public partial class ClipboardPage : UserControl
{
    private const int ClipboardUpdatedMessage = 0x031D;
    private const int HotkeyMessage = 0x0312;
    private const int HotkeyId = 0x44C;
    private readonly string archivePath = Path.Combine(Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DelkTools"), "clipboard.bin");
    private readonly DispatcherTimer expiryTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private ClipboardArchive archive = new();
    private HwndSource? source;
    private FileStream? archiveLock;
    private Task? saving;
    private bool listener;
    private bool ready;
    private bool dirty;
    private bool closing;
    private bool captureRunning;
    private bool captureQueued;
    private uint processedSequence;
    private int recordingEpoch;
    private (uint Modifiers, uint Key)? registered;

    public event Action? ShowRequested;

    public ClipboardPage()
    {
        InitializeComponent();
        if (Environment.GetEnvironmentVariable("DELKTOOLS_TEST_DATA") is not null)
            Status.Text = "验证模式 · 剪贴板访问已隔离";
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
                RefreshHistory();
        };
        expiryTimer.Tick += (_, _) =>
        {
            if (archive.Trim(DateTimeOffset.UtcNow))
                HistoryChanged();
            else if (dirty && (saving?.IsCompleted ?? true))
                SaveSoon();
        };
        RefreshHistory();
    }

    public async void Attach(Window window)
    {
        if (source is not null || closing)
            return;
        source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        if (source is null)
            return;
        source.AddHook(WindowMessage);
        window.Closed += WindowClosed;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
            archiveLock = new FileStream(archivePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var loaded = await Task.Run(() => ClipboardDisk.Load(archivePath));
            if (closing)
                return;
            archive = loaded;
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            archiveLock?.Dispose();
            archiveLock = null;
            if (!closing)
                Status.Text = "无法打开本机加密历史，记录已停用";
            return;
        }
        ready = true;
        processedSequence = GetClipboardSequenceNumber();
        listener = AddClipboardFormatListener(source.Handle);
        var hotkeyReady = ChangeHotkey(archive.HotkeyModifiers, archive.HotkeyVirtualKey);
        Retention.Text = archive.RetentionDays.ToString();
        Shortcut.Text = FormatHotkey(archive.HotkeyModifiers, archive.HotkeyVirtualKey);
        Exclusions.Text = archive.Exclusions;
        PauseButton.Content = archive.Paused ? "继续记录" : "暂停记录";
        expiryTimer.Start();
        if (archive.Trim(DateTimeOffset.UtcNow))
            HistoryChanged();
        else
            RefreshHistory();
        Status.Text = !listener ? "剪贴板监听不可用" : !hotkeyReady ? "全局快捷键不可用，可在设置中更改" :
            archive.Paused ? "记录已暂停" : "正在记录 · 本机加密";
    }

    private void WindowClosed(object? sender, EventArgs e)
    {
        closing = true;
        expiryTimer.Stop();
        if (source is not null && !source.IsDisposed)
        {
            if (listener)
                RemoveClipboardFormatListener(source.Handle);
            if (registered.HasValue)
                UnregisterHotKey(source.Handle, HotkeyId);
            source.RemoveHook(WindowMessage);
        }
        try
        {
            try { saving?.GetAwaiter().GetResult(); }
            catch (Exception exception) when (IsStorageError(exception)) { dirty = true; }
            if (ready && dirty)
                ClipboardDisk.Store(archivePath, archive);
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            if (ready)
                MessageBox.Show("剪贴板历史无法写入本机磁盘。", "剪贴板", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            archiveLock?.Dispose();
        }
    }

    private IntPtr WindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == ClipboardUpdatedMessage && ready && !archive.Paused)
        {
            captureQueued = true;
            if (!captureRunning)
            {
                captureRunning = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(CaptureChanges));
            }
        }
        else if (message == HotkeyMessage && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            ShowRequested?.Invoke();
        }
        return IntPtr.Zero;
    }

    private async void CaptureChanges()
    {
        try
        {
            while (captureQueued && !closing && !archive.Paused)
            {
                captureQueued = false;
                var epoch = recordingEpoch;
                var sequence = GetClipboardSequenceNumber();
                if (sequence == processedSequence)
                    continue;
                var entry = await CaptureCurrent(sequence);
                processedSequence = sequence;
                if (GetClipboardSequenceNumber() != sequence)
                    captureQueued = true;
                if (entry is null || epoch != recordingEpoch || closing)
                    continue;
                var duplicate = archive.Entries.FirstOrDefault(item => item.Matches(entry));
                if (duplicate is null)
                    archive.Entries.Add(entry);
                else
                {
                    duplicate.CapturedAt = entry.CapturedAt;
                    duplicate.Source = entry.Source;
                }
                archive.Trim(DateTimeOffset.UtcNow);
                HistoryChanged();
            }
        }
        finally
        {
            captureRunning = false;
        }
    }

    private async Task<ClipboardEntry?> CaptureCurrent(uint sequence)
    {
        var owner = ProcessAt(GetClipboardOwner());
        var foreground = ProcessAt(GetForegroundWindow());
        var excluded = archive.Exclusions.Split([',', '，', ';', '；', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        if (ClipboardPrivacy.ShouldExclude(owner, excluded) || ClipboardPrivacy.ShouldExclude(foreground, excluded))
            return null;
        var application = owner.Length > 0 ? owner : foreground;
        for (var attempt = 0; attempt < 4 && !closing && !archive.Paused; attempt++)
        {
            if (GetClipboardSequenceNumber() != sequence)
                return null;
            try
            {
                if (IsClipboardFormatAvailable(RegisterClipboardFormat(ClipboardPayload.PrivateFormat)) ||
                    IsClipboardFormatAvailable(RegisterClipboardFormat("application/x-kde-passwordManagerHint")) ||
                    HistorySuppressed())
                    return null;
                var data = System.Windows.Clipboard.GetDataObject();
                return data is null ? null : await ClipboardPayload.Read(data, application, () => GetClipboardSequenceNumber() == sequence);
            }
            catch (ExternalException)
            {
                await Task.Delay(45 * (attempt + 1));
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                return null;
            }
        }
        return null;
    }

    private static BitmapImage LoadImage(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static string ProcessAt(IntPtr window)
    {
        if (window == IntPtr.Zero)
            return "";
        GetWindowThreadProcessId(window, out var pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "";
        }
    }

    private static bool HistorySuppressed()
    {
        var format = RegisterClipboardFormat("CanIncludeInClipboardHistory");
        if (format == 0 || !IsClipboardFormatAvailable(format))
            return false;
        if (!OpenClipboard(IntPtr.Zero))
            throw new ExternalException();
        try
        {
            var data = GetClipboardData(format);
            if (data == IntPtr.Zero || GlobalSize(data) < 4)
                return true;
            var pointer = GlobalLock(data);
            if (pointer == IntPtr.Zero)
                return true;
            try { return Marshal.ReadInt32(pointer) != 1; }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (History is not null)
            RefreshHistory();
    }

    private ClipboardEntry? Selected => (History.SelectedItem as ClipboardRow)?.Entry;

    private void RefreshHistory()
    {
        var selected = Selected?.Id;
        var filter = Filter.SelectedIndex;
        var query = Search.Text.Trim();
        var rows = archive.Entries.Where(entry => filter switch
            {
                1 => entry.Kind == ClipboardKind.Text,
                2 => entry.Kind == ClipboardKind.Image,
                3 => entry.Kind == ClipboardKind.Files,
                4 => entry.IsFavorite,
                5 => entry.IsPinned,
                _ => true
            })
            .Where(entry => query.Length == 0 || entry.Preview.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Source.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(entry => entry.IsPinned).ThenByDescending(entry => entry.CapturedAt)
            .Select(entry => new ClipboardRow(entry)).ToArray();
        History.ItemsSource = rows;
        History.SelectedItem = rows.FirstOrDefault(row => row.Entry.Id == selected);
        Empty.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = query.Length != 0 || filter > 0 ? "没有匹配的记录" : "暂无剪贴板记录";
    }

    private void HistorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PreviewText is null)
            return;
        var entry = Selected;
        CopyButton.IsEnabled = FavoriteButton.IsEnabled = PinButton.IsEnabled = DeleteButton.IsEnabled = entry is not null;
        FavoriteButton.Content = entry?.IsFavorite == true ? "取消收藏" : "收藏";
        PinButton.Content = entry?.IsPinned == true ? "取消置顶" : "置顶";
        PreviewImage.Source = null;
        PreviewImage.Visibility = Visibility.Collapsed;
        PreviewText.Text = entry switch
        {
            { Kind: ClipboardKind.Text } => (entry.Text ?? "").Length > 16000 ? entry.Text![..16000] + "\n…（预览已截断）" : entry.Text,
            { Kind: ClipboardKind.Files } => string.Join(Environment.NewLine, entry.Paths ?? []),
            { Kind: ClipboardKind.Image } => entry.Description,
            _ => "选择一条记录"
        };
        if (entry?.Png is not { } png)
            return;
        try
        {
            PreviewImage.Source = LoadImage(png);
            PreviewImage.Visibility = Visibility.Visible;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        {
            PreviewText.Text = "图片无法预览";
        }
    }

    private void HistoryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject clicked && ItemsControl.ContainerFromElement(History, clicked) is DataGridRow)
            CopySelected(sender, e);
    }

    private async void CopySelected(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry)
            return;
        try
        {
            var data = new DataObject();
            data.SetData(ClipboardPayload.PrivateFormat, new MemoryStream(new byte[4]), false);
            switch (entry.Kind)
            {
                case ClipboardKind.Text:
                    data.SetText(entry.Text ?? "");
                    break;
                case ClipboardKind.Image:
                    data.SetImage(LoadImage(entry.Png ?? []));
                    break;
                case ClipboardKind.Files:
                    var paths = new StringCollection();
                    paths.AddRange(entry.Paths ?? []);
                    data.SetFileDropList(paths);
                    break;
            }
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    System.Windows.Clipboard.SetDataObject(data, true);
                    Status.Text = "已重新复制到系统剪贴板";
                    break;
                }
                catch (ExternalException) when (attempt < 2)
                {
                    await Task.Delay(80);
                }
            }
        }
        catch (Exception exception) when (exception is ExternalException or IOException or ArgumentException or NotSupportedException)
        {
            Status.Text = "重新复制失败，请稍后重试";
        }
    }

    private void TogglePause(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        archive.Paused = !archive.Paused;
        recordingEpoch++;
        processedSequence = GetClipboardSequenceNumber();
        PauseButton.Content = archive.Paused ? "继续记录" : "暂停记录";
        Status.Text = archive.Paused ? "记录已暂停" : listener ? "正在记录 · 本机加密" : "剪贴板监听不可用";
        HistoryChanged();
    }

    private void ToggleFavorite(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry)
            return;
        entry.IsFavorite = !entry.IsFavorite;
        HistoryChanged();
    }

    private void TogglePin(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry)
            return;
        entry.IsPinned = !entry.IsPinned;
        HistoryChanged();
    }

    private void DeleteSelected(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } entry)
            return;
        archive.Entries.Remove(entry);
        HistoryChanged();
    }

    private void ClearHistory(object sender, RoutedEventArgs e)
    {
        if (archive.Entries.Count == 0 || MessageBox.Show("清空全部剪贴板历史，包括已收藏和已置顶的记录？", "清空剪贴板历史",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        recordingEpoch++;
        processedSequence = GetClipboardSequenceNumber();
        archive.Entries.Clear();
        HistoryChanged();
    }

    private void ApplySettings(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        if (!int.TryParse(Retention.Text, out var days) || days is < 1 or > 3650)
        {
            Status.Text = "保留天数必须为 1–3650 的整数";
            return;
        }
        if (!TryParseHotkey(Shortcut.Text, out var modifiers, out var key))
        {
            Status.Text = "快捷键格式无效。请使用 Ctrl、Alt、Shift 或 Win 加字母、数字或功能键";
            return;
        }
        if (!ChangeHotkey(modifiers, key))
        {
            Status.Text = "该快捷键已被占用或保留";
            return;
        }
        archive.HotkeyModifiers = modifiers;
        archive.HotkeyVirtualKey = key;
        archive.RetentionDays = days;
        archive.Exclusions = Exclusions.Text.Trim();
        recordingEpoch++;
        Shortcut.Text = FormatHotkey(modifiers, key);
        archive.Trim(DateTimeOffset.UtcNow);
        Status.Text = "记录设置已更新";
        HistoryChanged();
    }

    private bool ChangeHotkey(uint modifiers, uint key)
    {
        if (source is null)
            return false;
        if (registered == (modifiers, key))
            return true;
        var previous = registered;
        if (previous.HasValue)
            UnregisterHotKey(source.Handle, HotkeyId);
        registered = null;
        if (RegisterHotKey(source.Handle, HotkeyId, modifiers | 0x4000, key))
        {
            registered = (modifiers, key);
            return true;
        }
        if (previous is { } old && RegisterHotKey(source.Handle, HotkeyId, old.Modifiers | 0x4000, old.Key))
            registered = old;
        return false;
    }

    private static bool TryParseHotkey(string text, out uint modifiers, out uint key)
    {
        modifiers = 0;
        key = 0;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        foreach (var part in parts.SkipLast(1))
        {
            uint flag = part.ToUpperInvariant() switch
            {
                "ALT" => 1,
                "CTRL" or "CONTROL" => 2,
                "SHIFT" => 4,
                "WIN" or "WINDOWS" => 8,
                _ => 0
            };
            if (flag == 0 || (modifiers & flag) != 0)
                return false;
            modifiers |= flag;
        }
        var last = parts[^1].ToUpperInvariant();
        if (last.Length == 1 && (char.IsAsciiLetter(last[0]) || char.IsAsciiDigit(last[0])))
            key = last[0];
        else if (last.StartsWith('F') && int.TryParse(last.AsSpan(1), out var function) && function is >= 1 and <= 24)
            key = (uint)(0x70 + function - 1);
        return modifiers != 0 && key != 0;
    }

    private static string FormatHotkey(uint modifiers, uint key)
    {
        var parts = new List<string>();
        if ((modifiers & 2) != 0) parts.Add("Ctrl");
        if ((modifiers & 1) != 0) parts.Add("Alt");
        if ((modifiers & 4) != 0) parts.Add("Shift");
        if ((modifiers & 8) != 0) parts.Add("Win");
        parts.Add(key is >= 0x70 and <= 0x87 ? $"F{key - 0x70 + 1}" : ((char)key).ToString());
        return string.Join("+", parts);
    }

    private void HistoryChanged()
    {
        if (IsVisible)
            RefreshHistory();
        dirty = true;
        SaveSoon();
    }

    private async void SaveSoon()
    {
        if (saving is not null || !dirty || closing)
            return;
        while (dirty && !closing)
        {
            var snapshot = new ClipboardArchive
            {
                RetentionDays = archive.RetentionDays, Exclusions = archive.Exclusions, Paused = archive.Paused,
                HotkeyModifiers = archive.HotkeyModifiers, HotkeyVirtualKey = archive.HotkeyVirtualKey,
                Entries = archive.Entries.Select(entry => new ClipboardEntry
                {
                    Id = entry.Id, Kind = entry.Kind, CapturedAt = entry.CapturedAt, Text = entry.Text, Png = entry.Png,
                    Paths = entry.Paths, Source = entry.Source, IsFavorite = entry.IsFavorite, IsPinned = entry.IsPinned,
                    Description = entry.Description
                }).ToList()
            };
            dirty = false;
            saving = Task.Run(() => ClipboardDisk.Store(archivePath, snapshot));
            try { await saving; }
            catch (Exception exception) when (IsStorageError(exception))
            {
                dirty = true;
                Status.Text = "加密历史未保存，将稍后重试";
                break;
            }
            finally { saving = null; }
        }
    }

    private static bool IsStorageError(Exception exception) => exception is IOException or UnauthorizedAccessException
        or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or ArgumentException;

    private sealed record ClipboardRow(ClipboardEntry Entry)
    {
        public string Time => Entry.CapturedAt.ToLocalTime().ToString("MM-dd HH:mm:ss");
        public string Kind => Entry.KindLabel;
        public string Preview { get; } = Summarize(Entry.Preview);
        public string Source => Entry.Source.Length == 0 ? "来源未知" : Entry.Source;
        public string Marks => (Entry.IsPinned, Entry.IsFavorite) switch
        {
            (true, true) => "置顶 · 收藏",
            (true, false) => "置顶",
            (false, true) => "收藏",
            _ => ""
        };

        private static string Summarize(string value) => value.Length > 180 ? value[..180] + "…" : value;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RemoveClipboardFormatListener(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string format);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr window, int id);
}
