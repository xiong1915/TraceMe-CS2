using TraceMe.Apps;

namespace TraceMe.Cs2;

/// <summary>
/// 多源网络故障定位引擎：
/// 综合本地网卡错误增量、本机默认网关、国内参考目标、逐跳路由与游戏自身遥测。
/// 严守审慎归因原则：每条结论必须包含「证据 + 判断依据 + 可信度 + 未排除项」。
/// </summary>
public static class Cs2FaultLocator
{
    public static Cs2FaultDiagnosis Diagnose(
        Cs2MetricWindowSummary? window,
        DiagnosisResult? pathDiag,
        string probeStatus,
        bool isSdr,
        long nicErrorDelta,
        double? gwLossPct,
        double? gwRttMs,
        double? refLossPct,
        double? refRttMs,
        bool hasGameTelemetry)
    {
        var d = new Cs2FaultDiagnosis
        {
            RouteDiffDisclaimer = true
        };

        // 1. 证据采集汇总
        if (window != null)
        {
            if (window.AvgRttMs != null) d.Evidence.Add($"主动探测平均延迟 {window.AvgRttMs:0.0} ms（峰值 {window.MaxRttMs:0.0} ms，抖动 {window.AvgJitterMs:0.0} ms）");
            if (window.AvgProbeLossPct != null) d.Evidence.Add($"主动探测丢包率 {window.AvgProbeLossPct:0.0}%（状态：{ProbeStatusZh(probeStatus)}）");
            if (window.AvgGameLossPct != null) d.Evidence.Add($"游戏自身报告丢包率 {window.AvgGameLossPct:0.0}%");
            else d.Evidence.Add("游戏自身报告丢包：不可用（未启用 -condebug 或日志暂无遥测）");
            if (window.AvgUdpIatJitterMs != null || window.MaxUdpIatGapMs != null)
                d.Evidence.Add($"UDP 到达间隔：抖动 {window.AvgUdpIatJitterMs:0.0} ms，最大间隔 {window.MaxUdpIatGapMs:0.0} ms（仅作流量特征，不等同于真实丢包）");
            if (window.TotalTickMiss > 0) d.Evidence.Add($"Tick 遗漏累计 {window.TotalTickMiss} 次");
            if (window.TotalCmdDrop > 0) d.Evidence.Add($"操作指令遗漏累计 {window.TotalCmdDrop} 次");
        }
        if (gwRttMs != null || gwLossPct != null) d.Evidence.Add($"本地网关探测：延迟 {gwRttMs?.ToString("0.0") ?? "不可用"} ms，丢包 {gwLossPct?.ToString("0.0") ?? "不可用"}%");
        if (refRttMs != null || refLossPct != null) d.Evidence.Add($"国内参考节点探测：延迟 {refRttMs?.ToString("0.0") ?? "不可用"} ms，丢包 {refLossPct?.ToString("0.0") ?? "不可用"}%");
        if (nicErrorDelta > 0) d.Evidence.Add($"本地网卡硬件/驱动错误及丢弃增量：{nicErrorDelta}");
        if (isSdr) d.Evidence.Add("当前对局连接经由 Steam Datagram Relay (SDR) 中继节点转发");

        // 检查中间跳 ICMP 限速提示（不得判为真实游戏丢包）
        if (pathDiag != null)
        {
            foreach (var ev in pathDiag.Evidence.Where(x => x.Contains("rate-limits", StringComparison.OrdinalIgnoreCase)))
                d.Reasoning.Add($"发现中间节点 ICMP 限速现象（非真实业务丢包）：{ev}");
        }

        // 2. 分层归因规则
        bool hasRealGameLoss = (window?.AvgGameLossPct ?? 0) >= 1.0;
        bool hasProbeLoss = probeStatus == "ok" && (window?.AvgProbeLossPct ?? 0) >= 2.0;
        bool hasUdpGap = (window?.MaxUdpIatGapMs ?? 0) >= 80.0;
        bool hasHighJitter = (window?.AvgJitterMs ?? 0) >= 12.0;
        bool gwBad = (gwLossPct ?? 0) >= 2.0 || (gwRttMs ?? 0) >= 25.0;
        bool refBad = (refLossPct ?? 0) >= 2.0;

        // 场景 A：本地网卡错误持续上升
        if (nicErrorDelta >= 5)
        {
            d.Location = "本地网卡";
            d.Severity = "bad";
            d.ConfidenceLevel = "高";
            d.ConfidenceScore = 82;
            d.Summary = "检测到本地物理网卡错误/丢弃包增量异常，优先怀疑网卡驱动、网线或端口协商问题。";
            d.Reasoning.Add($"网卡接口错误/丢弃增量达到 {nicErrorDelta}，发生在系统协议栈底层。");
            d.UnruledOut.Add("无法仅凭计数器区分网线物理接触不良与 Realtek 网卡驱动/节能设置问题。");
            d.Advice.Add("检查网线与路由器 LAN 口，更新 Realtek RTL8125 官方驱动并关闭节能以太网 (EEE)。");
            return d;
        }

        // 场景 B：本地网关丢包或高延迟
        if (gwBad)
        {
            d.Location = (gwRttMs ?? 0) >= 25 && (gwLossPct ?? 0) < 2 ? "局域网" : "路由器";
            d.Severity = (gwLossPct ?? 0) >= 5 ? "bad" : "warn";
            d.ConfidenceLevel = "高";
            d.ConfidenceScore = 85;
            d.Summary = "本地电脑到默认网关之间已出现丢包或高延迟，问题极大概率在局域网或路由器。";
            d.Reasoning.Add("第一跳默认网关异常通常会影响所有外网目标与游戏连接。");
            d.UnruledOut.Add("路由器 CPU 过载、局域网其他设备满速上传或光猫桥接波动仍需排查。");
            d.Advice.Add("建议重启路由器/光猫，使用有线直连并暂停局域网内大流量上传/下载或直播推流。");
            return d;
        }

        // 场景 C：参考节点与游戏路径同时丢包 -> 运营商接入/骨干或跨网
        if (refBad && (hasProbeLoss || hasRealGameLoss))
        {
            d.Location = (pathDiag?.Code == "transit") ? "跨网互联" : "运营商接入";
            d.Severity = "bad";
            d.ConfidenceLevel = "中";
            d.ConfidenceScore = 70;
            d.Summary = "国内参考节点与对局端点同时出现丢包，问题更可能位于宽带运营商接入、骨干网或跨网出口。";
            d.Reasoning.Add("多目标同步异常排除了单个游戏服务器偶发故障；本地网关正常排除了家庭局域网。");
            d.UnruledOut.Add("四川广电宽带借道联通 AS4837 出口在晚高峰可能出现跨网互联拥塞，客户端单向探测无法区分去程与回程拥塞。");
            d.Advice.Add("保留本报告及同时段参考节点截图，联系宽带运营商核查光衰与 AS4837 出口拥塞情况。");
            return d;
        }

        // 场景 D：ICMP 正常但游戏自身丢包 / UDP 间隔异常
        if (probeStatus == "ok" && !hasProbeLoss && (hasRealGameLoss || hasUdpGap))
        {
            d.Location = "无法确定";
            d.Severity = hasRealGameLoss ? "warn" : "info";
            d.ConfidenceLevel = "低";
            d.ConfidenceScore = 38;
            d.Summary = "ICMP 主动探测正常，但游戏遥测或 UDP 流量出现异常，可能为 UDP/ICMP 路由策略差异、QoS 或服务器侧问题。";
            d.Reasoning.Add("ICMP 正常并不代表游戏 UDP 无问题；运营商对 UDP 限速或游戏服务器 Tick 阻塞均会出现此现象。");
            d.UnruledOut.Add("客户端视角无法可靠区分末端线路 UDP 策略差异与游戏服务器/中继自身负载抖动。");
            d.Advice.Add("尝试在 TraceMe 中切换 UDP 探测（指向游戏实际端口）进行对比，或观察同局其他玩家是否同步卡顿。");
            return d;
        }

        // 场景 E：终点 ICMP 受限（禁止判定为 100% 丢包）
        if (probeStatus == "icmp_restricted" && !hasRealGameLoss && !hasUdpGap)
        {
            d.Location = "正常";
            d.Severity = "ok";
            d.ConfidenceLevel = "中";
            d.ConfidenceScore = 55;
            d.Summary = "服务器不响应 ICMP 探测（常见防扫描策略），并非 100% 丢包；前序路径及当前参考指标未见明显故障。";
            d.Reasoning.Add("中间路由与本地网关正常响应，UDP 游戏流未见严重异常。");
            d.UnruledOut.Add("由于终点不回应探测且缺少游戏端遥测时无法直接证实末端丢包情况。");
            d.Advice.Add("如需查看游戏真实丢包，建议在 Steam 启动参数中自行添加 -condebug 或打开游戏内网络数据图对照。");
            return d;
        }

        // 场景 F：基于逐跳路由诊断结果
        if (pathDiag != null && pathDiag.Code is "local" or "isp" or "transit" or "server")
        {
            d.Location = pathDiag.Code switch
            {
                "local" => "本地电脑",
                "isp" => "运营商骨干",
                "transit" => "跨网互联",
                "server" => isSdr ? "游戏中继" : "游戏服务器",
                _ => "无法确定"
            };
            d.Severity = pathDiag.Status == "bad" ? "bad" : "warn";
            d.ConfidenceLevel = pathDiag.Confidence switch { "high" => "高", "medium" => "中", _ => "低" };
            d.ConfidenceScore = pathDiag.Confidence switch { "high" => 80, "medium" => 62, _ => 42 };
            d.Summary = TranslatePathHeadline(pathDiag, isSdr);
            d.Reasoning.AddRange(pathDiag.Evidence.Take(4));
            if (isSdr) d.UnruledOut.Add("实际通信端点为 Steam SDR 中继，中继后端至真实游戏服的链路对客户端不可见。");
            if (!hasGameTelemetry) d.UnruledOut.Add("未采集到游戏自身报告丢包，无法 100% 验证探测丢包是否影响游戏体验。");
            d.Advice.Add("保留异常取证包，结合是否复发决定报修运营商或反馈完美世界平台客服。");
            return d;
        }

        // 场景 G：存在明显抖动但无丢包
        if (hasHighJitter)
        {
            d.Location = "中间路由";
            d.Severity = "warn";
            d.ConfidenceLevel = "低";
            d.ConfidenceScore = 45;
            d.Summary = $"未见持续丢包，但链路抖动偏高（{window?.AvgJitterMs:0.0} ms），可能由队列排队或跨网波动引起。";
            d.Reasoning.Add("本地网关正常且无明显网卡错误，抖动更可能源自接入网或跨网节点。");
            d.UnruledOut.Add("无法排除后台程序突发占满上行带宽造成的 bufferbloat。");
            d.Advice.Add("检查后台是否有云盘同步、系统更新或下载工具占用上行带宽。");
            return d;
        }

        // 场景 H：数据不足
        if (window == null || window.SampleCount < 5)
        {
            d.Location = "无法确定";
            d.Severity = "unknown";
            d.ConfidenceLevel = "低";
            d.ConfidenceScore = 15;
            d.Summary = "样本数量不足，尚无法给出可靠故障定位。";
            d.UnruledOut.Add("当前采样时间过短，请继续监测后再查看结论。");
            return d;
        }

        d.Location = "正常";
        d.Severity = "ok";
        d.ConfidenceLevel = hasGameTelemetry ? "高" : "中";
        d.ConfidenceScore = hasGameTelemetry ? 80 : 60;
        d.Summary = "当前多源网络指标未检测到持续性故障。";
        d.Reasoning.Add("本地网卡、网关、参考节点与当前探测路径均在正常基线范围内。");
        if (!hasGameTelemetry) d.UnruledOut.Add("未启用游戏自身日志遥测，不排除游戏服务端 Tick 波动或本机帧率卡顿。");
        d.Advice.Add("如游戏内仍感觉卡顿，可点击“我刚卡顿了”打点留证，并检查游戏内 FPS / Frametime。");
        return d;
    }

    static string TranslatePathHeadline(DiagnosisResult r, bool isSdr) => r.Code switch
    {
        "local" => $"问题起始于本地/路由器段（第 {r.Hop} 跳附近）。",
        "isp" => $"问题起始于宽带运营商网络（第 {r.Hop} 跳附近）。",
        "transit" => $"问题起始于跨网互联/中间骨干路由（第 {r.Hop} 跳附近）。",
        "server" => isSdr
            ? $"问题出现在 Steam SDR 中继节点及其末端链路（第 {r.Hop} 跳附近）。"
            : $"问题出现在游戏服务器或其托管机房入口（第 {r.Hop} 跳附近）。",
        _ => "路径状态无法确定。"
    };

    public static string ProbeStatusZh(string s) => s switch
    {
        "ok" => "正常响应",
        "icmp_restricted" => "不响应探测 / ICMP 受限",
        "no_response" => "全路径无响应",
        _ => "未知"
    };
}
