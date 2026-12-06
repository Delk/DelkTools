using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DelkTools.Modules.SystemTools;

internal sealed class HardwareSensors : IDisposable
{
    private readonly NvidiaSensors nvidia = new();
    private DateTimeOffset nextReading;
    private string[] gpuNames = [];
    private int[] physicalDisks = [];
    private bool discovered;
    private Temperatures values = new(null, null, null);

    internal IReadOnlyList<string> GpuModels
    {
        get
        {
            Discover();
            return gpuNames;
        }
    }

    internal Temperatures Read()
    {
        Discover();
        var now = DateTimeOffset.UtcNow;
        if (now < nextReading)
            return values;
        nextReading = now.AddSeconds(10);
        double? cpu = null;
        double? gpu = nvidia.Temperature();
        double? disk = physicalDisks.Select(ReadDiskTemperature).Max();

        // These optional providers identify sensors by hardware. ACPI thermal zones do not identify CPU packages.
        foreach (var provider in new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" })
        {
            Query(provider, "SELECT Identifier, Value FROM Sensor WHERE SensorType='Temperature'", row =>
            {
                string name = Convert.ToString(Property(row, "Identifier")) ?? "";
                var raw = Property(row, "Value");
                if (raw is null)
                    return;
                double value = Convert.ToDouble(raw);
                if (!double.IsFinite(value) || value is < -30 or > 150)
                    return;
                if (name.StartsWith("/intelcpu/", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("/amdcpu/", StringComparison.OrdinalIgnoreCase))
                    cpu = Math.Max(cpu ?? value, value);
                else if (name.StartsWith("/gpu", StringComparison.OrdinalIgnoreCase))
                    gpu = Math.Max(gpu ?? value, value);
                else if (name.StartsWith("/hdd/", StringComparison.OrdinalIgnoreCase) ||
                         name.StartsWith("/storage/", StringComparison.OrdinalIgnoreCase))
                    disk = Math.Max(disk ?? value, value);
            });
        }
        values = new Temperatures(cpu, gpu, disk);
        return values;
    }

    private void Discover()
    {
        if (discovered)
            return;
        discovered = true;
        gpuNames = DiscoverGpuModels();
        physicalDisks = DiscoverPhysicalDisks();
    }

    private static string[] DiscoverGpuModels()
    {
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        if (CreateDXGIFactory1(in iid, out var factory) < 0)
            return [];
        try
        {
            var models = new List<string>();
            // IDXGIFactory1::EnumAdapters1 and IDXGIAdapter1::GetDesc1 follow their inherited COM slots.
            var enumerate = Method<DxgiEnumAdapters>(factory, 12);
            for (uint index = 0; enumerate(factory, index, out var adapter) == 0; index++)
            {
                try
                {
                    if (Method<DxgiGetAdapterDescription>(adapter, 10)(adapter, out var description) == 0 &&
                        (description.Flags & 2) == 0 && !string.IsNullOrWhiteSpace(description.Name))
                        models.Add(description.Name.Trim());
                }
                finally { Marshal.Release(adapter); }
            }
            return models.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally { Marshal.Release(factory); }
    }

    private static T Method<T>(IntPtr pointer, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer), slot * IntPtr.Size));

    private static int[] DiscoverPhysicalDisks()
    {
        var names = new char[32768];
        var length = (int)QueryDosDevice(null, names, (uint)names.Length);
        if (length == 0)
            return [];
        var disks = new List<int>();
        const string prefix = "PhysicalDrive";
        foreach (var name in new string(names, 0, length).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(prefix.Length), out var index))
                disks.Add(index);
        }
        return disks.ToArray();
    }

    internal static string CpuModel()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "不可用";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return "不可用";
        }
    }

    private static double? ReadDiskTemperature(int number)
    {
        using var handle = CreateFile($@"\\.\PhysicalDrive{number}", 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return null;
        foreach (var property in new[] { 52, 51 }) // Device, then adapter temperature.
        {
            var query = new byte[12];
            query[0] = (byte)property;
            var output = new byte[1024];
            if (!DeviceIoControl(handle, 0x002D1400, query, query.Length, output, output.Length, out var written, IntPtr.Zero) ||
                written < 32)
                continue;
            var count = BitConverter.ToUInt16(output, 12);
            for (var index = 0; index < count; index++)
            {
                var entry = 24 + 16 * index;
                if (entry + 4 > written)
                    break;
                var temperature = BitConverter.ToInt16(output, entry + 2);
                if (BitConverter.ToUInt16(output, entry) == 0 && temperature is >= -30 and <= 150)
                    return temperature;
            }
        }
        return null;
    }

    private static object? Property(object row, string name)
    {
        object? properties = null;
        object? property = null;
        try
        {
            properties = WmiMember(row, "Properties_", BindingFlags.GetProperty);
            if (properties is null)
                return null;
            property = WmiMember(properties, "Item", BindingFlags.InvokeMethod, name, 0);
            return property is null ? null : WmiMember(property, "Value", BindingFlags.GetProperty);
        }
        finally
        {
            Release(property);
            Release(properties);
        }
    }

    private static object? WmiMember(object target, string name, BindingFlags access, params object[] parameters) =>
        target.GetType().InvokeMember(name, access, null, target, parameters);

    private static void Query(string nameSpace, string query, Action<object> process)
    {
        object? locator = null;
        object? services = null;
        object? results = null;
        try
        {
            var type = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (type is null || Activator.CreateInstance(type) is not { } instance)
                return;
            locator = instance;
            services = WmiMember(locator, "ConnectServer", BindingFlags.InvokeMethod, ".", nameSpace, "", "", "", "", 0, Type.Missing);
            if (services is null)
                return;
            results = WmiMember(services, "ExecQuery", BindingFlags.InvokeMethod, query, "WQL", 0x30, Type.Missing);
            if (results is not System.Collections.IEnumerable entries)
                return;
            foreach (object row in entries)
            {
                try { process(row); }
                finally { Release(row); }
            }
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or FormatException
            or UnauthorizedAccessException or InvalidCastException or Win32Exception or TargetInvocationException or MissingMemberException)
        {
            // Unsupported namespaces or properties are shown as unavailable in the UI.
        }
        finally
        {
            Release(results);
            Release(services);
            Release(locator);
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
            Marshal.ReleaseComObject(comObject);
    }

    public void Dispose() => nvidia.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string? device, [Out] char[] names, uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
        [Out] byte[] output, int outputSize, out int written, IntPtr overlapped);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid type, out IntPtr factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiEnumAdapters(IntPtr factory, uint index, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiGetAdapterDescription(IntPtr adapter, out DxgiDescription description);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DxgiDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Name;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    private sealed class NvidiaSensors : IDisposable
    {
        private IntPtr library;
        private bool attempted;
        private bool initialized;
        private NvCall? shutdown;
        private NvCount? count;
        private NvHandle? handle;
        private NvTemperature? temperature;

        internal double? Temperature()
        {
            if (!attempted)
                Initialize();
            if (!initialized || count!(out var devices) != 0)
                return null;
            double? maximum = null;
            for (uint index = 0; index < devices; index++)
            {
                if (handle!(index, out var device) != 0 || temperature!(device, 0, out var value) != 0 || value > 150)
                    continue;
                maximum = Math.Max(maximum ?? value, value);
            }
            return maximum;
        }

        private void Initialize()
        {
            attempted = true;
            var path = Path.Combine(Environment.SystemDirectory, "nvml.dll");
            if (!NativeLibrary.TryLoad(path, out library))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvml.dll");
                if (!NativeLibrary.TryLoad(path, out library))
                    return;
            }
            var init = Export<NvCall>("nvmlInit_v2");
            shutdown = Export<NvCall>("nvmlShutdown");
            count = Export<NvCount>("nvmlDeviceGetCount_v2");
            handle = Export<NvHandle>("nvmlDeviceGetHandleByIndex_v2");
            temperature = Export<NvTemperature>("nvmlDeviceGetTemperature");
            initialized = init is not null && shutdown is not null && count is not null && handle is not null &&
                temperature is not null && init() == 0;
        }

        private T? Export<T>(string name) where T : Delegate =>
            NativeLibrary.TryGetExport(library, name, out var pointer) ? Marshal.GetDelegateForFunctionPointer<T>(pointer) : null;

        public void Dispose()
        {
            if (initialized)
                shutdown!();
            if (library != IntPtr.Zero)
                NativeLibrary.Free(library);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvCall();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvCount(out uint devices);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvHandle(uint index, out IntPtr device);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int NvTemperature(IntPtr device, uint sensor, out uint temperature);
    }
}

internal sealed record Temperatures(double? Cpu, double? Gpu, double? Disk);
