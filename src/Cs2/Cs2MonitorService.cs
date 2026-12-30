using System.Net;
using System.Text.Json;
using TraceMe.Apps;
using TraceMe.Engine;
using TraceMe.Models;
using TraceMe.Services;

namespace TraceMe.Cs2;

/// <summary>
/// CS2 完美平台网络监测主服务（增量挂载到 Hub）。
/// 负责编排：cs2.exe 探测、闲置降频、端点分类、主动探测绑定、GSI/日志融合、状态机、环形缓冲取证、自动报告与崩溃恢复。
/// </summary>
public sealed class Cs2MonitorService : IDisposable
{
    readonly Hub _hub;
    readonly object _gate = new();
    Cs2Settings _cfg;
    readonly Cs2GsiListener _gsi = new();
    readonly Cs2ConsoleLogTailer _logTailer = new();
    readonly Cs2LocalNetworkProbe _localProbe = new();
    readonly Cs2MatchStateMachine _sm = new();
    readonly Cs2TelemetryRingBuffer _ring = new(600);
    readonly Cs2AnomalyDetector _detector = new();
    readonly Cs2PcapHelper _pcap = new();
    Cs2TrayService? _tray;

    struct Mean
    {
        double _sum;
        int _count;
        public void Add(double? value)
        {
            if (value is double v) { _sum += v; _count++; }
        }
        public readonly double? Value => _count == 0 ? null : Math.Round(_sum / _count, 2);
    }
    Mean _probeLoss, _gameLoss, _jitter, _gameJitter, _iatJitter;

    string? _cs2Dir;
    string? _activeTargetId;
    string? _lastMatchTargetId;
    Cs2CandidateEndpoint? _primary;
    List<Cs2CandidateEndpoint> _candidates = new();
    bool _endpointUncertain = true;
    string? _endpointUncertaintyReason;
    Cs2TelemetrySample? _latestSample;
    Cs2FaultDiagnosis? _latestDiag;
    Cs2RouteSnapshot? _latestRoute;
    List<Cs2AnomalyEvent> _recentAnomalies = new();
    readonly List<double> _matchRtts = new();
    bool _targetsChecked;
    long _lastCheckpointAt;
    long _lastRouteSnapshotAt;
    bool _idleMode = true;
    bool _cs2Running;
    bool _disposed;
    CancellationTokenSource _cts = new();
    Task? _loop;
    int _listenPort = 5055;
    Action<string, string>? _externalNotifier;

    public Cs2Settings Config { get { lock (_gate) return _cfg; } }
    public Cs2GsiListener Gsi => _gsi;
    public Cs2ConsoleLogTailer LogTailer => _logTailer;
    public bool IsIdleMode => _idleMode;
    public bool IsCs2Running => _cs2Running;
    public string? ActiveMatchId => _sm.ActiveMatch?.Id;

    public Cs2MonitorService(Hub hub)
    {
        _hub = hub;
        _cfg = LoadConfig();
        _ring.Resize(_cfg.RingBufferSeconds);
        _cs2Dir = Cs2GsiListener.DetectCs2Dir();

        _logTailer.OnDisconnectLine += (line, now) => _sm.NotifyDisconnectFromLog(now, line);
        _sm.OnMatchStarted += HandleMatchStarted;
        _sm.OnMatchEnded += HandleMatchEnded;
        _sm.OnServerSwitched += HandleServerSwitched;
        _detector.OnAnomalyFinalized += HandleAnomalyFinalized;
    }

    Cs2Settings LoadConfig()
    {
        try
        {
            var raw = _hub.Db.GetSetting("cs2_config");
            if (!string.IsNullOrWhiteSpace(raw))
                return (JsonSerializer.Deserialize<Cs2Settings>(raw) ?? new Cs2Settings()).Normalize();
        }
        catch { }
        return new Cs2Settings().Normalize();
    }

    public Cs2Settings SaveConfig(Cs2Settings next)
    {
        next.Normalize();
        lock (_gate)
        {
            _cfg = next;
            _ring.Resize(next.RingBufferSeconds);
        }
        _hub.Db.SetSetting("cs2_config", JsonSerializer.Serialize(next));
        Cs2TrayService.SetAutoStart(next.AutoStart);
        return next;
    }

    public void Start(int listenPort, Action onExitRequested, bool enableLegacyTray = true, Action<string, string>? externalNotifier = null)
    {
        _listenPort = listenPort;
        _externalNotifier = externalNotifier;
        // 崩溃恢复：自动收尾上次未闭合的对局
        int recovered = 0;
        try { recovered = _hub.Db.RecoverUnclosedCs2Matches(); } catch { }
        if (recovered > 0)
            _hub.Bus.Publish(null, "info", "warn", $"CS2 监测：已自动恢复并收尾 {recovered} 场未闭合的异常中断对局。", toast: true);

        _recentAnomalies = _hub.Db.QueryCs2Anomalies(limit: 20);
        _loop = Task.Run(() => LoopAsync(_cts.Token));

        if (enableLegacyTray && _cfg.EnableTray && OperatingSystem.IsWindows())
        {
            _tray = new Cs2TrayService(
                $"http://127.0.0.1:{listenPort}",
                () => { try { CreateManualMark("托盘快捷标记：我刚卡顿了"); } catch { } },
                onExitRequested,
                () => AppPaths.DataDir);
            _tray.Start();
        }
    }

    void NotifyBalloon(string title, string text)
    {
        if (_externalNotifier != null) _externalNotifier(title, text);
        else _tray?.ShowBalloon(title, text);
    }

    async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            long started = Environment.TickCount64;
            int delayMs = _cfg.IdlePollMs;
            try
            {
                if (_cfg.Enabled)
                {
                    await TickAsync(ct);
                    delayMs = _idleMode ? _cfg.IdlePollMs :
                        (int)Math.Max(1, _cfg.SampleIntervalMs - (Environment.TickCount64 - started));
                }
                else
                {
                    _sm.ForceClose(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "监测已停用");
                    EnterIdle();
                    delayMs = 5000;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                Console.Error.WriteLine("[cs2] tick error: " + e.Message);
                delayMs = 2000;
            }
            try { await Task.Delay(delayMs, ct); } catch (OperationCanceledException) { break; }
        }
    }

    public async Task TickAsync(CancellationToken ct)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var cfg = Config;

        // 1) 检查 cs2.exe 是否运行
        bool running = _hub.Apps.Procs.Running.ContainsKey(Cs2EndpointClassifier.ProcessKey);
        _cs2Running = running;
        var gsi = _gsi.Latest;
        bool gsiFresh = gsi != null && now - gsi.ReceivedAt <= 30_000;

        // 若无 cs2.exe 运行且无活跃对局且无近期 GSI -> 保持低频闲置态
        if (!running && !gsiFresh)
        {
            _sm.Step(now, false, null, null, cfg, false);
            EnterIdle();
            return;
        }
        _idleMode = false;

        // 2) 可选控制台日志只读 tail
        string? logPath = Cs2ConsoleLogTailer.ResolveDefaultPath(_cs2Dir, cfg.CustomConsoleLogPath);
        if (cfg.ReadConsoleLog) _logTailer.Poll(logPath, now);
        else _logTailer.ResetTelemetry();
        var logTel = _logTailer.TakeSample(now);
        bool logFresh = logTel != null && now - logTel.UpdatedAt <= 30_000;

        // 3) 端点分类（从 Hub.Apps.Flows 复用 ETW 实时数据）
        var cls = Cs2EndpointClassifier.Classify(
            _hub.Apps.Flows.All,
            now,
            gsiFresh ? gsi : null,
            logFresh ? logTel : null,
            ip => _hub.Dns.TryGet(ip, true),
            ip => _hub.Asn.TryGet(ip, _hub.Settings.Current.AsnLookup),
            cfg.UdpIatGapWarnMs);

        lock (_gate)
        {
            _primary = cls.Primary;
            _candidates = cls.Candidates;
            _endpointUncertain = cls.Uncertain;
            _endpointUncertaintyReason = cls.UncertaintyReason;
        }

        // 4) 对局生命周期状态机推进
        _sm.Step(now, running || gsiFresh, cls.Primary, gsi, cfg, gsiFresh);

        // 5) 确保为主选端点维护一个 TraceMe TargetRunner（用于持续逐跳追踪）
        if (_sm.ActiveMatch != null && cls.Primary != null && cls.Primary.Active)
        {
            EnsureTargetForEndpoint(cls.Primary, cfg);
            _lastMatchTargetId = _activeTargetId;
        }
        else if (_activeTargetId != null || !_targetsChecked)
            PauseOwnedTargets();

        // 6) 本地网关 / 参考节点 / 网卡错误采集
        var local = await _localProbe.SampleAsync(cfg.ProbeGateway, cfg.ReferenceHost, ct);

        // 7) 构造 1Hz 全维采样帧（严格区分各类指标，严禁伪造/混淆）
        ct.ThrowIfCancellationRequested();
        var target = _activeTargetId != null ? _hub.Targets.Get(_activeTargetId) : null;
        var destHop = target?.DestinationHop();
        double? probeRtt = null, probeJitter = null, probeLoss = null;
        string probeStatus = "unknown";
        if (target != null)
        {
            probeStatus = target.DestinationProbeStatus();
            if (destHop != null)
            {
                var (st, _, _, _) = destHop.Read();
                probeRtt = st.Last ?? st.Avg;
                probeJitter = st.Jitter;
                // 关键红线：若终点不响应 ICMP 探测但前序节点正常，probeLoss 置 null 而不冒充 100% 丢包
                if (probeStatus == "ok") probeLoss = Math.Round(st.LossPct, 2);
                else probeLoss = null;
            }
        }

        bool routeChanged = false;
        if (target != null)
        {
            var hops = target.VisibleHops();
            if (_latestRoute is { } prior)
            {
                routeChanged = prior.ServerIp != target.Config.Host || hops.Count != prior.Hops.Count;
                for (int i = 0; !routeChanged && i < hops.Count; i++)
                    routeChanged = hops[i].Hop != prior.Hops[i].Hop || hops[i].Address != prior.Hops[i].Ip;
            }
            if (routeChanged || _latestRoute == null || now - _lastRouteSnapshotAt >= 60_000)
            {
                var snap = BuildRouteSnapshot(target, _sm.ActiveMatch?.Id, now, routeChanged ? "route_changed" : "periodic");
                _lastRouteSnapshotAt = now;
                _latestRoute = snap;
                if (_sm.ActiveMatch != null && snap.Hops.Count > 0)
                {
                    _hub.Db.SaveCs2RouteSnapshot(snap);
                    if (routeChanged) _sm.ActiveMatch.RouteChangeCount++;
                }
            }
        }

        var sample = new Cs2TelemetrySample
        {
            T = now,
            ServerIp = cls.Primary?.Ip,
            ServerPort = cls.Primary?.Port,
            IsSdr = cls.Primary?.IsSdr,
            ProbeRttMs = probeRtt is double pr ? Math.Round(pr, 2) : null,
            ProbeJitterMs = probeJitter is double pj ? Math.Round(pj, 2) : null,
            ProbeLossPct = probeLoss,
            ProbeStatus = probeStatus,
            GatewayIp = local.GatewayIp,
            GatewayRttMs = local.GatewayRttMs,
            GatewayLossPct = local.GatewayLossPct,
            ReferenceIp = local.ReferenceIp,
            ReferenceRttMs = local.ReferenceRttMs,
            ReferenceLossPct = local.ReferenceLossPct,
            NicName = local.NicName,
            NicRxErrorsDelta = local.NicRxErrorsDelta,
            NicTxErrorsDelta = local.NicTxErrorsDelta,
            NicRxDiscardsDelta = local.NicRxDiscardsDelta,
            NicTxDiscardsDelta = local.NicTxDiscardsDelta,
            UdpBpsIn = cls.Primary?.BpsIn,
            UdpBpsOut = cls.Primary?.BpsOut,
            UdpPpsIn = cls.Primary?.PpsIn,
            UdpPpsOut = cls.Primary?.PpsOut,
            UdpIatMeanMs = cls.Primary?.UdpIatMeanMs,
            UdpIatJitterMs = cls.Primary?.UdpIatJitterMs,
            UdpIatMaxGapMs = cls.Primary?.UdpIatMaxGapMs,
            UdpIatAnomalyCount = cls.Primary?.UdpIatAnomalyCount,
            GameReportedLossPct = logFresh ? logTel?.GameReportedLossPct : null,
            GameReportedJitterMs = logFresh ? logTel?.GameReportedJitterMs : null,
            GameReportedPingMs = logFresh ? logTel?.GameReportedPingMs : null,
            TickMissCount = logFresh ? logTel?.TickMissCount : null,
            CommandDropCount = logFresh ? logTel?.CommandDropCount : null,
            MatchState = _sm.State.ToString(),
            MapName = gsiFresh ? gsi?.MapName : null,
            Round = gsiFresh ? gsi?.Round : null,
            RouteChanged = routeChanged
        };

        _latestSample = sample;
        _ring.Push(sample);

        // 8) 活跃对局时持久化采样点 & 定期 checkpoint
        if (_sm.ActiveMatch is { } match)
        {
            _hub.Db.SaveCs2Sample(match.Id, sample);
            match.SampleCount++;
            if (sample.ProbeRttMs is double r) _matchRtts.Add(r);
            if (sample.ProbeStatus == "ok") _probeLoss.Add(sample.ProbeLossPct);
            _gameLoss.Add(sample.GameReportedLossPct);
            _jitter.Add(sample.ProbeJitterMs);
            _gameJitter.Add(sample.GameReportedJitterMs);
            _iatJitter.Add(sample.UdpIatJitterMs);
            match.ProbeStatus = sample.ProbeStatus;
            if (sample.GameReportedLossPct is double loss)
            {
                match.HasConsoleLogData = true;
                match.MaxGameLossPct = Math.Max(match.MaxGameLossPct ?? loss, loss);
            }
            if (sample.TickMissCount is int ticks) match.TotalTickMiss = (match.TotalTickMiss ?? 0) + ticks;
            if (sample.CommandDropCount is int drops) match.TotalCmdDrop = (match.TotalCmdDrop ?? 0) + drops;
            if (sample.UdpIatAnomalyCount > 0) match.UdpIatAnomalyCount += sample.UdpIatAnomalyCount.Value;
            if (now - _lastCheckpointAt >= 10_000)
            {
                _lastCheckpointAt = now;
                RefreshMatchAggregates(match, target);
                _hub.Db.SaveCs2Match(match);
            }
        }

        // 9) 异常检测与自动取证
        _detector.Process(
            sample,
            _sm.ActiveMatch?.Id,
            cfg,
            _ring,
            () => _logTailer.GetRecentLines(40),
            () => _latestRoute,
            ev => DiagnoseAnomaly(ev, target, logFresh));

        // 10) 刷新实时综合故障定位（基于最近 30s 窗口）
        var win30 = Cs2TelemetryRingBuffer.Summarize(_ring.Range(now - 30_000, now));
        var pathDiag = target != null ? _hub.Diagnosis.Live(target, 120) : null;
        long nicErr = local.NicRxErrorsDelta + local.NicTxErrorsDelta + local.NicRxDiscardsDelta + local.NicTxDiscardsDelta;
        _latestDiag = Cs2FaultLocator.Diagnose(
            win30, pathDiag, probeStatus, cls.Primary?.IsSdr ?? false,
            nicErr, local.GatewayLossPct, local.GatewayRttMs, local.ReferenceLossPct, local.ReferenceRttMs,
            logFresh && logTel?.GameReportedLossPct != null);

        // 11) 可选元数据 PCAPNG 记录（默认关闭）
        if (cfg.EnablePcap && cls.Primary != null && cls.Primary.Active)
        {
            _pcap.RecordMetadataPacket(true, cfg.PcapMaxMb, cls.Primary.Ip, cls.Primary.Port, 0, true, (int)Math.Clamp(cls.Primary.BpsIn / Math.Max(1, cls.Primary.PpsIn), 0, 1200), now);
        }
    }

    public Cs2AnomalyEvent CreateManualMark(string? note)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var target = _activeTargetId != null ? _hub.Targets.Get(_activeTargetId) : null;
        var ev = _detector.CreateManualMark(
            now,
            _sm.ActiveMatch?.Id,
            _primary,
            note,
            Config,
            _ring,
            () => _logTailer.GetRecentLines(60),
            () => _latestRoute,
            a => DiagnoseAnomaly(a, target, Config.ReadConsoleLog && _logTailer.Fresh(now)?.GameReportedLossPct != null));
        _hub.Bus.Publish(_activeTargetId, "info", "warn", $"CS2 手动打点：{ev.UserNote}", toast: true);
        return ev;
    }

    Cs2FaultDiagnosis DiagnoseAnomaly(Cs2AnomalyEvent ev, TargetRunner? target, bool hasGameLog)
    {
        var pathDiag = target != null ? _hub.Diagnosis.Live(target, 120) : null;
        var pStatus = target?.DestinationProbeStatus() ?? "unknown";
        return Cs2FaultLocator.Diagnose(
            ev.During ?? ev.Before,
            pathDiag,
            pStatus,
            ev.IsSdr ?? false,
            0,
            ev.GatewayLossPct,
            ev.GatewayRttMs,
            ev.ReferenceLossPct,
            ev.ReferenceRttMs,
            hasGameLog);
    }

    void EnterIdle()
    {
        if (!_targetsChecked || _activeTargetId != null) PauseOwnedTargets();
        if (_idleMode) return;
        _idleMode = true;
        _localProbe.Reset();
        _logTailer.ResetTelemetry();
        lock (_gate)
        {
            _primary = null;
            _candidates = new();
            _latestSample = null;
            _latestDiag = null;
            _latestRoute = null;
        }
    }

    static bool Owned(TargetConfig c) =>
        c.Auto && c.AppKey == Cs2EndpointClassifier.ProcessKey && c.Group == "CS2 完美平台";

    void PauseOwnedTargets(string? keep = null)
    {
        foreach (var t in _hub.Targets.All())
        {
            if (!Owned(t.Config) || t.Id == keep || t.Config.Paused) continue;
            t.Pause(true);
            _hub.Targets.Persist(t);
        }
        _activeTargetId = keep;
        _targetsChecked = true;
    }

    void EnsureTargetForEndpoint(Cs2CandidateEndpoint ep, Cs2Settings cfg)
    {
        var cur = _activeTargetId != null ? _hub.Targets.Get(_activeTargetId) : null;
        var existing = cur != null && Owned(cur.Config) && cur.Config.Host == ep.Ip ? cur :
            _hub.Targets.All().FirstOrDefault(t => Owned(t.Config) && t.Config.Host == ep.Ip);
        if (existing != cur || !_targetsChecked || existing == null) PauseOwnedTargets(existing?.Id);
        int port = cfg.TraceMethod == "icmp" ? 0 : ep.Port;
        if (existing != null)
        {
            var prev = existing.Config;
            if (prev.Method != cfg.TraceMethod || prev.Port != port || prev.IntervalMs != cfg.SampleIntervalMs)
            {
                var updated = prev.Clone();
                updated.Method = cfg.TraceMethod;
                updated.Port = port;
                updated.IntervalMs = cfg.SampleIntervalMs;
                _hub.Targets.Update(existing.Id, updated);
            }
            if (existing.Config.Paused) { existing.Pause(false); _hub.Targets.Persist(existing); }
            _activeTargetId = existing.Id;
            return;
        }

        var label = ep.IsSdr ? $"CS2 SDR 中继 → {ep.Ip}" : $"CS2 直连 → {ep.Ip}";
        var tcfg = new TargetConfig
        {
            Host = ep.Ip,
            Name = label,
            Group = "CS2 完美平台",
            Method = cfg.TraceMethod,
            Port = port,
            IntervalMs = cfg.SampleIntervalMs,
            AppKey = Cs2EndpointClassifier.ProcessKey,
            Auto = true
        };
        try
        {
            var runner = _hub.Targets.Add(tcfg);
            _activeTargetId = runner.Id;
        }
        catch { }
    }

    Cs2RouteSnapshot BuildRouteSnapshot(TargetRunner target, string? matchId, long nowMs, string reason)
    {
        var hops = new List<Cs2RouteHopSnapshot>();
        foreach (var h in target.VisibleHops())
        {
            var (st, addr, _, _) = h.Read();
            var asn = addr != null ? _hub.Asn.TryGet(addr, _hub.Settings.Current.AsnLookup) : null;
            var (isp, region) = ChinaIspMap.Lookup(asn?.Asn, asn?.Name, asn?.Country);
            hops.Add(new Cs2RouteHopSnapshot
            {
                Hop = h.Hop,
                Ip = addr,
                Name = addr != null ? _hub.Dns.TryGet(addr, false) : null,
                Asn = asn?.Asn,
                Isp = isp,
                Region = region,
                AvgMs = st.Avg is double a ? Math.Round(a, 1) : null,
                LastMs = st.Last is double l ? Math.Round(l, 1) : null,
                LossPct = st.Recv == 0 ? null : Math.Round(st.LossPct, 1),
                Status = st.Recv == 0 ? "no_response" : st.LossPct >= 5 ? "bad" : st.LossPct >= 1 ? "warn" : "ok"
            });
        }
        return new Cs2RouteSnapshot { MatchId = matchId, T = nowMs, ServerIp = target.Config.Host, Reason = reason, Hops = hops };
    }

    void HandleMatchStarted(Cs2MatchRecord m)
    {
        _lastMatchTargetId = null;
        _matchRtts.Clear();
        _probeLoss = _gameLoss = _jitter = _gameJitter = _iatJitter = default;
        _lastCheckpointAt = 0;
        _latestRoute = null;
        _lastRouteSnapshotAt = 0;
        _hub.Db.SaveCs2Match(m);
        _hub.Bus.Publish(_activeTargetId, "info", "info", $"CS2：开始记录新对局 {m.Map ?? ""} {m.ServerIp ?? ""}".Trim(), toast: true);
    }

    void HandleServerSwitched(Cs2ServerSwitch sw)
    {
        _detector.RecordLifecycleEvent(
            sw.T, _sm.ActiveMatch?.Id, "掉线重连", "info",
            $"同场对局换服：{sw.FromIp}:{sw.FromPort} → {sw.ToIp}:{sw.ToPort}（{sw.Reason}）",
            sw.ToIp, sw.ToPort, sw.ToIsSdr, Config, _ring, () => _logTailer.GetRecentLines(30), () => _latestRoute, null);
    }

    void HandleAnomalyFinalized(Cs2AnomalyEvent ev)
    {
        ev.PcapFile = _pcap.CurrentFile;
        _hub.Db.SaveCs2Anomaly(ev);
        lock (_gate)
        {
            _recentAnomalies.Insert(0, ev);
            if (_recentAnomalies.Count > 30) _recentAnomalies.RemoveAt(_recentAnomalies.Count - 1);
        }
        if (_sm.ActiveMatch is { } m && ev.MatchId == m.Id)
        {
            m.AnomalyIds.Add(ev.Id);
            m.AnomalyCount++;
            m.AnomalyDurationMs += ev.DurationMs;
            if (ev.Type == "延迟突增") m.SpikeCount++;
            if (ev.Severity == "critical") m.Severity = "bad";
            else if (ev.Severity == "warn" && m.Severity == "ok") m.Severity = "warn";
        }
        if (Config.NotifyOnAnomaly && (ev.Severity is "warn" or "critical" || ev.IsManual))
        {
            _hub.Bus.Publish(_activeTargetId, "alert", ev.Severity, $"CS2 {ev.Type}：{ev.Summary}", toast: true);
            NotifyBalloon($"CS2 {ev.Type}", ev.Summary);
        }
    }

    void HandleMatchEnded(Cs2MatchRecord m)
    {
        var target = _lastMatchTargetId != null ? _hub.Targets.Get(_lastMatchTargetId) : null;
        _detector.FlushPending(m.Ended ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Config, _ring,
            () => _logTailer.GetRecentLines(40), () => _latestRoute, a => DiagnoseAnomaly(a, target, m.HasConsoleLogData));

        RefreshMatchAggregates(m, target);
        var samples = _hub.Db.GetCs2MatchSamples(m.Id);
        var routes = _hub.Db.GetCs2MatchRoutes(m.Id);
        var anomalies = _hub.Db.QueryCs2Anomalies(matchId: m.Id, limit: 500);
        var winAll = Cs2TelemetryRingBuffer.Summarize(samples);
        var pathDiag = target != null ? _hub.Diagnosis.ForTarget(target, m.Started, m.Ended ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) : null;
        var gwLosses = samples.Where(x => x.GatewayLossPct.HasValue).Select(x => x.GatewayLossPct!.Value).ToList();
        var refLosses = samples.Where(x => x.ReferenceLossPct.HasValue).Select(x => x.ReferenceLossPct!.Value).ToList();
        m.Diagnosis = Cs2FaultLocator.Diagnose(
            winAll, pathDiag, m.ProbeStatus, m.IsSdr,
            samples.Sum(x => x.NicRxErrorsDelta + x.NicTxErrorsDelta + x.NicRxDiscardsDelta + x.NicTxDiscardsDelta),
            gwLosses.Count > 0 ? Math.Round(gwLosses.Average(), 2) : null,
            winAll.AvgGatewayRttMs,
            refLosses.Count > 0 ? Math.Round(refLosses.Average(), 2) : null,
            winAll.AvgReferenceRttMs,
            m.HasConsoleLogData);

        // 自动生成并落盘离线 HTML 诊断报告
        try
        {
            Directory.CreateDirectory(AppPaths.ReportsDir);
            var reportPath = Path.Combine(AppPaths.ReportsDir, $"{m.Id}.html");
            File.WriteAllText(reportPath, Cs2ReportGenerator.BuildHtml(m, samples, routes, anomalies));
            m.ReportPath = reportPath;
        }
        catch { }

        _hub.Db.SaveCs2Match(m);

        // 退出对局后暂停自动探测避免空耗带宽
        if (target != null && Owned(target.Config) && !target.Config.Paused) { target.Pause(true); _hub.Targets.Persist(target); }

        if (Config.NotifyOnMatchEnd)
        {
            var msg = $"对局结束（{m.Map ?? "未知地图"} · {m.QualityGrade}），已生成中文诊断报告。";
            _hub.Bus.Publish(null, "info", m.Severity == "bad" ? "warn" : "info", $"CS2 {msg}", toast: true);
            NotifyBalloon("CS2 对局报告已生成", msg);
        }
    }

    void RefreshMatchAggregates(Cs2MatchRecord m, TargetRunner? target)
    {
        if (m.SampleCount == 0) return;
        var rtts = _matchRtts;
        rtts.Sort();
        if (rtts.Count > 0)
        {
            m.AvgRttMs = Math.Round(rtts.Average(), 2);
            m.MinRttMs = Math.Round(rtts[0], 2);
            m.MaxRttMs = Math.Round(rtts[^1], 2);
            m.P95RttMs = Math.Round(Percentile(rtts, 0.95), 2);
            m.P99RttMs = Math.Round(Percentile(rtts, 0.99), 2);
        }

        m.ProbeStatus = target?.DestinationProbeStatus() ?? m.ProbeStatus;
        m.AvgProbeLossPct = _probeLoss.Value;
        m.AvgGameLossPct = _gameLoss.Value;
        m.AvgJitterMs = _jitter.Value;
        m.AvgGameJitterMs = _gameJitter.Value;
        m.AvgUdpIatJitterMs = _iatJitter.Value;

        double hours = Math.Max(0.1, m.DurationMs / 3_600_000.0);
        var effLoss = m.AvgGameLossPct ?? (m.ProbeStatus == "icmp_restricted" ? null : m.AvgProbeLossPct);
        var (score, grade) = Cs2ServerStats.ComputeScore(m.AvgRttMs, effLoss, m.AvgJitterMs, m.AnomalyCount / hours, m.SampleCount);
        m.QualityGrade = grade;
        m.QualityScore = score > 0 ? score : null;
    }

    static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        int idx = Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    public Cs2DataSourceStatus GetDataSourceStatus()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool elevated = Elevation.IsElevated();
        var capJson = JsonSerializer.SerializeToElement(_hub.Apps.Capture);
        bool etw = capJson.TryGetProperty("live", out var l) && l.GetBoolean();
        string? etwErr = capJson.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

        _cs2Dir ??= Cs2GsiListener.DetectCs2Dir();
        var gsiCfgPath = Cs2GsiListener.GetCfgPath(_cs2Dir);
        bool gsiInstalled = gsiCfgPath != null && File.Exists(gsiCfgPath);
        var gsiLatest = _gsi.Latest;
        bool gsiActive = gsiLatest != null && now - gsiLatest.ReceivedAt <= 60_000;

        var logPath = Cs2ConsoleLogTailer.ResolveDefaultPath(_cs2Dir, Config.CustomConsoleLogPath);
        bool logExists = logPath != null && File.Exists(logPath);
        var logLatest = logExists && Config.ReadConsoleLog ? _logTailer.Fresh(now) : null;
        bool gameTelOk = logLatest != null && (logLatest.GameReportedLossPct.HasValue || logLatest.TickMissCount.HasValue || logLatest.CommandDropCount.HasValue);

        string level = !elevated || !etw ? "D" : (gsiInstalled || gsiActive) && gameTelOk ? "A" : (gsiInstalled || gsiActive) ? "B" : "C";
        return new Cs2DataSourceStatus
        {
            Level = level,
            Elevated = elevated,
            EtwActive = etw,
            EtwNote = etw ? "ETW 内核网络事件实时采集中" : (etwErr ?? "需要管理员权限开启 UDP 实时流量采集"),
            GsiInstalled = gsiInstalled,
            GsiActive = gsiActive,
            GsiLastEventAt = gsiLatest?.ReceivedAt,
            GsiConfigPath = gsiCfgPath,
            ConsoleLogAvailable = logExists,
            ConsoleLogActive = logExists && Config.ReadConsoleLog && !_idleMode && _logTailer.FileExists,
            ConsoleLogPath = logPath,
            ConsoleLogNote = logExists ? "检测到 console.log（纯只读追踪）" : "未检测到 console.log（可选：自行在 Steam 启动选项添加 -condebug）",
            GameTelemetryAvailable = gameTelOk,
            Cs2InstallDir = _cs2Dir,
            PcapEnabled = Config.EnablePcap
        };
    }

    public object GetLiveSnapshot()
    {
        lock (_gate)
        {
            var curve = _ring.Snapshot(180);
            var target = _activeTargetId != null ? _hub.Targets.Get(_activeTargetId) : null;
            return new
            {
                enabled = _cfg.Enabled,
                idleMode = _idleMode,
                cs2Running = _cs2Running,
                matchState = _sm.State.ToString(),
                activeMatch = _sm.ActiveMatch,
                primary = _primary,
                endpointUncertain = _endpointUncertain,
                endpointUncertaintyReason = _endpointUncertaintyReason,
                candidates = _candidates,
                latestSample = _latestSample,
                baselineRttMs = _detector.CurrentBaselineRttMs is double b ? Math.Round(b, 1) : (double?)null,
                diagnosis = _latestDiag,
                latestRoute = _latestRoute,
                targetId = _activeTargetId,
                targetSummary = target?.Summary(),
                dataSource = GetDataSourceStatus(),
                gsi = _gsi.Latest,
                recentAnomalies = _recentAnomalies.Take(10).ToList(),
                curve,
                autoStart = Cs2TrayService.IsAutoStartEnabled(),
                ringBufferCount = _ring.Count,
                ringBufferCapacity = _ring.Capacity,
                sampleIntervalMs = _cfg.SampleIntervalMs,
                serverFormula = Cs2ServerStats.FormulaDescription
            };
        }
    }

    public object GetStorageInfo()
    {
        long total = 0, dbBytes = 0, reportBytes = 0, pcapBytes = 0;
        long SafeDir(string d) => Directory.Exists(d) ? new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0;
        try
        {
            total = SafeDir(AppPaths.DataDir);
            if (File.Exists(AppPaths.DbPath)) dbBytes = new FileInfo(AppPaths.DbPath).Length;
            reportBytes = SafeDir(AppPaths.ReportsDir);
            pcapBytes = SafeDir(AppPaths.PcapDir);
        }
        catch { }
        return new
        {
            dataDir = AppPaths.DataDir,
            dbPath = AppPaths.DbPath,
            totalMb = Math.Round(total / (1024.0 * 1024.0), 2),
            dbMb = Math.Round(dbBytes / (1024.0 * 1024.0), 2),
            reportsMb = Math.Round(reportBytes / (1024.0 * 1024.0), 2),
            pcapMb = Math.Round(pcapBytes / (1024.0 * 1024.0), 2),
            maxStorageMb = Config.MaxStorageMb,
            retentionDays = Config.RetentionDays,
            matchCount = _hub.Db.QueryCs2Matches(limit: 1000).Count,
            anomalyCount = _hub.Db.QueryCs2Anomalies(limit: 1000).Count,
            schemaVersion = _hub.Db.GetSchemaVersion()
        };
    }

    public object CleanupStorage(int? retentionDays)
    {
        int days = Math.Clamp(retentionDays ?? Config.RetentionDays, 1, 3650);
        int removedMatches = _hub.Db.PurgeCs2ByDays(days, AppPaths.ReportsDir);
        int removedSamples = _hub.Db.Purge(_hub.Settings.Current.RetentionDays);
        int removedByQuota = EnforceMaxStorageQuota(Config.MaxStorageMb);
        _hub.Db.Vacuum();
        return new { removedMatches, removedByQuota, removedSamples, retentionDays = days, maxStorageMb = Config.MaxStorageMb };
    }

    int EnforceMaxStorageQuota(int maxMb)
    {
        long maxBytes = Math.Max(100, maxMb) * 1024L * 1024L;
        return _hub.Db.EnforceCs2Quota(maxBytes, AppPaths.ReportsDir);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(3)); } catch { }
        _sm.ForceClose(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "TraceMe 正常关闭");
        PauseOwnedTargets();
        _pcap.Dispose();
        _tray?.Dispose();
    }
}
