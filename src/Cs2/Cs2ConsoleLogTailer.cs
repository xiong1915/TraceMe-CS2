using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace TraceMe.Cs2;

/// <summary>
/// 可选的 CS2 控制台日志纯只读追踪器（需用户自行在 Steam 启动选项添加 -condebug）。
/// 绝不修改启动参数或游戏文件；文件不存在时优雅降级为「不可用」。
/// </summary>
public sealed class Cs2ConsoleLogTailer
{
    static readonly Regex RxIpPort = new(@"(\d{1,3}(?:\.\d{1,3}){3}):(\d{2,5})", RegexOptions.Compiled);
    static readonly Regex RxSdr = new(@"(?:SteamDatagram|SDR|relay|sdr\s+relay|via\s+relay)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxSdrPop = new(@"POP\s*'?([a-z]{3,5})'?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxLoss = new(@"(?:loss|packet\s*loss|丢包)[^0-9]{0,12}(\d+(?:\.\d+)?)\s*%", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxJitter = new(@"(?:jitter|抖动)[^0-9]{0,12}(\d+(?:\.\d+)?)\s*ms", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxPing = new(@"(?:ping|rtt|latency|延迟)[^0-9]{0,12}(\d+(?:\.\d+)?)\s*ms", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxTickMiss = new(@"(?:missed\s*tick|tick\s*miss|late\s*tick|recv\s*margin)[^0-9]{0,16}(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxCmdDrop = new(@"(?:cmd(?:s)?\s*(?:dropped|miss|lost)|command\s*(?:dropped|lost))[^0-9]{0,16}(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxDisconnect = new(@"(?:Disconnect|Connection\s+to\s+server\s+lost|Timed\s+out|Disconnected\s+from)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxReconnect = new(@"(?:Connected\s+to|Connecting\s+to\s+public|Retrying\s+public|Established\s+connection)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    long _offset;
    string? _activePath;
    readonly ConcurrentQueue<string> _recentLines = new();
    const int MaxRecentLines = 500;
    readonly object _gate = new();
    Cs2GameTelemetry? _latest;

    public bool FileExists { get; private set; }
    public string? ActivePath => _activePath;
    public Cs2GameTelemetry? Latest { get { lock (_gate) return _latest; } }
    public event Action<string, long>? OnDisconnectLine;
    public event Action<string, long>? OnConnectLine;

    public static string? ResolveDefaultPath(string? cs2Dir, string? customPath)
    {
        if (!string.IsNullOrWhiteSpace(customPath)) return customPath;
        if (string.IsNullOrWhiteSpace(cs2Dir)) return null;
        return Path.Combine(cs2Dir, "game", "csgo", "console.log");
    }

    public List<string> GetRecentLines(int count = 80) =>
        _recentLines.ToArray().TakeLast(Math.Clamp(count, 1, MaxRecentLines)).ToList();

    public void Poll(string? path, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            FileExists = false;
            _activePath = path;
            return;
        }

        FileExists = true;
        if (_activePath != path)
        {
            _activePath = path;
            try
            {
                var fi = new FileInfo(path);
                // 首次附加只读取末尾最多 32 KB，避免启动时吞掉数百 MB 历史日志
                _offset = Math.Max(0, fi.Length - 32 * 1024);
            }
            catch { _offset = 0; }
        }

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < _offset) _offset = 0; // 游戏重启清空了 console.log
            if (fs.Length == _offset) return;
            fs.Seek(_offset, SeekOrigin.Begin);
            using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? line;
            int count = 0;
            while ((line = sr.ReadLine()) != null && count < 400)
            {
                count++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                ParseLine(line, nowMs);
            }
            _offset = fs.Position;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void ParseLine(string line, long nowMs)
    {
        _recentLines.Enqueue(line);
        while (_recentLines.Count > MaxRecentLines && _recentLines.TryDequeue(out _)) { }

        bool touched = false;
        Cs2GameTelemetry snap;
        lock (_gate)
        {
            snap = _latest == null
                ? new Cs2GameTelemetry { UpdatedAt = nowMs }
                : new Cs2GameTelemetry
                {
                    UpdatedAt = _latest.UpdatedAt,
                    GameReportedLossPct = _latest.GameReportedLossPct,
                    GameReportedJitterMs = _latest.GameReportedJitterMs,
                    GameReportedPingMs = _latest.GameReportedPingMs,
                    TickMissCount = _latest.TickMissCount,
                    CommandDropCount = _latest.CommandDropCount,
                    LastServerIp = _latest.LastServerIp,
                    LastServerPort = _latest.LastServerPort,
                    IsSdrHint = _latest.IsSdrHint,
                    SdrRelayPop = _latest.SdrRelayPop,
                    RawLine = _latest.RawLine
                };
        }

        var sdrMatch = RxSdr.Match(line);
        var popMatch = RxSdrPop.Match(line);
        if (sdrMatch.Success || popMatch.Success)
        {
            snap.IsSdrHint = true;
            if (popMatch.Success) snap.SdrRelayPop = popMatch.Groups[1].Value.ToLowerInvariant();
            touched = true;
        }

        if (RxConnectLineMatch(line))
        {
            var ipm = RxIpPort.Match(line);
            if (ipm.Success && int.TryParse(ipm.Groups[2].Value, out var port))
            {
                snap.LastServerIp = ipm.Groups[1].Value;
                snap.LastServerPort = port;
                touched = true;
            }
            OnConnectLine?.Invoke(line, nowMs);
        }
        else if (RxDisconnect.IsMatch(line))
        {
            OnDisconnectLine?.Invoke(line, nowMs);
            touched = true;
        }

        var lm = RxLoss.Match(line);
        if (lm.Success && double.TryParse(lm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lossVal) && lossVal is >= 0 and <= 100)
        {
            snap.GameReportedLossPct = lossVal;
            touched = true;
        }
        var jm = RxJitter.Match(line);
        if (jm.Success && double.TryParse(jm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var jitVal) && jitVal is >= 0 and <= 5000)
        {
            snap.GameReportedJitterMs = jitVal;
            touched = true;
        }
        var pm = RxPing.Match(line);
        if (pm.Success && double.TryParse(pm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pingVal) && pingVal is >= 0 and <= 5000)
        {
            snap.GameReportedPingMs = pingVal;
            touched = true;
        }
        var tm = RxTickMiss.Match(line);
        if (tm.Success && int.TryParse(tm.Groups[1].Value, out var tickMiss))
        {
            snap.TickMissCount = tickMiss;
            touched = true;
        }
        var cm = RxCmdDrop.Match(line);
        if (cm.Success && int.TryParse(cm.Groups[1].Value, out var cmdDrop))
        {
            snap.CommandDropCount = cmdDrop;
            touched = true;
        }

        if (touched)
        {
            snap.UpdatedAt = nowMs;
            snap.RawLine = line;
            lock (_gate) _latest = snap;
        }
    }

    static bool RxConnectLineMatch(string line) => RxReconnect.IsMatch(line);

    public void ResetTelemetry() { lock (_gate) _latest = null; }
}
