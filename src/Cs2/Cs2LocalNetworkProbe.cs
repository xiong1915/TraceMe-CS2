using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TraceMe.Cs2;

/// <summary>
/// 本地网关探针、国内参考目标探针与物理网卡错误计数器增量采集（纯只读）。
/// </summary>
public sealed class Cs2LocalNetworkProbe
{
    public sealed record LocalProbeResult(
        string? GatewayIp,
        double? GatewayRttMs,
        double? GatewayLossPct,
        string? ReferenceIp,
        double? ReferenceRttMs,
        double? ReferenceLossPct,
        string? NicName,
        long NicRxErrorsDelta,
        long NicTxErrorsDelta,
        long NicRxDiscardsDelta,
        long NicTxDiscardsDelta);

    readonly Queue<bool> _gwWindow = new();
    readonly Queue<bool> _refWindow = new();
    const int LossWin = 20;

    long _prevRxErr = -1, _prevTxErr = -1, _prevRxDisc = -1, _prevTxDisc = -1;
    string? _prevNicName;
    string? _cachedGateway;
    string? _windowGateway, _windowReference;
    DateTime _lastGwDiscover = DateTime.MinValue;

    public string? DiscoverGateway()
    {
        if (_cachedGateway != null && DateTime.UtcNow - _lastGwDiscover < TimeSpan.FromSeconds(60))
            return _cachedGateway;
        _lastGwDiscover = DateTime.UtcNow;
        _cachedGateway = null;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var name = ni.Name + " " + ni.Description;
                if (name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Pseudo", StringComparison.OrdinalIgnoreCase)) continue;
                var gw = ni.GetIPProperties().GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                if (gw != null)
                {
                    _cachedGateway = gw.Address.ToString();
                    return _cachedGateway;
                }
            }
        }
        catch { }
        return _cachedGateway;
    }

    public async Task<LocalProbeResult> SampleAsync(bool probeGateway, string referenceHost, CancellationToken ct)
    {
        string? gwIp = probeGateway ? DiscoverGateway() : null;
        string? refIp = string.IsNullOrWhiteSpace(referenceHost) ? null : referenceHost;
        if (gwIp != _windowGateway) { _gwWindow.Clear(); _windowGateway = gwIp; }
        if (refIp != _windowReference) { _refWindow.Clear(); _windowReference = refIp; }
        var reference = refIp != null ? PingOnceAsync(refIp, 1200, ct) : null;
        double? gwRtt = null, gwLoss = null;
        if (gwIp != null)
        {
            gwRtt = await PingOnceAsync(gwIp, 800, ct);
            gwLoss = UpdateLoss(_gwWindow, gwRtt != null);
        }

        double? refRtt = null, refLoss = null;
        if (reference != null)
        {
            refRtt = await reference;
            refLoss = UpdateLoss(_refWindow, refRtt != null);
        }

        var (nicName, rxErrD, txErrD, rxDiscD, txDiscD) = ReadNicErrors();
        return new LocalProbeResult(gwIp, gwRtt, gwLoss, refIp, refRtt, refLoss, nicName, rxErrD, txErrD, rxDiscD, txDiscD);
    }

    static double? UpdateLoss(Queue<bool> q, bool ok)
    {
        q.Enqueue(ok);
        while (q.Count > LossWin) q.Dequeue();
        int lost = q.Count(x => !x);
        // A silent ICMP target alone cannot establish a loss percentage.
        if (lost == q.Count) return null;
        return Math.Round(lost * 100.0 / q.Count, 1);
    }

    static async Task<double?> PingOnceAsync(string host, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var p = new Ping();
            var sw = Stopwatch.StartNew();
            var reply = await p.SendPingAsync(host, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken: ct);
            sw.Stop();
            if (ct.IsCancellationRequested) return null;
            return reply.Status == IPStatus.Success ? Math.Round(Math.Max(0.1, sw.Elapsed.TotalMilliseconds), 2) : null;
        }
        catch { return null; }
    }

    (string? name, long rxErrD, long txErrD, long rxDiscD, long txDiscD) ReadNicErrors()
    {
        try
        {
            NetworkInterface? best = null;
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                var desc = ni.Description;
                if (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase))
                    continue;
                var hasGw = ni.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                if (hasGw) { best = ni; break; }
                best ??= ni;
            }
            if (best == null) return (null, 0, 0, 0, 0);

            var st = best.GetIPv4Statistics();
            long rxErr = st.IncomingPacketsWithErrors;
            long txErr = st.OutgoingPacketsWithErrors;
            long rxDisc = st.IncomingPacketsDiscarded;
            long txDisc = OperatingSystem.IsWindows() ? st.OutgoingPacketsDiscarded : 0;

            if (_prevNicName != best.Description || _prevRxErr < 0)
            {
                _prevNicName = best.Description;
                _prevRxErr = rxErr; _prevTxErr = txErr; _prevRxDisc = rxDisc; _prevTxDisc = txDisc;
                return (best.Description, 0, 0, 0, 0);
            }

            long dRxE = Math.Max(0, rxErr - _prevRxErr);
            long dTxE = Math.Max(0, txErr - _prevTxErr);
            long dRxD = Math.Max(0, rxDisc - _prevRxDisc);
            long dTxD = Math.Max(0, txDisc - _prevTxDisc);
            _prevRxErr = rxErr; _prevTxErr = txErr; _prevRxDisc = rxDisc; _prevTxDisc = txDisc;
            return (best.Description, dRxE, dTxE, dRxD, dTxD);
        }
        catch
        {
            return (null, 0, 0, 0, 0);
        }
    }

    public void Reset()
    {
        _gwWindow.Clear();
        _cachedGateway = null;
        _refWindow.Clear();
        _prevRxErr = -1;
    }
}
