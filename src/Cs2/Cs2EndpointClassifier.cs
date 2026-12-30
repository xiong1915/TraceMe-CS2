using System.Net;
using System.Net.Sockets;
using TraceMe.Apps;
using TraceMe.Services;

namespace TraceMe.Cs2;

/// <summary>
/// CS2 实际对局服务器识别器：交叉结合双向 UDP 吞吐、PPS、持续时长、端口、ASN/rDNS、GSI 与可选控制台日志。
/// </summary>
public static class Cs2EndpointClassifier
{
    public const string ProcessKey = "cs2.exe";

    static readonly HashSet<int> ServiceOrVoicePorts = new() { 53, 80, 123, 443, 3478, 3479, 3480, 3481, 5222, 8080, 8443, 19302, 19305 };
    static readonly HashSet<int> SteamCmPorts = new() { 27017, 27018, 27019, 27020, 27021, 27022, 27023, 27024 };

    public sealed record ClassificationResult(
        Cs2CandidateEndpoint? Primary,
        bool Uncertain,
        string? UncertaintyReason,
        List<Cs2CandidateEndpoint> Candidates);

    public static ClassificationResult Classify(
        IEnumerable<Flow> allFlows,
        long nowMs,
        Cs2GsiSnapshot? gsi,
        Cs2GameTelemetry? logTelemetry,
        Func<string, string?>? rdnsLookup = null,
        Func<string, AsnInfo?>? asnLookup = null,
        double iatGapWarnMs = 80.0)
    {
        var candidates = new List<Cs2CandidateEndpoint>();
        var active = allFlows
            .Where(f => f.App == ProcessKey && f.Proto == 17 && nowMs - f.Last <= 30_000)
            .GroupBy(f => (f.Remote, f.RemotePort))
            .ToList();

        foreach (var g in active)
        {
            if (!IPAddress.TryParse(g.Key.Remote, out var ip)) continue;
            var kind = NetClass.Classify(ip);
            if (kind != IpKind.Public) continue;

            var flows = g.ToList();
            double bpsIn = 0, bpsOut = 0, ppsIn = 0, ppsOut = 0;
            long first = long.MaxValue, last = long.MinValue;
            bool tableOnly = true;
            Flow.IatStats bestIat = default;
            int bestIatSamples = -1;

            foreach (var f in flows)
            {
                var r = f.GetRates(nowMs, 10);
                bpsIn += r.BpsIn; bpsOut += r.BpsOut;
                ppsIn += r.PpsIn; ppsOut += r.PpsOut;
                if (f.First < first) first = f.First;
                if (f.Last > last) last = f.Last;
                if (!f.TableOnly) tableOnly = false;
                var iat = f.GetIatStats(iatGapWarnMs);
                if (iat.Samples > bestIatSamples) { bestIat = iat; bestIatSamples = iat.Samples; }
            }

            if (tableOnly) continue; // 无计数器的连接表记录不足以判定 UDP 游戏流

            double totalPps = ppsIn + ppsOut;
            double durSec = Math.Max(0, (last - first) / 1000.0);
            bool isActiveNow = nowMs - last <= 15_000;
            string? rdns = rdnsLookup?.Invoke(g.Key.Remote);
            var asn = asnLookup?.Invoke(g.Key.Remote);
            var (isp, region) = ChinaIspMap.Lookup(asn?.Asn, asn?.Name, asn?.Country);
            region ??= ChinaIspMap.RegionHint(g.Key.Remote);

            var c = new Cs2CandidateEndpoint
            {
                Ip = g.Key.Remote,
                Port = g.Key.RemotePort,
                Proto = "UDP",
                Family = ip.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4",
                Active = isActiveNow,
                BpsIn = Math.Round(bpsIn, 1),
                BpsOut = Math.Round(bpsOut, 1),
                PpsIn = Math.Round(ppsIn, 1),
                PpsOut = Math.Round(ppsOut, 1),
                FirstSeen = first,
                LastSeen = last,
                DurationSeconds = Math.Round(durSec, 1),
                ReverseDns = rdns,
                Asn = asn?.Asn,
                Isp = isp,
                Region = region,
                UdpIatMeanMs = bestIat.MeanMs,
                UdpIatJitterMs = bestIat.JitterMs,
                UdpIatMaxGapMs = bestIat.MaxGapMs,
                UdpIatAnomalyCount = bestIat.AnomalyCount
            };

            ScoreCandidate(c, ip, totalPps, ppsIn, ppsOut, durSec, gsi, logTelemetry);
            candidates.Add(c);
        }

        // 排序：游戏主服（Direct/SDR）优先，其次置信度，其次总 PPS
        candidates = candidates
            .OrderByDescending(c => c.Type is Cs2EndpointType.DirectServer or Cs2EndpointType.SdrRelay ? 1 : 0)
            .ThenByDescending(c => c.Confidence)
            .ThenByDescending(c => c.PpsIn + c.PpsOut)
            .ToList();

        var primary = candidates.FirstOrDefault(c => c.Type is Cs2EndpointType.DirectServer or Cs2EndpointType.SdrRelay && c.Confidence >= 45);
        if (primary != null)
            return new ClassificationResult(primary, false, null, candidates);

        if (candidates.Count > 0)
        {
            var top = candidates[0];
            return new ClassificationResult(
                top.Confidence >= 25 ? top : null,
                true,
                $"最佳候选端点置信度不足（{top.Confidence:0}%），请确认是否已进入实际对局或启用 GSI/控制台日志交叉印证。",
                candidates);
        }

        return new ClassificationResult(null, true, "未检测到 cs2.exe 活跃的公网 UDP 对局流。", candidates);
    }

    static void ScoreCandidate(
        Cs2CandidateEndpoint c,
        IPAddress ip,
        double totalPps,
        double ppsIn,
        double ppsOut,
        double durSec,
        Cs2GsiSnapshot? gsi,
        Cs2GameTelemetry? logTelemetry)
    {
        var ev = c.Evidence;
        double score = 0;

        // 1. SDR 中继特征判定
        bool sdrByLog = logTelemetry?.IsSdrHint == true && logTelemetry.LastServerIp == c.Ip;
        bool sdrByAsn = string.Equals(c.Asn, "AS32590", StringComparison.OrdinalIgnoreCase);
        bool sdrByRange = ChinaIspMap.IsValveSdrRange(ip);
        bool sdrByRdns = c.ReverseDns != null &&
            (c.ReverseDns.Contains("valve", StringComparison.OrdinalIgnoreCase)
             || c.ReverseDns.Contains("sdr", StringComparison.OrdinalIgnoreCase)
             || c.ReverseDns.Contains("relay", StringComparison.OrdinalIgnoreCase)
             || c.ReverseDns.Contains("steampipe", StringComparison.OrdinalIgnoreCase));

        bool isSdr = sdrByLog || sdrByAsn || sdrByRange || sdrByRdns;
        if (sdrByLog) ev.Add("控制台日志明确指示经由 SDR 中继连接");
        if (sdrByAsn) ev.Add("ASN 属于 Valve Corporation (AS32590)，按 SDR 中继标注");
        if (sdrByRange) ev.Add("IP 位于已知 Valve SDR/游戏网段");
        if (sdrByRdns) ev.Add($"反向 DNS 含中继特征 ({c.ReverseDns})");

        // 2. 排除非对局杂项连接
        if (ServiceOrVoicePorts.Contains(c.Port))
        {
            if (c.Port is 3478 or 3479 or 3480 or 3481 or 19302 or 19305)
            {
                c.Type = Cs2EndpointType.Voice;
                c.Confidence = 15;
                ev.Add($"常用语音/STUN 端口 ({c.Port})，排除为主对局服务器");
                return;
            }
            c.Type = Cs2EndpointType.SteamService;
            c.Confidence = 10;
            ev.Add($"常规服务端口 ({c.Port})，降权为非对局服务");
            return;
        }

        if (SteamCmPorts.Contains(c.Port) && totalPps < 10)
        {
            c.Type = Cs2EndpointType.SteamService;
            c.Confidence = 15;
            ev.Add($"Steam 服务/CM 端口 ({c.Port}) 且发包率低 ({totalPps:0.0} PPS)");
            return;
        }

        // 3. 双向 UDP 实时对局特征打分
        score += 35;
        ev.Add($"公网 UDP 双向流量 (↓{ppsIn:0.0} / ↑{ppsOut:0.0} PPS)");

        if (totalPps >= 40) { score += 25; ev.Add($"高频持续发包 ({totalPps:0.0} PPS，符合 64-tick/subtick 对局特征)"); }
        else if (totalPps >= 15) { score += 18; ev.Add($"中高频发包 ({totalPps:0.0} PPS)"); }
        else if (totalPps >= 8) { score += 10; ev.Add($"低中频发包 ({totalPps:0.0} PPS)"); }
        else { score -= 10; ev.Add($"发包率较低 ({totalPps:0.0} PPS)，疑似信令/心跳"); }

        if (durSec >= 30) { score += 15; ev.Add($"连接持续 {durSec:0}s（稳定会话）"); }
        else if (durSec >= 10) { score += 8; ev.Add($"连接持续 {durSec:0}s"); }

        double maxP = Math.Max(ppsIn, ppsOut), minP = Math.Min(ppsIn, ppsOut);
        if (maxP > 0 && minP / maxP >= 0.15)
        {
            score += 10;
            ev.Add("上下行发包均衡（典型实时对战流量）");
        }
        else if (ppsIn < 1 || ppsOut < 1)
        {
            score -= 15;
            ev.Add("单向流量为主，不像双向同步游戏服");
        }

        if (c.Port is >= 27000 and <= 27100) { score += 5; ev.Add($"典型 Source/CS2 端口 ({c.Port})"); }
        else if (c.Port >= 10000) { score += 3; }

        if (logTelemetry != null && logTelemetry.LastServerIp == c.Ip)
        {
            score += 20;
            ev.Add("与 CS2 控制台日志记录的目标服务器 IP 一致");
        }
        if (gsi != null && gsi.RawAvailable && gsi.MapPhase is "warmup" or "live" or "intermission")
        {
            score += 10;
            ev.Add($"GSI 确认当前处于对局阶段 ({gsi.MapPhase})");
        }

        c.Confidence = Math.Clamp(Math.Round(score, 0), 0, 100);
        c.IsSdr = isSdr;

        if (totalPps >= 8 && ppsIn >= 2 && ppsOut >= 2)
            c.Type = isSdr ? Cs2EndpointType.SdrRelay : Cs2EndpointType.DirectServer;
        else if (isSdr)
            c.Type = Cs2EndpointType.SteamService;
        else
            c.Type = Cs2EndpointType.Unknown;
    }
}
