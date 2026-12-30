using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TraceMe.Cs2;

/// <summary>
/// CS2 官方 Game State Integration (GSI) 解析器与本地配置助手。
/// 仅在用户显式确认后写入 gamestate_integration_traceme.cfg，绝不修改启动参数或游戏二进制。
/// </summary>
public sealed class Cs2GsiListener
{
    public const string CfgFileName = "gamestate_integration_traceme.cfg";
    Cs2GsiSnapshot? _latest;
    readonly object _gate = new();

    public Cs2GsiSnapshot? Latest { get { lock (_gate) return _latest; } }

    public Cs2GsiSnapshot? Ingest(string rawJson, long nowMs)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var snap = new Cs2GsiSnapshot { ReceivedAt = nowMs };

            if (root.TryGetProperty("map", out var map))
            {
                if (map.TryGetProperty("name", out var mn)) snap.MapName = mn.GetString();
                if (map.TryGetProperty("mode", out var mm)) snap.Mode = mm.GetString();
                if (map.TryGetProperty("phase", out var mp)) snap.MapPhase = mp.GetString();
                if (map.TryGetProperty("round", out var mr) && mr.TryGetInt32(out var rn)) snap.Round = rn;
                if (map.TryGetProperty("team_ct", out var ct) && ct.TryGetProperty("score", out var cts) && cts.TryGetInt32(out var ctv))
                    snap.ScoreCt = ctv;
                if (map.TryGetProperty("team_t", out var tt) && tt.TryGetProperty("score", out var tts) && tts.TryGetInt32(out var ttv))
                    snap.ScoreT = ttv;
            }
            if (root.TryGetProperty("round", out var rd) && rd.TryGetProperty("phase", out var rp))
                snap.RoundPhase = rp.GetString();
            if (root.TryGetProperty("player", out var pl))
            {
                if (pl.TryGetProperty("activity", out var act)) snap.PlayerActivity = act.GetString();
                if (pl.TryGetProperty("team", out var tm)) snap.PlayerTeam = tm.GetString();
            }

            lock (_gate) _latest = snap;
            return snap;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Clear() { lock (_gate) _latest = null; }

    /// <summary>只读探测本机 Steam 与 CS2 安装目录（支持多库 libraryfolders.vdf）。</summary>
    public static string? DetectCs2Dir()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var steamRoots = new List<string>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string sp && !string.IsNullOrWhiteSpace(sp))
                steamRoots.Add(sp.Replace('/', '\\'));
            if (key?.GetValue("SourceModInstallPath") is string smp && !string.IsNullOrWhiteSpace(smp))
                steamRoots.Add(Path.GetFullPath(Path.Combine(smp, "..", "..")));
        }
        catch { }

        steamRoots.AddRange(new[]
        {
            @"C:\Program Files (x86)\Steam",
            @"D:\Steam",
            @"D:\SteamLibrary",
            @"D:\steam1",
            @"E:\SteamLibrary"
        });

        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sr in steamRoots.Where(Directory.Exists))
        {
            libraries.Add(sr);
            var vdf = Path.Combine(sr, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf)) continue;
            try
            {
                var text = File.ReadAllText(vdf);
                foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
                {
                    var p = m.Groups[1].Value.Replace("\\\\", "\\");
                    if (Directory.Exists(p)) libraries.Add(p);
                }
            }
            catch { }
        }

        foreach (var lib in libraries)
        {
            var candidate = Path.Combine(lib, "steamapps", "common", "Counter-Strike Global Offensive");
            if (Directory.Exists(Path.Combine(candidate, "game", "csgo"))) return candidate;
            // 兼容直接指向 SteamLibrary 根目录
            var direct = Path.Combine(lib, "common", "Counter-Strike Global Offensive");
            if (Directory.Exists(Path.Combine(direct, "game", "csgo"))) return direct;
        }
        return null;
    }

    public static string? GetCfgPath(string? cs2Dir) =>
        string.IsNullOrWhiteSpace(cs2Dir) ? null : Path.Combine(cs2Dir, "game", "csgo", "cfg", CfgFileName);

    public static string BuildGsiConfigContent(int port) =>
        $$"""
        "TraceMe CS2 Monitor"
        {
            "uri" "http://127.0.0.1:{{port}}/api/cs2/gsi"
            "timeout" "5.0"
            "buffer" "0.1"
            "throttle" "0.5"
            "heartbeat" "15.0"
            "data"
            {
                "provider" "1"
                "map" "1"
                "round" "1"
                "player_id" "1"
                "player_state" "1"
            }
        }
        """;

    public static (bool ok, string path, string? error) InstallConfig(int port, string? explicitCs2Dir = null)
    {
        var cs2Dir = string.IsNullOrWhiteSpace(explicitCs2Dir) ? DetectCs2Dir() : explicitCs2Dir;
        if (string.IsNullOrWhiteSpace(cs2Dir))
            return (false, "", "未能自动找到 CS2 安装目录，请手动选择 Counter-Strike Global Offensive 根目录。");

        var cfgDir = Path.Combine(cs2Dir, "game", "csgo", "cfg");
        if (!Directory.Exists(cfgDir))
            return (false, cfgDir, $"未找到 cfg 目录：{cfgDir}");

        var cfgPath = Path.Combine(cfgDir, CfgFileName);
        try
        {
            File.WriteAllText(cfgPath, BuildGsiConfigContent(port), new UTF8Encoding(false));
            return (true, cfgPath, null);
        }
        catch (Exception e)
        {
            return (false, cfgPath, "写入 GSI 配置文件失败：" + e.Message);
        }
    }
}
