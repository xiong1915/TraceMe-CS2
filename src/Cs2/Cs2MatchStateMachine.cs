namespace TraceMe.Cs2;

/// <summary>
/// CS2 对局生命周期状态机：
/// 融合 cs2.exe 进程 + GSI（主状态源）+ 主选 UDP 端点变化 + 可选控制台日志。
/// 支持多场独立切分、同场断线重连合并、换服时间线记录及无 GSI 降级边界待确认标注。
/// </summary>
public sealed class Cs2MatchStateMachine
{
    public Cs2MatchState State { get; private set; } = Cs2MatchState.Idle;
    public Cs2MatchRecord? ActiveMatch { get; private set; }

    public event Action<Cs2MatchRecord>? OnMatchStarted;
    public event Action<Cs2MatchRecord>? OnMatchEnded;
    public event Action<Cs2MatchTransition>? OnTransition;
    public event Action<Cs2ServerSwitch>? OnServerSwitched;

    bool _wasProcessRunning;
    long? _serverLostAt;
    long? _lastMatchEndedAt;
    string? _lastMapName;
    string? _lastServerIp;
    int? _lastServerPort;
    bool _lastIsSdr;
    string? _lastEndedMap;
    int? _lastEndedCtScore;
    int? _lastEndedTScore;

    public void Step(
        long nowMs,
        bool processRunning,
        Cs2CandidateEndpoint? primaryEndpoint,
        Cs2GsiSnapshot? gsi,
        Cs2Settings settings,
        bool gsiFresh)
    {
        if (!processRunning)
        {
            if (_wasProcessRunning)
            {
                Transition(nowMs, Cs2MatchState.GameExited, "cs2.exe 进程已退出", primaryEndpoint?.Ip, primaryEndpoint?.Port);
                if (ActiveMatch != null) CloseActiveMatch(nowMs, "left", "游戏退出，对局会话自动结束");
            }
            _wasProcessRunning = false;
            State = Cs2MatchState.Idle;
            _serverLostAt = null;
            return;
        }

        if (!_wasProcessRunning)
        {
            _wasProcessRunning = true;
            Transition(nowMs, Cs2MatchState.GameStarted, "检测到 cs2.exe 启动", null, null);
        }

        bool hasEndpoint = primaryEndpoint != null && primaryEndpoint.Active;
        bool hasGsiMap = gsiFresh && gsi != null && !string.IsNullOrWhiteSpace(gsi.MapName);
        string? gsiPhase = hasGsiMap ? gsi!.MapPhase?.ToLowerInvariant() : null;
        bool inMenu = gsiFresh && gsi?.PlayerActivity == "menu" && !hasGsiMap;

        // 1) GSI 明确报告 gameover -> 结束当前对局
        if (gsiPhase == "gameover")
        {
            if (ActiveMatch != null)
            {
                ApplyGsiFields(ActiveMatch, gsi!);
                string res = InferResult(gsi!);
                Transition(nowMs, Cs2MatchState.MatchEnded, $"GSI 报告对局结束 ({gsi!.MapName} {gsi.ScoreCt}:{gsi.ScoreT})", primaryEndpoint?.Ip, primaryEndpoint?.Port);
                CloseActiveMatch(nowMs, res, "比赛正常结束");
                _lastEndedMap = gsi.MapName;
                _lastEndedCtScore = gsi.ScoreCt;
                _lastEndedTScore = gsi.ScoreT;
                _lastMatchEndedAt = nowMs;
            }
            else
            {
                State = Cs2MatchState.MatchEnded;
            }
            return;
        }

        // 2) GSI 处于主菜单且无活跃对局端点
        if (inMenu && !hasEndpoint)
        {
            if (ActiveMatch != null && _serverLostAt == null)
            {
                _serverLostAt = nowMs;
                ActiveMatch.DisconnectCount++;
                Transition(nowMs, Cs2MatchState.Disconnected, "玩家返回主菜单，对局连接中断", _lastServerIp, _lastServerPort);
            }
            else if (ActiveMatch != null && _serverLostAt is long lost && nowMs - lost > settings.ReconnectWindowSeconds * 1000L)
            {
                Transition(nowMs, Cs2MatchState.LeftMatch, "超出重连窗口，判定为退出对局", _lastServerIp, _lastServerPort);
                CloseActiveMatch(nowMs, "left", "退出比赛且未在重连窗口内返回");
            }
            else if (ActiveMatch == null)
            {
                if (State != Cs2MatchState.MainMenu)
                    Transition(nowMs, Cs2MatchState.MainMenu, "GSI 报告位于主菜单", null, null);
            }
            return;
        }

        // 3) 检测到新的 GSI 地图（单次 cs2.exe 连续打多场，必须切分！）
        if (ActiveMatch != null && hasGsiMap && !string.IsNullOrEmpty(ActiveMatch.Map) &&
            !string.Equals(ActiveMatch.Map, gsi!.MapName, StringComparison.OrdinalIgnoreCase))
        {
            Transition(nowMs, Cs2MatchState.MatchEnded, $"地图切换 ({ActiveMatch.Map} → {gsi.MapName})，切分上一场对局", primaryEndpoint?.Ip, primaryEndpoint?.Port);
            CloseActiveMatch(nowMs, "unknown", "切换地图，自动切分为独立对局");
        }

        // 4) 有活跃 UDP 端点或 GSI 处于热身/正式对局
        if (hasEndpoint || (hasGsiMap && gsiPhase is "warmup" or "live" or "intermission"))
        {
            // 若刚结束一场且仍在同一个 gameover 地图的尾声，不立即误开新局
            if (ActiveMatch == null && _lastMatchEndedAt is long endedAt && nowMs - endedAt < 15_000 &&
                hasGsiMap && gsi!.MapName == _lastEndedMap && gsi.ScoreCt == _lastEndedCtScore && gsi.ScoreT == _lastEndedTScore &&
                gsiPhase is not "warmup")
            {
                return;
            }

            if (ActiveMatch == null)
            {
                StartNewMatch(nowMs, primaryEndpoint, gsi, gsiFresh);
                _serverLostAt = null;
            }
            else
            {
                // 断线后在窗口内重新出现连接 -> 合并入原对局并记录重连
                if (_serverLostAt != null)
                {
                    ActiveMatch.ReconnectCount++;
                    long outage = Math.Max(0, nowMs - _serverLostAt.Value);
                    ActiveMatch.OutageCount++;
                    ActiveMatch.OutageDurationMs += outage;
                    _serverLostAt = null;
                    Transition(nowMs, Cs2MatchState.Reconnecting, $"中断 {outage / 1000.0:0.0}s 后重新连接，归并入原对局", primaryEndpoint?.Ip, primaryEndpoint?.Port);
                }

                // 换服检测（同场内 IP 或端口变化，如 SDR 中继切换）
                if (hasEndpoint && (_lastServerIp != null && (primaryEndpoint!.Ip != _lastServerIp || primaryEndpoint.Port != _lastServerPort)))
                {
                    var sw = new Cs2ServerSwitch
                    {
                        T = nowMs,
                        FromIp = _lastServerIp,
                        FromPort = _lastServerPort,
                        FromIsSdr = _lastIsSdr,
                        ToIp = primaryEndpoint.Ip,
                        ToPort = primaryEndpoint.Port,
                        ToIsSdr = primaryEndpoint.IsSdr,
                        Reason = primaryEndpoint.IsSdr || _lastIsSdr ? "SDR 中继/节点切换" : "服务器端点变更"
                    };
                    ActiveMatch.ServerSwitches.Add(sw);
                    ApplyEndpointFields(ActiveMatch, primaryEndpoint);
                    Transition(nowMs, Cs2MatchState.ServerSwitched, $"换服: {sw.FromIp}:{sw.FromPort} → {sw.ToIp}:{sw.ToPort}", sw.ToIp, sw.ToPort);
                    OnServerSwitched?.Invoke(sw);
                }
                else if (hasEndpoint && ActiveMatch.ServerIp == null)
                {
                    ApplyEndpointFields(ActiveMatch, primaryEndpoint!);
                }
                else if (hasEndpoint)
                {
                    // 刷新最新置信度/ASN/运营商元数据
                    if (primaryEndpoint!.Confidence >= ActiveMatch.ServerConfidence)
                        ApplyEndpointFields(ActiveMatch, primaryEndpoint);
                }

                if (hasGsiMap)
                {
                    bool roundChanged = ActiveMatch.ScoreCt != gsi!.ScoreCt || ActiveMatch.ScoreT != gsi.ScoreT;
                    var prevMap = ActiveMatch.Map;
                    ApplyGsiFields(ActiveMatch, gsi);
                    if (gsiPhase == "warmup" && State != Cs2MatchState.Warmup)
                        Transition(nowMs, Cs2MatchState.Warmup, $"进入热身 ({gsi.MapName})", primaryEndpoint?.Ip, primaryEndpoint?.Port);
                    else if (gsiPhase is "live" or "intermission")
                    {
                        if (State != Cs2MatchState.LiveMatch && State != Cs2MatchState.RoundChanged)
                            Transition(nowMs, Cs2MatchState.LiveMatch, $"进入正式比赛 ({gsi.MapName})", primaryEndpoint?.Ip, primaryEndpoint?.Port);
                        else if (roundChanged && prevMap != null)
                            Transition(nowMs, Cs2MatchState.RoundChanged, $"回合更新 ({gsi.ScoreCt}:{gsi.ScoreT})", primaryEndpoint?.Ip, primaryEndpoint?.Port);
                    }
                }
                else if (hasEndpoint && State is Cs2MatchState.GameStarted or Cs2MatchState.MainMenu or Cs2MatchState.Matching or Cs2MatchState.Connecting)
                {
                    Transition(nowMs, Cs2MatchState.LiveMatch, "检测到持续活跃 CS2 UDP 端点（无 GSI，边界待确认）", primaryEndpoint!.Ip, primaryEndpoint.Port);
                }
            }

            if (hasEndpoint)
            {
                _lastServerIp = primaryEndpoint!.Ip;
                _lastServerPort = primaryEndpoint.Port;
                _lastIsSdr = primaryEndpoint.IsSdr;
            }
            if (hasGsiMap) _lastMapName = gsi!.MapName;
            return;
        }

        // 5) 活跃对局中但主端点暂时消失 -> 进入断线等待重连窗
        if (ActiveMatch != null)
        {
            if (_serverLostAt == null)
            {
                _serverLostAt = nowMs;
                ActiveMatch.DisconnectCount++;
                Transition(nowMs, Cs2MatchState.Disconnected, "未检测到活跃游戏 UDP 流，等待重连窗口", _lastServerIp, _lastServerPort);
            }
            else if (nowMs - _serverLostAt.Value >= settings.ReconnectWindowSeconds * 1000L)
            {
                Transition(nowMs, Cs2MatchState.LeftMatch, $"连续 {settings.ReconnectWindowSeconds}s 无对局连接，自动结束会话", _lastServerIp, _lastServerPort);
                CloseActiveMatch(nowMs, "left", "长时间断线未重连");
            }
        }
        else if (State == Cs2MatchState.GameStarted)
        {
            Transition(nowMs, Cs2MatchState.MainMenu, "等待进入服务器", null, null);
        }
    }

    public void NotifyDisconnectFromLog(long nowMs, string line)
    {
        if (ActiveMatch == null || _serverLostAt != null) return;
        _serverLostAt = nowMs;
        ActiveMatch.DisconnectCount++;
        Transition(nowMs, Cs2MatchState.Disconnected, "控制台日志检测到断线事件", _lastServerIp, _lastServerPort);
    }

    public void ForceClose(long nowMs, string reason)
    {
        if (ActiveMatch != null) CloseActiveMatch(nowMs, "left", reason);
        State = Cs2MatchState.Idle;
    }

    void StartNewMatch(long nowMs, Cs2CandidateEndpoint? ep, Cs2GsiSnapshot? gsi, bool gsiFresh)
    {
        var m = new Cs2MatchRecord
        {
            Started = nowMs,
            Status = "active",
            HasGsiData = gsiFresh && gsi != null && gsi.RawAvailable,
            BoundaryUncertain = !(gsiFresh && gsi != null && !string.IsNullOrWhiteSpace(gsi.MapName))
        };
        if (m.BoundaryUncertain)
            m.UncertaintyNote = "对局边界待确认（未收到 GSI 地图/阶段信号，当前仅依据 UDP 连接生命周期切分）";
        if (ep != null)
        {
            ApplyEndpointFields(m, ep);
            _lastServerIp = ep.Ip;
            _lastServerPort = ep.Port;
            _lastIsSdr = ep.IsSdr;
        }
        if (gsiFresh && gsi != null) ApplyGsiFields(m, gsi);

        ActiveMatch = m;
        var targetState = gsi?.MapPhase?.ToLowerInvariant() switch
        {
            "warmup" => Cs2MatchState.Warmup,
            "live" or "intermission" => Cs2MatchState.LiveMatch,
            _ => Cs2MatchState.Connecting
        };
        Transition(nowMs, targetState, $"开始记录新对局 {(m.Map ?? "")} {(m.ServerIp != null ? m.ServerIp + ":" + m.ServerPort : "")}".Trim(), m.ServerIp, m.ServerPort);
        OnMatchStarted?.Invoke(m);
    }

    void CloseActiveMatch(long nowMs, string result, string reason)
    {
        var m = ActiveMatch;
        if (m == null) return;
        m.Ended = nowMs;
        if (m.Result == "unknown") m.Result = result;
        m.Status = m.BoundaryUncertain ? "uncertain" : "ended";
        m.Transitions.Add(new Cs2MatchTransition
        {
            T = nowMs, From = State.ToString(), To = m.Status, Reason = reason, ServerIp = m.ServerIp, ServerPort = m.ServerPort
        });
        ActiveMatch = null;
        _serverLostAt = null;
        _lastServerIp = null;
        _lastServerPort = null;
        OnMatchEnded?.Invoke(m);
    }

    void Transition(long nowMs, Cs2MatchState next, string reason, string? ip, int? port)
    {
        var prev = State;
        State = next;
        var tr = new Cs2MatchTransition { T = nowMs, From = prev.ToString(), To = next.ToString(), Reason = reason, ServerIp = ip, ServerPort = port };
        ActiveMatch?.Transitions.Add(tr);
        OnTransition?.Invoke(tr);
    }

    static void ApplyEndpointFields(Cs2MatchRecord m, Cs2CandidateEndpoint ep)
    {
        m.ServerIp = ep.Ip;
        m.ServerPort = ep.Port;
        m.EndpointType = ep.Type;
        m.IsSdr = ep.IsSdr;
        m.ServerConfidence = ep.Confidence;
        m.ServerEvidence = ep.Evidence.ToList();
        m.ReverseDns = ep.ReverseDns;
        m.Asn = ep.Asn;
        m.Isp = ep.Isp;
        m.Region = ep.Region;
    }

    static void ApplyGsiFields(Cs2MatchRecord m, Cs2GsiSnapshot gsi)
    {
        m.HasGsiData = true;
        if (!string.IsNullOrWhiteSpace(gsi.MapName)) m.Map = gsi.MapName;
        if (!string.IsNullOrWhiteSpace(gsi.Mode)) m.Mode = gsi.Mode;
        if (gsi.ScoreCt.HasValue) m.ScoreCt = gsi.ScoreCt;
        if (gsi.ScoreT.HasValue) m.ScoreT = gsi.ScoreT;
        if (!string.IsNullOrWhiteSpace(gsi.MapName) && m.BoundaryUncertain)
        {
            m.BoundaryUncertain = false;
            m.UncertaintyNote = null;
        }
    }

    static string InferResult(Cs2GsiSnapshot gsi)
    {
        if (gsi.ScoreCt == null || gsi.ScoreT == null) return "unknown";
        if (gsi.ScoreCt == gsi.ScoreT) return "tie";
        if (string.Equals(gsi.PlayerTeam, "CT", StringComparison.OrdinalIgnoreCase))
            return gsi.ScoreCt > gsi.ScoreT ? "win" : "loss";
        if (string.Equals(gsi.PlayerTeam, "T", StringComparison.OrdinalIgnoreCase))
            return gsi.ScoreT > gsi.ScoreCt ? "win" : "loss";
        return "unknown";
    }
}
