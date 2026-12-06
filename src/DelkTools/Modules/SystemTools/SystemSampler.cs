using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace DelkTools.Modules.SystemTools;

internal sealed class SystemSampler : IDisposable
{
    private readonly PerformanceCounters counters = new();
    private readonly HardwareSensors sensors = new();
    private readonly string cpuModel = HardwareSensors.CpuModel();
    private readonly int threads = checked((int)GetActiveProcessorCount(ushort.MaxValue));
    private readonly int cores = CountPhysicalCores();
    private Dictionary<int, (long Started, double Cpu)> oldProcesses = [];
    private Dictionary<string, (long Received, long Sent)> oldNetwork = [];
    private NetworkInterface[] adapters = [];
    private long adapterScan;
    private long oldTick;
    private CpuTimes[] previousCpuTimes = [];

    internal SystemSample Sample(bool includeProcessRanking)
    {
        var tick = Stopwatch.GetTimestamp();
        var elapsed = oldTick == 0 ? 0 : Stopwatch.GetElapsedTime(oldTick, tick).TotalSeconds;
        oldTick = tick;
        var memory = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
        GlobalMemoryStatusEx(ref memory);
        var powerRead = GetSystemPowerStatus(out var power);
        var metrics = counters.Read();
        var fallback = ReadCpuTimes();
        var rates = ReadNetwork(tick, elapsed);
        var top = includeProcessRanking ? ReadProcesses(elapsed) : [];
        if (!includeProcessRanking)
            oldProcesses.Clear();
        return new SystemSample(
            DateTimeOffset.Now, cpuModel, cores, threads, metrics.Cpu ?? fallback.Cpu,
            metrics.Cores.Count != 0 ? metrics.Cores : fallback.Cores, ReadProcessorFrequency(),
            sensors.GpuModels, metrics.Gpu, metrics.GpuBytes, memory.TotalPhysical, memory.AvailablePhysical,
            metrics.DiskRead, metrics.DiskWrite, metrics.DiskActive, rates.Receive, rates.Send, sensors.Read(),
            TimeSpan.FromMilliseconds(GetTickCount64()), PowerLabel(powerRead, power), top);
    }

    private (double? Cpu, IReadOnlyList<CoreUsage> Cores) ReadCpuTimes()
    {
        if (threads <= 0)
            return (null, []);
        var step = Marshal.SizeOf<CpuTimes>();
        var bytes = threads * step;
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            if (NtQuerySystemInformation(8, buffer, bytes, out var returned) != 0 || returned < step || returned > bytes)
                return (null, []);
            var current = new CpuTimes[returned / step];
            for (var index = 0; index < current.Length; index++)
                current[index] = Marshal.PtrToStructure<CpuTimes>(IntPtr.Add(buffer, index * step));
            var previous = previousCpuTimes;
            previousCpuTimes = current;
            if (previous.Length != current.Length)
                return (null, []);
            var usage = new List<CoreUsage>(current.Length);
            long combined = 0;
            long combinedIdle = 0;
            for (var index = 0; index < current.Length; index++)
            {
                var total = current[index].Kernel - previous[index].Kernel + current[index].User - previous[index].User;
                var idle = current[index].Idle - previous[index].Idle;
                if (total <= 0 || idle < 0)
                    continue;
                combined += total;
                combinedIdle += idle;
                usage.Add(new CoreUsage(index.ToString(), Math.Clamp(100.0 * (total - idle) / total, 0, 100)));
            }
            return (combined > 0 ? Math.Clamp(100.0 * (combined - combinedIdle) / combined, 0, 100) : null, usage);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private (double? Receive, double? Send) ReadNetwork(long tick, double elapsed)
    {
        if (adapterScan == 0 || Stopwatch.GetElapsedTime(adapterScan, tick).TotalSeconds >= 5)
        {
            try
            {
                adapters = NetworkInterface.GetAllNetworkInterfaces().Where(adapter =>
                    adapter.OperationalStatus == OperationalStatus.Up &&
                    adapter.NetworkInterfaceType is not NetworkInterfaceType.Loopback and not NetworkInterfaceType.Tunnel).ToArray();
            }
            catch (NetworkInformationException) { adapters = []; }
            adapterScan = tick;
        }

        var current = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        long received = 0, sent = 0;
        var read = false;
        foreach (var adapter in adapters)
        {
            try
            {
                var stats = adapter.GetIPStatistics();
                current[adapter.Id] = (stats.BytesReceived, stats.BytesSent);
                if (!oldNetwork.TryGetValue(adapter.Id, out var previous))
                    continue;
                received += Math.Max(0, stats.BytesReceived - previous.Received);
                sent += Math.Max(0, stats.BytesSent - previous.Sent);
                read = true;
            }
            catch (NetworkInformationException) { }
        }
        oldNetwork = current;
        if (elapsed <= 0)
            return (null, null);
        if (adapters.Length == 0)
            return (0, 0);
        return read ? (received / elapsed, sent / elapsed) : (null, null);
    }

    private ProcessUsage[] ReadProcesses(double elapsed)
    {
        var processes = new List<ProcessUsage>();
        var current = new Dictionary<int, (long, double)>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == 0)
                    continue;
                try
                {
                    var name = process.ProcessName;
                    ulong? memory = (ulong)Math.Max(0, process.WorkingSet64);
                    double? cpu = null;
                    try
                    {
                        var started = process.StartTime.Ticks;
                        var time = process.TotalProcessorTime.TotalSeconds;
                        current.Add(process.Id, (started, time));
                        if (elapsed > 0 && oldProcesses.TryGetValue(process.Id, out var previous) && previous.Started == started)
                            cpu = Math.Clamp(100 * (time - previous.Cpu) / (elapsed * Math.Max(1, threads)), 0, 100);
                    }
                    catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException) { }
                    processes.Add(new ProcessUsage(process.Id, name, cpu, memory));
                }
                catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or UnauthorizedAccessException) { }
            }
        }
        oldProcesses = current;
        return processes.ToArray();
    }

    private double? ReadProcessorFrequency()
    {
        if (threads <= 0)
            return null;
        var values = new ProcessorPower[threads];
        if (CallNtPowerInformation(11, IntPtr.Zero, 0, values, (uint)(values.Length * Marshal.SizeOf<ProcessorPower>())) != 0)
            return null;
        return values.Where(value => value.CurrentMhz > 0).Select(value => (double?)value.CurrentMhz).Average();
    }

    private static int CountPhysicalCores()
    {
        uint size = 0;
        GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref size);
        if (size == 0)
            return 0;
        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (!GetLogicalProcessorInformationEx(0, buffer, ref size))
                return 0;
            var count = 0;
            for (var offset = 0; offset + 8 <= size;)
            {
                var entrySize = Marshal.ReadInt32(buffer, offset + 4);
                if (entrySize < 8 || offset + entrySize > size)
                    break;
                count++;
                offset += entrySize;
            }
            return count;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static string PowerLabel(bool read, PowerStatus power)
    {
        if (!read)
            return "不可用";
        var source = power.Ac switch { 0 => "电池供电", 1 => "外接电源", _ => "电源状态未知" };
        if (power.BatteryFlag == 255)
            return source + " · 电池状态未知";
        if ((power.BatteryFlag & 128) != 0)
            return source + " · 无电池";
        var charge = (power.BatteryFlag & 8) != 0 ? " · 充电中" : "";
        var percentage = power.BatteryLifePercent == 255 ? "电量不可用" : $"电量 {power.BatteryLifePercent}%";
        return source + " · " + percentage + charge;
    }

    public void Dispose()
    {
        sensors.Dispose();
        counters.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuTimes
    {
        public long Idle, Kernel, User, Dpc, Interrupt;
        public uint Interrupts;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPower
    {
        public uint Number, MaxMhz, CurrentMhz, MhzLimit, MaxIdle, CurrentIdle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte Ac, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public uint BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    [DllImport("kernel32.dll")] private static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint size);
    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int type, IntPtr input, uint inputLength, [Out] ProcessorPower[] output, uint outputLength);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int type, IntPtr output, int length, out int returned);
}

internal sealed record ProcessUsage(int Id, string Name, double? Cpu, ulong? Memory);

internal sealed record SystemSample(DateTimeOffset At, string CpuModel, int PhysicalCores, int LogicalProcessors,
    double? CpuPercent, IReadOnlyList<CoreUsage> Cores, double? FrequencyMhz, IReadOnlyList<string> GpuModels,
    double? GpuPercent, double? GpuMemoryUsed, ulong MemoryTotal, ulong MemoryAvailable, double? DiskRead, double? DiskWrite,
    double? DiskActive, double? NetworkReceive, double? NetworkSend, Temperatures Temperatures, TimeSpan Uptime, string Power,
    IReadOnlyList<ProcessUsage> Processes)
{
    internal double? MemoryPercent => MemoryTotal > 0 ? 100.0 * (MemoryTotal - Math.Min(MemoryTotal, MemoryAvailable)) / MemoryTotal : null;
}
