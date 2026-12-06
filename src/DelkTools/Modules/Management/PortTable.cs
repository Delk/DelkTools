using System.Runtime.InteropServices;

namespace DelkTools.Modules.Management;

internal sealed record ListeningPort(int ProcessId, string Protocol, int Port);

internal static class PortTable
{
    internal static IReadOnlyList<ListeningPort> Read()
    {
        var result = new List<ListeningPort>();
        Append(result, tcp: true, ipv6: false);
        Append(result, tcp: true, ipv6: true);
        Append(result, tcp: false, ipv6: false);
        Append(result, tcp: false, ipv6: true);
        return result.Distinct().ToArray();
    }

    internal static IReadOnlyDictionary<int, int> ReadParents()
    {
        var result = new Dictionary<int, int>();
        IntPtr handle = CreateToolhelp32Snapshot(2, 0);
        if (handle == new IntPtr(-1)) return result;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            if (!Process32First(handle, ref entry)) return result;
            do { result[(int)entry.ProcessId] = (int)entry.ParentProcessId; }
            while (Process32Next(handle, ref entry));
        }
        finally { CloseHandle(handle); }
        return result;
    }

    internal static string Format(int pid, IReadOnlyList<ListeningPort> ports, IReadOnlyDictionary<int, int> parents)
    {
        if (pid == 0) return "—";
        var matched = ports.Where(row => BelongsTo(row.ProcessId, pid, parents))
            .Select(row => $"{row.Protocol} {row.Port}").Distinct().ToArray();
        return matched.Length == 0 ? "未检测到监听" : string.Join("，", matched);
    }

    private static bool BelongsTo(int child, int root, IReadOnlyDictionary<int, int> parents)
    {
        for (int depth = 0; depth < 64 && child > 0; depth++)
        {
            if (child == root) return true;
            if (!parents.TryGetValue(child, out int parent) || child == parent) return false;
            child = parent;
        }
        return false;
    }

    private static void Append(List<ListeningPort> result, bool tcp, bool ipv6)
    {
        int family = ipv6 ? 23 : 2;
        int size = 0;
        Query(IntPtr.Zero);
        for (int attempt = 0; attempt < 3 && size is > 4 and < 16 * 1024 * 1024; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                uint code = Query(buffer);
                if (code == 122) continue;
                if (code != 0) return;
                int stride = (tcp, ipv6) switch
                {
                    (true, false) => 24,
                    (true, true) => 56,
                    (false, false) => 12,
                    _ => 28
                };
                int portOffset = ipv6 ? 20 : tcp ? 8 : 4;
                int count = Math.Min(Marshal.ReadInt32(buffer), (size - 4) / stride);
                for (int index = 0; index < count; index++)
                {
                    int row = 4 + index * stride;
                    int networkPort = Marshal.ReadInt32(buffer, row + portOffset);
                    int port = ((networkPort & 0xff) << 8) | ((networkPort >> 8) & 0xff);
                    int processId = Marshal.ReadInt32(buffer, row + stride - 4);
                    if (port > 0 && processId > 0) result.Add(new(processId, tcp ? "TCP" : "UDP", port));
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        uint Query(IntPtr pointer) => tcp
            ? GetExtendedTcpTable(pointer, ref size, false, family, 3, 0)
            : GetExtendedUdpTable(pointer, ref size, false, family, 1, 0);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Executable;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int addressFamily, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(IntPtr table, ref int size, bool order, int addressFamily, int tableClass, uint reserved);
}
