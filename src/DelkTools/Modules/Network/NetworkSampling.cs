using System.Diagnostics;

namespace DelkTools.Modules.Network;

internal readonly record struct RateSample(DateTime Time, double Received, double Sent, double ReceivedPackets, double SentPackets, int Segment);
internal sealed record NetworkSample(DateTime Timestamp, long Clock, AdapterCounters[] Adapters, Connection[] Connections,
                                     Dictionary<int, ProcessIdentity> Processes, string? EndpointError);

internal sealed class RateHistory
{
    private readonly Queue<RateSample> _history = new();
    private readonly Dictionary<string, AdapterCounters> _previous = new(StringComparer.OrdinalIgnoreCase);
    private long _clock;
    private int _segment;
    public long TotalReceived { get; private set; }
    public long TotalSent { get; private set; }
    public long TotalReceivedPackets { get; private set; }
    public long TotalSentPackets { get; private set; }
    public RateSample Latest => _history.LastOrDefault();
    public RateSample[] Snapshot() => _history.ToArray();

    public void Add(DateTime timestamp, long now, AdapterCounters[] adapters, string? adapterId)
    {
        var elapsed = _clock == 0 ? 0 : Stopwatch.GetElapsedTime(_clock, now).TotalSeconds;
        long inbound = 0, outbound = 0, inboundPackets = 0, outboundPackets = 0;
        foreach (var adapter in adapters.Where(a => adapterId == null ? a.Up : a.Id == adapterId))
        {
            if (!_previous.TryGetValue(adapter.Id, out var old) || (adapterId == null && !old.Up)) continue;
            inbound += Math.Max(0, adapter.Received - old.Received);
            outbound += Math.Max(0, adapter.Sent - old.Sent);
            inboundPackets += Math.Max(0, adapter.ReceivedPackets - old.ReceivedPackets);
            outboundPackets += Math.Max(0, adapter.SentPackets - old.SentPackets);
        }
        TotalReceived += inbound;
        TotalSent += outbound;
        TotalReceivedPackets += inboundPackets;
        TotalSentPackets += outboundPackets;
        if (elapsed > 0)
            _history.Enqueue(new RateSample(timestamp, inbound / elapsed, outbound / elapsed, inboundPackets / elapsed, outboundPackets / elapsed, _segment));
        while (_history.TryPeek(out var first) && (_history.Count > 1024 || first.Time < timestamp.AddMinutes(-16))) _history.Dequeue();
        _clock = now;
        _previous.Clear();
        foreach (var adapter in adapters) _previous[adapter.Id] = adapter;
    }

    public void Break()
    {
        _clock = 0;
        _segment++;
        _previous.Clear();
    }

    public void Clear()
    {
        _history.Clear();
        TotalReceived = TotalSent = TotalReceivedPackets = TotalSentPackets = 0;
        Break();
    }
}

internal static class NetworkFormat
{
    public static string Quantity(double amount, string unit)
    {
        var units = unit switch
        {
            "bit" => new[] { "bit", "kbit", "Mbit", "Gbit", "Tbit" },
            "包" => new[] { "包", "千包", "百万包", "十亿包", "万亿包" },
            _ => new[] { "B", "KiB", "MiB", "GiB", "TiB" }
        };
        var divisor = unit == "B" ? 1024 : 1000;
        var index = 0;
        while (amount >= divisor && index < units.Length - 1) { amount /= divisor; index++; }
        return $"{amount.ToString(index == 0 ? "0" : "0.##")} {units[index]}";
    }
}
