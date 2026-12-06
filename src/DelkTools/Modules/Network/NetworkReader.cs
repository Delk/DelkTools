using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace DelkTools.Modules.Network;

internal sealed record AdapterCounters(string Id, string Name, string Description, string Addresses, bool Up,
                                       long Received, long Sent, long ReceivedPackets, long SentPackets);

internal sealed record Connection(string Transport, IPEndPoint Local, IPEndPoint Remote, int Pid, string State)
{
    internal string Service => Transport + " " + (Remote.Port == 0 || (Local.Port > 0 && Local.Port <= 1024) ? Local.Port : Remote.Port);
}

internal static class NetworkReader
{
    private const uint BufferTooSmall = 122;
    private static readonly string[] TcpStates =
    [
        "未知", "关闭", "监听", "握手发送", "握手接收", "已连接", "结束等待 1", "结束等待 2", "关闭等待", "关闭中", "最后确认", "超时等待", "已删除"
    ];

    public static AdapterCounters[] ReadAdapters() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Select(TryReadAdapter).OfType<AdapterCounters>().ToArray();

    private static AdapterCounters? TryReadAdapter(NetworkInterface adapter)
    {
        try
        {
            var stats = adapter.GetIPStatistics();
            var addresses = string.Join("  ·  ", adapter.GetIPProperties().UnicastAddresses.Select(x => x.Address.ToString()));
            return new AdapterCounters(adapter.Id, adapter.Name, adapter.Description, addresses, adapter.OperationalStatus == OperationalStatus.Up,
                stats.BytesReceived, stats.BytesSent, (long)stats.UnicastPacketsReceived + stats.NonUnicastPacketsReceived,
                (long)stats.UnicastPacketsSent + stats.NonUnicastPacketsSent);
        }
        catch (NetworkInformationException) { return null; }
    }

    public static Connection[] ReadConnections()
    {
        var connections = new List<Connection>();
        ReadTable(true, false, connections);
        ReadTable(true, true, connections);
        ReadTable(false, false, connections);
        ReadTable(false, true, connections);
        return connections.ToArray();
    }

    private static void ReadTable(bool tcp, bool ipv6, List<Connection> connections)
    {
        var family = ipv6 ? 23 : 2;
        var rowLength = tcp ? (ipv6 ? 56 : 24) : (ipv6 ? 28 : 12);
        var size = 0;
        _ = Query(tcp, family, IntPtr.Zero, ref size);
        for (var attempt = 0; attempt < 4 && size > 0 && size <= 32 * 1024 * 1024; attempt++)
        {
            var allocated = size;
            var buffer = Marshal.AllocHGlobal(allocated);
            try
            {
                var result = Query(tcp, family, buffer, ref size);
                if (result == BufferTooSmall) continue;
                if (result != 0) throw new Win32Exception((int)result);
                var count = Marshal.ReadInt32(buffer);
                if (count < 0 || count > (allocated - 4) / rowLength) throw new InvalidDataException("连接表长度异常。");
                var row = new byte[rowLength];
                for (var i = 0; i < count; i++)
                {
                    Marshal.Copy(buffer + 4 + i * rowLength, row, 0, rowLength);
                    connections.Add(Parse(row, tcp, ipv6));
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new InvalidOperationException("连接表在采样期间变化过快。");
    }

    private static Connection Parse(ReadOnlySpan<byte> row, bool tcp, bool ipv6)
    {
        var local = ReadEndpoint(row[(tcp && !ipv6 ? 4 : 0)..], ipv6);
        if (!tcp)
        {
            var any = ipv6 ? IPAddress.IPv6Any : IPAddress.Any;
            return new Connection("UDP", local, new IPEndPoint(any, 0), BinaryPrimitives.ReadInt32LittleEndian(row[^4..]), "本地端点");
        }
        var remote = ReadEndpoint(row[(ipv6 ? 24 : 12)..], ipv6);
        var state = BinaryPrimitives.ReadInt32LittleEndian(row[(ipv6 ? 48 : 0)..]);
        var pid = BinaryPrimitives.ReadInt32LittleEndian(row[^4..]);
        return new Connection("TCP", local, remote, pid, state > 0 && state < TcpStates.Length ? TcpStates[state] : "未知");
    }

    private static IPEndPoint ReadEndpoint(ReadOnlySpan<byte> row, bool ipv6)
    {
        var address = ipv6 ? new IPAddress(row[..16], BinaryPrimitives.ReadUInt32LittleEndian(row[16..])) : new IPAddress(row[..4]);
        return new IPEndPoint(address, BinaryPrimitives.ReadUInt16BigEndian(row[(ipv6 ? 20 : 4)..]));
    }

    private static uint Query(bool tcp, int family, IntPtr buffer, ref int size) =>
        tcp ? GetExtendedTcpTable(buffer, ref size, false, family, 5, 0) : GetExtendedUdpTable(buffer, ref size, false, family, 1, 0);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr buffer, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort, int family, int tableClass, uint reserved);
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedUdpTable(IntPtr buffer, ref int size, [MarshalAs(UnmanagedType.Bool)] bool sort, int family, int tableClass, uint reserved);

    internal static ProcessIdentity ResolveProcess(int pid)
    {
        if (pid == 0) return new ProcessIdentity("未归属进程", "");
        if (pid == 4) return new ProcessIdentity("System", "");
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            var path = "";
            try { path = process.MainModule?.FileName ?? ""; }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException) { }
            return new ProcessIdentity(name, path);
        }
        catch (Exception ex) when (ex is ArgumentException or Win32Exception or InvalidOperationException)
        {
            return new ProcessIdentity($"PID {pid}", "");
        }
    }
}

internal sealed record ProcessIdentity(string Name, string Path);
