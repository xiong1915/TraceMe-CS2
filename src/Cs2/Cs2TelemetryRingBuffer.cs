namespace TraceMe.Cs2;

/// <summary>
/// 固定容量的滚动环形缓冲区（默认 600 帧 @ 1Hz = 10 分钟），内存严格可控，
/// 确保每次自动异常或手动打点都能截取异常前 + 异常期间 + 异常恢复后的完整上下文。
/// </summary>
public sealed class Cs2TelemetryRingBuffer
{
    readonly object _gate = new();
    Cs2TelemetrySample[] _buf;
    int _head;
    int _count;

    public int Capacity => _buf.Length;
    public int Count { get { lock (_gate) return _count; } }

    public Cs2TelemetryRingBuffer(int capacity = 600)
    {
        _buf = new Cs2TelemetrySample[Math.Clamp(capacity, 60, 3600)];
    }

    public void Resize(int newCapacity)
    {
        newCapacity = Math.Clamp(newCapacity, 60, 3600);
        lock (_gate)
        {
            if (newCapacity == _buf.Length) return;
            var all = SnapshotLocked();
            _buf = new Cs2TelemetrySample[newCapacity];
            _head = 0; _count = 0;
            foreach (var s in all.TakeLast(newCapacity)) PushLocked(s);
        }
    }

    public void Push(Cs2TelemetrySample sample)
    {
        lock (_gate) PushLocked(sample);
    }

    void PushLocked(Cs2TelemetrySample s)
    {
        _buf[_head] = s;
        _head = (_head + 1) % _buf.Length;
        if (_count < _buf.Length) _count++;
    }

    public List<Cs2TelemetrySample> Snapshot(int? lastN = null)
    {
        lock (_gate)
        {
            return SnapshotLocked(lastN);
        }
    }

    public List<Cs2TelemetrySample> Range(long fromMs, long toMs)
    {
        lock (_gate)
        {
            var list = new List<Cs2TelemetrySample>();
            int start = (_head - _count + _buf.Length) % _buf.Length;
            for (int i = 0; i < _count; i++)
            {
                var item = _buf[(start + i) % _buf.Length];
                if (item.T >= fromMs && item.T <= toMs) list.Add(item);
            }
            return list;
        }
    }

    List<Cs2TelemetrySample> SnapshotLocked(int? lastN = null)
    {
        int count = Math.Clamp(lastN ?? _count, 0, _count);
        var list = new List<Cs2TelemetrySample>(count);
        int start = (_head - count + _buf.Length) % _buf.Length;
        for (int i = 0; i < count; i++) list.Add(_buf[(start + i) % _buf.Length]);
        return list;
    }

    public static Cs2MetricWindowSummary Summarize(IEnumerable<Cs2TelemetrySample> samples)
    {
        var list = samples as List<Cs2TelemetrySample> ?? samples.ToList();
        var s = new Cs2MetricWindowSummary { SampleCount = list.Count };
        if (list.Count == 0) return s;
        static double? AvgOf(IEnumerable<double?> vals)
        {
            var v = vals.Where(x => x.HasValue).Select(x => x!.Value).ToList();
            return v.Count == 0 ? null : Math.Round(v.Average(), 2);
        }
        static double? MaxOf(IEnumerable<double?> vals)
        {
            var v = vals.Where(x => x.HasValue).Select(x => x!.Value).ToList();
            return v.Count == 0 ? null : Math.Round(v.Max(), 2);
        }

        s.AvgRttMs = AvgOf(list.Select(x => x.ProbeRttMs));
        s.MaxRttMs = MaxOf(list.Select(x => x.ProbeRttMs));
        s.AvgJitterMs = AvgOf(list.Select(x => x.ProbeJitterMs));
        s.AvgProbeLossPct = AvgOf(list.Select(x => x.ProbeLossPct));
        s.AvgGameLossPct = AvgOf(list.Select(x => x.GameReportedLossPct));
        s.AvgUdpIatJitterMs = AvgOf(list.Select(x => x.UdpIatJitterMs));
        s.MaxUdpIatGapMs = MaxOf(list.Select(x => x.UdpIatMaxGapMs));
        s.TotalTickMiss = list.Sum(x => x.TickMissCount ?? 0);
        s.TotalCmdDrop = list.Sum(x => x.CommandDropCount ?? 0);
        s.AvgGatewayRttMs = AvgOf(list.Select(x => x.GatewayRttMs));
        s.AvgReferenceRttMs = AvgOf(list.Select(x => x.ReferenceRttMs));
        return s;
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_buf);
            _head = 0; _count = 0;
        }
    }
}
