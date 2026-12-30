namespace TraceMe.Cs2;

/// <summary>端点类型：严格区分直连游戏服、SDR 中继与其他后台连接。</summary>
public enum Cs2EndpointType
{
    Unknown,
    DirectServer,
    SdrRelay,
    SteamService,
    PerfectWorldBackend,
    Voice
}

/// <summary>CS2 对局生命周期状态机枚举。</summary>
public enum Cs2MatchState
{
    Idle,
    GameStarted,
    MainMenu,
    Matching,
    Connecting,
    Warmup,
    LiveMatch,
    RoundChanged,
    Disconnected,
    Reconnecting,
    MatchEnded,
    LeftMatch,
    ServerSwitched,
    GameExited
}

/// <summary>CS2 专项监测设置（存储在 settings 表 cs2_config 键中）。</summary>
public sealed class Cs2Settings
{
    public bool Enabled { get; set; } = true;
    /// <summary>监测态采样间隔（毫秒），默认 1000ms (1 Hz)。</summary>
    public int SampleIntervalMs { get; set; } = 1000;
    /// <summary>闲置态进程轮询间隔（毫秒），默认 3000ms。</summary>
    public int IdlePollMs { get; set; } = 3000;
    /// <summary>是否启用可选控制台日志只读追踪（需用户自行在 Steam 中添加 -condebug）。</summary>
    public bool ReadConsoleLog { get; set; } = true;
    /// <summary>可选手动指定的 console.log 路径。</summary>
    public string? CustomConsoleLogPath { get; set; }
    /// <summary>国内参考目标 IP，用于区分骨干/跨网与单服问题。</summary>
    public string ReferenceHost { get; set; } = "223.5.5.5";
    /// <summary>是否探测本机默认网关。</summary>
    public bool ProbeGateway { get; set; } = true;
    /// <summary>是否启用可选 PCAPNG 轻量元数据抓包（默认关闭）。</summary>
    public bool EnablePcap { get; set; } = false;
    /// <summary>PCAPNG 总空间上限（MB）。</summary>
    public int PcapMaxMb { get; set; } = 100;
    /// <summary>历史对局保留天数。</summary>
    public int RetentionDays { get; set; } = 30;
    /// <summary>数据目录总空间上限（MB）。</summary>
    public int MaxStorageMb { get; set; } = 1024;
    /// <summary>异常触发/对局结束桌面通知开关。</summary>
    public bool NotifyOnAnomaly { get; set; } = true;
    public bool NotifyOnMatchEnd { get; set; } = true;
    /// <summary>最小化到系统托盘（启动时挂载原生 Win32 托盘图标）。</summary>
    public bool EnableTray { get; set; } = true;
    /// <summary>可选开机自启（默认关闭，需用户主动开启）。</summary>
    public bool AutoStart { get; set; } = false;
    /// <summary>自动创建的 CS2 路由探测方法（icmp / udp / tcp）。</summary>
    public string TraceMethod { get; set; } = "icmp";
    /// <summary>动态基线与异常阈值。</summary>
    public double LatencySpikeDeltaMs { get; set; } = 25;
    public double LatencySpikeRatio { get; set; } = 1.8;
    public double HighLatencyMs { get; set; } = 75;
    public double ProbeLossWarnPct { get; set; } = 2.0;
    public double GameLossWarnPct { get; set; } = 1.0;
    public double JitterWarnMs { get; set; } = 12.0;
    public double UdpIatGapWarnMs { get; set; } = 80.0;
    public int AnomalySustainSeconds { get; set; } = 3;
    /// <summary>断线重连合并窗口（秒）。</summary>
    public int ReconnectWindowSeconds { get; set; } = 300;
    /// <summary>环形缓冲区容量（秒 @ 1Hz）。</summary>
    public int RingBufferSeconds { get; set; } = 600;
    /// <summary>取证前后上下文窗口（秒）。</summary>
    public int EvidencePreSeconds { get; set; } = 30;
    public int EvidencePostSeconds { get; set; } = 20;

    public Cs2Settings Normalize()
    {
        SampleIntervalMs = Math.Clamp(SampleIntervalMs, 1000, 10_000);
        IdlePollMs = Math.Clamp(IdlePollMs, 1000, 15_000);
        PcapMaxMb = Math.Clamp(PcapMaxMb, 10, 2048);
        RetentionDays = Math.Clamp(RetentionDays, 1, 3650);
        MaxStorageMb = Math.Clamp(MaxStorageMb, 100, 50_000);
        TraceMethod = TraceMethod is "icmp" or "udp" or "tcp" ? TraceMethod : "icmp";
        LatencySpikeDeltaMs = Math.Clamp(LatencySpikeDeltaMs, 5, 500);
        LatencySpikeRatio = Math.Clamp(LatencySpikeRatio, 1.1, 10);
        HighLatencyMs = Math.Clamp(HighLatencyMs, 20, 500);
        ProbeLossWarnPct = Math.Clamp(ProbeLossWarnPct, 0.1, 100);
        GameLossWarnPct = Math.Clamp(GameLossWarnPct, 0.1, 100);
        JitterWarnMs = Math.Clamp(JitterWarnMs, 2, 200);
        UdpIatGapWarnMs = Math.Clamp(UdpIatGapWarnMs, 25, 500);
        AnomalySustainSeconds = Math.Clamp(AnomalySustainSeconds, 1, 60);
        ReconnectWindowSeconds = Math.Clamp(ReconnectWindowSeconds, 30, 1800);
        RingBufferSeconds = Math.Clamp(RingBufferSeconds, 120, 1800);
        EvidencePreSeconds = Math.Clamp(EvidencePreSeconds, 10, 120);
        EvidencePostSeconds = Math.Clamp(EvidencePostSeconds, 5, 60);
        if (string.IsNullOrWhiteSpace(ReferenceHost)) ReferenceHost = "223.5.5.5";
        return this;
    }
}

/// <summary>数据源就绪状态（严格区分可用与不可用/未启用）。</summary>
public sealed class Cs2DataSourceStatus
{
    /// <summary>A / B / C / D</summary>
    public string Level { get; set; } = "D";
    public bool Elevated { get; set; }
    public bool EtwActive { get; set; }
    public string? EtwNote { get; set; }
    public bool GsiInstalled { get; set; }
    public bool GsiActive { get; set; }
    public long? GsiLastEventAt { get; set; }
    public string? GsiConfigPath { get; set; }
    public bool ConsoleLogAvailable { get; set; }
    public bool ConsoleLogActive { get; set; }
    public string? ConsoleLogPath { get; set; }
    public string? ConsoleLogNote { get; set; }
    public bool GameTelemetryAvailable { get; set; }
    public string? Cs2InstallDir { get; set; }
    public bool PcapEnabled { get; set; }
    public string PcapModeNote { get; set; } = "默认关闭；开启后仅保存 ETW 元数据合成的 PCAPNG 包头（不含游戏负载）";
}

/// <summary>单个候选端点及识别依据。</summary>
public sealed class Cs2CandidateEndpoint
{
    public string Ip { get; set; } = "";
    public int Port { get; set; }
    public string Proto { get; set; } = "UDP";
    public string Family { get; set; } = "IPv4";
    public Cs2EndpointType Type { get; set; } = Cs2EndpointType.Unknown;
    public bool IsSdr { get; set; }
    public double Confidence { get; set; }
    public bool Active { get; set; }
    public double BpsIn { get; set; }
    public double BpsOut { get; set; }
    public double PpsIn { get; set; }
    public double PpsOut { get; set; }
    public long FirstSeen { get; set; }
    public long LastSeen { get; set; }
    public double DurationSeconds { get; set; }
    public string? ReverseDns { get; set; }
    public string? Asn { get; set; }
    public string? Isp { get; set; }
    public string? Region { get; set; }
    public double? UdpIatMeanMs { get; set; }
    public double? UdpIatJitterMs { get; set; }
    public double? UdpIatMaxGapMs { get; set; }
    public int UdpIatAnomalyCount { get; set; }
    public List<string> Evidence { get; set; } = new();
}

/// <summary>CS2 GSI 解析后的实时状态快照。</summary>
public sealed class Cs2GsiSnapshot
{
    public long ReceivedAt { get; set; }
    public string? MapName { get; set; }
    public string? Mode { get; set; }
    public string? MapPhase { get; set; } // warmup | live | intermission | gameover
    public int? Round { get; set; }
    public string? RoundPhase { get; set; } // live | freezetime | over
    public int? ScoreCt { get; set; }
    public int? ScoreT { get; set; }
    public string? PlayerActivity { get; set; } // menu | playing | textinput
    public string? PlayerTeam { get; set; }
    public string? ServerAddressHint { get; set; }
    public bool RawAvailable => ReceivedAt > 0;
}

/// <summary>可选控制台日志解析出的最新游戏自身遥测（未启用时字段保持 null）。</summary>
public sealed class Cs2GameTelemetry
{
    public long UpdatedAt { get; set; }
    public double? GameReportedLossPct { get; set; }
    public double? GameReportedJitterMs { get; set; }
    public double? GameReportedPingMs { get; set; }
    public int? TickMissCount { get; set; }
    public int? CommandDropCount { get; set; }
    public string? LastServerIp { get; set; }
    public int? LastServerPort { get; set; }
    public bool? IsSdrHint { get; set; }
    public string? SdrRelayPop { get; set; }
    public string? RawLine { get; set; }
}

/// <summary>
/// 1Hz 全维采样帧（用于环形缓冲区与时序落盘）。
/// 严格区分：主动探测丢包 / 游戏报告丢包 / Tick 遗漏 / 指令遗漏 / UDP 到达间隔异常。
/// </summary>
public sealed class Cs2TelemetrySample
{
    public long T { get; set; }
    public string? ServerIp { get; set; }
    public int? ServerPort { get; set; }
    public bool? IsSdr { get; set; }
    // 主动探测指标
    public double? ProbeRttMs { get; set; }
    public double? ProbeJitterMs { get; set; }
    public double? ProbeLossPct { get; set; }
    /// <summary>ok | icmp_restricted | no_response | unknown</summary>
    public string ProbeStatus { get; set; } = "unknown";
    // 本地网关 & 网卡 & 参考目标
    public string? GatewayIp { get; set; }
    public double? GatewayRttMs { get; set; }
    public double? GatewayLossPct { get; set; }
    public string? ReferenceIp { get; set; }
    public double? ReferenceRttMs { get; set; }
    public double? ReferenceLossPct { get; set; }
    public long NicRxErrorsDelta { get; set; }
    public long NicTxErrorsDelta { get; set; }
    public long NicRxDiscardsDelta { get; set; }
    public long NicTxDiscardsDelta { get; set; }
    public string? NicName { get; set; }
    // UDP 流量特征（绝对不反推为丢包率）
    public double? UdpBpsIn { get; set; }
    public double? UdpBpsOut { get; set; }
    public double? UdpPpsIn { get; set; }
    public double? UdpPpsOut { get; set; }
    public double? UdpIatMeanMs { get; set; }
    public double? UdpIatJitterMs { get; set; }
    public double? UdpIatMaxGapMs { get; set; }
    public int? UdpIatAnomalyCount { get; set; }
    // 游戏自身遥测（无数据源时保持 null = 不可用）
    public double? GameReportedLossPct { get; set; }
    public double? GameReportedJitterMs { get; set; }
    public double? GameReportedPingMs { get; set; }
    public int? TickMissCount { get; set; }
    public int? CommandDropCount { get; set; }
    // 状态上下文
    public string MatchState { get; set; } = "Idle";
    public string? MapName { get; set; }
    public int? Round { get; set; }
    public bool RouteChanged { get; set; }
}

/// <summary>状态转换时间线条目。</summary>
public sealed class Cs2MatchTransition
{
    public long T { get; set; }
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? ServerIp { get; set; }
    public int? ServerPort { get; set; }
}

/// <summary>换服记录。</summary>
public sealed class Cs2ServerSwitch
{
    public long T { get; set; }
    public string? FromIp { get; set; }
    public int? FromPort { get; set; }
    public bool? FromIsSdr { get; set; }
    public string ToIp { get; set; } = "";
    public int ToPort { get; set; }
    public bool ToIsSdr { get; set; }
    public string Reason { get; set; } = "";
}

/// <summary>逐跳路由快照。</summary>
public sealed class Cs2RouteHopSnapshot
{
    public int Hop { get; set; }
    public string? Ip { get; set; }
    public string? Name { get; set; }
    public string? Asn { get; set; }
    public string? Isp { get; set; }
    public string? Region { get; set; }
    public double? AvgMs { get; set; }
    public double? LastMs { get; set; }
    public double? LossPct { get; set; }
    public string Status { get; set; } = "unknown";
}

public sealed class Cs2RouteSnapshot
{
    public long Id { get; set; }
    public string? MatchId { get; set; }
    public long T { get; set; }
    public string? ServerIp { get; set; }
    public string Reason { get; set; } = "periodic";
    public List<Cs2RouteHopSnapshot> Hops { get; set; } = new();
}

/// <summary>多源网络故障定位结论（严格附带证据 + 判断依据 + 可信度 + 未排除项）。</summary>
public sealed class Cs2FaultDiagnosis
{
    /// <summary>本地电脑 | 本地网卡 | 路由器 | 局域网 | 运营商接入 | 运营商骨干 | 跨网互联 | 中间路由 | 游戏中继 | 游戏服务器 | 正常 | 无法确定</summary>
    public string Location { get; set; } = "无法确定";
    /// <summary>ok | warn | bad | unknown</summary>
    public string Severity { get; set; } = "unknown";
    public string Summary { get; set; } = "";
    /// <summary>高 | 中 | 低</summary>
    public string ConfidenceLevel { get; set; } = "低";
    /// <summary>0–100 数值可信度</summary>
    public int ConfidenceScore { get; set; }
    public List<string> Evidence { get; set; } = new();
    public List<string> Reasoning { get; set; } = new();
    public List<string> UnruledOut { get; set; } = new();
    public List<string> Advice { get; set; } = new();
    public bool RouteDiffDisclaimer { get; set; } = true;
}

/// <summary>异常事件与完整前后取证上下文。</summary>
public sealed class Cs2AnomalyEvent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..12];
    public string? MatchId { get; set; }
    public long Started { get; set; }
    public long? Ended { get; set; }
    public long DurationMs => Math.Max(0, (Ended ?? Started) - Started);
    /// <summary>延迟突增 | 持续高延迟 | 主动探测丢包异常 | 游戏报告丢包异常 | 抖动异常 | UDP到达间隔异常 | Tick遗漏 | 指令遗漏 | 连接中断 | 服务器无响应 | 路由跳变 | 掉线重连 | 手动标记卡顿</summary>
    public string Type { get; set; } = "";
    /// <summary>info | warn | critical</summary>
    public string Severity { get; set; } = "warn";
    public bool IsManual { get; set; }
    public string? UserNote { get; set; }
    public string? ServerIp { get; set; }
    public int? ServerPort { get; set; }
    public bool? IsSdr { get; set; }
    public string Summary { get; set; } = "";
    public string DataSource { get; set; } = "etw+probe";
    // 异常前/中/后汇总对比
    public Cs2MetricWindowSummary? Before { get; set; }
    public Cs2MetricWindowSummary? During { get; set; }
    public Cs2MetricWindowSummary? After { get; set; }
    // 本地网关 / 参考节点 / 路由 / 日志 / UDP 元数据
    public double? GatewayRttMs { get; set; }
    public double? GatewayLossPct { get; set; }
    public double? ReferenceRttMs { get; set; }
    public double? ReferenceLossPct { get; set; }
    public Cs2RouteSnapshot? RouteSnapshot { get; set; }
    public List<string> RawLogLines { get; set; } = new();
    public List<Cs2TelemetrySample> ContextSamples { get; set; } = new();
    public string? PcapFile { get; set; }
    public Cs2FaultDiagnosis? Diagnosis { get; set; }
}

public sealed class Cs2MetricWindowSummary
{
    public int SampleCount { get; set; }
    public double? AvgRttMs { get; set; }
    public double? MaxRttMs { get; set; }
    public double? AvgJitterMs { get; set; }
    public double? AvgProbeLossPct { get; set; }
    public double? AvgGameLossPct { get; set; }
    public double? AvgUdpIatJitterMs { get; set; }
    public double? MaxUdpIatGapMs { get; set; }
    public int TotalTickMiss { get; set; }
    public int TotalCmdDrop { get; set; }
    public double? AvgGatewayRttMs { get; set; }
    public double? AvgReferenceRttMs { get; set; }
}

/// <summary>单场 CS2 对局完整档案。</summary>
public sealed class Cs2MatchRecord
{
    public string Id { get; set; } = "m_" + Guid.NewGuid().ToString("n")[..12];
    public long Started { get; set; }
    public long? Ended { get; set; }
    public long DurationMs => Math.Max(0, (Ended ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) - Started);
    /// <summary>active | ended | recovered | uncertain</summary>
    public string Status { get; set; } = "active";
    public bool BoundaryUncertain { get; set; }
    public string? UncertaintyNote { get; set; }
    public string? Map { get; set; }
    public string? Mode { get; set; }
    public int? ScoreCt { get; set; }
    public int? ScoreT { get; set; }
    /// <summary>win | loss | tie | left | unknown</summary>
    public string Result { get; set; } = "unknown";
    public string? ServerIp { get; set; }
    public int? ServerPort { get; set; }
    public Cs2EndpointType EndpointType { get; set; } = Cs2EndpointType.Unknown;
    public bool IsSdr { get; set; }
    public double ServerConfidence { get; set; }
    public List<string> ServerEvidence { get; set; } = new();
    public string? ReverseDns { get; set; }
    public string? Asn { get; set; }
    public string? Isp { get; set; }
    public string? Region { get; set; }
    public List<Cs2ServerSwitch> ServerSwitches { get; set; } = new();
    public List<Cs2MatchTransition> Transitions { get; set; } = new();
    // 质量聚合统计（严禁混淆探测丢包与游戏报告丢包）
    public int SampleCount { get; set; }
    public double? AvgRttMs { get; set; }
    public double? MinRttMs { get; set; }
    public double? MaxRttMs { get; set; }
    public double? P95RttMs { get; set; }
    public double? P99RttMs { get; set; }
    public double? AvgProbeLossPct { get; set; }
    public string ProbeStatus { get; set; } = "unknown";
    public double? AvgGameLossPct { get; set; }
    public double? MaxGameLossPct { get; set; }
    public double? AvgJitterMs { get; set; }
    public double? AvgGameJitterMs { get; set; }
    public int? TotalTickMiss { get; set; }
    public int? TotalCmdDrop { get; set; }
    public double? AvgUdpIatJitterMs { get; set; }
    public int UdpIatAnomalyCount { get; set; }
    public int SpikeCount { get; set; }
    public int OutageCount { get; set; }
    public long OutageDurationMs { get; set; }
    public int AnomalyCount { get; set; }
    public long AnomalyDurationMs { get; set; }
    public int DisconnectCount { get; set; }
    public int ReconnectCount { get; set; }
    public int RouteChangeCount { get; set; }
    /// <summary>ok | warn | bad</summary>
    public string Severity { get; set; } = "ok";
    /// <summary>优 | 良 | 中 | 差 | 样本不足</summary>
    public string QualityGrade { get; set; } = "样本不足";
    public double? QualityScore { get; set; }
    public Cs2FaultDiagnosis? Diagnosis { get; set; }
    public List<string> AnomalyIds { get; set; } = new();
    public bool HasGsiData { get; set; }
    public bool HasConsoleLogData { get; set; }
    public string? ReportPath { get; set; }
}

/// <summary>服务器历史聚合统计（严格区分直连服与 SDR 中继）。</summary>
public sealed class Cs2ServerAggregate
{
    public string Key { get; set; } = "";
    public string Ip { get; set; } = "";
    public int Port { get; set; }
    public string Subnet24 { get; set; } = "";
    public bool IsSdr { get; set; }
    public string EndpointType { get; set; } = "Unknown";
    public string? Isp { get; set; }
    public string? Asn { get; set; }
    public string? Region { get; set; }
    public int MatchCount { get; set; }
    public bool SmallSample => MatchCount < 3;
    public long TotalDurationMs { get; set; }
    public double? AvgRttMs { get; set; }
    public double? P95RttMs { get; set; }
    public double? P99RttMs { get; set; }
    public double? AvgProbeLossPct { get; set; }
    public double? AvgGameLossPct { get; set; }
    public double? AvgJitterMs { get; set; }
    public int TotalSpikes { get; set; }
    public int TotalAnomalies { get; set; }
    public long TotalAnomalyDurationMs { get; set; }
    public double AnomalyPerHour { get; set; }
    public int TotalDisconnects { get; set; }
    public long? LastAnomalyAt { get; set; }
    public long LastMatchAt { get; set; }
    public double Score { get; set; }
    public string Grade { get; set; } = "样本不足";
    public List<double?> RttTrend { get; set; } = new();
    public List<double?> LossTrend { get; set; } = new();
}
