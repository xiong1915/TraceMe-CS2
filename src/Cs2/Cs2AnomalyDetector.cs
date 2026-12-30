namespace TraceMe.Cs2;

/// <summary>
/// 动态基线 + 持续时间 + 可调阈值的 CS2 网络异常检测器。
/// 严格区分主动探测丢包、游戏报告丢包、Tick 遗漏、指令遗漏、UDP 到达间隔异常与 ICMP 受限。
/// </summary>
public sealed class Cs2AnomalyDetector
{
    sealed class ActiveAnomaly
    {
        public Cs2AnomalyEvent Event = null!;
        public long LastTriggeredAt;
        public long? RecoveredAt;
        public bool Finalized;
    }

    readonly Dictionary<string, int> _consec = new();
    readonly Dictionary<string, ActiveAnomaly> _active = new();
    readonly Queue<double> _rttBaseline = new();
    const int BaselineWindow = 60;

    public event Action<Cs2AnomalyEvent>? OnAnomalyFinalized;

    public void Reset()
    {
        _consec.Clear();
        _active.Clear();
        _rttBaseline.Clear();
    }

    public double? CurrentBaselineRttMs => _rttBaseline.Count < 10 ? null : Median(_rttBaseline.ToList());

    public List<Cs2AnomalyEvent> Process(
        Cs2TelemetrySample s,
        string? matchId,
        Cs2Settings cfg,
        Cs2TelemetryRingBuffer ring,
        Func<List<string>> recentLogs,
        Func<Cs2RouteSnapshot?> latestRoute,
        Func<Cs2AnomalyEvent, Cs2FaultDiagnosis?>? diagnose)
    {
        var finalized = new List<Cs2AnomalyEvent>();
        long now = s.T;

        // 维护延迟动态基线（仅吸收非尖峰且有效的主动探测值）
        double? baseRtt = CurrentBaselineRttMs;
        if (s.ProbeRttMs is double rtt && rtt > 0)
        {
            bool isSpikeSample = baseRtt is double b && rtt > b + cfg.LatencySpikeDeltaMs && rtt > b * cfg.LatencySpikeRatio;
            if (!isSpikeSample)
            {
                _rttBaseline.Enqueue(rtt);
                while (_rttBaseline.Count > BaselineWindow) _rttBaseline.Dequeue();
            }
        }
        baseRtt = CurrentBaselineRttMs;

        int sustain = Math.Max(1, cfg.AnomalySustainSeconds);

        // 逐类独立评估（严禁混淆指标）
        CheckRule("延迟突增", "warn", s.ProbeRttMs is double r1 && baseRtt is double b1 && r1 > b1 + cfg.LatencySpikeDeltaMs && r1 > b1 * cfg.LatencySpikeRatio,
            sustain, s, matchId, $"主动探测延迟从基线 {baseRtt:0.0} ms 突增至 {s.ProbeRttMs:0.0} ms", ring, recentLogs, latestRoute, cfg);

        CheckRule("持续高延迟", s.ProbeRttMs >= cfg.HighLatencyMs * 1.5 ? "critical" : "warn",
            s.ProbeRttMs is double r2 && r2 >= cfg.HighLatencyMs,
            Math.Max(sustain, 5), s, matchId, $"主动探测延迟持续高于 {cfg.HighLatencyMs:0} ms（当前 {s.ProbeRttMs:0.0} ms）", ring, recentLogs, latestRoute, cfg);

        // 仅在终点真实响应探测或明确有部分回包丢包时判定「主动探测丢包异常」，ICMP 受限不记为 100% 丢包
        bool validProbeLoss = s.ProbeStatus == "ok" && s.ProbeLossPct is double pl && pl >= cfg.ProbeLossWarnPct;
        CheckRule("主动探测丢包异常", (s.ProbeLossPct ?? 0) >= cfg.ProbeLossWarnPct * 2.5 ? "critical" : "warn",
            validProbeLoss, sustain, s, matchId, $"主动探测丢包率达 {s.ProbeLossPct:0.0}%（注意：与游戏自身丢包独立统计）", ring, recentLogs, latestRoute, cfg);

        bool gameLossHit = s.GameReportedLossPct is double gl && gl >= cfg.GameLossWarnPct;
        CheckRule("游戏报告丢包异常", (s.GameReportedLossPct ?? 0) >= cfg.GameLossWarnPct * 2.5 ? "critical" : "warn",
            gameLossHit, Math.Max(1, sustain - 1), s, matchId, $"游戏自身日志报告丢包 {s.GameReportedLossPct:0.0}%", ring, recentLogs, latestRoute, cfg);

        CheckRule("抖动异常", "warn",
            s.ProbeJitterMs is double j && j >= cfg.JitterWarnMs,
            sustain, s, matchId, $"网络抖动升高至 {s.ProbeJitterMs:0.0} ms", ring, recentLogs, latestRoute, cfg);

        CheckRule("UDP到达间隔异常", "warn",
            (s.UdpIatMaxGapMs ?? 0) >= cfg.UdpIatGapWarnMs && (s.UdpIatAnomalyCount ?? 0) >= 1,
            Math.Max(1, sustain - 1), s, matchId, $"UDP 包最大到达间隔 {s.UdpIatMaxGapMs:0.0} ms（抖动 {s.UdpIatJitterMs:0.0} ms，不等同于真实丢包）", ring, recentLogs, latestRoute, cfg);

        CheckRule("Tick遗漏", "warn", (s.TickMissCount ?? 0) > 0, 1, s, matchId, $"游戏日志报告 Tick 遗漏 {s.TickMissCount} 次", ring, recentLogs, latestRoute, cfg);
        CheckRule("指令遗漏", "warn", (s.CommandDropCount ?? 0) > 0, 1, s, matchId, $"游戏日志报告操作指令遗漏 {s.CommandDropCount} 次", ring, recentLogs, latestRoute, cfg);

        CheckRule("服务器无响应", "warn", s.ProbeStatus == "no_response", Math.Max(3, sustain), s, matchId,
            "全路径探测无响应（请排查本地断网或上游禁 ICMP）", ring, recentLogs, latestRoute, cfg);

        CheckRule("路由跳变", "info", s.RouteChanged, 1, s, matchId, "探测路由出现新节点变化", ring, recentLogs, latestRoute, cfg);

        // 检查已恢复异常，等待 post 窗口采样完成后冻结落盘
        long postMs = cfg.EvidencePostSeconds * 1000L;
        foreach (var kv in _active.ToList())
        {
            var a = kv.Value;
            if (a.Finalized) { _active.Remove(kv.Key); continue; }
            bool expiredLong = now - a.Event.Started >= 60_000;
            bool postReady = a.RecoveredAt is long rec && now - rec >= postMs;
            if (postReady || expiredLong)
            {
                a.Event.Ended ??= a.RecoveredAt ?? now;
                FinalizeEvent(a.Event, ring, cfg, recentLogs, latestRoute, diagnose);
                a.Finalized = true;
                finalized.Add(a.Event);
                _active.Remove(kv.Key);
            }
        }

        return finalized;
    }

    public Cs2AnomalyEvent CreateManualMark(
        long nowMs,
        string? matchId,
        Cs2CandidateEndpoint? endpoint,
        string? note,
        Cs2Settings cfg,
        Cs2TelemetryRingBuffer ring,
        Func<List<string>> recentLogs,
        Func<Cs2RouteSnapshot?> latestRoute,
        Func<Cs2AnomalyEvent, Cs2FaultDiagnosis?>? diagnose)
    {
        var ev = new Cs2AnomalyEvent
        {
            MatchId = matchId,
            Started = nowMs,
            Ended = nowMs,
            Type = "手动标记卡顿",
            Severity = "warn",
            IsManual = true,
            UserNote = string.IsNullOrWhiteSpace(note) ? "用户手动打点：我刚卡顿了" : note.Trim(),
            ServerIp = endpoint?.Ip,
            ServerPort = endpoint?.Port,
            IsSdr = endpoint?.IsSdr,
            Summary = string.IsNullOrWhiteSpace(note) ? "用户手动标记卡顿瞬间" : $"手动标记：{note.Trim()}",
            DataSource = "manual+ringbuffer"
        };
        FinalizeEvent(ev, ring, cfg, recentLogs, latestRoute, diagnose);
        return ev;
    }

    public Cs2AnomalyEvent RecordLifecycleEvent(
        long nowMs,
        string? matchId,
        string type,
        string severity,
        string summary,
        string? serverIp,
        int? serverPort,
        bool? isSdr,
        Cs2Settings cfg,
        Cs2TelemetryRingBuffer ring,
        Func<List<string>> recentLogs,
        Func<Cs2RouteSnapshot?> latestRoute,
        Func<Cs2AnomalyEvent, Cs2FaultDiagnosis?>? diagnose)
    {
        var ev = new Cs2AnomalyEvent
        {
            MatchId = matchId,
            Started = nowMs,
            Ended = nowMs,
            Type = type,
            Severity = severity,
            IsManual = false,
            ServerIp = serverIp,
            ServerPort = serverPort,
            IsSdr = isSdr,
            Summary = summary,
            DataSource = "lifecycle+ringbuffer"
        };
        FinalizeEvent(ev, ring, cfg, recentLogs, latestRoute, diagnose);
        return ev;
    }

    void CheckRule(
        string type,
        string severity,
        bool condition,
        int sustain,
        Cs2TelemetrySample s,
        string? matchId,
        string summary,
        Cs2TelemetryRingBuffer ring,
        Func<List<string>> recentLogs,
        Func<Cs2RouteSnapshot?> latestRoute,
        Cs2Settings cfg)
    {
        if (condition)
        {
            int c = _consec.GetValueOrDefault(type) + 1;
            _consec[type] = c;
            if (c >= sustain)
            {
                if (!_active.TryGetValue(type, out var act))
                {
                    var ev = new Cs2AnomalyEvent
                    {
                        MatchId = matchId,
                        Started = s.T,
                        Type = type,
                        Severity = severity,
                        ServerIp = s.ServerIp,
                        ServerPort = s.ServerPort,
                        IsSdr = s.IsSdr,
                        Summary = summary,
                        GatewayRttMs = s.GatewayRttMs,
                        GatewayLossPct = s.GatewayLossPct,
                        ReferenceRttMs = s.ReferenceRttMs,
                        ReferenceLossPct = s.ReferenceLossPct,
                        DataSource = type is "游戏报告丢包异常" or "Tick遗漏" or "指令遗漏" ? "console.log+ringbuffer" : "etw+probe"
                    };
                    _active[type] = new ActiveAnomaly { Event = ev, LastTriggeredAt = s.T };
                }
                else
                {
                    act.LastTriggeredAt = s.T;
                    act.RecoveredAt = null;
                    if (severity == "critical") act.Event.Severity = "critical";
                }
            }
        }
        else
        {
            _consec[type] = 0;
            if (_active.TryGetValue(type, out var act) && act.RecoveredAt == null)
            {
                act.RecoveredAt = s.T;
                act.Event.Ended = s.T;
            }
        }
    }

    void FinalizeEvent(
        Cs2AnomalyEvent ev,
        Cs2TelemetryRingBuffer ring,
        Cs2Settings cfg,
        Func<List<string>> recentLogs,
        Func<Cs2RouteSnapshot?> latestRoute,
        Func<Cs2AnomalyEvent, Cs2FaultDiagnosis?>? diagnose)
    {
        long preFrom = ev.Started - cfg.EvidencePreSeconds * 1000L;
        long postTo = (ev.Ended ?? ev.Started) + cfg.EvidencePostSeconds * 1000L;
        var ctx = ring.Range(preFrom, postTo);
        ev.ContextSamples = ctx;
        ev.Before = Cs2TelemetryRingBuffer.Summarize(ctx.Where(x => x.T < ev.Started));
        ev.During = Cs2TelemetryRingBuffer.Summarize(ctx.Where(x => x.T >= ev.Started && x.T <= (ev.Ended ?? ev.Started)));
        ev.After = Cs2TelemetryRingBuffer.Summarize(ctx.Where(x => x.T > (ev.Ended ?? ev.Started)));
        ev.RawLogLines = recentLogs();
        ev.RouteSnapshot = latestRoute();
        ev.Diagnosis = diagnose?.Invoke(ev);
        OnAnomalyFinalized?.Invoke(ev);
    }

    public void FlushPending(
        long nowMs,
        Cs2Settings cfg,
        Cs2TelemetryRingBuffer ring,
        Func<List<string>> recentLogs,
        Func<Cs2RouteSnapshot?> latestRoute,
        Func<Cs2AnomalyEvent, Cs2FaultDiagnosis?>? diagnose)
    {
        foreach (var kv in _active.ToList())
        {
            if (kv.Value.Finalized) continue;
            kv.Value.Event.Ended ??= nowMs;
            FinalizeEvent(kv.Value.Event, ring, cfg, recentLogs, latestRoute, diagnose);
            kv.Value.Finalized = true;
            _active.Remove(kv.Key);
        }
    }

    static double Median(List<double> values)
    {
        values.Sort();
        int m = values.Count / 2;
        return values.Count % 2 == 1 ? values[m] : (values[m - 1] + values[m]) / 2.0;
    }
}
