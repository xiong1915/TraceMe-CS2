using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using SkiaSharp;
using System.Runtime.InteropServices;

namespace TraceMe.Cs2;

/// <summary>
/// 自动生成面向完美世界客服 / 宽带运营商 / 技术排查的 15 项完整中文对局诊断报告。
/// 支持 HTML（离线单文件含 SVG 曲线）、CSV（UTF-8 BOM）、JSON、PDF（SkiaSharp 中文排版与矢量图）。
/// </summary>
public static class Cs2ReportGenerator
{
    static readonly JsonSerializerOptions JsonOpt = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    static string F(double? v, string suffix = "", int digits = 1) => v == null ? "不可用" : v.Value.ToString("F" + digits, CultureInfo.InvariantCulture) + suffix;
    static string FI(int? v, string suffix = "") => v == null ? "不可用" : v.Value.ToString(CultureInfo.InvariantCulture) + suffix;
    static string Ts(long? ms) => ms == null ? "—" : DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    static string Dur(long ms) => TimeSpan.FromMilliseconds(Math.Max(0, ms)).ToString(@"hh\:mm\:ss");

    static string ModeZh(string? mode) => mode?.ToLowerInvariant() switch
    {
        "competitive" => "竞技", "casual" => "休闲", "deathmatch" => "死亡竞赛",
        "wingman" or "scrimcomp2v2" => "搭档", "premier" => "优先模式",
        "gungameprogressive" => "军备竞赛", "custom" => "自定义", "training" => "训练",
        null or "" or "unknown" => "未知模式", _ => mode
    };

    static string StatusZh(string status) => status switch
    {
        "critical" => "严重", "bad" => "异常", "warn" => "警告", "info" => "提示",
        "ok" => "正常", "no_response" => "无响应", "icmp_restricted" => "ICMP 受限",
        "unknown" => "未知", _ => status
    };

    static string? IspZh(string? isp) => isp == "Private network" ? "专用网络" : isp;

    static string EndpointLabel(Cs2MatchRecord m) => m.EndpointType switch
    {
        Cs2EndpointType.SdrRelay => "Steam SDR 中继节点（非直连游戏服）",
        Cs2EndpointType.DirectServer => "直连游戏服务器",
        _ => "待确认 / 未知类型"
    };

    public static string BuildJson(Cs2MatchRecord m, List<Cs2TelemetrySample> samples, List<Cs2RouteSnapshot> routes, List<Cs2AnomalyEvent> anomalies)
    {
        var doc = new
        {
            title = "TraceMe CS2 完美平台对局网络诊断报告",
            generatedAt = DateTimeOffset.Now.ToString("o"),
            match = m,
            diagnosis = m.Diagnosis,
            anomalies = anomalies.Select(a => new { a.Id, a.Started, a.Ended, a.DurationMs, a.Type, a.Severity, a.IsManual, a.UserNote, a.Summary, a.Before, a.During, a.After, a.Diagnosis, rawLogCount = a.RawLogLines.Count }),
            routes,
            sampleCount = samples.Count,
            samples,
            disclaimer = "本报告由 TraceMe 本地被动监测生成，未修改游戏文件或读取内存。主动探测路径与游戏实际 UDP/SDR 路径可能存在差异；ICMP 受限不等于游戏丢包。"
        };
        return JsonSerializer.Serialize(doc, JsonOpt);
    }

    public static byte[] BuildCsvBytes(Cs2MatchRecord m, List<Cs2TelemetrySample> samples, List<Cs2AnomalyEvent> anomalies)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# TraceMe CS2 对局诊断报告");
        sb.AppendLine($"# 对局ID,{m.Id},地图,{m.Map ?? "不可用"},模式,{ModeZh(m.Mode)},服务器,{m.ServerIp ?? "未知"}:{m.ServerPort},类型,{EndpointLabel(m)},运营商,{IspZh(m.Isp) ?? "未知"},ASN,{m.Asn ?? "未知"},评级,{m.QualityGrade}");
        sb.AppendLine("时间,时间戳_ms,服务器IP,是否SDR,主动探测延迟_ms,主动探测抖动_ms,主动探测丢包_pct,探测状态,游戏报告延迟_ms,游戏报告抖动_ms,游戏报告丢包_pct,Tick遗漏,指令遗漏,UDP到达间隔均值_ms,UDP到达间隔抖动_ms,UDP最大间隔_ms,UDP异常间隔数,本地网关延迟_ms,本地网关丢包_pct,参考节点延迟_ms,网卡错误增量,状态,路由跳变");
        foreach (var s in samples)
        {
            sb.AppendLine(string.Join(',',
                CsvCell(Ts(s.T)), s.T, CsvCell(s.ServerIp), s.IsSdr?.ToString() ?? "",
                CsvNum(s.ProbeRttMs), CsvNum(s.ProbeJitterMs), CsvNum(s.ProbeLossPct), CsvCell(Cs2FaultLocator.ProbeStatusZh(s.ProbeStatus)),
                CsvNum(s.GameReportedPingMs), CsvNum(s.GameReportedJitterMs), CsvNum(s.GameReportedLossPct),
                s.TickMissCount?.ToString() ?? "", s.CommandDropCount?.ToString() ?? "",
                CsvNum(s.UdpIatMeanMs), CsvNum(s.UdpIatJitterMs), CsvNum(s.UdpIatMaxGapMs), s.UdpIatAnomalyCount?.ToString() ?? "",
                CsvNum(s.GatewayRttMs), CsvNum(s.GatewayLossPct), CsvNum(s.ReferenceRttMs),
                s.NicRxErrorsDelta + s.NicTxErrorsDelta + s.NicRxDiscardsDelta + s.NicTxDiscardsDelta,
                CsvCell(s.MatchState), s.RouteChanged ? "1" : "0"));
        }
        sb.AppendLine();
        sb.AppendLine("# 异常事件时间线");
        sb.AppendLine("异常ID,开始时间,持续_ms,类型,严重度,手动打点,摘要,可能位置,可信度");
        foreach (var a in anomalies)
        {
            sb.AppendLine(string.Join(',',
                CsvCell(a.Id), CsvCell(Ts(a.Started)), a.DurationMs, CsvCell(a.Type), CsvCell(StatusZh(a.Severity)),
                a.IsManual ? "是" : "否", CsvCell(a.Summary), CsvCell(a.Diagnosis?.Location), CsvCell(a.Diagnosis?.ConfidenceLevel)));
        }
        // UTF-8 BOM 保证 Excel 直接打开中文不乱码
        var utf8 = Encoding.UTF8.GetBytes(sb.ToString());
        var bom = Encoding.UTF8.GetPreamble();
        var result = new byte[bom.Length + utf8.Length];
        bom.CopyTo(result, 0);
        utf8.CopyTo(result, bom.Length);
        return result;
    }

    static string CsvCell(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n')) return $"\"{s.Replace("\"", "\"\"")}\"";
        return s;
    }
    static string CsvNum(double? v) => v == null ? "" : v.Value.ToString("0.##", CultureInfo.InvariantCulture);

    public static string BuildHtml(Cs2MatchRecord m, List<Cs2TelemetrySample> samples, List<Cs2RouteSnapshot> routes, List<Cs2AnomalyEvent> anomalies)
    {
        var worst = anomalies.OrderByDescending(a => a.Severity == "critical" ? 3 : a.Severity == "warn" ? 2 : 1)
                             .ThenByDescending(a => a.DurationMs).FirstOrDefault();
        var diag = m.Diagnosis ?? Cs2FaultLocator.Diagnose(null, null, m.ProbeStatus, m.IsSdr, 0, null, null, null, null, m.HasConsoleLogData);
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang='zh-CN'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>");
        sb.Append($"<title>CS2 对局网络诊断报告 — {E(m.Id)}</title><style>");
        sb.Append("body{font:14px/1.6 'Microsoft YaHei','Segoe UI',system-ui,sans-serif;color:#111827;background:#f8fafc;margin:0;padding:24px}");
        sb.Append(".wrap{max-width:960px;margin:0 auto;background:#fff;border:1px solid #e5e7eb;border-radius:12px;padding:28px}");
        sb.Append("h1{margin:0 0 6px;font-size:22px}h2{font-size:16px;margin:24px 0 8px;padding-bottom:4px;border-bottom:2px solid #e5e7eb;color:#1e3a8a}");
        sb.Append(".mute{color:#6b7280;font-size:12.5px}.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(170px,1fr));gap:10px}");
        sb.Append(".kpi{background:#f8fafc;border:1px solid #e5e7eb;border-radius:8px;padding:10px 12px}.kpi b{display:block;font-size:18px}.kpi span{font-size:12px;color:#6b7280}");
        sb.Append(".box{border:1px solid #e5e7eb;border-left:5px solid #2563eb;border-radius:8px;padding:12px 14px;background:#f8fafc;margin:8px 0}");
        sb.Append(".box.warn{border-left-color:#d97706}.box.bad{border-left-color:#dc2626}.box.ok{border-left-color:#16a34a}");
        sb.Append("table{border-collapse:collapse;width:100%;font-size:13px}th,td{padding:6px 8px;border-bottom:1px solid #e5e7eb;text-align:left;vertical-align:top}th{background:#f1f5f9;color:#475569;font-weight:600}");
        sb.Append(".tag{display:inline-block;padding:1px 7px;border-radius:10px;font-size:11.5px;background:#e0f2fe;color:#0369a1;margin-right:4px}");
        sb.Append(".tag.bad{background:#fee2e2;color:#b91c1c}.tag.warn{background:#fef3c7;color:#b45309}.tag.ok{background:#dcfce7;color:#15803d}");
        sb.Append("ul{margin:6px 0;padding-left:20px}@media print{body{background:#fff;padding:0}.wrap{border:0}}");
        sb.Append("</style></head><body><div class='wrap'>");
        sb.Append($"<h1>TraceMe CS2 完美平台对局网络诊断报告</h1><div class='mute'>生成时间：{Ts(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())} · 主机：{E(Environment.MachineName)} · 本报告仅包含本地被动监测数据</div>");

        // 1. 对局基本信息
        sb.Append("<h2>1. 对局基本信息</h2><div class='grid'>");
        sb.Append($"<div class='kpi'><span>对局唯一 ID</span><b style='font-size:13px'>{E(m.Id)}</b></div>");
        sb.Append($"<div class='kpi'><span>地图 / 模式</span><b>{E(m.Map ?? "不可用")}</b><span class='mute'>{E(ModeZh(m.Mode))}</span></div>");
        sb.Append($"<div class='kpi'><span>比分与结果</span><b>{(m.ScoreCt != null ? $"{m.ScoreCt} : {m.ScoreT}" : "不可用")}</b><span>{E(ResultZh(m.Result))}</span></div>");
        sb.Append($"<div class='kpi'><span>开始 / 结束 / 时长</span><b style='font-size:13px'>{Dur(m.DurationMs)}</b><span>{Ts(m.Started)} → {Ts(m.Ended)}</span></div>");
        sb.Append("</div>");
        if (m.BoundaryUncertain) sb.Append($"<div class='box warn'><b>提示：</b>{E(m.UncertaintyNote ?? "对局边界待确认")}</div>");

        // 2. 服务器 IP/端口及识别依据
        sb.Append("<h2>2. 服务器 IP/端口及识别依据</h2><div class='box'>");
        sb.Append($"<b>{E(m.ServerIp ?? "未识别")}{(m.ServerPort > 0 ? ":" + m.ServerPort : "")}</b> ");
        sb.Append($"<span class='tag {(m.IsSdr ? "warn" : "ok")}'>{E(EndpointLabel(m))}</span> ");
        sb.Append($"<span class='tag'>置信度 {m.ServerConfidence:0}%</span>");
        if (m.ReverseDns != null) sb.Append($"<div class='mute'>反向 DNS：{E(m.ReverseDns)}</div>");
        if (m.ServerEvidence.Count > 0) sb.Append("<ul>" + string.Concat(m.ServerEvidence.Select(e => $"<li>{E(e)}</li>")) + "</ul>");
        if (m.ServerSwitches.Count > 0)
        {
            sb.Append("<div><b>换服记录：</b><ul>");
            foreach (var sw in m.ServerSwitches)
                sb.Append($"<li>{Ts(sw.T)}：{E(sw.FromIp)}:{sw.FromPort} → {E(sw.ToIp)}:{sw.ToPort}（{E(sw.Reason)}）</li>");
            sb.Append("</ul></div>");
        }
        sb.Append("</div>");

        // 3. 运营商与 ASN
        sb.Append("<h2>3. 运营商与 ASN</h2><div class='grid'>");
        sb.Append($"<div class='kpi'><span>运营商</span><b style='font-size:15px'>{E(IspZh(m.Isp) ?? "未知")}</b></div>");
        sb.Append($"<div class='kpi'><span>ASN</span><b>{E(m.Asn ?? "未知")}</b></div>");
        sb.Append($"<div class='kpi'><span>归属地</span><b style='font-size:15px'>{E(m.Region ?? "未知")}</b></div>");
        sb.Append($"<div class='kpi'><span>链路类型</span><b style='font-size:15px'>{(m.IsSdr ? "SDR 中继" : "直连")}</b></div></div>");

        // 4. 整场质量概览
        sb.Append("<h2>4. 整场质量概览</h2><div class='grid'>");
        sb.Append($"<div class='kpi'><span>质量评级</span><b>{E(m.QualityGrade)}</b><span>{(m.QualityScore != null ? $"{m.QualityScore:0.0} 分" : "样本不足")}</span></div>");
        sb.Append($"<div class='kpi'><span>平均 / 最低 / 最高延迟</span><b style='font-size:15px'>{F(m.AvgRttMs, " ms")}</b><span>{F(m.MinRttMs)} / {F(m.MaxRttMs)} ms</span></div>");
        sb.Append($"<div class='kpi'><span>P95 / P99 延迟</span><b style='font-size:15px'>{F(m.P95RttMs, " ms")}</b><span>P99：{F(m.P99RttMs, " ms")}</span></div>");
        sb.Append($"<div class='kpi'><span>主动探测丢包</span><b>{F(m.ProbeStatus is "icmp_restricted" or "no_response" ? null : m.AvgProbeLossPct, "%")}</b><span>{E(Cs2FaultLocator.ProbeStatusZh(m.ProbeStatus))}</span></div>");
        sb.Append($"<div class='kpi'><span>游戏报告丢包</span><b>{F(m.AvgGameLossPct, "%")}</b><span>峰值 {F(m.MaxGameLossPct, "%")}</span></div>");
        sb.Append($"<div class='kpi'><span>抖动 / 尖峰次数</span><b>{F(m.AvgJitterMs, " ms")}</b><span>尖峰 {m.SpikeCount} 次</span></div>");
        sb.Append($"<div class='kpi'><span>异常次数 / 累计时长</span><b>{m.AnomalyCount} 次</b><span>{Dur(m.AnomalyDurationMs)}</span></div>");
        sb.Append($"<div class='kpi'><span>掉线 / 重连 / 路由变化</span><b>{m.DisconnectCount} / {m.ReconnectCount} / {m.RouteChangeCount}</b><span>采样数 {m.SampleCount}</span></div>");
        sb.Append("</div>");

        // 5. 延迟/丢包/抖动曲线
        sb.Append("<h2>5. 延迟 / 丢包 / 抖动曲线</h2>");
        sb.Append(BuildSvgChart(samples));

        // 6. 异常时间线
        sb.Append("<h2>6. 异常时间线</h2>");
        if (anomalies.Count == 0) sb.Append("<div class='box ok'>本场对局未记录到异常事件或手动打点。</div>");
        else
        {
            sb.Append("<table><thead><tr><th>时间</th><th>类型</th><th>严重度</th><th>时长</th><th>摘要</th><th>定位</th></tr></thead><tbody>");
            foreach (var a in anomalies.OrderBy(x => x.Started))
            {
                string sc = a.Severity == "critical" ? "bad" : a.Severity == "warn" ? "warn" : "ok";
                sb.Append($"<tr><td>{Ts(a.Started)}</td><td>{E(a.Type)}{(a.IsManual ? " <span class='tag'>手动</span>" : "")}</td><td><span class='tag {sc}'>{E(StatusZh(a.Severity))}</span></td><td>{a.DurationMs / 1000.0:0.0}s</td><td>{E(a.Summary)}</td><td>{E(a.Diagnosis?.Location ?? "—")}</td></tr>");
            }
            sb.Append("</tbody></table>");
        }

        // 7. 最严重异常事件
        sb.Append("<h2>7. 最严重异常事件</h2>");
        if (worst == null) sb.Append("<p class='mute'>无异常事件。</p>");
        else
        {
            sb.Append($"<div class='box {(worst.Severity == "critical" ? "bad" : "warn")}'><b>{E(worst.Type)}</b>（{Ts(worst.Started)}，持续 {worst.DurationMs / 1000.0:0.0}s）<br>{E(worst.Summary)}");
            if (worst.UserNote != null) sb.Append($"<div class='mute'>用户备注：{E(worst.UserNote)}</div>");
            sb.Append("</div>");
        }

        // 8. 异常前后数据对比
        sb.Append("<h2>8. 异常前后数据对比</h2>");
        if (worst == null) sb.Append("<p class='mute'>无异常事件可对比。</p>");
        else
        {
            sb.Append("<table><thead><tr><th>指标</th><th>异常前</th><th>异常期间</th><th>异常恢复后</th></tr></thead><tbody>");
            sb.Append($"<tr><td>主动探测平均延迟</td><td>{F(worst.Before?.AvgRttMs, " ms")}</td><td>{F(worst.During?.AvgRttMs, " ms")}</td><td>{F(worst.After?.AvgRttMs, " ms")}</td></tr>");
            sb.Append($"<tr><td>主动探测丢包率</td><td>{F(worst.Before?.AvgProbeLossPct, "%")}</td><td>{F(worst.During?.AvgProbeLossPct, "%")}</td><td>{F(worst.After?.AvgProbeLossPct, "%")}</td></tr>");
            sb.Append($"<tr><td>游戏报告丢包率</td><td>{F(worst.Before?.AvgGameLossPct, "%")}</td><td>{F(worst.During?.AvgGameLossPct, "%")}</td><td>{F(worst.After?.AvgGameLossPct, "%")}</td></tr>");
            sb.Append($"<tr><td>UDP 最大到达间隔</td><td>{F(worst.Before?.MaxUdpIatGapMs, " ms")}</td><td>{F(worst.During?.MaxUdpIatGapMs, " ms")}</td><td>{F(worst.After?.MaxUdpIatGapMs, " ms")}</td></tr>");
            sb.Append($"<tr><td>本地网关延迟</td><td>{F(worst.Before?.AvgGatewayRttMs, " ms")}</td><td>{F(worst.During?.AvgGatewayRttMs, " ms")}</td><td>{F(worst.After?.AvgGatewayRttMs, " ms")}</td></tr>");
            sb.Append($"<tr><td>参考节点延迟</td><td>{F(worst.Before?.AvgReferenceRttMs, " ms")}</td><td>{F(worst.During?.AvgReferenceRttMs, " ms")}</td><td>{F(worst.After?.AvgReferenceRttMs, " ms")}</td></tr>");
            sb.Append("</tbody></table>");
        }

        // 9. 路由及变化记录
        sb.Append("<h2>9. 路由及变化记录</h2>");
        sb.Append("<p class='mute'>说明：主动探测路由路径（ICMP/UDP/TCP）可能与 CS2 实际游戏 UDP 转发路径（尤其是 SDR 中继封装路径）存在差异，仅供参考。</p>");
        if (routes.Count == 0) sb.Append("<p class='mute'>暂无逐跳路由快照。</p>");
        else
        {
            var latest = routes[^1];
            sb.Append($"<div class='mute'>记录路由快照数：{routes.Count} 次（以下展示最新一次 {Ts(latest.T)}）</div>");
            sb.Append("<table><thead><tr><th>跳数</th><th>IP 地址</th><th>归属/运营商/ASN</th><th>平均延迟</th><th>探测丢包</th><th>状态</th></tr></thead><tbody>");
            foreach (var h in latest.Hops)
            {
                sb.Append($"<tr><td>{h.Hop}</td><td>{E(h.Ip ?? "无回应 (*)")}</td><td>{E(string.Join(" · ", new[] { h.Asn, IspZh(h.Isp), h.Region }.Where(x => !string.IsNullOrEmpty(x))))}</td><td>{F(h.AvgMs, " ms")}</td><td>{F(h.Status == "no_response" ? null : h.LossPct, "%")}</td><td>{E(StatusZh(h.Status))}</td></tr>");
            }
            sb.Append("</tbody></table>");
        }

        // 10. 游戏自身报告异常
        sb.Append("<h2>10. 游戏自身报告异常</h2><div class='grid'>");
        sb.Append($"<div class='kpi'><span>游戏报告平均丢包</span><b>{F(m.AvgGameLossPct, "%")}</b></div>");
        sb.Append($"<div class='kpi'><span>游戏报告抖动</span><b>{F(m.AvgGameJitterMs, " ms")}</b></div>");
        sb.Append($"<div class='kpi'><span>Tick 遗漏</span><b>{FI(m.TotalTickMiss, " 次")}</b></div>");
        sb.Append($"<div class='kpi'><span>操作指令遗漏</span><b>{FI(m.TotalCmdDrop, " 次")}</b></div>");
        sb.Append($"<div class='kpi'><span>UDP 到达间隔抖动</span><b>{F(m.AvgUdpIatJitterMs, " ms")}</b></div>");
        sb.Append($"<div class='kpi'><span>UDP 到达间隔异常次数</span><b>{m.UdpIatAnomalyCount} 次</b></div></div>");
        if (!m.HasConsoleLogData) sb.Append("<p class='mute'>注：未启用可选控制台日志（-condebug），因此游戏自身报告丢包/Tick 遗漏/指令遗漏显示为「不可用」。</p>");

        // 11. 可能故障位置
        sb.Append($"<h2>11. 可能故障位置</h2><div class='box {(diag.Severity == "bad" ? "bad" : diag.Severity == "warn" ? "warn" : "ok")}'><b>定位：{E(diag.Location)}</b><br>{E(diag.Summary)}</div>");

        // 12. 诊断依据与可信度
        sb.Append($"<h2>12. 诊断依据与可信度</h2><div class='box'><b>可信度：{E(diag.ConfidenceLevel)}（{diag.ConfidenceScore}/100）</b>");
        if (diag.Evidence.Count > 0) sb.Append("<div class='mute'>证据：</div><ul>" + string.Concat(diag.Evidence.Select(x => $"<li>{E(x)}</li>")) + "</ul>");
        if (diag.Reasoning.Count > 0) sb.Append("<div class='mute'>判断依据：</div><ul>" + string.Concat(diag.Reasoning.Select(x => $"<li>{E(x)}</li>")) + "</ul>");
        if (diag.UnruledOut.Count > 0) sb.Append("<div class='mute'>未排除项：</div><ul>" + string.Concat(diag.UnruledOut.Select(x => $"<li>{E(x)}</li>")) + "</ul>");
        sb.Append("</div>");

        // 13. 原始证据索引
        sb.Append("<h2>13. 原始证据索引</h2>");
        if (anomalies.Count == 0) sb.Append("<p class='mute'>暂无异常证据文件索引。</p>");
        else
        {
            sb.Append("<ul>");
            foreach (var a in anomalies) sb.Append($"<li>异常 ID <code>{E(a.Id)}</code>：{E(a.Type)}（上下文采样 {a.ContextSamples.Count} 帧，日志片段 {a.RawLogLines.Count} 行{(a.PcapFile != null ? $"，元数据抓包：{E(a.PcapFile)}" : "")}）</li>");
            sb.Append("</ul>");
        }

        // 14. 数据来源与指标解释
        sb.Append("<h2>14. 数据来源与指标解释</h2><ul>");
        sb.Append("<li><b>主动探测丢包</b>：TraceMe 发出的 ICMP/UDP/TCP 探针未收到回应的比例。若终点服务器禁 Ping，状态会标为「不响应探测 / ICMP 受限」，不代表真实游戏丢包。</li>");
        sb.Append("<li><b>游戏报告丢包 / Tick 遗漏 / 指令遗漏</b>：仅来源于只读追踪的 CS2 官方控制台日志（需用户自选添加 -condebug）。未启用时严格显示「不可用」。</li>");
        sb.Append("<li><b>UDP 到达间隔异常</b>：由 Windows ETW 被动观察到的入站 UDP 包到达间隔波动，仅用于辅助判断卡顿与抖动，严禁反推为真实游戏丢包率。</li>");
        sb.Append("<li><b>中间跳 ICMP 丢包</b>：若某中间跳丢包而后续节点正常，说明该节点仅限速 ICMP 回复，不计为游戏丢包。</li>");
        sb.Append("<li><b>合规声明</b>：TraceMe 仅使用系统级被动网络状态、官方 GSI 与可选只读日志，不注入进程、不读内存、不修改游戏文件。</li></ul>");

        // 15. 针对性排查建议
        sb.Append("<h2>15. 针对性排查建议</h2><ul>");
        if (diag.Advice.Count > 0) foreach (var ad in diag.Advice) sb.Append($"<li>{E(ad)}</li>");
        else sb.Append("<li>保持有线连接，出现明显卡顿时使用 TraceMe 一键打点并导出完整证据包。</li>");
        sb.Append("<li>如向宽带运营商报修（如四川广电借道联通 AS4837 跨网波动），建议同时附上本报告第 3、5、6、8、9 节数据。</li>");
        sb.Append("<li>如向完美世界平台反馈服务器问题，建议附上本报告第 1、2、4、6、10、12 节数据与对应异常证据 ZIP 包。</li></ul>");

        sb.Append("</div></body></html>");
        return sb.ToString();
    }

    static string BuildSvgChart(List<Cs2TelemetrySample> samples)
    {
        if (samples.Count < 2) return "<p class='mute'>采样点不足，无法绘制时序曲线。</p>";
        const int W = 860, H = 200, L = 44, R = 14, T = 16, B = 24;
        var validRtt = samples.Where(x => x.ProbeRttMs.HasValue).Select(x => x.ProbeRttMs!.Value).ToList();
        double maxRtt = Math.Max(30, (validRtt.Count > 0 ? validRtt.Max() : 30) * 1.15);
        long t0 = samples[0].T, t1 = samples[^1].T;
        if (t1 <= t0) t1 = t0 + 1000;
        double X(long t) => L + (t - t0) / (double)(t1 - t0) * (W - L - R);
        double Y(double v) => T + (H - T - B) * (1 - Math.Clamp(v / maxRtt, 0, 1));

        var sb = new StringBuilder($"<svg viewBox='0 0 {W} {H}' width='100%' style='background:#fff;border:1px solid #e5e7eb;border-radius:8px'>");
        for (int i = 0; i <= 4; i++)
        {
            double v = maxRtt * i / 4;
            double y = Y(v);
            sb.Append($"<line x1='{L}' x2='{W - R}' y1='{y:F1}' y2='{y:F1}' stroke='#e5e7eb'/>");
            sb.Append($"<text x='{L - 6}' y='{y + 4:F1}' font-size='10' text-anchor='end' fill='#64748b'>{v:0}</text>");
        }
        // 丢包红柱
        foreach (var s in samples.Where(x => x.ProbeStatus == "ok" && (x.ProbeLossPct ?? 0) > 0))
            sb.Append($"<rect x='{X(s.T):F1}' y='{T}' width='2.5' height='{H - T - B}' fill='#dc2626' opacity='0.35'/>");
        // 延迟折线
        var rttPts = samples.Where(x => x.ProbeRttMs.HasValue).Select(x => $"{X(x.T):F1},{Y(x.ProbeRttMs!.Value):F1}");
        sb.Append($"<polyline fill='none' stroke='#2563eb' stroke-width='1.8' points='{string.Join(' ', rttPts)}'/>");
        // 抖动折线（青色）
        var jitPts = samples.Where(x => x.ProbeJitterMs.HasValue).Select(x => $"{X(x.T):F1},{Y(x.ProbeJitterMs!.Value):F1}");
        sb.Append($"<polyline fill='none' stroke='#0891b2' stroke-width='1.2' opacity='0.85' points='{string.Join(' ', jitPts)}'/>");
        sb.Append($"<text x='{L}' y='{H - 6}' font-size='10' fill='#64748b'>{Ts(t0)}</text>");
        sb.Append($"<text x='{W - R}' y='{H - 6}' font-size='10' text-anchor='end' fill='#64748b'>{Ts(t1)}</text>");
        sb.Append($"<text x='{L + 6}' y='{T + 10}' font-size='10' fill='#2563eb'>■ 延迟(ms)</text>");
        sb.Append($"<text x='{L + 84}' y='{T + 10}' font-size='10' fill='#0891b2'>■ 抖动(ms)</text>");
        sb.Append($"<text x='{L + 162}' y='{T + 10}' font-size='10' fill='#dc2626'>▮ 主动探测丢包</text>");
        sb.Append("</svg>");
        return sb.ToString();
    }

    delegate IntPtr Allocate(nint bytes);
    delegate IntPtr Reallocate(IntPtr ptr, nint bytes);
    delegate void Release(IntPtr ptr);

    [DllImport("FontSub.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint CreateFontPackage(byte[] source, uint length, out IntPtr output,
        out uint capacity, out uint written, ushort flags, ushort index, ushort format,
        ushort language, ushort platform, ushort encoding, ushort[] chars, ushort count,
        Allocate alloc, Reallocate realloc, Release free, IntPtr reserved);

    static SKTypeface? PdfSubset(string text)
    {
        if (!OperatingSystem.IsWindows() || text.Any(char.IsSurrogate)) return null;
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "msyh.ttc");
        if (!File.Exists(path)) return null;
        IntPtr output = IntPtr.Zero;
        try
        {
            var bytes = File.ReadAllBytes(path);
            var chars = text.Distinct().Order().Select(c => (ushort)c).ToArray();
            // TTFCFP_FLAGS_SUBSET | TTFCFP_FLAGS_TTC, first face, Microsoft Unicode cmap.
            if (CreateFontPackage(bytes, (uint)bytes.Length, out output, out var capacity, out var written,
                5, 0, 0, 0, 3, 1, chars, checked((ushort)chars.Length), Marshal.AllocHGlobal,
                Marshal.ReAllocHGlobal, Marshal.FreeHGlobal, IntPtr.Zero) != 0 ||
                output == IntPtr.Zero || written == 0 || written > capacity) return null;
            using var data = SKData.CreateCopy(output, written);
            var subset = SKTypeface.FromData(data);
            if (subset == null) return null;
            using var font = new SKFont(subset);
            if (font.ContainsGlyphs(new string(chars.Select(c => (char)c).ToArray()))) return subset;
            subset.Dispose();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        finally { Marshal.FreeHGlobal(output); }
        return null;
    }

    /// <summary>使用 SkiaSharp 生成原生支持中文系统字体与矢量折线图的 PDF 报告。</summary>
    public static byte[] BuildPdf(Cs2MatchRecord m, List<Cs2TelemetrySample> samples, List<Cs2RouteSnapshot> routes, List<Cs2AnomalyEvent> anomalies)
    {
        using var typeface = SKTypeface.FromFamilyName("Microsoft YaHei")
            ?? SKTypeface.FromFamilyName("SimHei")
            ?? SKTypeface.FromFamilyName("SimSun")
            ?? SKTypeface.Default;

        using var ms = new MemoryStream();
        using var doc = SKDocument.CreatePdf(ms);

        using var titlePaint = new SKPaint { Color = new SKColor(0x1E, 0x3A, 0x8A), IsAntialias = true };
        using var hPaint = new SKPaint { Color = new SKColor(0x1E, 0x3A, 0x8A), IsAntialias = true };
        using var bodyPaint = new SKPaint { Color = new SKColor(0x11, 0x18, 0x27), IsAntialias = true };
        using var mutePaint = new SKPaint { Color = new SKColor(0x64, 0x74, 0x8B), IsAntialias = true };
        using var linePaint = new SKPaint { Color = new SKColor(0xE2, 0xE8, 0xF0), StrokeWidth = 1 };

        using var titleFont = new SKFont(typeface, 16);
        using var hFont = new SKFont(typeface, 12);
        using var bodyFont = new SKFont(typeface, 9.5f);
        using var smallFont = new SKFont(typeface, 8.5f);

        const float pageW = 595, pageH = 842, margin = 36, maxY = 800;
        var canvas = doc.BeginPage(pageW, pageH);
        float y = margin + 12;

        void NewPage()
        {
            doc.EndPage();
            canvas = doc.BeginPage(pageW, pageH);
            y = margin + 12;
        }
        void Ensure(float need) { if (y + need > maxY) NewPage(); }
        var parts = new List<(string Kind, string Text, SKPaint? Paint, SKFont? Font)>();
        void Section(string text) => parts.Add(("section", text, null, null));
        void Line(string text, SKPaint? paint = null, SKFont? font = null) => parts.Add(("line", text, paint, font));
        void DrawSection(string text)
        {
            Ensure(28);
            y += 6;
            canvas.DrawText(text, margin, y, hFont, hPaint);
            y += 5;
            canvas.DrawLine(margin, y, pageW - margin, y, linePaint);
            y += 12;
        }
        void DrawLine(string text, SKPaint? paint, SKFont? font)
        {
            var p = paint ?? bodyPaint;
            var f = font ?? bodyFont;
            foreach (var chunk in WrapText(text, 58))
            {
                Ensure(14);
                canvas.DrawText(chunk, margin, y, f, p);
                y += 13;
            }
        }

        var diag = m.Diagnosis ?? Cs2FaultLocator.Diagnose(null, null, m.ProbeStatus, m.IsSdr, 0, null, null, null, null, m.HasConsoleLogData);
        var worst = anomalies.OrderByDescending(a => a.Severity == "critical" ? 3 : a.Severity == "warn" ? 2 : 1)
                             .ThenByDescending(a => a.DurationMs).FirstOrDefault();

        const string title = "TraceMe CS2 完美平台对局网络诊断报告";
        Line($"生成时间：{Ts(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())}  |  主机：{Environment.MachineName}  |  本地被动监测报告", mutePaint, smallFont);

        Section("1. 对局基本信息");
        Line($"对局 ID：{m.Id}  |  地图：{m.Map ?? "不可用"}  |  模式：{ModeZh(m.Mode)}");
        Line($"比分：{(m.ScoreCt != null ? $"{m.ScoreCt}:{m.ScoreT}" : "不可用")} ({ResultZh(m.Result)})  |  时长：{Dur(m.DurationMs)}  ({Ts(m.Started)} → {Ts(m.Ended)})");
        if (m.BoundaryUncertain) Line($"提示：{m.UncertaintyNote ?? "对局边界待确认"}", mutePaint);

        Section("2. 服务器 IP/端口及识别依据");
        Line($"端点：{m.ServerIp ?? "未识别"}{(m.ServerPort > 0 ? ":" + m.ServerPort : "")}  |  类型：{EndpointLabel(m)}  |  置信度：{m.ServerConfidence:0}%");
        foreach (var ev in m.ServerEvidence.Take(4)) Line($"• {ev}", mutePaint, smallFont);

        Section("3. 运营商与 ASN");
        Line($"运营商：{IspZh(m.Isp) ?? "未知"}  |  ASN：{m.Asn ?? "未知"}  |  归属地：{m.Region ?? "未知"}");

        Section("4. 整场质量概览");
        Line($"评级：{m.QualityGrade} ({(m.QualityScore != null ? $"{m.QualityScore:0.0}分" : "样本不足")})  |  采样数：{m.SampleCount}");
        Line($"延迟 Avg/Min/Max：{F(m.AvgRttMs, "ms")} / {F(m.MinRttMs, "ms")} / {F(m.MaxRttMs, "ms")}  |  P95/P99：{F(m.P95RttMs, "ms")} / {F(m.P99RttMs, "ms")}");
        Line($"主动探测丢包：{F(m.ProbeStatus is "icmp_restricted" or "no_response" ? null : m.AvgProbeLossPct, "%")} ({Cs2FaultLocator.ProbeStatusZh(m.ProbeStatus)})  |  游戏报告丢包：{F(m.AvgGameLossPct, "%")}");
        Line($"抖动：{F(m.AvgJitterMs, "ms")}  |  尖峰：{m.SpikeCount} 次  |  异常：{m.AnomalyCount} 次  |  掉线/重连：{m.DisconnectCount}/{m.ReconnectCount}");

        Section("5. 延迟 / 丢包 / 抖动曲线");
        parts.Add(("chart", "采样点不足，无法绘制曲线蓝色: 主动探测延迟(ms)  红色竖条: 探测丢包0123456789", null, null));

        Section("6. 异常时间线");
        if (anomalies.Count == 0) Line("未记录到异常事件或手动打点。", mutePaint);
        else foreach (var a in anomalies.OrderBy(x => x.Started).Take(12))
            Line($"{Ts(a.Started)} [{StatusZh(a.Severity)}] {a.Type}{(a.IsManual ? "(手动)" : "")} {a.DurationMs / 1000.0:0.0}s — {a.Summary}", bodyPaint, smallFont);

        Section("7. 最严重异常事件");
        Line(worst == null ? "无异常事件。" : $"{worst.Type} ({Ts(worst.Started)}, {worst.DurationMs / 1000.0:0.0}s)：{worst.Summary}");

        Section("8. 异常前后数据对比");
        if (worst == null) Line("无异常事件可对比。", mutePaint);
        else
        {
            Line($"延迟(ms)：前 {F(worst.Before?.AvgRttMs)} / 中 {F(worst.During?.AvgRttMs)} / 后 {F(worst.After?.AvgRttMs)}");
            Line($"探测丢包(%)：前 {F(worst.Before?.AvgProbeLossPct)} / 中 {F(worst.During?.AvgProbeLossPct)} / 后 {F(worst.After?.AvgProbeLossPct)}");
            Line($"游戏丢包(%)：前 {F(worst.Before?.AvgGameLossPct)} / 中 {F(worst.During?.AvgGameLossPct)} / 后 {F(worst.After?.AvgGameLossPct)}");
        }

        Section("9. 路由及变化记录");
        Line("注：主动探测路径可能与 CS2 实际游戏 UDP/SDR 路径存在差异。", mutePaint, smallFont);
        if (routes.Count == 0) Line("暂无逐跳路由快照。", mutePaint);
        else foreach (var h in routes[^1].Hops.Take(16))
            Line($"#{h.Hop} {h.Ip ?? "*"}  {h.Asn ?? ""} {IspZh(h.Isp) ?? ""}  {F(h.AvgMs, "ms")}  丢包 {F(h.Status == "no_response" ? null : h.LossPct, "%")}", bodyPaint, smallFont);

        Section("10. 游戏自身报告异常");
        Line($"游戏丢包：{F(m.AvgGameLossPct, "%")}  |  游戏抖动：{F(m.AvgGameJitterMs, "ms")}  |  Tick 遗漏：{FI(m.TotalTickMiss)}  |  指令遗漏：{FI(m.TotalCmdDrop)}");
        Line($"UDP 到达间隔抖动：{F(m.AvgUdpIatJitterMs, "ms")}  |  异常间隔次数：{m.UdpIatAnomalyCount}（不等同于丢包率）");

        Section("11. 可能故障位置");
        Line($"定位：{diag.Location} — {diag.Summary}");

        Section("12. 诊断依据与可信度");
        Line($"可信度：{diag.ConfidenceLevel}（{diag.ConfidenceScore}/100）");
        foreach (var r in diag.Reasoning.Take(4)) Line($"• 依据：{r}", mutePaint, smallFont);
        foreach (var u in diag.UnruledOut.Take(3)) Line($"• 未排除：{u}", mutePaint, smallFont);

        Section("13. 原始证据索引");
        if (anomalies.Count == 0) Line("无异常证据记录。", mutePaint);
        else foreach (var a in anomalies.Take(10)) Line($"ID={a.Id} | {a.Type} | 采样={a.ContextSamples.Count}帧 | 日志={a.RawLogLines.Count}行", mutePaint, smallFont);

        Section("14. 数据来源与指标解释");
        Line("主动探测丢包≠游戏真实丢包；ICMP 受限不记为 100% 丢包；未启用 -condebug 时游戏遥测显示不可用；本工具不注入游戏、不读内存。", mutePaint, smallFont);

        Section("15. 针对性排查建议");
        foreach (var ad in diag.Advice.Take(4)) Line($"• {ad}", bodyPaint, smallFont);
        Line("• 运营商排查附第 3/5/6/8/9 节；平台客服反馈附第 1/2/4/6/10/12 节与证据 ZIP。", mutePaint, smallFont);

        using var subset = PdfSubset(title + string.Concat(parts.Select(p => p.Text)));
        if (subset != null)
            titleFont.Typeface = hFont.Typeface = bodyFont.Typeface = smallFont.Typeface = subset;
        canvas.DrawText(title, margin, y, titleFont, titlePaint);
        y += 16;
        foreach (var part in parts)
        {
            if (part.Kind == "section") DrawSection(part.Text);
            else if (part.Kind == "chart")
            {
                Ensure(135);
                DrawPdfChart(canvas, margin, y, pageW - margin * 2, 118, samples, smallFont, mutePaint);
                y += 130;
            }
            else DrawLine(part.Text, part.Paint, part.Font);
        }
        doc.EndPage();
        doc.Close();
        return ms.ToArray();
    }

    static void DrawPdfChart(SKCanvas canvas, float x, float y, float w, float h, List<Cs2TelemetrySample> samples, SKFont font, SKPaint mute)
    {
        using var border = new SKPaint { Color = new SKColor(0xCB, 0xD5, 0xE1), IsStroke = true, StrokeWidth = 1 };
        canvas.DrawRect(x, y, w, h, border);
        if (samples.Count < 2)
        {
            canvas.DrawText("采样点不足，无法绘制曲线", x + 12, y + h / 2, font, mute);
            return;
        }
        var valid = samples.Where(s => s.ProbeRttMs.HasValue).Select(s => s.ProbeRttMs!.Value).ToList();
        double maxRtt = Math.Max(30, (valid.Count > 0 ? valid.Max() : 30) * 1.15);
        long t0 = samples[0].T, t1 = samples[^1].T;
        if (t1 <= t0) t1 = t0 + 1000;
        float pl = 32, pr = 8, pt = 14, pb = 14;
        float px(long t) => x + pl + (float)((t - t0) / (double)(t1 - t0) * (w - pl - pr));
        float py(double v) => y + pt + (float)((h - pt - pb) * (1 - Math.Clamp(v / maxRtt, 0, 1)));

        using var lossPaint = new SKPaint { Color = new SKColor(0xDC, 0x26, 0x26, 0x60), IsStroke = false };
        foreach (var s in samples.Where(s => s.ProbeStatus == "ok" && (s.ProbeLossPct ?? 0) > 0))
            canvas.DrawRect(px(s.T), y + pt, 2, h - pt - pb, lossPaint);

        using var rttPaint = new SKPaint { Color = new SKColor(0x25, 0x63, 0xEB), IsStroke = true, StrokeWidth = 1.5f, IsAntialias = true };
        using var path = new SKPath();
        bool started = false;
        foreach (var s in samples)
        {
            if (!s.ProbeRttMs.HasValue) { started = false; continue; }
            float cx = px(s.T), cy = py(s.ProbeRttMs.Value);
            if (!started) { path.MoveTo(cx, cy); started = true; } else path.LineTo(cx, cy);
        }
        canvas.DrawPath(path, rttPaint);
        canvas.DrawText($"{maxRtt:0}ms", x + 2, y + pt + 6, font, mute);
        canvas.DrawText("0ms", x + 8, y + h - pb, font, mute);
        canvas.DrawText("蓝色: 主动探测延迟(ms)  红色竖条: 探测丢包", x + pl, y + 10, font, mute);
    }

    public static byte[] BuildEvidenceZip(Cs2MatchRecord? match, List<Cs2AnomalyEvent> anomalies, List<Cs2TelemetrySample>? samples = null, List<Cs2RouteSnapshot>? routes = null)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (match != null)
            {
                AddText(zip, "match.json", JsonSerializer.Serialize(match, JsonOpt));
                AddText(zip, "report.html", BuildHtml(match, samples ?? new(), routes ?? new(), anomalies));
                AddBytes(zip, "report.csv", BuildCsvBytes(match, samples ?? new(), anomalies));
            }
            if (routes != null && routes.Count > 0)
                AddText(zip, "routes.json", JsonSerializer.Serialize(routes, JsonOpt));
            foreach (var a in anomalies)
                AddText(zip, $"anomalies/{a.Id}.json", JsonSerializer.Serialize(a, JsonOpt));
        }
        return ms.ToArray();
    }

    static void AddText(ZipArchive zip, string name, string content) => AddBytes(zip, name, Encoding.UTF8.GetBytes(content));
    static void AddBytes(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var s = entry.Open();
        s.Write(bytes);
    }

    static IEnumerable<string> WrapText(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        for (int i = 0; i < text.Length; i += maxChars)
            yield return text.Substring(i, Math.Min(maxChars, text.Length - i));
    }

    static string ResultZh(string r) => r switch
    {
        "win" => "胜",
        "loss" => "负",
        "tie" => "平",
        "left" => "提前退出/中断",
        _ => "未知"
    };
}
