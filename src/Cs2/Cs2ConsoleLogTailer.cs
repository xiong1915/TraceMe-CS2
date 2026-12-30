using System.Buffers;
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
    static readonly Regex RxSdr = new(@"(?:\bSteamDatagram\w*|\bSDR\b|\bvia\s+relay\b)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxSdrPop = new(@"\bPOP\b[\s:=]+'?([a-z]{3,5})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxLoss = new(@"(?:loss|packet\s*loss|丢包)[^0-9]{0,12}(\d+(?:\.\d+)?)\s*%", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxJitter = new(@"(?:jitter|抖动)[^0-9]{0,12}(\d+(?:\.\d+)?)\s*ms", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxPing = new(@"(?:ping|rtt|latency|延迟)[^0-9]{0,12}(\d+(?:\.\d+)?)\s*ms", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxTickMiss = new(@"(?:missed\s*tick|tick\s*miss|late\s*tick)[^0-9]{0,16}(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxCmdDrop = new(@"(?:cmd(?:s)?\s*(?:dropped|miss|lost)|command\s*(?:dropped|lost))[^0-9]{0,16}(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxDisconnect = new(@"(?:Disconnect|Connection\s+to\s+server\s+lost|Timed\s+out|Disconnected\s+from)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex RxReconnect = new(@"\b(?:Connected\s+to|Connecting\s+to\s+public|Retrying\s+public|Established\s+connection)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    long _offset;
    string? _activePath;
    readonly Queue<string> _recentLines = new();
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

    int? _pendingTicks, _pendingCommands;
    long _lossAt, _pingAt, _jitterAt, _tickAt, _cmdAt, _serverAt, _sdrAt;

    public Cs2GameTelemetry? Fresh(long now)
    {
        lock (_gate)
        {
            bool Valid(long t) => now - t is >= 0 and <= 30_000;
            if (_latest is not { } v || !Valid(v.UpdatedAt)) return null;
            return new Cs2GameTelemetry
            {
                UpdatedAt = v.UpdatedAt, RawLine = v.RawLine,
                GameReportedLossPct = Valid(_lossAt) ? v.GameReportedLossPct : null,
                GameReportedPingMs = Valid(_pingAt) ? v.GameReportedPingMs : null,
                GameReportedJitterMs = Valid(_jitterAt) ? v.GameReportedJitterMs : null,
                TickMissCount = Valid(_tickAt) ? v.TickMissCount : null,
                CommandDropCount = Valid(_cmdAt) ? v.CommandDropCount : null,
                LastServerIp = Valid(_serverAt) ? v.LastServerIp : null,
                LastServerPort = Valid(_serverAt) ? v.LastServerPort : null,
                IsSdrHint = Valid(_sdrAt) ? v.IsSdrHint : null,
                SdrRelayPop = Valid(_sdrAt) ? v.SdrRelayPop : null
            };
        }
    }

    public Cs2GameTelemetry? TakeSample(long now)
    {
        lock (_gate)
        {
            var v = Fresh(now);
            if (v != null)
            {
                v.TickMissCount = v.TickMissCount.HasValue ? _pendingTicks : null;
                v.CommandDropCount = v.CommandDropCount.HasValue ? _pendingCommands : null;
            }
            _pendingTicks = _pendingCommands = null;
            return v;
        }
    }

    public List<string> GetRecentLines(int count = 80)
    {
        lock (_recentLines) return _recentLines.TakeLast(Math.Clamp(count, 1, MaxRecentLines)).ToList();
    }

    public void Poll(string? path, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            FileExists = false;
            _activePath = null;
            ResetTelemetry();
            return;
        }
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            FileExists = true;
            if (_activePath != path || fs.Length < _offset)
            {
                ResetTelemetry();
                lock (_recentLines) _recentLines.Clear();
                _offset = _activePath != path ? Math.Max(0, fs.Length - 32768) : 0;
                if (_activePath != path && nowMs - new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds() > 30_000)
                    _offset = fs.Length;
                _activePath = path;
                // Skip a partial initial line, never interpret a suffix as a metric.
                if (_offset > 0 && _offset < fs.Length)
                {
                    fs.Position = _offset - 1;
                    int ch;
                    while ((ch = fs.ReadByte()) >= 0 && ch != 10) { }
                    _offset = fs.Position;
                }
            }
            if (fs.Length == _offset) return;
            fs.Position = _offset;
            var bytes = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                int size = fs.ReadAtLeast(bytes, (int)Math.Min(bytes.Length, fs.Length - _offset), false);
                int start = 0;
                // Only commit complete UTF-8 lines, including when the batch limit is hit.
                for (int i = 0, lines = 0; i < size && lines < 400; i++)
                {
                    if (bytes[i] != 10) continue;
                    var line = Encoding.UTF8.GetString(bytes, start, i - start).TrimEnd('\r');
                    if (!string.IsNullOrWhiteSpace(line)) ParseLine(line, nowMs);
                    _offset += i + 1 - start;
                    start = i + 1;
                    lines++;
                }
                if (start == 0 && size == bytes.Length)
                {
                    using var buffer = new MemoryStream();
                    buffer.Write(bytes, 0, size);
                    int b;
                    while ((b = fs.ReadByte()) >= 0 && b != 10) buffer.WriteByte((byte)b);
                    if (b == 10)
                    {
                        ParseLine(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimEnd('\r'), nowMs);
                        _offset = fs.Position;
                    }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(bytes); }
        }
        catch (IOException) { FileExists = false; ResetTelemetry(); }
        catch (UnauthorizedAccessException) { FileExists = false; ResetTelemetry(); }
    }

    public void ParseLine(string line, long nowMs)
    {
        lock (_recentLines)
        {
            if (_recentLines.Count == MaxRecentLines) _recentLines.Dequeue();
            _recentLines.Enqueue(line);
        }
        lock (_gate) ParseMetrics(line, nowMs);
        if (RxConnectLineMatch(line)) OnConnectLine?.Invoke(line, nowMs);
        else if (RxDisconnect.IsMatch(line)) OnDisconnectLine?.Invoke(line, nowMs);
    }

    void ParseMetrics(string line, long nowMs)
    {
        bool touched = false;
        if (RxConnectLineMatch(line) || RxDisconnect.IsMatch(line)) _pendingTicks = _pendingCommands = null;
        Cs2GameTelemetry snap;
        lock (_gate)
        {
            snap = _latest == null || RxConnectLineMatch(line)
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
            _sdrAt = nowMs;
            snap.IsSdrHint = true;
            snap.SdrRelayPop = null;
            if (popMatch.Success) snap.SdrRelayPop = popMatch.Groups[1].Value.ToLowerInvariant();
            touched = true;
        }

        if (RxConnectLineMatch(line))
        {
            var ipm = RxIpPort.Match(line);
            if (ipm.Success && int.TryParse(ipm.Groups[2].Value, out var port))
            {
                _serverAt = nowMs;
                snap.LastServerIp = ipm.Groups[1].Value;
                snap.LastServerPort = port;
                touched = true;
            }
            touched = true;
        }
        else if (RxDisconnect.IsMatch(line))
        {
            snap = new Cs2GameTelemetry();
            touched = true;
        }

        var lm = RxLoss.Match(line);
        if (lm.Success && double.TryParse(lm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lossVal) && lossVal is >= 0 and <= 100)
        {
            _lossAt = nowMs;
            snap.GameReportedLossPct = lossVal;
            touched = true;
        }
        var jm = RxJitter.Match(line);
        if (jm.Success && double.TryParse(jm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var jitVal) && jitVal is >= 0 and <= 5000)
        {
            _jitterAt = nowMs;
            snap.GameReportedJitterMs = jitVal;
            touched = true;
        }
        var pm = RxPing.Match(line);
        if (pm.Success && double.TryParse(pm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pingVal) && pingVal is >= 0 and <= 5000)
        {
            _pingAt = nowMs;
            snap.GameReportedPingMs = pingVal;
            touched = true;
        }
        var tm = RxTickMiss.Match(line);
        if (tm.Success && int.TryParse(tm.Groups[1].Value, out var tickMiss))
        {
            _pendingTicks = (nowMs - _tickAt > 30000 ? 0 : _pendingTicks ?? 0) + tickMiss;
            _tickAt = nowMs;
            snap.TickMissCount = tickMiss;
            touched = true;
        }
        var cm = RxCmdDrop.Match(line);
        if (cm.Success && int.TryParse(cm.Groups[1].Value, out var cmdDrop))
        {
            _pendingCommands = (nowMs - _cmdAt > 30000 ? 0 : _pendingCommands ?? 0) + cmdDrop;
            _cmdAt = nowMs;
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

    public void ResetTelemetry() { lock (_gate) { _latest = null; _pendingTicks = _pendingCommands = null; } }
}
