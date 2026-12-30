using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using TraceMe.Apps;
using TraceMe.Cs2;
using TraceMe.Data;
using TraceMe.Models;
using TraceMe.Services;

namespace TraceMe.Tests;

public class Cs2Tests
{
    [Fact]
    public void SilentProbe_IsUnknownUntilThereIsAResponse()
    {
        var window = new Queue<bool>();
        var update = typeof(Cs2LocalNetworkProbe).GetMethod("UpdateLoss",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        double? Push(bool ok) => (double?)update.Invoke(null, new object[] { window, ok });
        Assert.Null(Push(false));
        Assert.Equal(50, Push(true));
        for (int i = 0; i < 19; i++) Push(false);
        Assert.Null(Push(false));
    }

    [Fact]
    public async Task AutoTargets_ResumeOnReturnAndLeaveManualTargetsAlone()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var hub = new TraceMe.Engine.Hub(Path.Combine(dir.FullName, "test.db"));
            try
            {
                var manual = hub.Targets.Add(new TargetConfig { Host = "127.0.0.1", Paused = true });
                var ensure = typeof(Cs2MonitorService).GetMethod("EnsureTargetForEndpoint",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                void Switch(string ip) => ensure.Invoke(hub.Cs2,
                    new object[] { new Cs2CandidateEndpoint { Ip = ip, Port = 27015 }, hub.Cs2.Config });
                Switch("127.0.0.1");
                var a = hub.Targets.All().Single(t => t.Config.Auto);
                Switch("127.0.0.2");
                Assert.True(a.Config.Paused);
                Switch("127.0.0.1");
                Assert.Same(a, hub.Targets.All().Single(t => !t.Config.Paused));
                Assert.True(manual.Config.Paused);
                await hub.Cs2.TickAsync(default);
                Assert.All(hub.Targets.All(), t => Assert.True(t.Config.Paused));
            }
            finally { await hub.Targets.StopAllAsync(); }
        }
        finally { SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

    [Fact]
    public void Telemetry_ExpiresIndependentlyAndCountsEventsOnce()
    {
        var tail = new Cs2ConsoleLogTailer();
        tail.ParseLine("recv margin 32ms, popular", 900);
        Assert.Null(tail.Latest);
        tail.ParseLine("packet loss 2%, missed tick 3, cmds dropped 1", 1000);
        tail.ParseLine("missed tick 2", 1100);
        var sample = tail.TakeSample(1200)!;
        Assert.Equal(5, sample.TickMissCount);
        Assert.Equal(1, sample.CommandDropCount);
        Assert.Null(tail.TakeSample(1300)!.TickMissCount);
        Assert.Null(tail.TakeSample(1400)!.CommandDropCount);
        tail.ParseLine("ping 20ms", 30000);
        Assert.Equal(2, tail.Fresh(31000)!.GameReportedLossPct);
        Assert.Null(tail.Fresh(31001)!.GameReportedLossPct);
        Assert.Equal(20, tail.Fresh(31001)!.GameReportedPingMs);
        tail.ParseLine("Connected to 127.0.0.1:27015", 32000);
        Assert.Null(tail.Fresh(32000)!.GameReportedPingMs);
        tail.ParseLine("Disconnected to menu", 33000);
        Assert.Null(tail.Fresh(33000)!.LastServerIp);
    }

    [Fact]
    public void Tail_PreservesBatchBoundaryAndPartialLines()
    {
        var path = Path.GetTempFileName();
        try
        {
            var tail = new Cs2ConsoleLogTailer();
            File.WriteAllText(path, "ping 99ms\n");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
            tail.Poll(path, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Assert.Null(tail.Latest);
            File.AppendAllText(path, string.Concat(Enumerable.Repeat("中文 missed tick 1\r\n", 450)) + "ping 4");
            tail.Poll(path, 1000);
            Assert.Equal(400, tail.TakeSample(1000)!.TickMissCount);
            tail.Poll(path, 2000);
            Assert.Equal(50, tail.TakeSample(2000)!.TickMissCount);
            Assert.Null(tail.Latest!.GameReportedPingMs);
            File.AppendAllText(path, "2ms\n");
            tail.Poll(path, 3000);
            Assert.Equal(42, tail.Latest!.GameReportedPingMs);
            File.WriteAllText(path, "packet loss 3%\n");
            tail.Poll(path, 4000);
            Assert.Null(tail.Latest!.GameReportedPingMs);
            Assert.Equal(3, tail.Latest.GameReportedLossPct);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Ring_LastSamplesRemainOrderedAfterWrap()
    {
        var ring = new Cs2TelemetryRingBuffer(120);
        for (int i = 0; i < 250; i++) ring.Push(new Cs2TelemetrySample { T = i });
        Assert.Equal(new long[] { 247, 248, 249 }, ring.Snapshot(3).Select(s => s.T));
    }

    [Fact]
    public void Quota_OnlyRemovesOldCompletedMatchesAndTheirReports()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var db = new Db(Path.Combine(dir.FullName, "test.db"));
            db.SaveCs2Match(new() { Id = "old", Started = 1, Ended = 2, Status = "ended" });
            db.SaveCs2Match(new() { Id = "new", Started = 3, Ended = 4, Status = "ended" });
            db.SaveCs2Match(new() { Id = "live", Started = 5, Status = "active" });
            db.SaveCs2Sample("old", new() { T = 1 });
            foreach (var id in new[] { "old", "live", "other" })
                File.WriteAllBytes(Path.Combine(dir.FullName, id + ".html"), new byte[100000]);
            Assert.Equal(1, db.EnforceCs2Quota(50000, dir.FullName));
            Assert.Null(db.GetCs2Match("old"));
            Assert.Empty(db.GetCs2MatchSamples("old"));
            Assert.NotNull(db.GetCs2Match("new"));
            Assert.NotNull(db.GetCs2Match("live"));
            Assert.False(File.Exists(Path.Combine(dir.FullName, "old.html")));
            Assert.Equal(2, dir.GetFiles("*.html").Length);
            db.SaveCs2Sample("live", new() { T = 6 });
            Assert.False(db.DeleteCs2Match("live"));
            Assert.Single(db.GetCs2MatchSamples("live"));
            File.WriteAllText(Path.Combine(dir.FullName, "new.html"), "test");
            Assert.Equal(1, db.PurgeCs2ByDays(1, dir.FullName));
            Assert.False(File.Exists(Path.Combine(dir.FullName, "new.html")));
            Assert.Equal(2, dir.GetFiles("*.html").Length);
        }
        finally { SqliteConnection.ClearAllPools(); dir.Delete(true); }
    }

    static Flow MakeUdpFlow(int pid, string remote, int rport, long startMs, int ppsIn, int ppsOut, int seconds, int bytes = 120)
    {
        var f = new Flow(pid, "cs2.exe", 17, remote, rport, startMs);
        for (int s = 0; s < seconds; s++)
        {
            for (int i = 0; i < ppsIn; i++)
                f.Add(inbound: true, bytes, startMs + s * 1000L + (int)(i * (1000.0 / Math.Max(1, ppsIn))), 50000);
            for (int i = 0; i < ppsOut; i++)
                f.Add(inbound: false, bytes / 2, startMs + s * 1000L + (int)(i * (1000.0 / Math.Max(1, ppsOut))), 50000);
        }
        return f;
    }

    [Fact]
    public void EndpointClassifier_DistinguishesDirectSdrVoiceAndPrivate()
    {
        long t0 = 1_700_000_000_000;
        var sdrFlow = MakeUdpFlow(100, "162.254.192.10", 27035, t0, 32, 32, 20);
        var directFlow = MakeUdpFlow(100, "114.114.114.114", 27015, t0, 20, 20, 15);
        var voiceFlow = MakeUdpFlow(100, "1.1.1.1", 3478, t0, 15, 15, 20);
        var webFlow = MakeUdpFlow(100, "8.8.4.4", 443, t0, 20, 10, 20);
        var privFlow = MakeUdpFlow(100, "192.168.1.5", 27015, t0, 64, 64, 20);

        long now = t0 + 19_900;
        var r = Cs2EndpointClassifier.Classify(
            new[] { sdrFlow, directFlow, voiceFlow, webFlow, privFlow },
            now,
            new Cs2GsiSnapshot { ReceivedAt = now, MapName = "de_mirage", MapPhase = "live" },
            null,
            null,
            ip => ip == "162.254.192.10" ? new AsnInfo("AS32590", "162.254.192.0/22", "CN", "apnic", "VALVE", false) : null);

        Assert.NotNull(r.Primary);
        Assert.False(r.Uncertain);
        Assert.Equal("162.254.192.10", r.Primary!.Ip);
        Assert.True(r.Primary.IsSdr);
        Assert.Equal(Cs2EndpointType.SdrRelay, r.Primary.Type);
        Assert.Contains(r.Primary.Evidence, e => e.Contains("SDR") || e.Contains("AS32590"));

        var direct = r.Candidates.Single(c => c.Ip == "114.114.114.114");
        Assert.False(direct.IsSdr);
        Assert.Equal(Cs2EndpointType.DirectServer, direct.Type);

        var voice = r.Candidates.Single(c => c.Ip == "1.1.1.1");
        Assert.Equal(Cs2EndpointType.Voice, voice.Type);

        var svc = r.Candidates.Single(c => c.Ip == "8.8.4.4");
        Assert.Equal(Cs2EndpointType.SteamService, svc.Type);

        Assert.DoesNotContain(r.Candidates, c => c.Ip == "192.168.1.5");
    }

    [Fact]
    public void FlowIatStats_DetectsLargeGapsSeparatelyFromLoss()
    {
        var f = new Flow(1, "cs2.exe", 17, "114.114.114.114", 27015, 1000);
        long t = 1000;
        for (int i = 0; i < 30; i++)
        {
            t += (i == 15 ? 160 : 15); // single 160ms gap
            f.Add(true, 100, t, 50000);
        }
        var iat = f.GetIatStats(80);
        Assert.NotNull(iat.MeanMs);
        Assert.NotNull(iat.JitterMs);
        Assert.Equal(160, iat.MaxGapMs);
        Assert.True(iat.AnomalyCount >= 1);
    }

    [Fact]
    public void MatchStateMachine_SplitsMultipleMatchesAndMergesReconnects()
    {
        var sm = new Cs2MatchStateMachine();
        var cfg = new Cs2Settings { ReconnectWindowSeconds = 120 };
        var started = new List<Cs2MatchRecord>();
        var ended = new List<Cs2MatchRecord>();
        sm.OnMatchStarted += m => started.Add(m);
        sm.OnMatchEnded += m => ended.Add(m);

        var ep1 = new Cs2CandidateEndpoint { Ip = "101.1.1.1", Port = 27015, Active = true, Type = Cs2EndpointType.DirectServer, Confidence = 90 };
        var ep2 = new Cs2CandidateEndpoint { Ip = "101.1.1.2", Port = 27035, Active = true, Type = Cs2EndpointType.SdrRelay, IsSdr = true, Confidence = 90 };

        long t = 1_700_000_000_000;
        // 第 1 场开始
        sm.Step(t, true, ep1, new Cs2GsiSnapshot { ReceivedAt = t, MapName = "de_mirage", MapPhase = "live", ScoreCt = 1, ScoreT = 0 }, cfg, true);
        Assert.Single(started);

        // 断线 20s 后重连换服到 SDR 中继 -> 归入同一场对局
        t += 5_000;
        sm.Step(t, true, null, new Cs2GsiSnapshot { ReceivedAt = t, PlayerActivity = "menu" }, cfg, true);
        Assert.Single(started);
        Assert.Empty(ended);
        t += 20_000;
        sm.Step(t, true, ep2, new Cs2GsiSnapshot { ReceivedAt = t, MapName = "de_mirage", MapPhase = "live", ScoreCt = 2, ScoreT = 1 }, cfg, true);
        Assert.Single(started);
        Assert.Empty(ended);
        Assert.Equal(1, sm.ActiveMatch!.ReconnectCount);
        Assert.Single(sm.ActiveMatch.ServerSwitches);
        Assert.True(sm.ActiveMatch.IsSdr);

        // 第 1 场结束
        t += 60_000;
        sm.Step(t, true, ep2, new Cs2GsiSnapshot { ReceivedAt = t, MapName = "de_mirage", MapPhase = "gameover", ScoreCt = 13, ScoreT = 9, PlayerTeam = "CT" }, cfg, true);
        Assert.Single(ended);
        Assert.Equal("win", ended[0].Result);

        // 同一 cs2.exe 进程内开第 2 场不同地图 -> 必须切分为独立对局
        t += 30_000;
        sm.Step(t, true, ep1, new Cs2GsiSnapshot { ReceivedAt = t, MapName = "de_inferno", MapPhase = "warmup", ScoreCt = 0, ScoreT = 0 }, cfg, true);
        Assert.Equal(2, started.Count);
        Assert.NotEqual(started[0].Id, started[1].Id);
        Assert.Equal("de_inferno", sm.ActiveMatch!.Map);
    }

    [Fact]
    public void MatchStateMachine_MarksUncertainBoundaryWithoutGsi()
    {
        var sm = new Cs2MatchStateMachine();
        var ep = new Cs2CandidateEndpoint { Ip = "101.2.2.2", Port = 27015, Active = true, Type = Cs2EndpointType.DirectServer, Confidence = 85 };
        sm.Step(10_000, true, ep, null, new Cs2Settings(), false);
        Assert.NotNull(sm.ActiveMatch);
        Assert.True(sm.ActiveMatch!.BoundaryUncertain);
        Assert.Contains("对局边界待确认", sm.ActiveMatch.UncertaintyNote);
    }

    [Fact]
    public void FaultLocator_HandlesIcmpRestrictedAndUncertainAttribution()
    {
        var winOk = new Cs2MetricWindowSummary { SampleCount = 30, AvgRttMs = 25, AvgProbeLossPct = 0, AvgGameLossPct = null };
        var dIcmp = Cs2FaultLocator.Diagnose(winOk, null, "icmp_restricted", false, 0, 0, 1, 0, 15, false);
        Assert.Equal("正常", dIcmp.Location);
        Assert.Contains("ICMP", dIcmp.Summary);

        // ICMP 正常但游戏报告丢包 -> 不得武断归咎，必须附带未排除项与低置信度
        var winGameLoss = new Cs2MetricWindowSummary { SampleCount = 30, AvgRttMs = 28, AvgProbeLossPct = 0, AvgGameLossPct = 4.5 };
        var dDiff = Cs2FaultLocator.Diagnose(winGameLoss, null, "ok", false, 0, 0, 1, 0, 15, true);
        Assert.Equal("无法确定", dDiff.Location);
        Assert.Equal("低", dDiff.ConfidenceLevel);
        Assert.NotEmpty(dDiff.UnruledOut);

        // 本地网卡错误升高
        var dNic = Cs2FaultLocator.Diagnose(winOk, null, "ok", false, 12, 0, 1, 0, 15, false);
        Assert.Equal("本地网卡", dNic.Location);
    }

    [Fact]
    public void ConsoleLogTailer_ParsesGameTelemetryAndSdr()
    {
        var tail = new Cs2ConsoleLogTailer();
        tail.ParseLine("Connecting to public(162.254.192.15:27035) via SDR relay POP 'shg'", 1000);
        tail.ParseLine("Net stats: ping 34.5ms, jitter 4.2ms, packet loss 2.5%, missed tick 3, cmds dropped 1", 2000);
        var tel = tail.Latest;
        Assert.NotNull(tel);
        Assert.Equal("162.254.192.15", tel!.LastServerIp);
        Assert.True(tel.IsSdrHint);
        Assert.Equal("shg", tel.SdrRelayPop);
        Assert.Equal(34.5, tel.GameReportedPingMs);
        Assert.Equal(4.2, tel.GameReportedJitterMs);
        Assert.Equal(2.5, tel.GameReportedLossPct);
        Assert.Equal(3, tel.TickMissCount);
        Assert.Equal(1, tel.CommandDropCount);
    }

    [Fact]
    public void AnomalyDetector_CapturesRingBufferPreDuringPostAndManualMark()
    {
        var cfg = new Cs2Settings { AnomalySustainSeconds = 2, EvidencePreSeconds = 10, EvidencePostSeconds = 5 };
        var ring = new Cs2TelemetryRingBuffer(120);
        var det = new Cs2AnomalyDetector();
        var finalized = new List<Cs2AnomalyEvent>();
        det.OnAnomalyFinalized += e => finalized.Add(e);

        long t0 = 1_700_000_000_000;
        // 30s 正常基线（30ms）
        for (int i = 0; i < 30; i++)
        {
            var s = new Cs2TelemetrySample { T = t0 + i * 1000, ServerIp = "10.1.1.1", ProbeRttMs = 30, ProbeStatus = "ok", ProbeLossPct = 0 };
            ring.Push(s);
            det.Process(s, "m1", cfg, ring, () => new() { "log line" }, () => null, null);
        }
        // 4s 突增到 120ms
        for (int i = 30; i < 34; i++)
        {
            var s = new Cs2TelemetrySample { T = t0 + i * 1000, ServerIp = "10.1.1.1", ProbeRttMs = 120, ProbeStatus = "ok", ProbeLossPct = 0 };
            ring.Push(s);
            det.Process(s, "m1", cfg, ring, () => new() { "spike log" }, () => null, null);
        }
        // 10s 恢复到 30ms
        for (int i = 34; i < 44; i++)
        {
            var s = new Cs2TelemetrySample { T = t0 + i * 1000, ServerIp = "10.1.1.1", ProbeRttMs = 30, ProbeStatus = "ok", ProbeLossPct = 0 };
            ring.Push(s);
            det.Process(s, "m1", cfg, ring, () => new() { "recover log" }, () => null, null);
        }

        Assert.Contains(finalized, e => e.Type == "延迟突增" && e.Before!.SampleCount > 0 && e.During!.SampleCount > 0 && e.After!.SampleCount > 0);

        var manual = det.CreateManualMark(t0 + 44_000, "m1", new Cs2CandidateEndpoint { Ip = "10.1.1.1", Port = 27015 }, "测试卡顿", cfg, ring, () => new(), () => null, null);
        Assert.True(manual.IsManual);
        Assert.Equal("手动标记卡顿", manual.Type);
        Assert.NotEmpty(manual.ContextSamples);
    }

    [Fact]
    public async Task DbMigration_PreservesLegacyV1DataAndRecoversUnclosedMatches()
    {
        var dir = Path.Combine(Path.GetTempPath(), "traceme-cs2-mig-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "legacy.db");
        try
        {
            // 先创建原版 v1 表结构并写入旧数据
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE targets(id TEXT PRIMARY KEY, json TEXT NOT NULL);
                    CREATE TABLE samples(tid TEXT NOT NULL, hop INTEGER NOT NULL, t INTEGER NOT NULL, rtt REAL, PRIMARY KEY(tid,hop,t)) WITHOUT ROWID;
                    CREATE TABLE routes(tid TEXT NOT NULL, hop INTEGER NOT NULL, t INTEGER NOT NULL, addr TEXT NOT NULL, PRIMARY KEY(tid,hop,t)) WITHOUT ROWID;
                    CREATE TABLE events(id INTEGER PRIMARY KEY AUTOINCREMENT, t INTEGER NOT NULL, tid TEXT, type TEXT NOT NULL, severity TEXT NOT NULL, message TEXT NOT NULL, data TEXT);
                    CREATE TABLE comments(id INTEGER PRIMARY KEY AUTOINCREMENT, tid TEXT NOT NULL, t INTEGER NOT NULL, text TEXT NOT NULL);
                    CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE alerts(id TEXT PRIMARY KEY, json TEXT NOT NULL);
                    CREATE TABLE asn(ip TEXT PRIMARY KEY, json TEXT NOT NULL, t INTEGER NOT NULL);
                    CREATE TABLE app_rules(id TEXT PRIMARY KEY, json TEXT NOT NULL);
                    CREATE TABLE app_sessions(id TEXT PRIMARY KEY, app TEXT NOT NULL, started INTEGER NOT NULL, ended INTEGER, json TEXT NOT NULL);
                    INSERT INTO targets VALUES('old1', '{"Id":"old1","Host":"8.8.8.8","Method":"icmp"}');
                    INSERT INTO samples VALUES('old1', 1, 1700000000000, 12.5);
                    """;
                cmd.ExecuteNonQuery();
            }

            // 用新版 Db 打开 -> 自动增量迁移
            using var db = new Db(dbPath);
            Assert.Equal("2", db.GetSchemaVersion());
            Assert.Contains(db.LoadTargets(), t => t.Id == "old1");
            Assert.Equal(1, db.CountSamples("old1", 0, long.MaxValue));

            // 模拟未闭合对局崩溃恢复
            var unclosed = new Cs2MatchRecord { Id = "m_crash", Started = 1_700_000_000_000, Status = "active", Map = "de_dust2", ServerIp = "1.2.3.4" };
            db.SaveCs2Match(unclosed);
            db.SaveCs2Sample("m_crash", new Cs2TelemetrySample { T = 1_700_000_030_000, ProbeRttMs = 42 });
            int rec = db.RecoverUnclosedCs2Matches();
            Assert.Equal(1, rec);
            var after = db.GetCs2Match("m_crash")!;
            Assert.Equal("recovered", after.Status);
            Assert.Equal(1_700_000_030_000, after.Ended);

            await db.FlushAsync();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void ReportGenerator_ExportsAllFormatsWith15ChineseSectionsAndValidPdf()
    {
        var m = new Cs2MatchRecord
        {
            Id = "m_rep1", Started = 1_700_000_000_000, Ended = 1_700_001_800_000, Map = "de_mirage", Mode = "competitive",
            ScoreCt = 13, ScoreT = 10, Result = "win", ServerIp = "162.254.192.10", ServerPort = 27035,
            EndpointType = Cs2EndpointType.SdrRelay, IsSdr = true, ServerConfidence = 92, Asn = "AS32590", Isp = "Valve SDR",
            SampleCount = 20, AvgRttMs = 38.2, MinRttMs = 30, MaxRttMs = 88, P95RttMs = 60, P99RttMs = 82,
            AvgProbeLossPct = 0.5, ProbeStatus = "ok", QualityGrade = "优", QualityScore = 88.5,
            ServerEvidence = new() { "ASN 属于 AS32590", "高频双向 UDP" },
            Diagnosis = new Cs2FaultDiagnosis { Location = "正常", Severity = "ok", ConfidenceLevel = "中", ConfidenceScore = 65, Summary = "整体稳定" }
        };
        var samples = Enumerable.Range(0, 20).Select(i => new Cs2TelemetrySample
        {
            T = m.Started + i * 5000L, ServerIp = m.ServerIp, IsSdr = true, ProbeRttMs = 30 + (i % 5) * 4, ProbeJitterMs = 2.5, ProbeLossPct = i == 10 ? 5 : 0, ProbeStatus = "ok"
        }).ToList();
        var anomalies = new List<Cs2AnomalyEvent>
        {
            new() { Id = "a1", MatchId = m.Id, Started = m.Started + 50_000, Ended = m.Started + 55_000, Type = "延迟突增", Severity = "warn", Summary = "短暂升高",
                    Before = new() { AvgRttMs = 32 }, During = new() { AvgRttMs = 88 }, After = new() { AvgRttMs = 34 } }
        };
        var routes = new List<Cs2RouteSnapshot>
        {
            new() { MatchId = m.Id, T = m.Started, ServerIp = m.ServerIp, Hops = new() { new() { Hop = 1, Ip = "192.168.1.1", AvgMs = 1.0, Status = "ok" } } }
        };

        var html = Cs2ReportGenerator.BuildHtml(m, samples, routes, anomalies);
        Assert.Contains(">竞技<", html);
        Assert.Contains(">警告<", html);
        Assert.DoesNotContain(">warn<", html);
        for (int i = 1; i <= 15; i++) Assert.Contains($"<h2>{i}. ", html);

        var json = Cs2ReportGenerator.BuildJson(m, samples, routes, anomalies);
        Assert.Contains("m_rep1", json);

        var csv = Cs2ReportGenerator.BuildCsvBytes(m, samples, anomalies);
        Assert.True(csv.Length > 3 && csv[0] == 0xEF && csv[1] == 0xBB && csv[2] == 0xBF); // UTF-8 BOM
        Assert.Contains("主动探测丢包_pct", Encoding.UTF8.GetString(csv));

        var pdf = Cs2ReportGenerator.BuildPdf(m, samples, routes, anomalies);
        Assert.True(pdf.Length > 1000);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));

        var zip = Cs2ReportGenerator.BuildEvidenceZip(m, anomalies, samples, routes);
        Assert.True(zip.Length > 500);
        Assert.Equal((byte)'P', zip[0]); Assert.Equal((byte)'K', zip[1]);
    }

    [Fact]
    public void ServerStats_SeparatesDirectAndSdrAndMarksSmallSample()
    {
        long t = 1_700_000_000_000;
        var matches = new List<Cs2MatchRecord>
        {
            new() { Id = "d1", Started = t, Ended = t + 1_800_000, ServerIp = "114.114.114.114", ServerPort = 27015, IsSdr = false, EndpointType = Cs2EndpointType.DirectServer, SampleCount = 100, AvgRttMs = 25, AvgJitterMs = 2, AvgProbeLossPct = 0, ProbeStatus = "ok", Asn = "AS4837", Isp = "中国联通 169" },
            new() { Id = "d2", Started = t + 2_000_000, Ended = t + 3_800_000, ServerIp = "114.114.114.114", ServerPort = 27015, IsSdr = false, EndpointType = Cs2EndpointType.DirectServer, SampleCount = 100, AvgRttMs = 28, AvgJitterMs = 3, AvgProbeLossPct = 0.5, ProbeStatus = "ok", Asn = "AS4837", Isp = "中国联通 169" },
            new() { Id = "d3", Started = t + 4_000_000, Ended = t + 5_800_000, ServerIp = "114.114.114.114", ServerPort = 27015, IsSdr = false, EndpointType = Cs2EndpointType.DirectServer, SampleCount = 100, AvgRttMs = 24, AvgJitterMs = 2, AvgProbeLossPct = 0, ProbeStatus = "ok", Asn = "AS4837", Isp = "中国联通 169" },
            new() { Id = "s1", Started = t, Ended = t + 1_800_000, ServerIp = "162.254.192.10", ServerPort = 27035, IsSdr = true, EndpointType = Cs2EndpointType.SdrRelay, SampleCount = 80, AvgRttMs = 45, AvgJitterMs = 5, AvgProbeLossPct = 100, ProbeStatus = "icmp_restricted", Asn = "AS32590", Isp = "Valve SDR" },
        };

        var all = Cs2ServerStats.Aggregate(matches);
        Assert.Equal(2, all.Count);
        var direct = all.Single(x => !x.IsSdr);
        var sdr = all.Single(x => x.IsSdr);
        Assert.Equal(3, direct.MatchCount);
        Assert.False(direct.SmallSample);
        Assert.Equal(1, sdr.MatchCount);
        Assert.True(sdr.SmallSample);
        // ICMP 受限不得计入主动探测丢包率
        Assert.Null(sdr.AvgProbeLossPct);

        Assert.Single(Cs2ServerStats.Aggregate(matches, sdrFilter: true));
        Assert.Single(Cs2ServerStats.Aggregate(matches, sdrFilter: false));
    }

    [Fact]
    public void ServerStats_ComparesRouteDiffs()
    {
        var a = new Cs2RouteSnapshot
        {
            MatchId = "m1",
            Hops = new() { new() { Hop = 1, Ip = "192.168.1.1", AvgMs = 1 }, new() { Hop = 2, Ip = "10.0.0.1", AvgMs = 10 }, new() { Hop = 3, Ip = "218.88.1.1", AvgMs = 25 } }
        };
        var b = new Cs2RouteSnapshot
        {
            MatchId = "m2",
            Hops = new() { new() { Hop = 1, Ip = "192.168.1.1", AvgMs = 1 }, new() { Hop = 2, Ip = "10.0.0.2", AvgMs = 12 }, new() { Hop = 3, Ip = "218.88.1.1", AvgMs = 26 } }
        };
        var json = System.Text.Json.JsonSerializer.Serialize(Cs2ServerStats.CompareRoutes(a, b));
        Assert.Contains("\"diffCount\":1", json);
        Assert.Contains("10.0.0.2", json);
    }
}
