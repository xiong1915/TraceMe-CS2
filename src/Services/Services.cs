using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Jint;
using JintEngine = Jint.Engine;
using Acornima.Ast;
using Jint.Native;
using Jint.Runtime;
using TraceMe.Data;
using TraceMe.Models;

namespace TraceMe.Services;

public static class AppPaths
{
    static string? _cachedDataDir;
    public static string ConfigFilePath => System.IO.Path.Combine(AppContext.BaseDirectory, "data-path.json");
    public static string PortableMarkerPath => System.IO.Path.Combine(AppContext.BaseDirectory, "portable-mode");

    public static string DataDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("TRACEME_DATA");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            if (_cachedDataDir != null) return _cachedDataDir;
            return _cachedDataDir = ResolveDefaultDataDir();
        }
    }

    public static void ResetCache() => _cachedDataDir = null;

    static string ResolveDefaultDataDir()
    {
        // 1) Explicit user choice stored next to the executable
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(ConfigFilePath));
                if (doc.RootElement.TryGetProperty("dataDir", out var prop) && prop.GetString() is { Length: > 0 } configured)
                    return configured;
            }
        }
        catch { }

        // 2) Portable mode marker next to executable
        if (File.Exists(PortableMarkerPath))
            return System.IO.Path.Combine(AppContext.BaseDirectory, "data");

        // 3) Backwards compatibility: keep existing legacy database if present
        var legacy = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TraceMe");
        if (File.Exists(System.IO.Path.Combine(legacy, "traceme.db")))
            return legacy;

        // 4) Default to D: drive when available
        if (OperatingSystem.IsWindows() && Directory.Exists(@"D:\"))
            return @"D:\TraceMe\data";

        return legacy;
    }

    public static bool SaveDataDirConfig(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        var full = System.IO.Path.GetFullPath(dir.Trim());
        Directory.CreateDirectory(full);
        var json = JsonSerializer.Serialize(new { dataDir = full });
        var tmp = ConfigFilePath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, ConfigFilePath, overwrite: true);
        _cachedDataDir = full;
        return true;
    }

    public static string DbPath => System.IO.Path.Combine(DataDir, "traceme.db");
    public static string EvidenceDir => System.IO.Path.Combine(DataDir, "evidence");
    public static string ReportsDir => System.IO.Path.Combine(DataDir, "reports");
    public static string PcapDir => System.IO.Path.Combine(DataDir, "pcap");
}

public static class Elevation
{
    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows()) return Environment.UserName == "root";
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Starts a new elevated copy of this process (UAC prompt). The copy waits for this process to exit before binding the port.</summary>
    public static void RelaunchElevated() => Relaunch(elevate: true);

    /// <summary>Starts a new copy of this process with the same arguments (elevated through UAC, or with the current rights).</summary>
    public static void Relaunch(bool elevate)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine process path.");
        var args = Environment.GetCommandLineArgs().Skip(1).Where(a => !a.StartsWith("--wait-pid") && a != "--open").ToList();
        var parts = new List<string>();
        if (System.IO.Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            parts.Add(Quote(Environment.GetCommandLineArgs()[0]));
        parts.AddRange(args.Select(Quote));
        parts.Add("--wait-pid=" + Environment.ProcessId);
        Process.Start(new ProcessStartInfo(exe, string.Join(' ', parts))
        {
            UseShellExecute = true, Verb = elevate ? "runas" : "", WorkingDirectory = Directory.GetCurrentDirectory()
        });
    }

    static string Quote(string s) => s.Contains(' ') || s.Contains('"') ? "\"" + s.Replace("\"", "\\\"") + "\"" : s;
}

/// <summary>Cached global settings and alert rules, persisted to the database.</summary>
public sealed class SettingsStore
{
    readonly Db _db;
    readonly object _gate = new();
    GlobalSettings _cur;
    List<AlertRule> _alerts;
    List<AppRule> _appRules;

    public SettingsStore(Db db)
    {
        _db = db;
        _cur = Load();
        _alerts = db.LoadAlerts();
        _appRules = db.LoadAppRules();
    }

    GlobalSettings Load()
    {
        try
        {
            var j = _db.GetSetting("global");
            if (j != null) return JsonSerializer.Deserialize<GlobalSettings>(j)!.Normalize();
        }
        catch (JsonException) { }
        return new GlobalSettings().Normalize();
    }

    public GlobalSettings Current { get { lock (_gate) return _cur; } }
    public IReadOnlyList<AlertRule> Alerts { get { lock (_gate) return _alerts.ToList(); } }
    public IReadOnlyList<AppRule> AppRules { get { lock (_gate) return _appRules.ToList(); } }

    public AppRule UpsertAppRule(AppRule r)
    {
        r.Normalize();
        lock (_gate)
        {
            var other = _appRules.FirstOrDefault(x => x.Key == r.Key && x.Id != r.Id);
            if (other != null) throw new ArgumentException($"There is already a rule for {r.Key}.");
            _db.SaveAppRule(r);
            var i = _appRules.FindIndex(x => x.Id == r.Id);
            if (i >= 0) _appRules[i] = r; else _appRules.Add(r);
        }
        return r;
    }

    public bool DeleteAppRule(string id)
    {
        _db.DeleteAppRule(id);
        lock (_gate) return _appRules.RemoveAll(x => x.Id == id) > 0;
    }

    public void Save(GlobalSettings s)
    {
        s.Normalize();
        _db.SetSetting("global", JsonSerializer.Serialize(s));
        lock (_gate) _cur = s;
    }

    public AlertRule UpsertAlert(AlertRule a)
    {
        a.Normalize();
        _db.SaveAlert(a);
        lock (_gate)
        {
            var i = _alerts.FindIndex(x => x.Id == a.Id);
            if (i >= 0) _alerts[i] = a; else _alerts.Add(a);
        }
        return a;
    }

    public bool DeleteAlert(string id)
    {
        _db.DeleteAlert(id);
        lock (_gate) return _alerts.RemoveAll(a => a.Id == id) > 0;
    }
}

public sealed record BusMessage(EventRecord Event, string? Sound, bool Toast);

/// <summary>Persists events and fans them out to live subscribers (the UI's toast/sound stream).</summary>
public sealed class EventBus
{
    readonly Db _db;
    readonly ConcurrentDictionary<Guid, System.Threading.Channels.Channel<BusMessage>> _subs = new();

    public EventBus(Db db) => _db = db;

    public EventRecord Publish(string? tid, string type, string severity, string message, string? data = null, string? sound = null, bool toast = true)
    {
        var e = new EventRecord { T = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Tid = tid, Type = type, Severity = severity, Message = message, Data = data };
        try { _db.InsertEvent(e); } catch (Exception ex) { Console.Error.WriteLine("[events] " + ex.Message); }
        var msg = new BusMessage(e, sound, toast);
        foreach (var ch in _subs.Values) ch.Writer.TryWrite(msg);
        return e;
    }

    public (System.Threading.Channels.ChannelReader<BusMessage> reader, IDisposable sub) Subscribe()
    {
        var id = Guid.NewGuid();
        var ch = System.Threading.Channels.Channel.CreateBounded<BusMessage>(new System.Threading.Channels.BoundedChannelOptions(100)
        { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });
        _subs[id] = ch;
        return (ch.Reader, new Unsub(() => { _subs.TryRemove(id, out _); ch.Writer.TryComplete(); }));
    }

    sealed class Unsub(Action a) : IDisposable { public void Dispose() => a(); }
}

/// <summary>Reverse DNS with a cache (failures are retried after ten minutes).</summary>
public sealed class DnsService
{
    record Entry(string? Name, DateTime At);
    readonly ConcurrentDictionary<string, Entry> _cache = new();
    readonly ConcurrentDictionary<string, byte> _inflight = new();

    /// <summary>Returns the cached name (null if unknown). When <paramref name="lookup"/> is true a missing entry triggers a background lookup.</summary>
    public string? TryGet(string ip, bool lookup)
    {
        if (_cache.TryGetValue(ip, out var e))
        {
            if (e.Name != null || DateTime.UtcNow - e.At < TimeSpan.FromMinutes(10) || !lookup) return e.Name;
        }
        if (lookup && _inflight.TryAdd(ip, 0))
            _ = Task.Run(async () =>
            {
                string? name = null;
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    var he = await Dns.GetHostEntryAsync(ip, cts.Token);
                    name = he.HostName is { Length: > 0 } h && h != ip ? h : null;
                }
                catch { }
                _cache[ip] = new Entry(name, DateTime.UtcNow);
                _inflight.TryRemove(ip, out _);
            });
        return _cache.TryGetValue(ip, out var e2) ? e2.Name : null;
    }
}

public sealed record AsnInfo(string? Asn, string? Prefix, string? Country, string? Registry, string? Name, bool Private);

/// <summary>中文常见运营商 / ASN 映射与离线回退（重点覆盖国内三大运营商、云厂商及 Valve/SDR）。</summary>
public static class ChinaIspMap
{
    static readonly Dictionary<string, (string isp, string region)> KnownAsns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AS4837"] = ("中国联通 169 骨干网", "中国"),
        ["AS9929"] = ("中国联通 A 网 (CUII)", "中国"),
        ["AS17621"] = ("中国联通上海", "中国·上海"),
        ["AS17622"] = ("中国联通广州", "中国·广东"),
        ["AS17623"] = ("中国联通深圳", "中国·广东"),
        ["AS4134"] = ("中国电信 163 骨干网", "中国"),
        ["AS4809"] = ("中国电信 CN2", "中国"),
        ["AS4812"] = ("中国电信上海", "中国·上海"),
        ["AS4816"] = ("中国电信广东", "中国·广东"),
        ["AS9808"] = ("中国移动骨干网", "中国"),
        ["AS56040"] = ("中国移动广东", "中国·广东"),
        ["AS56041"] = ("中国移动浙江", "中国·浙江"),
        ["AS56042"] = ("中国移动四川", "中国·四川"),
        ["AS56046"] = ("中国移动江苏", "中国·江苏"),
        ["AS24400"] = ("中国移动上海", "中国·上海"),
        ["AS24445"] = ("中国移动河南", "中国·河南"),
        ["AS7497"] = ("中国科技网 CSTNET", "中国"),
        ["AS4538"] = ("教育网 CERNET", "中国"),
        ["AS58461"] = ("中国电信江苏", "中国·江苏"),
        ["AS58543"] = ("中国广电骨干网", "中国"),
        ["AS7641"] = ("中国广电/有线", "中国"),
        ["AS45102"] = ("阿里云 BGP", "中国"),
        ["AS37963"] = ("阿里云杭州/国内", "中国"),
        ["AS45090"] = ("腾讯云 BGP", "中国"),
        ["AS132203"] = ("腾讯云全球", "中国/全球"),
        ["AS55990"] = ("华为云", "中国"),
        ["AS136907"] = ("华为云国际", "全球"),
        ["AS32590"] = ("Valve Corporation (Steam / SDR)", "全球"),
        ["AS13335"] = ("Cloudflare", "全球"),
        ["AS15169"] = ("Google", "全球"),
        ["AS8075"] = ("Microsoft Azure", "全球"),
        ["AS16509"] = ("Amazon AWS", "全球"),
    };

    public static (string? isp, string? region) Lookup(string? asn, string? name, string? country)
    {
        if (!string.IsNullOrEmpty(asn) && KnownAsns.TryGetValue(asn, out var hit))
            return (hit.isp, hit.region);
        if (!string.IsNullOrEmpty(name))
        {
            var upper = name.ToUpperInvariant();
            if (upper.Contains("VALVE")) return ("Valve Corporation (Steam / SDR)", country ?? "全球");
            if (upper.Contains("CHINA169") || upper.Contains("CNCGROUP") || upper.Contains("UNICOM")) return ("中国联通", country == "CN" ? "中国" : country);
            if (upper.Contains("CHINANET") || upper.Contains("CHINATELECOM")) return ("中国电信", country == "CN" ? "中国" : country);
            if (upper.Contains("CMNET") || upper.Contains("CHINA MOBILE") || upper.Contains("CMCC")) return ("中国移动", country == "CN" ? "中国" : country);
            if (upper.Contains("CBN") || upper.Contains("BROADCAST")) return ("中国广电", country == "CN" ? "中国" : country);
            if (upper.Contains("ALIBABA") || upper.Contains("ALIYUN")) return ("阿里云", country == "CN" ? "中国" : country);
            if (upper.Contains("TENCENT")) return ("腾讯云", country == "CN" ? "中国" : country);
            if (upper.Contains("PERFECT WORLD") || upper.Contains("WANMEI")) return ("完美世界", country == "CN" ? "中国" : country);
            return (name, country == "CN" ? "中国" : country);
        }
        return (null, country == "CN" ? "中国" : country);
    }

    public static string? RegionHint(string ip)
    {
        if (!IPAddress.TryParse(ip, out var a) || a.AddressFamily != AddressFamily.InterNetwork) return null;
        var b = a.GetAddressBytes();
        // Valve 常见 SDR/游戏段（用于离线/无 ASN 查询时辅助标注，仍需与日志/ASN 交叉确认）
        if (IsInCidr(b, 162, 254, 192, 0, 22) || IsInCidr(b, 155, 133, 224, 0, 19) || IsInCidr(b, 146, 66, 152, 0, 21) ||
            IsInCidr(b, 103, 10, 124, 0, 23) || IsInCidr(b, 103, 28, 54, 0, 23) || IsInCidr(b, 185, 25, 180, 0, 22) ||
            IsInCidr(b, 192, 69, 96, 0, 22) || IsInCidr(b, 205, 196, 6, 0, 24) || IsInCidr(b, 208, 78, 164, 0, 22))
            return "Valve SDR/游戏网络";
        return null;
    }

    public static bool IsValveSdrRange(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return IsInCidr(b, 162, 254, 192, 0, 22)
            || IsInCidr(b, 155, 133, 224, 0, 19)
            || IsInCidr(b, 146, 66, 152, 0, 21)
            || IsInCidr(b, 103, 10, 124, 0, 23)
            || IsInCidr(b, 103, 28, 54, 0, 23)
            || IsInCidr(b, 185, 25, 180, 0, 22)
            || IsInCidr(b, 192, 69, 96, 0, 22)
            || IsInCidr(b, 205, 196, 6, 0, 24)
            || IsInCidr(b, 208, 78, 164, 0, 22);
    }

    static bool IsInCidr(byte[] addr, byte c0, byte c1, byte c2, byte c3, int prefix)
    {
        uint ipVal = ((uint)addr[0] << 24) | ((uint)addr[1] << 16) | ((uint)addr[2] << 8) | addr[3];
        uint netVal = ((uint)c0 << 24) | ((uint)c1 << 16) | ((uint)c2 << 8) | c3;
        uint mask = prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);
        return (ipVal & mask) == (netVal & mask);
    }
}

/// <summary>AS owner lookup through Team Cymru's whois service (opt-in; sends hop IPs to a third party).</summary>
public sealed class AsnService
{
    readonly Db _db;
    readonly ConcurrentDictionary<string, AsnInfo?> _cache = new();
    readonly ConcurrentDictionary<string, byte> _inflight = new();
    readonly SemaphoreSlim _gate = new(4);

    public AsnService(Db db) => _db = db;

    public static bool IsPrivate(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = a.GetAddressBytes();
            return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC;
        }
        var v = a.GetAddressBytes();
        return v[0] == 10 || (v[0] == 172 && v[1] >= 16 && v[1] <= 31) || (v[0] == 192 && v[1] == 168)
            || (v[0] == 169 && v[1] == 254) || (v[0] == 100 && v[1] >= 64 && v[1] <= 127) || v[0] == 0;
    }

    public AsnInfo? TryGet(string ip, bool lookup)
    {
        if (_cache.TryGetValue(ip, out var info)) return info;
        if (!IPAddress.TryParse(ip, out var addr)) return null;
        if (IsPrivate(addr)) return _cache[ip] = new AsnInfo(null, null, null, null, "Private network", true);
        if (!lookup) return null;
        if (_inflight.TryAdd(ip, 0))
            _ = Task.Run(async () =>
            {
                try { _cache[ip] = await LoadAsync(ip, addr); }
                catch { /* try again on a later snapshot */ }
                finally { _inflight.TryRemove(ip, out _); }
            });
        return null;
    }

    async Task<AsnInfo?> LoadAsync(string ip, IPAddress addr)
    {
        var cached = _db.GetAsn(ip);
        if (cached is { } c && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - c.t < 7L * 86_400_000)
            return JsonSerializer.Deserialize<AsnInfo>(c.json);
        await _gate.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("whois.cymru.com", 43, cts.Token);
            var s = tcp.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes($"begin\nverbose\n{addr}\nend\n"), cts.Token);
            using var rd = new StreamReader(s, Encoding.ASCII);
            var text = await rd.ReadToEndAsync(cts.Token);
            var info = Parse(text);
            _db.SetAsn(ip, JsonSerializer.Serialize(info));
            return info;
        }
        finally { _gate.Release(); }
    }

    public static AsnInfo? Parse(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split('|').Select(x => x.Trim()).ToArray();
            if (f.Length < 7 || f[0].Length == 0 || f[0].Equals("AS", StringComparison.OrdinalIgnoreCase)) continue; // header / "Bulk mode" banner
            string? Nz(string x) => x is "" or "NA" ? null : x;
            return new AsnInfo(Nz(f[0]) is { } a ? "AS" + a : null, Nz(f[2]), Nz(f[3]), Nz(f[4]), Nz(f[6]), false);
        }
        return null;
    }
}

/// <summary>Runs user JavaScript (custom columns) in a sandboxed Jint engine: no I/O, time and memory limited.</summary>
public sealed class ScriptHost
{
    readonly object _gate = new();
    readonly JintEngine _engine = Create();
    readonly Dictionary<string, (string body, Jint.Prepared<Script>? prep, string? err)> _cache = new();

    public static JintEngine Create() => new(o =>
    {
        o.Strict = true;
        o.TimeoutInterval(TimeSpan.FromMilliseconds(150));
        o.LimitMemory(16_000_000);
        o.LimitRecursion(64);
    });

    public (object? value, string? error) Eval(string key, string body, IReadOnlyDictionary<string, object?> vars)
    {
        lock (_gate)
        {
            if (!_cache.TryGetValue(key, out var c) || c.body != body)
            {
                try { c = (body, JintEngine.PrepareScript("(function(){\n" + body + "\n})()"), null); }
                catch (Exception e) { c = (body, null, e.Message); }
                _cache[key] = c;
            }
            if (c.prep == null) return (null, c.err);
            try
            {
                foreach (var kv in vars) _engine.SetValue(kv.Key, kv.Value is null ? JsValue.Null : JsValue.FromObject(_engine, kv.Value));
                var r = _engine.Evaluate(c.prep.Value);
                return (Convert(r), null);
            }
            catch (JavaScriptException e) { return (null, e.Message); }
            catch (Exception e) { return (null, e.Message); }
        }
    }

    static object? Convert(JsValue v) =>
        v.IsNumber() ? (double.IsFinite(v.AsNumber()) ? v.AsNumber() : null)
        : v.IsString() ? v.AsString()
        : v.IsBoolean() ? v.AsBoolean()
        : null;
}
