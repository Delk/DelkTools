using System.Runtime.InteropServices;

namespace DelkTools.Modules.SystemTools;

internal sealed class PerformanceCounters : IDisposable
{
    private const uint Format = 0x00000200 | 0x00008000;
    private const uint MoreData = 0x800007D2;
    private readonly IntPtr query;
    private readonly IntPtr processors;
    private readonly IntPtr gpuEngines;
    private readonly IntPtr gpuMemory;
    private readonly IntPtr diskRead;
    private readonly IntPtr diskWrite;
    private readonly IntPtr diskIdle;

    internal PerformanceCounters()
    {
        if (PdhOpenQuery(null, 0, out query) != 0)
            return;
        processors = Add(@"\Processor Information(*)\% Processor Time");
        gpuEngines = Add(@"\GPU Engine(*)\Utilization Percentage");
        gpuMemory = Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
        diskRead = Add(@"\PhysicalDisk(_Total)\Disk Read Bytes/sec");
        diskWrite = Add(@"\PhysicalDisk(_Total)\Disk Write Bytes/sec");
        diskIdle = Add(@"\PhysicalDisk(_Total)\% Idle Time");
    }

    private IntPtr Add(string path) => PdhAddEnglishCounter(query, path, 0, out var counter) == 0 ? counter : IntPtr.Zero;

    internal CounterSample Read()
    {
        if (query == IntPtr.Zero || PdhCollectQueryData(query) != 0)
            return new([]);

        var cpu = ReadArray(processors);
        var cores = cpu.Where(pair => !pair.Name.Contains("_Total", StringComparison.OrdinalIgnoreCase))
            .OrderBy(pair => ProcessorIndex(pair.Name, 0)).ThenBy(pair => ProcessorIndex(pair.Name, 1))
            .Select(pair => new CoreUsage(pair.Name, Math.Clamp(pair.Value, 0, 100))).ToArray();

        double? gpu = ReadArray(gpuEngines)
            .Select(pair => (Engine: pair.Name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase), Pair: pair))
            .Where(item => item.Engine >= 0)
            .GroupBy(item => item.Pair.Name[(item.Engine + 1)..], StringComparer.OrdinalIgnoreCase)
            .Select(group => (double?)Math.Clamp(group.Sum(item => item.Pair.Value), 0, 100)).Max();

        var gpuBytes = ReadArray(gpuMemory);
        var idle = ReadSingle(diskIdle);
        return new CounterSample(cores,
            cpu.Where(pair => pair.Name.Equals("_Total", StringComparison.OrdinalIgnoreCase))
                .Select(pair => (double?)Math.Clamp(pair.Value, 0, 100)).SingleOrDefault(),
            gpu,
            gpuBytes.Length == 0 ? null : gpuBytes.Sum(pair => pair.Value),
            ReadSingle(diskRead), ReadSingle(diskWrite), idle is null ? null : 100 - Math.Clamp(idle.Value, 0, 100));
    }

    private static int ProcessorIndex(string name, int index)
    {
        var parts = name.Split(',');
        return index < parts.Length && int.TryParse(parts[index], out var parsed) ? parsed : 0;
    }

    private static double? ReadSingle(IntPtr counter)
    {
        return counter != IntPtr.Zero && PdhGetFormattedCounterValue(counter, Format, IntPtr.Zero, out var value) == 0 &&
               value.Status <= 1 && double.IsFinite(value.Number) && value.Number >= 0
            ? value.Number : null;
    }

    private static (string Name, double Value)[] ReadArray(IntPtr counter)
    {
        if (counter == IntPtr.Zero)
            return [];
        uint bytes = 0;
        if (PdhGetFormattedCounterArray(counter, Format, ref bytes, out _, IntPtr.Zero) != MoreData || bytes == 0 || bytes > 16 * 1024 * 1024)
            return [];
        var buffer = Marshal.AllocHGlobal((int)bytes);
        try
        {
            if (PdhGetFormattedCounterArray(counter, Format, ref bytes, out var count, buffer) != 0)
                return [];
            var values = new List<(string, double)>((int)count);
            var step = Marshal.SizeOf<CounterItem>();
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<CounterItem>(IntPtr.Add(buffer, index * step));
                if (item.Value.Status <= 1 && double.IsFinite(item.Value.Number) && item.Value.Number >= 0 &&
                    Marshal.PtrToStringUni(item.Name) is { } name)
                    values.Add((name, item.Value.Number));
            }
            return values.ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        if (query != IntPtr.Zero)
            PdhCloseQuery(query);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Number; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterItem { public IntPtr Name; public CounterValue Value; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? source, nuint userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string path, nuint userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bytes, out uint count, IntPtr buffer);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}

internal sealed record CoreUsage(string Instance, double Percent);

internal sealed record CounterSample(IReadOnlyList<CoreUsage> Cores, double? Cpu = null, double? Gpu = null, double? GpuBytes = null,
    double? DiskRead = null, double? DiskWrite = null, double? DiskActive = null);
