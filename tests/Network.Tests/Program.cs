using DelkTools.Modules.Network;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;

using var tcp = new TcpListener(IPAddress.Loopback, 0);
tcp.Start();
var tcpPort = ((IPEndPoint)tcp.LocalEndpoint).Port;
using var client = new TcpClient();
await client.ConnectAsync(IPAddress.Loopback, tcpPort);
using var peer = await tcp.AcceptTcpClientAsync();
using var udp = new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
var udpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
var rows = NetworkReader.ReadConnections();
Check(rows.Any(row => row.Pid == Environment.ProcessId && row.Transport == "TCP" &&
                      row.Local.Port == tcpPort && row.Remote.Port > 0), "TCP IPv4 established");
Check(rows.Any(row => row.Pid == Environment.ProcessId && row.Transport == "TCP" &&
                      row.Local.Port == tcpPort && row.Remote.Port == 0), "TCP IPv4 listener");
Check(rows.Any(row => row.Pid == Environment.ProcessId && row.Transport == "UDP" &&
                      row.Local.Address.Equals(IPAddress.IPv6Loopback) && row.Local.Port == udpPort),
      "UDP IPv6 endpoint");
Check(NetworkReader.ReadAdapters().All(adapter => adapter.Received >= 0 && adapter.Sent >= 0),
      "Adapter counters");

var history = new RateHistory();
var now = DateTime.Now;
var clock = Stopwatch.GetTimestamp();
var adapter = new AdapterCounters("id", "name", "desc", "", true, 100, 150, 10, 20);
history.Add(now, clock, [adapter], null);
Check(history.Snapshot().Length == 0, "Initial counter baseline does not report a measured zero");
history.Add(now.AddSeconds(1), clock + Stopwatch.Frequency, [adapter with { Received = 180, Sent = 200 }], null);
Check(history.Latest.Received == 80 && history.Latest.Sent == 50, "Rates use measured deltas and elapsed time");
history.Break();
history.Add(now.AddSeconds(5), clock + Stopwatch.Frequency * 5, [adapter with { Received = 500, Sent = 400 }], null);
history.Add(now.AddSeconds(6), clock + Stopwatch.Frequency * 6, [adapter with { Received = 550, Sent = 450 }], null);
Check(history.TotalReceived == 130 && history.Snapshot()[0].Segment != history.Latest.Segment, "Pause gap excluded from totals and chart");

var locations = IpLocationIndex.Parse(["192.0.2.0/24\t文档网段\t\tA", "192.0.2.64/26\t文档网段\t子网\tB", "2001:db8::/32\tIPv6\t\tC", "bad"]);
Check(locations.Find(IPAddress.Parse("192.0.2.75")) == "文档网段 · 子网 · B", "IPv4 longest available prefix");
Check(locations.Find(IPAddress.Parse("2001:db8::99")) == "IPv6 · C", "IPv6 prefix");
Check(locations.Find(IPAddress.Parse("198.51.100.1")) == null, "Location remains unavailable without a match");

if (args.Contains("--live-etw"))
{
    using var traffic = new TrafficEvents();
    traffic.Start();
    Console.WriteLine($"ETW session state: {traffic.State}");
    if (traffic.Running)
    {
        var data = new byte[8192];
        for (var i = 0; i < 24; i++)
        {
            await client.GetStream().WriteAsync(data);
            await peer.GetStream().ReadExactlyAsync(data);
        }
        await Task.Delay(3200);
        var observed = traffic.Snapshot().Entries.Where(x => x.Key.Pid == Environment.ProcessId && x.Key.Host == "127.0.0.1").ToArray();
        Check(observed.Sum(x => x.Value.Received) > 0 && observed.Sum(x => x.Value.Sent) > 0, "ETW reports TCP receive and send");
        traffic.Pause(true);
        var baseline = traffic.Snapshot().Entries.Sum(x => x.Value.Total);
        await client.GetStream().WriteAsync(data);
        await peer.GetStream().ReadExactlyAsync(data);
        await Task.Delay(1200);
        Check(baseline == traffic.Snapshot().Entries.Sum(x => x.Value.Total), "ETW paused counters stay fixed");
    }
}

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {name}");
}
