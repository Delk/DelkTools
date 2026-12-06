using System.Net;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace DelkTools.Modules.Network;

internal readonly record struct TrafficKey(string Host, string Service, int Pid, ProcessIdentity Identity);
internal readonly record struct TrafficCount(long Received, long Sent)
{
    public long Total => Received + Sent;
}

internal sealed class TrafficEvents : IDisposable
{
    private const int MaximumKeys = 16384;
    private readonly object _gate = new();
    private readonly Dictionary<TrafficKey, TrafficCount> _counts = new();
    private readonly Dictionary<int, ProcessIdentity> _identities = new();
    private TraceEventSession? _session;
    private long _skipped;
    private DateTime _cutoffUtc;
    private volatile bool _paused;
    private bool _closed;
    private volatile string _state = "未启用";

    public string State => _state;
    public bool Running => State == "采集中";

    public void Start()
    {
        lock (_gate)
        {
            if (_closed || _session != null) return;
            _state = "启动中";
            try
            {
                var session = new TraceEventSession($"DelkTools-Net-{Environment.ProcessId}-{Guid.NewGuid():N}") { StopOnDispose = true };
                _session = session;
                _identities.Clear();
                _cutoffUtc = DateTime.UtcNow;
                session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process);
                var source = session.Source;
                source.Kernel.ProcessStart += e => ResetIdentity(session, e.ProcessID);
                source.Kernel.ProcessStop += e => ResetIdentity(session, e.ProcessID);
                source.Kernel.TcpIpSend += e => Add(session, e.TimeStamp, e.daddr, "TCP", e.sport, e.dport, e.ProcessID, e.size, false);
                // The TCP kernel receive schema still reports local source / remote destination.
                source.Kernel.TcpIpRecv += e => Add(session, e.TimeStamp, e.daddr, "TCP", e.sport, e.dport, e.ProcessID, e.size, true);
                source.Kernel.TcpIpSendIPV6 += e => Add(session, e.TimeStamp, e.daddr, "TCP", e.sport, e.dport, e.ProcessID, e.size, false);
                source.Kernel.TcpIpRecvIPV6 += e => Add(session, e.TimeStamp, e.daddr, "TCP", e.sport, e.dport, e.ProcessID, e.size, true);
                source.Kernel.UdpIpSend += e => Add(session, e.TimeStamp, e.daddr, "UDP", e.sport, e.dport, e.ProcessID, e.size, false);
                source.Kernel.UdpIpRecv += e => Add(session, e.TimeStamp, e.saddr, "UDP", e.dport, e.sport, e.ProcessID, e.size, true);
                source.Kernel.UdpIpSendIPV6 += e => Add(session, e.TimeStamp, e.daddr, "UDP", e.sport, e.dport, e.ProcessID, e.size, false);
                source.Kernel.UdpIpRecvIPV6 += e => Add(session, e.TimeStamp, e.saddr, "UDP", e.dport, e.sport, e.ProcessID, e.size, true);
                _state = "采集中";
                Task.Factory.StartNew(() =>
                {
                    try { source.Process(); }
                    catch (Exception) { /* The state below reports the interrupted tracing session. */ }
                    finally
                    {
                        bool interrupted;
                        lock (_gate)
                        {
                            interrupted = ReferenceEquals(_session, session);
                            if (interrupted) { _session = null; _state = "采集中断"; }
                        }
                        if (interrupted) CloseSession(session);
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch (Exception)
            {
                CloseSession(_session);
                _session = null;
                _state = "启动失败";
            }
        }
    }

    public void Pause(bool paused)
    {
        lock (_gate)
        {
            _paused = paused;
            _cutoffUtc = DateTime.UtcNow;
        }
    }

    private void ResetIdentity(TraceEventSession session, int pid)
    {
        lock (_gate) if (ReferenceEquals(_session, session)) _identities.Remove(pid);
    }

    private void Add(TraceEventSession session, DateTime timestamp, IPAddress address, string protocol,
                     int localPort, int remotePort, int pid, int bytes, bool inbound)
    {
        if (_paused || bytes <= 0) return;
        var service = protocol + " " + (localPort is > 0 and <= 1024 ? localPort : remotePort);
        lock (_gate)
        {
            if (_paused || !ReferenceEquals(_session, session) || timestamp.ToUniversalTime() < _cutoffUtc) return;
            if (!_identities.TryGetValue(pid, out var identity))
            {
                identity = NetworkReader.ResolveProcess(pid);
                if (_identities.Count < MaximumKeys) _identities[pid] = identity;
            }
            var key = new TrafficKey(address.ToString(), service, pid, identity);
            if (!_counts.TryGetValue(key, out var current) && _counts.Count >= MaximumKeys) { _skipped++; return; }
            _counts[key] = inbound ? current with { Received = current.Received + bytes } : current with { Sent = current.Sent + bytes };
        }
    }

    public (KeyValuePair<TrafficKey, TrafficCount>[] Entries, long Skipped) Snapshot()
    {
        lock (_gate) return (_counts.ToArray(), _skipped);
    }

    public void Clear()
    {
        lock (_gate) { _counts.Clear(); _skipped = 0; _cutoffUtc = DateTime.UtcNow; }
    }

    public void Stop()
    {
        TraceEventSession? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
            _state = "未启用";
            _identities.Clear();
        }
        CloseSession(session);
    }

    public void Dispose()
    {
        lock (_gate) _closed = true;
        Stop();
    }

    private static void CloseSession(TraceEventSession? session)
    {
        try { session?.Dispose(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { }
    }
}
