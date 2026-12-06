using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DelkTools.Modules.SystemTools;

public partial class SystemPage : UserControl
{
    private readonly DispatcherTimer timer = new(DispatcherPriority.Background);
    private readonly Queue<SystemSample> history = new(921);
    private SystemSampler? sampler;
    private SystemSample? latest;
    private Window? owner;
    private bool sampling;
    private bool closing;
    private bool paused;
    private bool resetSampler;
    private int interval = 1;
    private int captureGeneration;

    public SystemPage()
    {
        InitializeComponent();
        timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            if (owner is null && Window.GetWindow(this) is { } window)
            {
                owner = window;
                window.Closed += (_, _) => Stop();
                window.StateChanged += (_, _) => UpdateSchedule();
            }
            UpdateSchedule();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && latest is { } current)
                Render(current);
            UpdateSchedule();
        };
    }

    public bool IsPaused
    {
        get => paused;
        set
        {
            if (paused == value)
                return;
            paused = value;
            captureGeneration++;
            resetSampler = true;
            SampleStatus.Text = paused ? "采集已暂停" : "正在采集…";
            UpdateSchedule();
        }
    }

    public int IntervalSeconds
    {
        get => interval;
        set
        {
            interval = Math.Clamp(value, 1, 60);
            UpdateSchedule();
        }
    }

    private bool IsForeground => IsVisible && owner?.WindowState != WindowState.Minimized;

    private void UpdateSchedule()
    {
        if (owner is null || closing)
            return;
        if (paused)
        {
            timer.Stop();
            return;
        }
        timer.Interval = TimeSpan.FromSeconds(IsForeground ? interval : Math.Max(5, interval));
        timer.Start();
        if (IsForeground)
            Refresh();
    }

    public async void Refresh()
    {
        if (sampling || paused || closing || owner is null)
            return;
        sampling = true;
        var generation = captureGeneration;
        var detail = IsForeground;
        var reset = resetSampler;
        resetSampler = false;
        try
        {
            var sample = await Task.Run(() =>
            {
                if (reset)
                {
                    sampler?.Dispose();
                    sampler = null;
                }
                sampler ??= new SystemSampler();
                return sampler.Sample(detail);
            });
            if (closing || captureGeneration != generation)
                return;
            latest = sample;
            history.Enqueue(sample with { Processes = [], Cores = [], GpuModels = [] });
            while (history.Count > 921 || history.Count > 0 && sample.At - history.Peek().At > TimeSpan.FromMinutes(16))
                history.Dequeue();
            if (IsForeground)
                Render(sample);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            resetSampler = true;
            if (IsForeground && !paused)
                SampleStatus.Text = "系统读数暂不可用，将重试";
        }
        finally
        {
            sampling = false;
            if (closing)
                sampler?.Dispose();
        }
    }

    private void Stop()
    {
        closing = true;
        timer.Stop();
        if (!sampling)
            sampler?.Dispose();
    }

    private void Render(SystemSample current)
    {
        CpuRing.Update(current.CpuPercent);
        GpuRing.Update(current.GpuPercent);
        MemoryRing.Update(current.MemoryPercent);
        CpuModel.Text = "CPU · " + current.CpuModel;
        CpuModel.ToolTip = CpuModel.Text;
        var frequency = current.FrequencyMhz is { } mhz ? $"{mhz:N0} MHz" : "频率不可用";
        var cores = current.PhysicalCores == 0 ? "物理核心数不可用" : $"{current.PhysicalCores} 核";
        var threads = current.LogicalProcessors == 0 ? "逻辑处理器数不可用" : $"{current.LogicalProcessors} 线程";
        CpuDetail.Text = $"{cores} / {threads} · {frequency}";
        GpuModel.Text = current.GpuModels.Count == 0 ? "GPU · 不可用" : "GPU · " + string.Join("\n", current.GpuModels.Take(3));
        GpuModel.ToolTip = current.GpuModels.Count == 0 ? GpuModel.Text : string.Join("\n", current.GpuModels);
        GpuDetail.Text = current.GpuMemoryUsed is { } used ? $"专用显存已用 {SystemDisplay.Size(used)}" : "专用显存不可用";
        MemoryDetail.Text = current.MemoryTotal > 0
            ? $"内存 · 已用 {SystemDisplay.Size(current.MemoryTotal - Math.Min(current.MemoryTotal, current.MemoryAvailable))} / " +
                $"总量 {SystemDisplay.Size(current.MemoryTotal)}\n可用 {SystemDisplay.Size(current.MemoryAvailable)}"
            : "内存不可用";
        Uptime.Text = $"运行时间 · {current.Uptime.Days} 天 {current.Uptime:hh\\:mm\\:ss}";
        Power.Text = current.Power;
        DiskRate.Text = $"{SystemDisplay.Rate(current.DiskRead)} / {SystemDisplay.Rate(current.DiskWrite)}";
        NetworkRate.Text = $"{SystemDisplay.Rate(current.NetworkReceive)} / {SystemDisplay.Rate(current.NetworkSend)}";
        DiskActivity.Text = SystemDisplay.Percent(current.DiskActive);
        Temperature.Text = $"{SystemDisplay.Temperature(current.Temperatures.Cpu)} / {SystemDisplay.Temperature(current.Temperatures.Gpu)} / " +
            SystemDisplay.Temperature(current.Temperatures.Disk);
        CoreTable.ItemsSource = current.Cores.Select(core =>
            new CoreRow(core.Instance.Replace(',', ':'), core.Percent, SystemDisplay.Percent(core.Percent))).ToArray();
        if (current.Processes.Count > 0)
            RenderRanking(current);
        UpdateChart();
        SampleStatus.Text = paused ? "采集已暂停" : $"更新 {current.At:HH:mm:ss}";
    }

    private void RankingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (latest is { } current && ProcessTable is not null)
            RenderRanking(current);
    }

    private void RenderRanking(SystemSample current)
    {
        var sorted = Ranking.SelectedIndex == 1
            ? current.Processes.OrderByDescending(process => process.Memory).ThenByDescending(process => process.Cpu)
            : current.Processes.OrderByDescending(process => process.Cpu).ThenByDescending(process => process.Memory);
        var selected = (ProcessTable.SelectedItem as ProcessRow)?.Pid;
        var rows = sorted.Take(40).Select(process => new ProcessRow(process.Name, process.Id, process.Cpu, process.Memory)).ToArray();
        ProcessTable.ItemsSource = rows;
        if (selected.HasValue)
            ProcessTable.SelectedItem = rows.FirstOrDefault(row => row.Pid == selected.Value);
    }

    private void ChartSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PerformanceChart is not null)
            UpdateChart();
    }

    private void UpdateChart()
    {
        var seconds = Range.SelectedIndex switch { 0 => 30, 2 => 300, 3 => 900, _ => 60 };
        var metric = Metric.SelectedIndex;
        var (first, second) = metric switch
        {
            1 => ("GPU 峰值", "磁盘活动"),
            2 => ("磁盘读取", "磁盘写入"),
            3 => ("下载", "上传"),
            _ => ("CPU", "内存")
        };
        FirstLegend.Text = first;
        SecondLegend.Text = second;
        var points = history.Select(sample => metric switch
        {
            1 => new ChartSample(sample.At, sample.GpuPercent, sample.DiskActive),
            2 => new ChartSample(sample.At, sample.DiskRead, sample.DiskWrite),
            3 => new ChartSample(sample.At, sample.NetworkReceive, sample.NetworkSend),
            _ => new ChartSample(sample.At, sample.CpuPercent, sample.MemoryPercent)
        }).ToArray();
        PerformanceChart.Update(points, TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(Math.Max(5, interval) * 2.4), metric < 2, first, second);
    }

    private sealed record CoreRow(string Name, double Percent, string Label);

    private sealed record ProcessRow(string Name, int Pid, double? CpuValue, ulong? MemoryValue)
    {
        public string Cpu => SystemDisplay.Percent(CpuValue);
        public string Memory => MemoryValue is { } bytes ? SystemDisplay.Size(bytes) : "不可用";
    }
}
