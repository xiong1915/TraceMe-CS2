using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using TraceMe.Services;

namespace TraceMe.Cs2;

/// <summary>
/// 可选轻量 PCAPNG 记录器（默认关闭）。
/// 明确限制：Windows ETW 仅提供包头元数据（IP/端口/方向/包长/时间戳），不包含真实游戏载荷。
/// </summary>
public sealed class Cs2PcapHelper : IDisposable
{
    readonly object _gate = new();
    FileStream? _stream;
    string? _currentFile;
    long _currentBytes;
    const long MaxSingleFileBytes = 20 * 1024 * 1024; // 单文件 20 MB

    public string? CurrentFile { get { lock (_gate) return _currentFile; } }

    public void RecordMetadataPacket(
        bool enabled,
        int maxTotalMb,
        string remoteIp,
        int remotePort,
        int localPort,
        bool inbound,
        int payloadLen,
        long nowMs)
    {
        if (!enabled) return;
        if (!IPAddress.TryParse(remoteIp, out var rip) || rip.AddressFamily != AddressFamily.InterNetwork) return;

        lock (_gate)
        {
            try
            {
                EnsureStream(maxTotalMb, nowMs);
                if (_stream == null) return;

                // 构造合成 Ethernet(14) + IPv4(20) + UDP(8) 包头（payload 置零，标注仅元数据）
                var frame = new byte[42];
                frame[12] = 0x08; frame[13] = 0x00; // IPv4
                frame[14] = 0x45; // v4, IHL 5
                ushort ipLen = (ushort)Math.Clamp(28 + Math.Max(0, payloadLen), 28, 1500);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(16, 2), ipLen);
                frame[22] = 64; frame[23] = 17; // TTL, UDP
                var src = inbound ? rip.GetAddressBytes() : new byte[] { 127, 0, 0, 1 };
                var dst = inbound ? new byte[] { 127, 0, 0, 1 } : rip.GetAddressBytes();
                src.CopyTo(frame, 26);
                dst.CopyTo(frame, 30);
                ushort sp = (ushort)(inbound ? remotePort : localPort);
                ushort dp = (ushort)(inbound ? localPort : remotePort);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(34, 2), sp);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(36, 2), dp);
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(38, 2), (ushort)Math.Clamp(8 + payloadLen, 8, 1480));

                WriteEnhancedPacketBlock(_stream, frame, (uint)Math.Clamp(42 + Math.Max(0, payloadLen), 42, 65535), nowMs);
                _currentBytes += 32 + 44;
                if (_currentBytes >= MaxSingleFileBytes) RotateLocked();
            }
            catch { }
        }
    }

    void EnsureStream(int maxTotalMb, long nowMs)
    {
        if (_stream != null) return;
        Directory.CreateDirectory(AppPaths.PcapDir);
        EnforceQuotaLocked(maxTotalMb);
        var name = $"cs2-meta-{DateTimeOffset.FromUnixTimeMilliseconds(nowMs).LocalDateTime:yyyyMMdd-HHmmss}.pcapng";
        _currentFile = Path.Combine(AppPaths.PcapDir, name);
        _stream = new FileStream(_currentFile, FileMode.Create, FileAccess.Write, FileShare.Read);
        WriteSectionHeader(_stream);
        WriteInterfaceDescription(_stream);
        _currentBytes = 52;
    }

    void RotateLocked()
    {
        try { _stream?.Flush(); _stream?.Dispose(); } catch { }
        _stream = null;
        _currentBytes = 0;
    }

    static void EnforceQuotaLocked(int maxTotalMb)
    {
        long maxBytes = Math.Max(10, maxTotalMb) * 1024L * 1024L;
        var files = new DirectoryInfo(AppPaths.PcapDir).GetFiles("*.pcapng").OrderBy(f => f.LastWriteTimeUtc).ToList();
        long total = files.Sum(f => f.Length);
        foreach (var f in files)
        {
            if (total <= maxBytes) break;
            try { total -= f.Length; f.Delete(); } catch { }
        }
    }

    static void WriteSectionHeader(Stream s)
    {
        // SHB (28 bytes)
        Span<byte> b = stackalloc byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(b[0..4], 0x0A0D0D0A);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..8], 28);
        BinaryPrimitives.WriteUInt32LittleEndian(b[8..12], 0x1A2B3C4D);
        BinaryPrimitives.WriteUInt16LittleEndian(b[12..14], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b[14..16], 0);
        BinaryPrimitives.WriteInt64LittleEndian(b[16..24], -1);
        BinaryPrimitives.WriteUInt32LittleEndian(b[24..28], 28);
        s.Write(b);
    }

    static void WriteInterfaceDescription(Stream s)
    {
        // IDB (20 bytes): LinkType Ethernet (1), SnapLen 65535
        Span<byte> b = stackalloc byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(b[0..4], 0x00000001);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..8], 20);
        BinaryPrimitives.WriteUInt16LittleEndian(b[8..10], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b[10..12], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b[12..16], 65535);
        BinaryPrimitives.WriteUInt32LittleEndian(b[16..20], 20);
        s.Write(b);
    }

    static void WriteEnhancedPacketBlock(Stream s, byte[] frame, uint origLen, long nowMs)
    {
        int padded = (frame.Length + 3) & ~3;
        int total = 32 + padded;
        byte[] b = new byte[total];
        ulong tsUs = (ulong)Math.Max(0, nowMs) * 1000UL;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0, 4), 0x00000006);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4, 4), (uint)total);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(8, 4), 0); // iface 0
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12, 4), (uint)(tsUs >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16, 4), (uint)(tsUs & 0xFFFFFFFF));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20, 4), (uint)frame.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24, 4), origLen);
        frame.CopyTo(b, 28);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(total - 4, 4), (uint)total);
        s.Write(b);
    }

    public void Dispose() { lock (_gate) RotateLocked(); }
}
