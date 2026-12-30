using System.Net;
using System.Text;
using TraceMe.Cs2;
using TraceMe.Engine;
using TraceMe.Services;

namespace TraceMe.Api;

public sealed record Cs2MarkReq(string? Note);
public sealed record Cs2CompareReq(string[]? Ids);
public sealed record Cs2GsiInstallReq(string? Cs2Dir, bool Confirmed);
public sealed record Cs2StorageDirReq(string? Dir);
public sealed record Cs2CleanupReq(int? RetentionDays);
public sealed record Cs2AutoStartReq(bool Enabled);
public sealed record Cs2RouteCompareReq(string? MatchIdA, string? MatchIdB);

public static class Cs2Endpoints
{
    public static void MapCs2Api(this WebApplication app, Hub hub, int listenPort)
    {
        // ---- 实时监测与配置
        app.MapGet("/api/cs2/status", () => hub.Cs2.GetLiveSnapshot());
        app.MapGet("/api/cs2/config", () => hub.Cs2.Config);
        app.MapPut("/api/cs2/config", (Cs2Settings s) => Results.Ok(hub.Cs2.SaveConfig(s)));

        // ---- CS2 官方 GSI 回环回调（免 X-TraceMe，但强制校验来源为本机回环）
        app.MapPost("/api/cs2/gsi", async (HttpContext ctx) =>
        {
            var rip = ctx.Connection.RemoteIpAddress;
            if (rip != null && !IPAddress.IsLoopback(rip.IsIPv4MappedToIPv6 ? rip.MapToIPv4() : rip))
                return Results.StatusCode(403);
            using var sr = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var raw = await sr.ReadToEndAsync();
            var snap = hub.Cs2.Gsi.Ingest(raw, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return snap != null ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = "invalid gsi payload" });
        });

        app.MapGet("/api/cs2/gsi/status", () => hub.Cs2.GetDataSourceStatus());
        app.MapPost("/api/cs2/gsi/install", (Cs2GsiInstallReq r) =>
        {
            if (!r.Confirmed) return Results.BadRequest(new { error = "需要用户明确确认后才能写入 GSI 配置文件。" });
            var (ok, path, err) = Cs2GsiListener.InstallConfig(listenPort, r.Cs2Dir);
            return ok ? Results.Ok(new { ok = true, path }) : Results.BadRequest(new { error = err, path });
        });

        // ---- 手动打点“我刚卡顿了”
        app.MapPost("/api/cs2/mark", (Cs2MarkReq? r) => Results.Ok(hub.Cs2.CreateManualMark(r?.Note)));

        // ---- 历史对局
        app.MapGet("/api/cs2/matches", (long? from, long? to, string? map, string? ip, string? isp, string? asn, string? severity, string? q, int? limit) =>
            hub.Db.QueryCs2Matches(from, to, map, ip, isp, asn, severity, q, limit ?? 200));

        app.MapGet("/api/cs2/matches/{id}", (string id) =>
        {
            var m = hub.Db.GetCs2Match(id);
            if (m == null) return Results.NotFound();
            return Results.Ok(new
            {
                match = m,
                samples = hub.Db.GetCs2MatchSamples(id),
                routes = hub.Db.GetCs2MatchRoutes(id),
                anomalies = hub.Db.QueryCs2Anomalies(matchId: id, limit: 500)
            });
        });

        app.MapDelete("/api/cs2/matches/{id}", (string id) =>
            hub.Db.DeleteCs2Match(id) ? Results.NoContent() : Results.NotFound());

        app.MapPost("/api/cs2/matches/compare", (Cs2CompareReq r) =>
        {
            var ids = (r.Ids ?? Array.Empty<string>()).Take(8).ToList();
            var matches = ids.Select(id => hub.Db.GetCs2Match(id)).Where(m => m != null).Cast<Cs2MatchRecord>().ToList();
            return Results.Ok(new { matches });
        });

        app.MapGet("/api/cs2/matches/{id}/report", (string id, string? format, HttpContext ctx) =>
        {
            var m = hub.Db.GetCs2Match(id);
            if (m == null) return Results.NotFound();
            var samples = hub.Db.GetCs2MatchSamples(id);
            var routes = hub.Db.GetCs2MatchRoutes(id);
            var anomalies = hub.Db.QueryCs2Anomalies(matchId: id, limit: 500);
            var fmt = (format ?? "html").ToLowerInvariant();
            switch (fmt)
            {
                case "json":
                    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"cs2-report-{id}.json\"";
                    return Results.Text(Cs2ReportGenerator.BuildJson(m, samples, routes, anomalies), "application/json; charset=utf-8");
                case "csv":
                    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"cs2-report-{id}.csv\"";
                    return Results.File(Cs2ReportGenerator.BuildCsvBytes(m, samples, anomalies), "text/csv; charset=utf-8");
                case "pdf":
                    ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"cs2-report-{id}.pdf\"";
                    return Results.File(Cs2ReportGenerator.BuildPdf(m, samples, routes, anomalies), "application/pdf");
                default:
                    ctx.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src data:";
                    return Results.Text(Cs2ReportGenerator.BuildHtml(m, samples, routes, anomalies), "text/html; charset=utf-8");
            }
        });

        app.MapGet("/api/cs2/matches/{id}/evidence.zip", (string id, HttpContext ctx) =>
        {
            var m = hub.Db.GetCs2Match(id);
            if (m == null) return Results.NotFound();
            var samples = hub.Db.GetCs2MatchSamples(id);
            var routes = hub.Db.GetCs2MatchRoutes(id);
            var anomalies = hub.Db.QueryCs2Anomalies(matchId: id, limit: 500);
            var zip = Cs2ReportGenerator.BuildEvidenceZip(m, anomalies, samples, routes);
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"cs2-evidence-{id}.zip\"";
            return Results.File(zip, "application/zip");
        });

        // ---- 服务器历史质量统计（区分直连/SDR）
        app.MapGet("/api/cs2/servers", (bool? sdr, string? subnet, string? isp, string? asn, bool? highAnomaly, long? from, long? to) =>
        {
            var matches = hub.Db.QueryCs2Matches(fromMs: from, toMs: to, limit: 1000);
            var agg = Cs2ServerStats.Aggregate(matches, sdr, subnet, isp, asn, highAnomaly == true);
            return Results.Ok(new { formula = Cs2ServerStats.FormulaDescription, servers = agg });
        });

        app.MapPost("/api/cs2/servers/compare", (Cs2CompareReq r) =>
        {
            var keys = (r.Ids ?? Array.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var matches = hub.Db.QueryCs2Matches(limit: 1000);
            var agg = Cs2ServerStats.Aggregate(matches).Where(s => keys.Contains(s.Key) || keys.Contains(s.Ip)).ToList();
            return Results.Ok(new { servers = agg });
        });

        // ---- 异常证据集中检索与导出
        app.MapGet("/api/cs2/anomalies", (string? matchId, string? type, string? severity, bool? manual, string? ip, int? limit) =>
            hub.Db.QueryCs2Anomalies(matchId, type, severity, manual, ip, limit ?? 200));

        app.MapGet("/api/cs2/anomalies/{id}", (string id) =>
            hub.Db.GetCs2Anomaly(id) is { } a ? Results.Ok(a) : Results.NotFound());

        app.MapDelete("/api/cs2/anomalies/{id}", (string id) =>
            hub.Db.DeleteCs2Anomaly(id) ? Results.NoContent() : Results.NotFound());

        app.MapGet("/api/cs2/anomalies/{id}/evidence.zip", (string id, HttpContext ctx) =>
        {
            var a = hub.Db.GetCs2Anomaly(id);
            if (a == null) return Results.NotFound();
            var m = a.MatchId != null ? hub.Db.GetCs2Match(a.MatchId) : null;
            var zip = Cs2ReportGenerator.BuildEvidenceZip(m, new List<Cs2AnomalyEvent> { a });
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"cs2-anomaly-{id}.zip\"";
            return Results.File(zip, "application/zip");
        });

        // ---- 跨对局路由差异对比
        app.MapPost("/api/cs2/routes/compare", (Cs2RouteCompareReq r) =>
        {
            var ra = !string.IsNullOrWhiteSpace(r.MatchIdA) ? hub.Db.GetCs2MatchRoutes(r.MatchIdA).LastOrDefault() : null;
            var rb = !string.IsNullOrWhiteSpace(r.MatchIdB) ? hub.Db.GetCs2MatchRoutes(r.MatchIdB).LastOrDefault() : null;
            return Results.Ok(Cs2ServerStats.CompareRoutes(ra, rb));
        });

        // ---- 存储空间 / 清理 / 数据目录配置 / 开机自启
        app.MapGet("/api/cs2/storage", () => hub.Cs2.GetStorageInfo());
        app.MapPost("/api/cs2/storage/cleanup", (Cs2CleanupReq? r) => Results.Ok(hub.Cs2.CleanupStorage(r?.RetentionDays)));
        app.MapPost("/api/cs2/storage/dir", (Cs2StorageDirReq r) =>
        {
            if (string.IsNullOrWhiteSpace(r.Dir)) return Results.BadRequest(new { error = "目录不能为空" });
            try
            {
                AppPaths.SaveDataDirConfig(r.Dir);
                return Results.Ok(new { ok = true, dir = AppPaths.DataDir, note = "已保存新数据目录配置，重启 TraceMe 后生效。" });
            }
            catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
        });

        app.MapPost("/api/cs2/autostart", (Cs2AutoStartReq r) =>
        {
            var (ok, err) = Cs2TrayService.SetAutoStart(r.Enabled);
            if (!ok) return Results.BadRequest(new { error = err });
            var cfg = hub.Cs2.Config;
            cfg.AutoStart = r.Enabled;
            hub.Cs2.SaveConfig(cfg);
            return Results.Ok(new { ok = true, enabled = r.Enabled });
        });
    }
}
