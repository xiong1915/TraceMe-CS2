using System.Globalization;
using System.Net;
using TraceMe.Engine;

namespace TraceMe.Apps;

public sealed record HopInput(int Hop, string? Address, string? Name, int Sent, int Recv, double LossPct, double? Avg, double? Jitter, double? Max, string? Asn);

public sealed class DiagnosisOptions
{
    public double LossWarn = 1, LossBad = 5, JitterWarn = 10, LatencyWarn = 100, LatencyBad = 250;
    public int MinSamples = 20;
    /// <summary>Length of the recent window (seconds) that is passed to <see cref="Diagnosis.Analyze"/> as <c>recent</c>.</summary>
    public int RecentSec = 30;
}

public sealed class DiagSegment
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public int FromHop { get; set; }
    public int ToHop { get; set; }
    public double? Avg { get; set; }
    public double? Jitter { get; set; }
    public double LossPct { get; set; }
    /// <summary>good | warn | bad | unknown</summary>
    public string Status { get; set; } = "unknown";
    public bool Culprit { get; set; }
}

public sealed class DiagnosisResult
{
    /// <summary>ok | burst | local | isp | transit | server | latency | insufficient | no_response</summary>
    public string Code { get; set; } = "insufficient";
    /// <summary>none | yours | isp | internet | server | unknown</summary>
    public string Side { get; set; } = "unknown";
    /// <summary>ok | warn | bad | unknown</summary>
    public string Status { get; set; } = "unknown";
    public string Headline { get; set; } = "";
    public string Confidence { get; set; } = "low";
    public int? Hop { get; set; }
    public List<string> Evidence { get; set; } = new();
    public List<string> Advice { get; set; } = new();
    public List<DiagSegment> Segments { get; set; } = new();
    public int Samples { get; set; }
    public bool DestinationAnswers { get; set; }
    public double? DestLoss { get; set; }
    public double? DestAvg { get; set; }
    public double? DestJitter { get; set; }
    public double? DestMax { get; set; }
    public double? Mos { get; set; }
}

/// <summary>
/// Decides where along a traced path a problem sits. The central rule: loss at an intermediate hop only counts when the hops
/// after it lose packets too — a router that merely rate-limits its ICMP replies shows loss that disappears further along.
/// </summary>
public static class Diagnosis
{
    static string Fmt(double v, int d = 1) => v.ToString("0." + new string('#', d), CultureInfo.InvariantCulture);

    static bool IsPrivate(string? addr) =>
        addr != null && IPAddress.TryParse(addr, out var ip) && NetClass.Classify(ip) is IpKind.Private or IpKind.LinkLocal or IpKind.Loopback;

    static string Label(HopInput h) => h.Address == null ? $"第 {h.Hop} 跳" : $"第 {h.Hop} 跳 ({(string.IsNullOrEmpty(h.Name) ? h.Address : h.Name)})";

    public static DiagnosisResult Analyze(IReadOnlyList<HopInput> all, bool destReached, DiagnosisOptions? opt = null, IReadOnlyList<HopInput>? recent = null)
    {
        var o = opt ?? new DiagnosisOptions();
        var r = new DiagnosisResult { DestinationAnswers = destReached };
        var hops = all.OrderBy(h => h.Hop).ToList();
        r.Samples = hops.Select(h => h.Sent).DefaultIfEmpty(0).Max();
        if (hops.Count == 0 || r.Samples < o.MinSamples)
        {
            r.Headline = $"正在采集数据，已完成 {r.Samples} 次追踪，至少需要 {o.MinSamples} 次。";
            return r;
        }
        var responders = hops.Where(h => h.Recv > 0).ToList();
        if (responders.Count == 0)
        {
            r.Code = "no_response"; r.Status = "warn";
            r.Headline = "路由器和服务器均未响应探测。";
            r.Evidence.Add("每一跳均超时，可能是网络中断或沿途设备拦截了 ICMP 响应。");
            r.Advice.Add("请确认网络已连接，再尝试 UDP 或 TCP 追踪。");
            return r;
        }

        int effHop = destReached ? hops[^1].Hop : responders[^1].Hop;
        var eff = hops.Where(h => h.Hop <= effHop).ToList();
        var dest = eff[^1];
        r.DestLoss = Math.Round(dest.LossPct, 2); r.DestAvg = dest.Avg; r.DestJitter = dest.Jitter; r.DestMax = dest.Max;
        if (dest.Avg is double da && dest.Recv >= 2) r.Mos = Mos.Compute(da, dest.Jitter ?? 0, dest.LossPct);
        if (!destReached)
            r.Evidence.Add($"目标未响应探测，目前只能分析到{Label(dest)}。游戏服务器可能忽略 ICMP，可尝试 UDP 或 TCP 追踪。");

        int half = Math.Max(5, o.MinSamples / 2);
        var segs = BuildSegments(eff, o, dest);

        // ---- packet loss: first hop whose loss persists to everything after it
        HopInput? lossStart = null;
        foreach (var h in eff)
        {
            if (h.Sent < half || h.LossPct < o.LossWarn) continue;
            if (h.Recv == 0 && h.Hop != dest.Hop) continue; // a silent hop is a filter, not evidence
            var later = eff.Where(x => x.Hop > h.Hop && x.Recv > 0 && x.Sent >= half).ToList();
            if (later.Count == 0) { if (h.Hop == dest.Hop) lossStart = h; break; }
            double need = Math.Max(o.LossWarn, h.LossPct * 0.5);
            if (later.All(x => x.LossPct >= need)) { lossStart = h; break; }
        }

        // hops that show loss which does not persist: rate limiting, worth telling the user to ignore
        foreach (var h in eff.Where(h => h.Recv > 0 && h.Sent >= half && h.LossPct >= Math.Max(10, o.LossWarn * 3) && (lossStart == null || h.Hop < lossStart.Hop)))
            r.Evidence.Add($"{Label(h)}有 {Fmt(h.LossPct)}% 的探测未响应，后续节点正常。该路由器可能限制响应频率，不能据此认定发生丢包。");

        string? segOfLoss = null;
        if (lossStart != null)
        {
            segOfLoss = SegmentOf(segs, lossStart.Hop);
            var seg = segs.FirstOrDefault(s => s.Id == segOfLoss);
            if (seg != null) { seg.Culprit = true; seg.Status = dest.LossPct >= o.LossBad ? "bad" : "warn"; }
            var after = eff.Where(x => x.Hop > lossStart.Hop && x.Recv > 0).ToList();
            r.Hop = lossStart.Hop;
            r.Evidence.Insert(0, after.Count > 0
                ? $"从{Label(lossStart)}开始出现探测丢包（{Fmt(lossStart.LossPct)}%），后续节点也有丢包（{Fmt(after.Min(x => x.LossPct))}–{Fmt(after.Max(x => x.LossPct))}%）。"
                : $"{Label(lossStart)}的探测丢包率为 {Fmt(lossStart.LossPct)}%。");
            if (lossStart.Hop > 1 && eff.Any(x => x.Hop < lossStart.Hop && x.Recv > 0)) // by construction no earlier hop has loss that persists
                r.Evidence.Add($"第 {lossStart.Hop} 跳之前未发现持续丢包。");
            r.Code = segOfLoss switch { "local" => "local", "isp" => "isp", "transit" => "transit", _ => "server" };
            r.Side = r.Code switch { "local" => "yours", "isp" => "isp", "transit" => "internet", _ => "server" };
            r.Status = dest.LossPct >= o.LossBad ? "bad" : "warn";
            string where = Label(lossStart);
            r.Headline = r.Code switch
            {
                "local" => $"探测丢包始于本机或路由器附近的{where}。",
                "isp" => $"探测丢包始于运营商网络的{where}。",
                "transit" => $"探测丢包始于运营商与服务器之间的{where}。",
                _ => lossStart.Hop == dest.Hop && !destReached
                    ? $"仅在路径末端的{where}出现探测丢包，可能与服务器或其所在网络有关。"
                    : $"前段线路正常，探测丢包出现在靠近服务器的{where}。"
            };
            r.Advice.AddRange(AdviceFor(r.Code, lossStart));
            r.Confidence = r.Samples >= 100 && dest.LossPct >= o.LossWarn * 2 ? "high" : r.Samples >= 50 ? "medium" : "low";
            ApplyRecency(r, segs, lossStart, eff, dest, destReached, recent, o);
        }

        // ---- jitter
        HopInput? jitterStart = null;
        if (dest.Jitter is double dj && dj >= o.JitterWarn)
        {
            foreach (var h in eff.Where(h => h.Recv >= half && (h.Jitter ?? 0) >= o.JitterWarn * 0.6))
            {
                var later = eff.Where(x => x.Hop > h.Hop && x.Recv >= half && x.Jitter != null).ToList();
                if (later.All(x => x.Jitter >= h.Jitter * 0.6)) { jitterStart = h; break; }
            }
            jitterStart ??= dest;
        }
        if (lossStart == null && jitterStart != null)
        {
            var seg = segs.FirstOrDefault(s => s.Id == SegmentOf(segs, jitterStart.Hop));
            if (seg != null) { seg.Culprit = true; seg.Status = "warn"; }
            r.Hop = jitterStart.Hop;
            r.Code = seg?.Id switch { "local" => "local", "isp" => "isp", "transit" => "transit", _ => "server" };
            r.Side = r.Code switch { "local" => "yours", "isp" => "isp", "transit" => "internet", _ => "server" };
            r.Status = "warn";
            r.Evidence.Insert(0, $"末端抖动为 {Fmt(dest.Jitter!.Value)} ms，波动始于{Label(jitterStart)}（{Fmt(jitterStart.Jitter ?? 0)} ms）。");
            r.Headline = r.Code switch
            {
                "local" => $"未发现丢包，抖动始于本机或路由器附近的{Label(jitterStart)}，可能与无线干扰或网络繁忙有关。",
                "isp" => $"未发现丢包，延迟从运营商网络的{Label(jitterStart)}开始波动。",
                "transit" => $"未发现丢包，延迟从跨网线路的{Label(jitterStart)}开始波动。",
                _ => $"未发现丢包，服务器附近延迟不稳定（{Label(jitterStart)}）。"
            };
            r.Advice.AddRange(AdviceFor(r.Code == "local" ? "jitter_local" : r.Code, jitterStart));
            r.Confidence = r.Samples >= 100 ? "medium" : "low";
        }

        // ---- plain high latency
        if (lossStart == null && jitterStart == null && dest.Avg is double avg && avg >= o.LatencyWarn)
        {
            r.Code = "latency"; r.Side = "unknown"; r.Status = avg >= o.LatencyBad ? "bad" : "warn";
            var rs = eff.Where(h => h.Recv > 0 && h.Avg != null).ToList();
            HopInput? jump = null; double best = 0;
            for (int i = 1; i < rs.Count; i++)
            {
                double d = rs[i].Avg!.Value - rs[i - 1].Avg!.Value;
                if (d > best && rs.Skip(i).All(x => x.Avg >= rs[i].Avg * 0.8)) { best = d; jump = rs[i]; } // persistent step
            }
            if (jump != null && best >= Math.Max(25, avg * 0.3)) // a real step, not just steady growth with distance
            {
                var seg = segs.FirstOrDefault(s => s.Id == SegmentOf(segs, jump.Hop));
                if (seg != null) { seg.Culprit = true; seg.Status = "warn"; }
                r.Hop = jump.Hop;
                r.Evidence.Insert(0, $"延迟在{Label(jump)}增加 {Fmt(best, 0)} ms，此后保持较高水平。");
                r.Headline = $"未发现丢包，但到服务器的延迟偏高（{Fmt(avg, 0)} ms），主要增幅出现在{Label(jump)}。";
            }
            else r.Headline = $"未发现丢包，但全程延迟偏高（{Fmt(avg, 0)} ms），可能与服务器距离有关。";
            r.Advice.Add("如游戏允许，可选择距离更近的服务器或地区。");
            r.Confidence = "medium";
        }

        if (r.Code == "insufficient")
        {
            r.Code = "ok"; r.Side = "none"; r.Status = "ok";
            r.Headline = "未发现丢包，当前探测路径状况良好。";
            r.Confidence = r.Samples >= 100 ? "high" : "medium";
            if (dest.Avg != null) r.Evidence.Add($"共 {dest.Sent} 次采样，平均延迟 {Fmt(dest.Avg.Value)} ms，最高 {Fmt(dest.Max ?? dest.Avg.Value)} ms，抖动 {Fmt(dest.Jitter ?? 0)} ms。");
            r.Advice.Add("如仍有卡顿或回弹，请查看游戏内网络统计及服务器负载。");
        }

        r.Segments = segs;
        return r;
    }

    /// <summary>
    /// A loss figure averaged over minutes says nothing about <i>when</i> the loss happened. Look at the most recent seconds: loss that
    /// has already stopped is a burst (not a standing fault), loss that only just began is not yet proven, and a small number of lost
    /// probes is weak evidence either way. Also say when the destination itself never answers, because then the loss cannot be
    /// confirmed to affect real traffic.
    /// </summary>
    static void ApplyRecency(DiagnosisResult r, List<DiagSegment> segs, HopInput lossStart, List<HopInput> eff, HopInput dest, bool destReached,
        IReadOnlyList<HopInput>? recent, DiagnosisOptions o)
    {
        int lostN = (int)Math.Round(lossStart.Sent * lossStart.LossPct / 100.0);
        var rh = recent?.FirstOrDefault(x => x.Hop == lossStart.Hop);
        bool haveRecent = rh != null && rh.Sent >= 8;
        bool ended = haveRecent && rh!.LossPct < o.LossWarn;
        string Cap(string c, string max) => (c, max) switch { ("high", _) => max, ("medium", "low") => "low", _ => c };

        if (lostN < 20) { r.Confidence = "low"; r.Evidence.Add($"仅有 {lostN} 个探测包未返回，证据有限。"); }

        if (ended && lostN < 20)
        {
            // a short burst that is over: not a standing fault
            var seg = segs.FirstOrDefault(s => s.Culprit);
            if (seg != null) { seg.Culprit = false; seg.Status = "warn"; }
            r.Code = "burst"; r.Side = "none"; r.Status = "warn"; r.Confidence = "low";
            r.Headline = $"{Label(lossStart)}曾出现短时探测丢包，最近 {o.RecentSec} 秒正常，当前未发现异常。";
            r.Evidence[0] = $"从{Label(lossStart)}起有 {Fmt(lossStart.LossPct)}% 的探测包未返回（共 {lostN} 个），随后恢复。";
            r.Advice.Clear();
            r.Advice.Add("目前无需处理。若当时游戏卡顿，请记下时间，排查无线干扰、调制解调器负载和后台上传。");
            r.Advice.Add("若总在同一阶段发生（如加载游戏时），请检查当时的上传流量。");
            r.Advice.Add("请对照游戏自身的丢包统计，探测丢包不等于游戏丢包。");
            return;
        }
        if (ended)
        {
            r.Evidence.Add($"最近 {o.RecentSec} 秒内{Label(lossStart)}没有丢包，问题可能已消失。");
            r.Confidence = Cap(r.Confidence, "medium");
        }
        else if (haveRecent && lostN >= 1)
        {
            int recentLost = (int)Math.Round(rh!.Sent * rh.LossPct / 100.0);
            int earlierSent = lossStart.Sent - rh.Sent, earlierLost = lostN - recentLost;
            if (earlierSent >= 15 && earlierLost * 100.0 / earlierSent < o.LossWarn)
            {
                r.Evidence.Add($"丢包刚在最近 {o.RecentSec} 秒内出现，请先观察是否持续。");
                r.Confidence = "low";
            }
        }
        if (!destReached && r.Code != "server")
            r.Evidence.Add("服务器始终未响应探测，无法确认游戏流量是否受影响。若游戏未报告丢包，请仅按探测异常处理。");
    }

    static IEnumerable<string> AdviceFor(string code, HopInput h)
    {
        switch (code)
        {
            case "local":
                yield return "建议使用网线连接，或靠近无线路由器。";
                yield return "可尝试重启路由器，暂停其他设备的上传和直播。上传带宽占满可能导致丢包和延迟突增。";
                yield return "若有线连接仍有问题，可尝试更换网线或路由器。";
                break;
            case "jitter_local":
                yield return "第一跳抖动常与无线干扰或网络繁忙有关，建议改用网线或 5 GHz 无线网络。";
                yield return "游戏期间暂停其他设备的上传和下载。";
                break;
            case "isp":
                yield return "可尝试重启调制解调器。若仍持续丢包，请联系运营商并提供本报告。";
                yield return "请对照时间轴，检查问题是否只出现在晚高峰等特定时段。";
                break;
            case "transit":
                yield return "问题可能出在运营商到服务器的路由或互联线路，可向运营商反馈并咨询能否调整路由。";
                yield return "使用其他线路的网络服务可能有所帮助。";
                break;
            default:
                yield return "服务器或其所在网络可能存在丢包，可尝试切换服务器或地区，或稍后再试。";
                yield return "若只有 ICMP 探测异常，请改用 UDP 或 TCP 追踪复核。";
                break;
        }
    }

    static string SegmentOf(List<DiagSegment> segs, int hop) =>
        segs.FirstOrDefault(s => hop >= s.FromHop && hop <= s.ToHop)?.Id ?? "transit";

    /// <summary>Splits the path into: your PC/router (hop 1), ISP network, the internet in between, and the server's own network (last hops).</summary>
    static List<DiagSegment> BuildSegments(List<HopInput> eff, DiagnosisOptions o, HopInput dest)
    {
        int n = eff.Count;
        var segs = new List<DiagSegment>();
        if (n == 0) return segs;
        int localEnd = eff[0].Address == null || IsPrivate(eff[0].Address) ? 0 : -1;
        int serverStart = Math.Max(localEnd + 1, n - (n >= 9 ? 3 : n >= 4 ? 2 : 1)); // the destination's own network is usually the last 2–3 hops
        if (dest.Asn != null)
            while (serverStart - 1 > localEnd + 1 && eff[serverStart - 1].Asn == dest.Asn && n - serverStart < 4) serverStart--;
        int i = localEnd + 1;
        while (i < serverStart && (eff[i].Address == null || IsPrivate(eff[i].Address))) i++;   // modem / carrier-grade NAT hops
        int ispEnd = i - 1;
        if (i < serverStart)
        {
            string? asn0 = eff[i].Asn; int j = i;
            while (j < serverStart && ((asn0 != null && eff[j].Asn == asn0) || (asn0 == null && j - i < 2))) j++;
            ispEnd = Math.Max(j, i + 1) - 1;
        }
        ispEnd = Math.Min(ispEnd, serverStart - 1);

        void Add(string id, string name, int from, int to)
        {
            if (to < from) return;
            var hs = eff.Skip(from).Take(to - from + 1).ToList();
            var rep = hs.LastOrDefault(h => h.Recv > 0);
            segs.Add(new DiagSegment
            {
                Id = id, Name = name, FromHop = hs[0].Hop, ToHop = hs[^1].Hop,
                Avg = rep?.Avg, Jitter = rep?.Jitter, LossPct = Math.Round(rep?.LossPct ?? 0, 2),
                Status = rep == null ? "unknown" : "good"
            });
        }
        Add("local", "本机与路由器", 0, localEnd);
        Add("isp", "宽带运营商", localEnd + 1, ispEnd);
        Add("transit", "跨网互联", ispEnd + 1, serverStart - 1);
        Add("server", "游戏服务器", serverStart, n - 1);
        return segs;
    }
}
