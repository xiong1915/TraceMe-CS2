namespace TraceMe.Cs2;

/// <summary>
/// 服务器历史质量聚合统计器。
/// 公开透明评分公式（0–100）：
///   Score = 100 - min(40, AvgRtt * 0.45) - min(35, AvgLoss * 5) - min(15, AvgJitter * 0.8) - min(10, AnomalyPerHour * 2)
/// 其中 AvgLoss 优先使用游戏报告丢包；若不可用且非 ICMP 受限则采用主动探测丢包。
/// 直连服与 SDR 中继严格分类统计，样本数 &lt; 3 时显式标记 SmallSample。
/// </summary>
public static class Cs2ServerStats
{
    public const string FormulaDescription =
        "评分 = 100 - min(40, 平均延迟×0.45) - min(35, 丢包率×5) - min(15, 抖动×0.8) - min(10, 每小时异常次数×2)；" +
        "丢包率优先采用游戏报告丢包，若不可用且非 ICMP 受限则采用主动探测丢包；样本数 < 3 标注为「样本较少，仅供参考」。";

    public static (double score, string grade) ComputeScore(double? avgRtt, double? lossPct, double? jitter, double anomPerHour, int sampleCount)
    {
        if (sampleCount < 5 || (avgRtt == null && lossPct == null))
            return (0, "样本不足");

        double pRtt = Math.Min(40, Math.Max(0, (avgRtt ?? 0) * 0.45));
        double pLoss = Math.Min(35, Math.Max(0, (lossPct ?? 0) * 5.0));
        double pJit = Math.Min(15, Math.Max(0, (jitter ?? 0) * 0.8));
        double pAnom = Math.Min(10, Math.Max(0, anomPerHour * 2.0));
        double score = Math.Clamp(Math.Round(100 - pRtt - pLoss - pJit - pAnom, 1), 0, 100);
        string grade = score >= 85 ? "优" : score >= 70 ? "良" : score >= 50 ? "中" : "差";
        return (score, grade);
    }

    public static List<Cs2ServerAggregate> Aggregate(
        IEnumerable<Cs2MatchRecord> matches,
        bool? sdrFilter = null,
        string? subnetFilter = null,
        string? ispFilter = null,
        string? asnFilter = null,
        bool highAnomalyOnly = false)
    {
        var list = matches.Where(m => !string.IsNullOrWhiteSpace(m.ServerIp));
        if (sdrFilter.HasValue) list = list.Where(m => m.IsSdr == sdrFilter.Value);
        if (!string.IsNullOrWhiteSpace(ispFilter)) list = list.Where(m => (m.Isp ?? "").Contains(ispFilter, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(asnFilter)) list = list.Where(m => (m.Asn ?? "").Contains(asnFilter, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(subnetFilter)) list = list.Where(m => (m.ServerIp ?? "").StartsWith(subnetFilter, StringComparison.OrdinalIgnoreCase));

        var result = new List<Cs2ServerAggregate>();
        foreach (var g in list.GroupBy(m => $"{m.ServerIp}:{m.ServerPort ?? 0}:{(m.IsSdr ? "SDR" : "DIR")}"))
        {
            var ms = g.OrderBy(x => x.Started).ToList();
            var latest = ms[^1];
            string ip = latest.ServerIp!;
            int port = latest.ServerPort ?? 0;
            string subnet = ToSubnet24(ip);
            long totalDur = ms.Sum(x => x.DurationMs);
            double hours = Math.Max(0.1, totalDur / 3_600_000.0);

            static double? Avg(IEnumerable<double?> vals)
            {
                var v = vals.Where(x => x.HasValue).Select(x => x!.Value).ToList();
                return v.Count == 0 ? null : Math.Round(v.Average(), 2);
            }

            double? avgRtt = Avg(ms.Select(x => x.AvgRttMs));
            double? p95 = Avg(ms.Select(x => x.P95RttMs));
            double? p99 = Avg(ms.Select(x => x.P99RttMs));
            double? avgProbeLoss = Avg(ms.Where(x => x.ProbeStatus != "icmp_restricted").Select(x => x.AvgProbeLossPct));
            double? avgGameLoss = Avg(ms.Select(x => x.AvgGameLossPct));
            double? avgJit = Avg(ms.Select(x => x.AvgJitterMs));
            int spikes = ms.Sum(x => x.SpikeCount);
            int anom = ms.Sum(x => x.AnomalyCount);
            long anomDur = ms.Sum(x => x.AnomalyDurationMs);
            double anomPerHour = Math.Round(anom / hours, 2);
            double? effLoss = avgGameLoss ?? avgProbeLoss;
            var (score, grade) = ComputeScore(avgRtt, effLoss, avgJit, anomPerHour, ms.Sum(x => x.SampleCount));

            var agg = new Cs2ServerAggregate
            {
                Key = g.Key,
                Ip = ip,
                Port = port,
                Subnet24 = subnet,
                IsSdr = latest.IsSdr,
                EndpointType = latest.EndpointType.ToString(),
                Isp = latest.Isp,
                Asn = latest.Asn,
                Region = latest.Region,
                MatchCount = ms.Count,
                TotalDurationMs = totalDur,
                AvgRttMs = avgRtt,
                P95RttMs = p95,
                P99RttMs = p99,
                AvgProbeLossPct = avgProbeLoss,
                AvgGameLossPct = avgGameLoss,
                AvgJitterMs = avgJit,
                TotalSpikes = spikes,
                TotalAnomalies = anom,
                TotalAnomalyDurationMs = anomDur,
                AnomalyPerHour = anomPerHour,
                TotalDisconnects = ms.Sum(x => x.DisconnectCount),
                LastAnomalyAt = ms.Where(x => x.AnomalyCount > 0).Select(x => (long?)(x.Ended ?? x.Started)).DefaultIfEmpty(null).Max(),
                LastMatchAt = latest.Ended ?? latest.Started,
                Score = score,
                Grade = grade,
                RttTrend = ms.TakeLast(10).Select(x => x.AvgRttMs).ToList(),
                LossTrend = ms.TakeLast(10).Select(x => x.AvgGameLossPct ?? (x.ProbeStatus == "icmp_restricted" ? null : x.AvgProbeLossPct)).ToList()
            };

            if (highAnomalyOnly && agg.AnomalyPerHour < 1 && agg.TotalAnomalies == 0) continue;
            result.Add(agg);
        }

        return result.OrderByDescending(x => x.Score).ThenByDescending(x => x.MatchCount).ToList();
    }

    static string ToSubnet24(string ip)
    {
        var parts = ip.Split('.');
        return parts.Length == 4 ? $"{parts[0]}.{parts[1]}.{parts[2]}.0/24" : ip;
    }

    /// <summary>跨对局路由差异对比。</summary>
    public static object CompareRoutes(Cs2RouteSnapshot? a, Cs2RouteSnapshot? b)
    {
        if (a == null || b == null) return new { diffs = Array.Empty<object>(), summary = "缺少可对比的路由快照" };
        int maxH = Math.Max(a.Hops.Count, b.Hops.Count);
        var diffs = new List<object>();
        for (int i = 0; i < maxH; i++)
        {
            var ha = i < a.Hops.Count ? a.Hops[i] : null;
            var hb = i < b.Hops.Count ? b.Hops[i] : null;
            bool changed = (ha?.Ip ?? "*") != (hb?.Ip ?? "*");
            if (changed)
            {
                diffs.Add(new
                {
                    hop = i + 1,
                    fromIp = ha?.Ip ?? "*",
                    fromAsn = ha?.Asn,
                    toIp = hb?.Ip ?? "*",
                    toAsn = hb?.Asn,
                    fromAvgMs = ha?.AvgMs,
                    toAvgMs = hb?.AvgMs
                });
            }
        }
        return new
        {
            aMatchId = a.MatchId,
            bMatchId = b.MatchId,
            diffCount = diffs.Count,
            diffs,
            summary = diffs.Count == 0 ? "两次对局主动探测路由完全一致" : $"检测到 {diffs.Count} 跳路径节点不同（注意：探测路由与实际 UDP/SDR 路径可能不同）"
        };
    }
}
