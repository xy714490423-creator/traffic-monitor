using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;
using NetFlowGlass.Views;

namespace NetFlowGlass.Tests;

internal static class Program
{
    private const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
    private static readonly IntPtr RT_MANIFEST = new(24);
    private static readonly IntPtr CREATEPROCESS_MANIFEST_RESOURCE_ID = new(1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr hModule);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindResource(IntPtr hModule, IntPtr lpName, IntPtr lpType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr hResData);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    private static int _passed;

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("ASSERTION FAILED: " + message);
        _passed++;
    }

    public static int Main()
    {
        try
        {
            TestWinDivertStructLayout();
            TestPacketParserIPv4AndIPv6();
            TestPacketParserPacketInfo();
            TestTokenBucketShaperAccuracy();
            TestTokenBucketShaperWave1Regressions();
            TestConfigAndHistoryStore();
            TestDailyShardedHistoryAndSettingsStore();
            TestFormattingAndClassification();
            TestUpdateServiceHardening();
            TestStartupTaskMatching();
            TestSpeedLimitInputParser();
            TestEmbeddedWin32Manifest();
            TestFloatingCapsuleAltTabStealth();

            Console.WriteLine($"ALL_TESTS_PASSED ({_passed} assertions verified)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static unsafe void TestWinDivertStructLayout()
    {
        Assert(Marshal.SizeOf<WinDivertAddress>() == 80, $"WinDivertAddress size must be 80, got {Marshal.SizeOf<WinDivertAddress>()}");
        Assert(Marshal.SizeOf<WinDivertDataFlow>() == 64, $"WinDivertDataFlow size must be 64, got {Marshal.SizeOf<WinDivertDataFlow>()}");

        WinDivertAddress addr = default;
        byte* basePtr = (byte*)&addr;
        Assert((byte*)&addr.Timestamp - basePtr == 0, "Timestamp offset == 0");
        Assert((byte*)&addr.FlagsBitfield - basePtr == 8, "FlagsBitfield offset == 8");
        Assert((byte*)&addr.Reserved2 - basePtr == 12, "Reserved2 offset == 12");
        Assert((byte*)&addr.Flow.EndpointId - basePtr == 16, "Flow.EndpointId offset == 16");
        Assert((byte*)&addr.Flow.ProcessId - basePtr == 32, "Flow.ProcessId offset == 32");
        Assert((byte*)&addr.Flow.LocalPort - basePtr == 68, "Flow.LocalPort offset == 68");
        Assert((byte*)&addr.Flow.RemotePort - basePtr == 70, "Flow.RemotePort offset == 70");
        Assert((byte*)&addr.Flow.Protocol - basePtr == 72, "Flow.Protocol offset == 72");

        // Layer = 2 (Flow), Event = 1 (FlowEstablished), Sniffed = 1 (bit 16), Outbound = 1 (bit 17), IPv6 = 1 (bit 20)
        addr.FlagsBitfield = 2u | (1u << 8) | (1u << 16) | (1u << 17) | (1u << 20);
        Assert(addr.Layer == 2, "Layer bitfield");
        Assert(addr.Event == WinDivertEvent.FlowEstablished, "Event bitfield");
        Assert(addr.Sniffed, "Sniffed bitfield");
        Assert(addr.Outbound, "Outbound bitfield");
        Assert(!addr.Loopback, "Loopback false");
        Assert(!addr.Impostor, "Impostor false");
        Assert(addr.IPv6, "IPv6 true");
    }

    private static void TestPacketParserIPv4AndIPv6()
    {
        // 1. IPv4 TCP packet (IHL=20, proto=6, src=54321, dst=443)
        byte[] ipv4Tcp = new byte[40];
        ipv4Tcp[0] = 0x45; // v4, IHL=5 (20B)
        ipv4Tcp[9] = 6;    // TCP
        ipv4Tcp[20] = (byte)(54321 >> 8);
        ipv4Tcp[21] = (byte)(54321 & 0xFF);
        ipv4Tcp[22] = (byte)(443 >> 8);
        ipv4Tcp[23] = (byte)(443 & 0xFF);

        Assert(PacketParser.TryParsePorts(ipv4Tcp, isOutbound: true, out byte p1, out ushort lp1, out ushort rp1), "IPv4 TCP outbound parse");
        Assert(p1 == 6 && lp1 == 54321 && rp1 == 443, "IPv4 TCP outbound ports");

        Assert(PacketParser.TryParsePorts(ipv4Tcp, isOutbound: false, out byte p2, out ushort lp2, out ushort rp2), "IPv4 TCP inbound parse");
        Assert(p2 == 6 && lp2 == 443 && rp2 == 54321, "IPv4 TCP inbound ports");

        // 2. IPv4 UDP with 4B options (IHL=24, proto=17, src=19800, dst=3478)
        byte[] ipv4OptUdp = new byte[36];
        ipv4OptUdp[0] = 0x46; // v4, IHL=6 (24B)
        ipv4OptUdp[9] = 17;   // UDP
        ipv4OptUdp[24] = (byte)(19800 >> 8);
        ipv4OptUdp[25] = (byte)(19800 & 0xFF);
        ipv4OptUdp[26] = (byte)(3478 >> 8);
        ipv4OptUdp[27] = (byte)(3478 & 0xFF);

        Assert(PacketParser.TryParsePorts(ipv4OptUdp, isOutbound: true, out byte p3, out ushort lp3, out ushort rp3), "IPv4 options UDP");
        Assert(p3 == 17 && lp3 == 19800 && rp3 == 3478, "IPv4 options UDP ports");

        // 3. IPv4 non-initial fragment -> TryParsePorts must return false
        ipv4Tcp[6] = 0x00;
        ipv4Tcp[7] = 0x20; // fragment offset = 32
        Assert(!PacketParser.TryParsePorts(ipv4Tcp, isOutbound: true, out _, out _, out _), "IPv4 non-zero fragment skipped");

        // 4. IPv6 UDP with Hop-by-Hop (0) + Fragment (44, offset=0) -> UDP (17)
        byte[] ipv6ExtUdp = new byte[40 + 8 + 8 + 8];
        ipv6ExtUdp[0] = 0x60; // v6
        ipv6ExtUdp[6] = 0;    // NextHdr = Hop-by-Hop
        // Hop-by-Hop at 40..47
        ipv6ExtUdp[40] = 44;  // NextHdr = Fragment
        ipv6ExtUdp[41] = 0;   // ExtLen = (0 + 1) * 8 = 8
        // Fragment at 48..55
        ipv6ExtUdp[48] = 17;  // NextHdr = UDP
        ipv6ExtUdp[50] = 0;   // Frag offset = 0
        ipv6ExtUdp[51] = 1;   // M flag = 1, but offset = 0 (first fragment has UDP header!)
        // UDP at 56..63
        ipv6ExtUdp[56] = (byte)(51413 >> 8);
        ipv6ExtUdp[57] = (byte)(51413 & 0xFF);
        ipv6ExtUdp[58] = (byte)(6881 >> 8);
        ipv6ExtUdp[59] = (byte)(6881 & 0xFF);

        Assert(PacketParser.TryParsePorts(ipv6ExtUdp, isOutbound: true, out byte p6, out ushort lp6, out ushort rp6), "IPv6 ext UDP parse");
        Assert(p6 == 17 && lp6 == 51413 && rp6 == 6881, "IPv6 ext UDP ports");
    }

    private static byte[] BuildIPv4TcpPacket(
        uint srcIp,
        uint dstIp,
        ushort srcPort,
        ushort dstPort,
        byte tcpFlags,
        int payloadLength,
        ushort ident = 0x1234,
        ushort flagsAndFrag = 0)
    {
        int totalLen = 20 + 20 + payloadLength;
        byte[] buf = new byte[totalLen];
        buf[0] = 0x45; // v4, IHL=20
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), (ushort)totalLen);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), ident);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), flagsAndFrag);
        buf[9] = PacketParser.PROTO_TCP;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), srcIp);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), dstIp);

        // TCP header at offset 20
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(20, 2), srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(22, 2), dstPort);
        buf[32] = 0x50; // Data offset = 5 (20 bytes)
        buf[33] = tcpFlags;
        return buf;
    }

    private static void TestPacketParserPacketInfo()
    {
        const uint srcV4 = 0xC0A8010Au; // 192.168.1.10
        const uint dstV4 = 0x5DB8D822u; // 93.184.216.34

        // 1. Pure TCP ACK / SYN / FIN / RST detection vs payload packet
        byte[] pureAck = BuildIPv4TcpPacket(srcV4, dstV4, 54321, 443, tcpFlags: 0x10, payloadLength: 0);
        Assert(PacketParser.TryParsePacketInfo(pureAck, out var ackInfo), "IPv4 pure ACK parses");
        Assert(!ackInfo.IsIPv6 && ackInfo.SrcIp == new UInt128(0, srcV4) && ackInfo.DstIp == new UInt128(0, dstV4), "IPv4 5-tuple IPs");
        Assert(ackInfo.Protocol == PacketParser.PROTO_TCP && ackInfo.SrcPort == 54321 && ackInfo.DstPort == 443, "IPv4 5-tuple ports");
        Assert(ackInfo.IsPureTcpControl, "Pure zero-payload TCP ACK detected as control");
        Assert(!ackInfo.IsFragment && !ackInfo.IsFirstFragment, "Non-fragmented flags");

        byte[] pureSyn = BuildIPv4TcpPacket(srcV4, dstV4, 54321, 443, tcpFlags: 0x02, payloadLength: 0);
        Assert(PacketParser.TryParsePacketInfo(pureSyn, out var synInfo) && synInfo.IsPureTcpControl, "TCP SYN detected as control");

        byte[] pureFin = BuildIPv4TcpPacket(srcV4, dstV4, 54321, 443, tcpFlags: 0x01, payloadLength: 0);
        Assert(PacketParser.TryParsePacketInfo(pureFin, out var finInfo) && !finInfo.IsPureTcpControl,
            "TCP FIN (0x01) must NOT bypass paced FIFO queue as pure control");

        byte[] finAck = BuildIPv4TcpPacket(srcV4, dstV4, 54321, 443, tcpFlags: 0x11, payloadLength: 0);
        Assert(PacketParser.TryParsePacketInfo(finAck, out var finAckInfo) && !finAckInfo.IsPureTcpControl,
            "TCP FIN+ACK (0x11) must return IsPureTcpControl == false");

        byte[] pureRst = BuildIPv4TcpPacket(srcV4, dstV4, 54321, 443, tcpFlags: 0x04, payloadLength: 0);
        Assert(PacketParser.TryParsePacketInfo(pureRst, out var rstInfo) && rstInfo.IsPureTcpControl, "TCP RST detected as control");

        byte[] dataPkt = BuildIPv4TcpPacket(srcV4, dstV4, 54321, 443, tcpFlags: 0x18, payloadLength: 120);
        Assert(PacketParser.TryParsePacketInfo(dataPkt, out var dataInfo) && !dataInfo.IsPureTcpControl, "TCP PSH+ACK with payload is NOT pure control");

        byte[] ackWithData = BuildIPv4TcpPacket(srcV4, dstV4, 54321, 443, tcpFlags: 0x10, payloadLength: 32);
        Assert(PacketParser.TryParsePacketInfo(ackWithData, out var ackDataInfo) && !ackDataInfo.IsPureTcpControl, "TCP ACK with payload is NOT pure control");

        // 2. IPv4 first fragment & non-initial fragment
        byte[] v4FirstFrag = BuildIPv4TcpPacket(srcV4, dstV4, 50001, 80, tcpFlags: 0x10, payloadLength: 0, ident: 0x4567, flagsAndFrag: 0x2000);
        Assert(PacketParser.TryParsePacketInfo(v4FirstFrag, out var f1), "IPv4 first fragment parses");
        Assert(f1.IsFragment && f1.IsFirstFragment && f1.FragmentId == 0x4567u && f1.SrcPort == 50001 && f1.DstPort == 80, "IPv4 first fragment metadata");

        byte[] v4TailFrag = new byte[40];
        v4TailFrag[0] = 0x45;
        BinaryPrimitives.WriteUInt16BigEndian(v4TailFrag.AsSpan(2, 2), 40);
        BinaryPrimitives.WriteUInt16BigEndian(v4TailFrag.AsSpan(4, 2), 0x4567);
        BinaryPrimitives.WriteUInt16BigEndian(v4TailFrag.AsSpan(6, 2), 0x00B9); // offset > 0, MF=0
        v4TailFrag[9] = PacketParser.PROTO_TCP;
        BinaryPrimitives.WriteUInt32BigEndian(v4TailFrag.AsSpan(12, 4), srcV4);
        BinaryPrimitives.WriteUInt32BigEndian(v4TailFrag.AsSpan(16, 4), dstV4);
        Assert(PacketParser.TryParsePacketInfo(v4TailFrag, out var f2), "IPv4 non-initial fragment parses");
        Assert(f2.IsFragment && !f2.IsFirstFragment && f2.FragmentId == 0x4567u && f2.SrcPort == 0 && f2.DstPort == 0 && !f2.IsPureTcpControl,
            "IPv4 non-initial fragment yields FragmentId without bogus L4 ports");

        // 3. IPv6 with IPsec Authentication Header (51) -> TCP pure ACK
        // AH header length = (HdrExtLen + 2) * 4; with HdrExtLen=4 => 24 bytes
        const ulong v6SrcHi = 0x20010DB800000000UL;
        const ulong v6SrcLo = 0x0000000000000001UL;
        const ulong v6DstHi = 0x20010DB800000000UL;
        const ulong v6DstLo = 0x0000000000000002UL;
        byte[] ipv6AhTcp = new byte[40 + 24 + 20];
        ipv6AhTcp[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(ipv6AhTcp.AsSpan(4, 2), 24 + 20);
        ipv6AhTcp[6] = 51; // Authentication Header
        BinaryPrimitives.WriteUInt64BigEndian(ipv6AhTcp.AsSpan(8, 8), v6SrcHi);
        BinaryPrimitives.WriteUInt64BigEndian(ipv6AhTcp.AsSpan(16, 8), v6SrcLo);
        BinaryPrimitives.WriteUInt64BigEndian(ipv6AhTcp.AsSpan(24, 8), v6DstHi);
        BinaryPrimitives.WriteUInt64BigEndian(ipv6AhTcp.AsSpan(32, 8), v6DstLo);
        // AH at offset 40..63
        ipv6AhTcp[40] = PacketParser.PROTO_TCP;
        ipv6AhTcp[41] = 4; // (4 + 2) * 4 = 24 bytes
        // TCP at offset 64..83
        BinaryPrimitives.WriteUInt16BigEndian(ipv6AhTcp.AsSpan(64, 2), 51234);
        BinaryPrimitives.WriteUInt16BigEndian(ipv6AhTcp.AsSpan(66, 2), 443);
        ipv6AhTcp[76] = 0x50; // 20B TCP header
        ipv6AhTcp[77] = 0x10; // Pure ACK

        Assert(PacketParser.TryParsePacketInfo(ipv6AhTcp, out var ahInfo), "IPv6 Auth Header (51) parses");
        Assert(ahInfo.IsIPv6 && ahInfo.Protocol == PacketParser.PROTO_TCP, "IPv6 AH protocol");
        Assert(ahInfo.SrcIp == new UInt128(v6SrcHi, v6SrcLo) && ahInfo.DstIp == new UInt128(v6DstHi, v6DstLo), "IPv6 AH 128-bit IPs");
        Assert(ahInfo.SrcPort == 51234 && ahInfo.DstPort == 443 && ahInfo.IsPureTcpControl, "IPv6 AH ports & pure ACK");

        // 4. IPv6 first fragment & non-initial fragment
        byte[] v6FirstFrag = new byte[40 + 8 + 8];
        v6FirstFrag[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(v6FirstFrag.AsSpan(4, 2), 16);
        v6FirstFrag[6] = 44; // Fragment header
        BinaryPrimitives.WriteUInt64BigEndian(v6FirstFrag.AsSpan(8, 8), v6SrcHi);
        BinaryPrimitives.WriteUInt64BigEndian(v6FirstFrag.AsSpan(16, 8), v6SrcLo);
        BinaryPrimitives.WriteUInt64BigEndian(v6FirstFrag.AsSpan(24, 8), v6DstHi);
        BinaryPrimitives.WriteUInt64BigEndian(v6FirstFrag.AsSpan(32, 8), v6DstLo);
        v6FirstFrag[40] = PacketParser.PROTO_UDP;
        BinaryPrimitives.WriteUInt16BigEndian(v6FirstFrag.AsSpan(42, 2), 0x0001); // offset=0, M=1
        BinaryPrimitives.WriteUInt32BigEndian(v6FirstFrag.AsSpan(44, 4), 0xCAFEBABEu);
        BinaryPrimitives.WriteUInt16BigEndian(v6FirstFrag.AsSpan(48, 2), 12000);
        BinaryPrimitives.WriteUInt16BigEndian(v6FirstFrag.AsSpan(50, 2), 3478);

        Assert(PacketParser.TryParsePacketInfo(v6FirstFrag, out var v6f1), "IPv6 first fragment parses");
        Assert(v6f1.IsIPv6 && v6f1.IsFragment && v6f1.IsFirstFragment && v6f1.FragmentId == 0xCAFEBABEu && v6f1.SrcPort == 12000 && v6f1.DstPort == 3478,
            "IPv6 first fragment metadata & ports");

        byte[] v6TailFrag = new byte[40 + 8 + 16];
        v6TailFrag[0] = 0x60;
        BinaryPrimitives.WriteUInt16BigEndian(v6TailFrag.AsSpan(4, 2), 24);
        v6TailFrag[6] = 44;
        v6TailFrag[40] = PacketParser.PROTO_UDP;
        BinaryPrimitives.WriteUInt16BigEndian(v6TailFrag.AsSpan(42, 2), 0x0500); // non-zero offset, M=0
        BinaryPrimitives.WriteUInt32BigEndian(v6TailFrag.AsSpan(44, 4), 0xCAFEBABEu);
        Assert(PacketParser.TryParsePacketInfo(v6TailFrag, out var v6f2), "IPv6 non-initial fragment parses");
        Assert(v6f2.IsIPv6 && v6f2.IsFragment && !v6f2.IsFirstFragment && v6f2.FragmentId == 0xCAFEBABEu && v6f2.SrcPort == 0 && v6f2.DstPort == 0,
            "IPv6 non-initial fragment preserves FragmentId without L4 ports");

        // 5. Truncated / malformed packet safety
        Assert(!PacketParser.TryParsePacketInfo(ReadOnlySpan<byte>.Empty, out _), "Empty packet safely rejected");
        Assert(!PacketParser.TryParsePacketInfo(new byte[12], out _), "Short 12B packet safely rejected");
        Assert(!PacketParser.TryParsePacketInfo(new byte[] { 0x45, 0, 0, 100, 0, 0, 0, 0, 64, 6, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8 }, out _),
            "IPv4 TotalLength > buffer length safely rejected");
        Assert(!PacketParser.TryParsePacketInfo(ipv6AhTcp.AsSpan(0, 50), out _), "Truncated IPv6 AH header safely rejected");
    }

    private static void TestTokenBucketShaperAccuracy()
    {
        const long fakeFreq = 1_000_000L; // 1 tick = 1 microsecond

        // Test 1: Ultra-low 10 KB/s (10,240 B/s) with 1500B MTU packets over 10 seconds
        var lowShaper = new TokenBucketShaper(10 * 1024, fakeFreq);
        long now = 1_000_000L;
        lowShaper.UpdateLimit(10 * 1024, now);

        long acceptedBytes10k = 0;
        int dropped10k = 0;
        // Offer 1 packet every 20ms (50 pkt/s = 75 KB/s offered load) over 10 seconds (500 packets)
        for (int i = 0; i < 500; i++)
        {
            var d = lowShaper.EvaluatePacket(1500, now);
            if (d.Action == ShaperAction.SendNow || d.Action == ShaperAction.Delay)
                acceptedBytes10k += 1500;
            else
                dropped10k++;
            now += 20_000; // +20ms
        }

        // Expected over 10s at 10,240 B/s = ~102,400 bytes (+ initial ~3,200B burst + ~4,800B queue tail = ~110,400B max)
        Assert(acceptedBytes10k >= 95_000 && acceptedBytes10k <= 115_000,
            $"10KB/s shaper over 10s accepted {acceptedBytes10k} bytes (expected 95k..115k)");
        Assert(dropped10k > 350, "10KB/s shaper tail-dropped excess packets");

        // Test 2: Tencent Video QQLive.exe 150 KB/s (153,600 B/s) with 1400B packets over 10 seconds
        var midShaper = new TokenBucketShaper(150 * 1024, fakeFreq);
        now = 10_000_000L;
        midShaper.UpdateLimit(150 * 1024, now);

        long acceptedBytes150k = 0;
        // Offer 1 packet every 2ms (500 pkt/s = 700 KB/s offered load) over 10 seconds (5000 packets)
        for (int i = 0; i < 5000; i++)
        {
            var d = midShaper.EvaluatePacket(1400, now);
            if (d.Action != ShaperAction.Drop)
                acceptedBytes150k += 1400;
            now += 2_000; // +2ms
        }

        // Expected over 10s at 153,600 B/s = ~1,536,000 bytes (+ ~30KB burst + ~38KB queue = ~1.60MB max)
        Assert(acceptedBytes150k >= 1_480_000 && acceptedBytes150k <= 1_630_000,
            $"150KB/s shaper over 10s accepted {acceptedBytes150k} bytes (expected 1.48M..1.63M)");
    }

    private static void TestTokenBucketShaperWave1Regressions()
    {
        const long fakeFreq = 1_000_000L; // 1 tick = 1 microsecond
        long now = 1_000_000L;

        // 1. 64 KB LSOv2 jumbo packet accepted on 10 KB/s limit without permanent drop deadlock
        var shaper = new TokenBucketShaper(10 * 1024, fakeFreq);
        shaper.UpdateLimit(10 * 1024, now);

        var d1 = shaper.EvaluatePacket(65_536, now);
        Assert(d1.Action != ShaperAction.Drop, "64KB LSOv2 jumbo packet must be admitted on 10KB/s limit");

        // Immediate follow-up while bucket carries negative debt must be dropped
        var d2 = shaper.EvaluatePacket(1500, now);
        Assert(d2.Action == ShaperAction.Drop, "Packet arriving while jumbo debt is unpaid must be tail-dropped");

        // 2. UpdateLimit preserves negative token debt (never resets debt back up to +3200B burst)
        shaper.UpdateLimit(12 * 1024, now);
        var afterLimitChange = shaper.EvaluatePacket(1500, now);
        Assert(afterLimitChange.Action == ShaperAction.Drop,
            "UpdateLimit must preserve negative debt and not inject burst tokens");

        // After advancing time sufficiently to amortize the 64KB debt (~6.5s at 12KB/s = 78KB > 62.3KB), next jumbo packet succeeds
        now += 6_500_000L;
        var d3 = shaper.EvaluatePacket(65_536, now);
        Assert(d3.Action != ShaperAction.Drop, "Shaper recovers cleanly after jumbo debt drains");

        // 3. RefundTokens restores bucket tokens cleanly when a packet cannot be enqueued
        var refundShaper = new TokenBucketShaper(10 * 1024, fakeFreq);
        long t = 5_000_000L;
        refundShaper.UpdateLimit(10 * 1024, t);

        var first = refundShaper.EvaluatePacket(3000, t);
        Assert(first.Action == ShaperAction.SendNow, "First 3000B packet consumes initial 3200B burst");

        refundShaper.RefundTokens(3000);
        var second = refundShaper.EvaluatePacket(3000, t);
        Assert(second.Action == ShaperAction.SendNow, "RefundTokens restores tokens so 3000B sends immediately");

        // 4. Wave-2 regression: steep downward limit drop (10 MB/s saturated to ~-2.5 MB debt -> 10 KB/s)
        var steepShaper = new TokenBucketShaper(10 * 1024 * 1024, fakeFreq);
        long tDrop = 20_000_000L;
        steepShaper.UpdateLimit(10 * 1024 * 1024, tDrop);
        int saturatedPackets = 0;
        for (int i = 0; i < 3000; i++)
        {
            if (steepShaper.EvaluatePacket(1500, tDrop).Action == ShaperAction.Drop)
                break;
            saturatedPackets++;
        }
        Assert(saturatedPackets >= 1700,
            $"10 MB/s shaper should saturate to ~-2.5 MB queue debt (admitted={saturatedPackets})");

        steepShaper.UpdateLimit(10 * 1024, tDrop);

        // Zero-side-effect probe for _tokens < 0: 64 KB jumbo frame is admitted iff _tokens >= 0
        var probeNegativeDebt = steepShaper.EvaluatePacket(65_536, tDrop);
        Assert(probeNegativeDebt.Action == ShaperAction.Drop,
            "Steep downward UpdateLimit must keep _tokens < 0 (no burst injection)");

        // Must recover within < 10s (not a ~256s blackout!)
        tDrop += 9_500_000L; // +9.5s
        var recoveredAfterDrop = steepShaper.EvaluatePacket(1500, tDrop);
        Assert(recoveredAfterDrop.Action != ShaperAction.Drop,
            $"Shaper must recover within < 10s after steep downward limit drop (got {recoveredAfterDrop.Action})");
    }

    private static void TestConfigAndHistoryStore()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "NetFlowGlass_UnitTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigAndHistoryStore(tmpDir);
            var today = DateOnly.FromDateTime(DateTime.Now);

            store.RecordTraffic("path:d:\\qqlive.exe", "QQLive.exe", "腾讯视频", @"D:\QQLive\QQLive.exe", 10_000, 5_000, today);
            store.RecordTraffic("path:d:\\qqlive.exe", "QQLive.exe", "腾讯视频", @"D:\QQLive\QQLive.exe", 20_000, 15_000, today.AddDays(-2));
            store.RecordTraffic("path:d:\\steam.exe", "steam.exe", "Steam", @"D:\Steam\steam.exe", 100_000, 1_000, today.AddDays(-10));
            store.FlushHistoryIfDirty();

            // Reload from disk to verify persistence
            var reloaded = new ConfigAndHistoryStore(tmpDir);

            var qToday = reloaded.QueryHistory(today, today);
            Assert(qToday.TotalDownload == 10_000 && qToday.TotalUpload == 5_000, "Today query");

            var todayTotals = reloaded.QueryTodayTotals(today);
            Assert(todayTotals.TodayDownload == 10_000 && todayTotals.TodayUpload == 5_000, "QueryTodayTotals today");

            // Midnight 00:00 rollover must reset right-column daily totals to (0, 0) automatically!
            var nextMidnightTotals = reloaded.QueryTodayTotals(today.AddDays(1));
            Assert(nextMidnightTotals.TodayDownload == 0 && nextMidnightTotals.TodayUpload == 0, "Midnight 00:00 reset to 0");

            var q3Days = reloaded.QueryHistory(today.AddDays(-2), today);
            Assert(q3Days.TotalDownload == 30_000 && q3Days.TotalUpload == 20_000, "Last 3 days query");

            var qAll = reloaded.QueryHistory(null, null);
            Assert(qAll.TotalDownload == 130_000 && qAll.TotalUpload == 21_000 && qAll.Apps.Count == 2, "All history query");

            // Wildcard filename rule survives version directory changes!
            int added = reloaded.AddCommonPcdnUploadPresets();
            Assert(added >= 10, "Added PCDN presets");
            Assert(reloaded.AddCommonPcdnUploadPresets() == 0, "Idempotent PCDN presets");

            var matchV1 = reloaded.FindMatchingRule("QQLive.exe", @"C:\Program Files\Tencent\QQLive\v1.0\QQLive.exe");
            var matchV2 = reloaded.FindMatchingRule("QQLive.exe", @"D:\Apps\QQLive\2026.12\QQLive.exe");
            Assert(matchV1 != null && matchV1.UploadLimitBytesPerSec == 150 * 1024, "Wildcard rule match v1");
            Assert(matchV2 != null && matchV2.UploadLimitBytesPerSec == 150 * 1024, "Wildcard rule match v2 after update");

            reloaded.ClearHistory();
            Assert(reloaded.QueryHistory(null, null).TotalDownload == 0, "ClearHistory works");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestDailyShardedHistoryAndSettingsStore()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "NetFlowGlass_ShardTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpDir);
            var today = DateOnly.FromDateTime(DateTime.Now);
            var yesterday = today.AddDays(-1);
            var twoDaysAgo = today.AddDays(-2);

            string todayStr = today.ToString("yyyy-MM-dd");
            string yesterdayStr = yesterday.ToString("yyyy-MM-dd");
            string twoDaysAgoStr = twoDaysAgo.ToString("yyyy-MM-dd");

            // 1. Legacy history.json migration -> daily shards + automatic purge of name:pid_* garbage
            var legacyPayload = new Dictionary<string, Dictionary<string, DailyAppTrafficEntry>>
            {
                [todayStr] = new()
                {
                    ["path:d:\\qqlive.exe"] = new DailyAppTrafficEntry
                    {
                        AppKey = "path:d:\\qqlive.exe",
                        ExeName = "QQLive.exe",
                        DisplayName = "腾讯视频",
                        ExePath = @"D:\QQLive\QQLive.exe",
                        DownloadBytes = 10_000,
                        UploadBytes = 5_000,
                    },
                    ["name:pid_4242"] = new DailyAppTrafficEntry
                    {
                        AppKey = "name:pid_4242",
                        ExeName = "pid_4242",
                        DisplayName = "pid_4242",
                        ExePath = "",
                        DownloadBytes = 888_888,
                        UploadBytes = 777_777,
                    },
                },
                [yesterdayStr] = new()
                {
                    ["path:d:\\steam.exe"] = new DailyAppTrafficEntry
                    {
                        AppKey = "path:d:\\steam.exe",
                        ExeName = "steam.exe",
                        DisplayName = "Steam",
                        ExePath = @"D:\Steam\steam.exe",
                        DownloadBytes = 50_000,
                        UploadBytes = 2_000,
                    },
                    ["name:pid_9999"] = new DailyAppTrafficEntry
                    {
                        AppKey = "name:pid_9999",
                        ExeName = "pid_9999",
                        DisplayName = "pid_9999",
                        ExePath = "",
                        DownloadBytes = 123_456,
                        UploadBytes = 654_321,
                    },
                },
            };

            File.WriteAllText(Path.Combine(tmpDir, "history.json"), JsonSerializer.Serialize(legacyPayload));

            var store = new ConfigAndHistoryStore(tmpDir);
            string todayShard = Path.Combine(tmpDir, "history", todayStr + ".json");
            string yesterdayShard = Path.Combine(tmpDir, "history", yesterdayStr + ".json");

            Assert(File.Exists(todayShard), "Legacy history.json migrated to today's daily shard");
            Assert(File.Exists(yesterdayShard), "Legacy history.json migrated to yesterday's daily shard");
            Assert(!File.Exists(Path.Combine(tmpDir, "history.json")), "Legacy history.json moved after migration");
            Assert(File.Exists(Path.Combine(tmpDir, "history.json.migrated.bak")), "Legacy history.json backed up");

            var migratedAll = store.QueryHistory(null, null);
            Assert(migratedAll.TotalDownload == 60_000 && migratedAll.TotalUpload == 7_000 && migratedAll.Apps.Count == 2,
                $"Migration must purge name:pid_* garbage (got {migratedAll.TotalDownload}/{migratedAll.TotalUpload}, apps={migratedAll.Apps.Count})");

            // Live RecordTraffic must also drop name:pid_* garbage
            store.RecordTraffic("name:pid_5555", "pid_5555", "pid_5555", "", 50_000, 50_000, today);
            Assert(store.QueryTodayTotals(today) == (10_000, 5_000), "RecordTraffic ignores name:pid_* garbage");

            // 2. Past days remain untouched when today flushes
            DateTime pinnedOldTime = new(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(yesterdayShard, pinnedOldTime);
            store.RecordTraffic("path:d:\\qqlive.exe", "QQLive.exe", "腾讯视频", @"D:\QQLive\QQLive.exe", 1_000, 500, today);
            store.FlushHistoryIfDirty();

            Assert(File.GetLastWriteTimeUtc(yesterdayShard) == pinnedOldTime,
                "Past day shard timestamp must remain untouched when flushing today");
            Assert(store.QueryTodayTotals(today) == (11_000, 5_500), "Today shard updated");

            // 3. Transient FileShare.None lock protection (data preserved and retried cleanly after lock release)
            using (var exclusiveLock = new FileStream(todayShard, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                store.RecordTraffic("path:d:\\qqlive.exe", "QQLive.exe", "腾讯视频", @"D:\QQLive\QQLive.exe", 4_000, 2_000, today);
                store.FlushHistoryIfDirty(); // Must not throw, and must keep today dirty
            }
            store.FlushHistoryIfDirty(); // Retry succeeds once lock released

            var afterRetry = new ConfigAndHistoryStore(tmpDir);
            Assert(afterRetry.QueryTodayTotals(today) == (15_000, 7_500),
                "Traffic flushed cleanly after transient FileShare.None lock released");

            // 4. Case-insensitive reload merges mixed-case duplicate AppKeys
            string caseShard = Path.Combine(tmpDir, "history", twoDaysAgoStr + ".json");
            File.WriteAllText(caseShard,
                "{\"path:D:\\\\CaseApp.exe\":{\"AppKey\":\"path:D:\\\\CaseApp.exe\",\"ExeName\":\"CaseApp.exe\",\"DisplayName\":\"CaseApp\",\"ExePath\":\"D:\\\\CaseApp.exe\",\"DownloadBytes\":1000,\"UploadBytes\":500}," +
                "\"path:d:\\\\caseapp.exe\":{\"AppKey\":\"path:d:\\\\caseapp.exe\",\"ExeName\":\"CaseApp.exe\",\"DisplayName\":\"CaseApp\",\"ExePath\":\"D:\\\\CaseApp.exe\",\"DownloadBytes\":2000,\"UploadBytes\":700}}");

            var caseStore = new ConfigAndHistoryStore(tmpDir);
            var caseQuery = caseStore.QueryHistory(twoDaysAgo, twoDaysAgo);
            Assert(caseQuery.Apps.Count == 1 && caseQuery.TotalDownload == 3_000 && caseQuery.TotalUpload == 1_200,
                $"Case-insensitive reload must merge mixed-case keys (got apps={caseQuery.Apps.Count}, down={caseQuery.TotalDownload})");

            caseStore.RecordTraffic("PATH:D:\\CASEAPP.EXE", "CaseApp.exe", "CaseApp", @"D:\CaseApp.exe", 500, 300, twoDaysAgo);
            var caseQuery2 = caseStore.QueryHistory(twoDaysAgo, twoDaysAgo);
            Assert(caseQuery2.Apps.Count == 1 && caseQuery2.TotalDownload == 3_500 && caseQuery2.TotalUpload == 1_500,
                "Case-insensitive RecordTraffic after reload merges into same entry");

            // 5. FloatingOpacity NaN/Infinity clamping & coordinate sanitization
            caseStore.UpdateSettings(s =>
            {
                s.FloatingOpacity = double.NaN;
                s.FloatingLeft = double.NaN;
                s.FloatingTop = double.PositiveInfinity;
            });
            var sanitized = caseStore.GetSettings();
            Assert(double.IsFinite(sanitized.FloatingOpacity) && Math.Abs(sanitized.FloatingOpacity - 0.86) < 0.001,
                $"NaN FloatingOpacity must clamp/reset to default 0.86 (got {sanitized.FloatingOpacity})");
            Assert(sanitized.FloatingLeft == -1 && sanitized.FloatingTop == -1,
                "Non-finite FloatingLeft/FloatingTop sanitized to -1");

            var reloadedSettings = new ConfigAndHistoryStore(tmpDir).GetSettings();
            Assert(double.IsFinite(reloadedSettings.FloatingOpacity) && Math.Abs(reloadedSettings.FloatingOpacity - 0.86) < 0.001,
                "Sanitized FloatingOpacity survives disk reload");

            // 6. Wave-2 regression: RecordPhysicalDailyTotals de-duplication & hidden meta key isolation
            string physDir = Path.Combine(tmpDir, "physical_dedup");
            var physStore = new ConfigAndHistoryStore(physDir);
            Assert(ConfigAndHistoryStore.PhysicalTotalMetaKey == "__sys_physical_total__",
                $"PhysicalTotalMetaKey must be __sys_physical_total__ (got {ConfigAndHistoryStore.PhysicalTotalMetaKey})");
            physStore.RecordTraffic("path:c:\\program files\\google\\chrome\\chrome.exe", "chrome.exe", "Chrome", @"C:\Program Files\Google\Chrome\chrome.exe", 100_000_000, 10_000_000, today);
            physStore.RecordTraffic("path:d:\\clash\\verge-mihomo.exe", "verge-mihomo.exe", "Mihomo", @"D:\Clash\verge-mihomo.exe", 100_000_000, 10_000_000, today);
            physStore.RecordPhysicalDailyTotals(100_000_000, 10_000_000, dateOverride: today);

            var physTodayMem = physStore.QueryTodayTotals(today);
            Assert(physTodayMem == (100_000_000L, 10_000_000L),
                $"QueryTodayTotals must return de-duplicated physical totals (100M, 10M), got {physTodayMem}");

            physStore.FlushHistoryIfDirty();
            var physReloaded = new ConfigAndHistoryStore(physDir);
            var physTodayDisk = physReloaded.QueryTodayTotals(today);
            Assert(physTodayDisk == (100_000_000L, 10_000_000L),
                $"Reloaded QueryTodayTotals must return de-duplicated physical totals (100M, 10M), got {physTodayDisk}");

            var physHist = physReloaded.QueryHistory(null, null);
            Assert(physHist.Apps.Count == 2,
                $"QueryHistory must return ONLY the 2 app rows (got {physHist.Apps.Count})");
            Assert(!physHist.Apps.Any(a =>
                    string.Equals(a.AppKey, ConfigAndHistoryStore.PhysicalTotalMetaKey, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.ExeName, ConfigAndHistoryStore.PhysicalTotalMetaKey, StringComparison.OrdinalIgnoreCase)),
                "QueryHistory must never expose __sys_physical_total__ as an app row");
            Assert(physHist.Apps.Any(a => string.Equals(a.ExeName, "chrome.exe", StringComparison.OrdinalIgnoreCase)) &&
                   physHist.Apps.Any(a => string.Equals(a.ExeName, "verge-mihomo.exe", StringComparison.OrdinalIgnoreCase)),
                "QueryHistory must preserve chrome.exe and verge-mihomo.exe app rows");

            // 7. Wave-2 regression: transient FileShare.None lock on today's shard during startup merges instead of wiping
            string startupLockDir = Path.Combine(tmpDir, "startup_lock_merge");
            var seedStore = new ConfigAndHistoryStore(startupLockDir);
            seedStore.RecordTraffic("path:d:\\chrome.exe", "chrome.exe", "Chrome", @"D:\Chrome\chrome.exe", 50_000, 12_000, today);
            seedStore.RecordTraffic("path:d:\\steam.exe", "steam.exe", "Steam", @"D:\Steam\steam.exe", 80_000, 4_000, today);
            seedStore.FlushHistoryIfDirty();

            string lockedShardPath = Path.Combine(startupLockDir, "history", todayStr + ".json");
            Assert(File.Exists(lockedShardPath), "Seeded today shard must exist before startup lock test");

            ConfigAndHistoryStore lockedStartupStore;
            using (var startupExclusiveLock = new FileStream(lockedShardPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                lockedStartupStore = new ConfigAndHistoryStore(startupLockDir);
            }

            // Once unlocked, subsequent RecordTraffic + FlushHistoryIfDirty must merge with earlier on-disk traffic
            lockedStartupStore.RecordTraffic("path:d:\\chrome.exe", "chrome.exe", "Chrome", @"D:\Chrome\chrome.exe", 10_000, 3_000, today);
            lockedStartupStore.RecordTraffic("path:d:\\edge.exe", "msedge.exe", "Edge", @"D:\Edge\msedge.exe", 20_000, 5_000, today);
            lockedStartupStore.FlushHistoryIfDirty();

            var mergedAfterUnlock = new ConfigAndHistoryStore(startupLockDir);
            var mergedTotals = mergedAfterUnlock.QueryTodayTotals(today);
            Assert(mergedTotals == (160_000L, 24_000L),
                $"Post-unlock flush must merge with earlier on-disk shard (expected 160000/24000, got {mergedTotals})");
            var mergedHist = mergedAfterUnlock.QueryHistory(today, today);
            Assert(mergedHist.Apps.Count == 3,
                $"Post-unlock flush must retain all 3 apps without wiping earlier shard (got {mergedHist.Apps.Count})");

            // Subsequent flush must not double-merge the already-merged baseline
            lockedStartupStore.RecordTraffic("path:d:\\edge.exe", "msedge.exe", "Edge", @"D:\Edge\msedge.exe", 5_000, 1_000, today);
            lockedStartupStore.FlushHistoryIfDirty();
            var secondFlushCheck = new ConfigAndHistoryStore(startupLockDir);
            Assert(secondFlushCheck.QueryTodayTotals(today) == (165_000L, 25_000L),
                $"Subsequent flush after merge must not double-count earlier shard (got {secondFlushCheck.QueryTodayTotals(today)})");

            // 8. Wave-3 regression: mid-day v1.0.x -> v1.1.0 legacy shard upgrade without __sys_physical_total__
            string legacyUpgradeDir = Path.Combine(tmpDir, "legacy_v10x_upgrade");
            string legacyUpgradeHistoryDir = Path.Combine(legacyUpgradeDir, "history");
            Directory.CreateDirectory(legacyUpgradeHistoryDir);

            var legacyDayShard = new Dictionary<string, DailyAppTrafficEntry>
            {
                ["path:c:\\program files\\google\\chrome\\chrome.exe"] = new DailyAppTrafficEntry
                {
                    AppKey = "path:c:\\program files\\google\\chrome\\chrome.exe",
                    ExeName = "chrome.exe",
                    DisplayName = "Chrome",
                    ExePath = @"C:\Program Files\Google\Chrome\chrome.exe",
                    DownloadBytes = 10_000_000_000L,
                    UploadBytes = 500_000_000L,
                },
            };
            File.WriteAllText(
                Path.Combine(legacyUpgradeHistoryDir, todayStr + ".json"),
                JsonSerializer.Serialize(legacyDayShard));

            var upgradedStore = new ConfigAndHistoryStore(legacyUpgradeDir);
            var preUpgradeTotals = upgradedStore.QueryTodayTotals(today);
            Assert(preUpgradeTotals == (10_000_000_000L, 500_000_000L),
                $"Legacy v1.0.x shard without __sys_physical_total__ must report (10GB, 500MB), got {preUpgradeTotals}");

            upgradedStore.RecordTraffic(
                "path:c:\\program files\\google\\chrome\\chrome.exe",
                "chrome.exe",
                "Chrome",
                @"C:\Program Files\Google\Chrome\chrome.exe",
                1024,
                512,
                today);
            upgradedStore.RecordPhysicalDailyTotals(1024, 512, dateOverride: today);

            var postUpgradeMem = upgradedStore.QueryTodayTotals(today);
            Assert(postUpgradeMem == (10_000_001_024L, 500_000_512L),
                $"Mid-day v1.0.x->v1.1.0 upgrade must accumulate onto legacy baseline (10_000_001_024, 500_000_512) and never drop to 1024, got {postUpgradeMem}");

            upgradedStore.FlushHistoryIfDirty();
            var upgradedReloaded = new ConfigAndHistoryStore(legacyUpgradeDir);
            var postUpgradeDisk = upgradedReloaded.QueryTodayTotals(today);
            Assert(postUpgradeDisk == (10_000_001_024L, 500_000_512L),
                $"Reloaded mid-day v1.0.x->v1.1.0 upgrade must preserve (10_000_001_024, 500_000_512), got {postUpgradeDisk}");

            var upgradedHist = upgradedReloaded.QueryHistory(today, today);
            Assert(upgradedHist.Apps.Count == 1 &&
                   upgradedHist.TotalDownload == 10_000_001_024L &&
                   upgradedHist.TotalUpload == 500_000_512L,
                $"Reloaded legacy upgrade QueryHistory must expose only chrome.exe (apps={upgradedHist.Apps.Count}, down={upgradedHist.TotalDownload}, up={upgradedHist.TotalUpload})");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestFormattingAndClassification()
    {
        Assert(FormatUtils.FormatSpeed(0) == "0B/s", "0 speed");
        Assert(FormatUtils.FormatSpeed(856) == "856B/s", "856B/s");
        Assert(FormatUtils.FormatSpeed(150 * 1024) == "150.0KB/s", "150.0KB/s");
        Assert(FormatUtils.FormatLimit(0) == "无限制", "Unlimited label");
        Assert(FormatUtils.ClassifyExecutable("System", "") == AppCategory.SystemApp, "System category");
        Assert(FormatUtils.ClassifyExecutable("5.4.7.340.tmp", @"C:\Temp\5.4.7.340.tmp", checkFileExists: true) == AppCategory.InvalidApp, "Invalid tmp category");

        // Wave-1 FormatUtils regressions: WindowsTools prefix boundary, Huorong AV protection, compact dock rounding
        Assert(FormatUtils.ClassifyExecutable("foo.exe", @"C:\WindowsTools\foo.exe", checkFileExists: false) != AppCategory.SystemApp,
            @"C:\WindowsTools\foo.exe must NOT be misclassified as SystemApp");
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert(FormatUtils.ClassifyExecutable("notepad.exe", Path.Combine(winDir, @"System32\notepad.exe"), checkFileExists: false) == AppCategory.SystemApp,
            @"Actual Windows\System32 executable is classified as SystemApp");
        Assert(FormatUtils.ClassifyExecutable("foo.tmp", Path.Combine(winDir, @"Temp\foo.tmp"), checkFileExists: false) == AppCategory.InvalidApp,
            @"Windows\Temp\foo.tmp must be classified as InvalidApp, not SystemApp");
        Assert(FormatUtils.ClassifyExecutable("foo.tmp", @"C:\Windows\Temp\foo.tmp", checkFileExists: false) == AppCategory.InvalidApp,
            @"C:\Windows\Temp\foo.tmp must be classified as InvalidApp, not SystemApp");
        Assert(FormatUtils.IsCriticalSystemOrSecurityApp("HipsDaemon.exe", AppCategory.ThirdParty), "Huorong HipsDaemon.exe flagged as security app");
        Assert(FormatUtils.IsCriticalSystemOrSecurityApp("HipsTray.exe", AppCategory.ThirdParty), "Huorong HipsTray.exe flagged as security app");
        Assert(FormatUtils.FormatCompactDockSpeed(1_023_950) == "1.0M",
            $"FormatCompactDockSpeed(1_023_950) must be 1.0M, got {FormatUtils.FormatCompactDockSpeed(1_023_950)}");

        // UpdateService version comparison tests
        Assert(!UpdateService.IsRemoteNewer("1.0.0", "v1.0"), "v1.0 is not newer than 1.0.0");
        Assert(!UpdateService.IsRemoteNewer("1.0.0", "1.0.0"), "1.0.0 is not newer than 1.0.0");
        Assert(UpdateService.IsRemoteNewer("1.0.0", "v1.0.1"), "v1.0.1 is newer than 1.0.0");
        Assert(UpdateService.IsRemoteNewer("1.0.0", "v1.1"), "v1.1 is newer than 1.0.0");
        Assert(UpdateService.IsRemoteNewer("1.0.0", "2.0.0"), "2.0.0 is newer than 1.0.0");
        Assert(UpdateService.ParseNormalizedVersion(UpdateService.CurrentVersionString) >= new Version(1, 0, 7),
            $"Assembly-bound CurrentVersionString must be >= 1.0.7, got {UpdateService.CurrentVersionString}");
        Assert(!UpdateService.IsRemoteNewer(UpdateService.CurrentVersionString, "1.0.6"),
            "CurrentVersionString must never treat older 1.0.6 as an update");

        // Smart driver-skip OTA extraction tests (prevents %TEMP% WinDivert64.sys antivirus alerts)
        string otaTestRoot = Path.Combine(Path.GetTempPath(), "NetFlow_SmartOtaUnitTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            string mockAppWithDriver = Path.Combine(otaTestRoot, "app_with_driver");
            string mockAppWithoutDriver = Path.Combine(otaTestRoot, "app_missing_driver");
            string extractWhenPresent = Path.Combine(otaTestRoot, "extract_present");
            string extractWhenMissing = Path.Combine(otaTestRoot, "extract_missing");
            Directory.CreateDirectory(mockAppWithDriver);
            Directory.CreateDirectory(mockAppWithoutDriver);

            // Dummy 16KB zero-filled placeholder (not real driver bytes, safe & fast)
            File.WriteAllBytes(Path.Combine(mockAppWithDriver, "WinDivert64.sys"), new byte[16_384]);

            using var zipMs = new MemoryStream();
            using (var za = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var s1 = za.CreateEntry("NetFlowMonitor.exe").Open())
                    s1.Write(new byte[] { 1, 2, 3, 4 });
                using (var s2 = za.CreateEntry("NetFlowMonitor.dll").Open())
                    s2.Write(new byte[] { 5, 6, 7, 8 });
                using (var s3 = za.CreateEntry("WinDivert64.sys").Open())
                    s3.Write(new byte[16_384]);
                using (var s4 = za.CreateEntry("data/rules.json").Open())
                    s4.Write(new byte[] { 9, 9 });
            }

            zipMs.Position = 0;
            int countPresent = UpdateService.ExtractUpdateArchiveSmart(zipMs, extractWhenPresent, mockAppWithDriver);
            Assert(countPresent == 2, $"Expected 2 extracted files when driver exists, got {countPresent}");
            Assert(File.Exists(Path.Combine(extractWhenPresent, "NetFlowMonitor.exe")), "Main exe extracted");
            Assert(!File.Exists(Path.Combine(extractWhenPresent, "WinDivert64.sys")), "WinDivert64.sys skipped in Temp when already in appDir!");
            Assert(!Directory.Exists(Path.Combine(extractWhenPresent, "data")), "User data/ folder never extracted");

            zipMs.Position = 0;
            int countMissing = UpdateService.ExtractUpdateArchiveSmart(zipMs, extractWhenMissing, mockAppWithoutDriver);
            Assert(countMissing == 3, $"Expected 3 extracted files when driver missing, got {countMissing}");
            Assert(File.Exists(Path.Combine(extractWhenMissing, "WinDivert64.sys")), "WinDivert64.sys restored when missing from appDir");
        }
        finally
        {
            try { Directory.Delete(otaTestRoot, recursive: true); } catch { }
        }

        // Idle & System non-throttlable kernel check + widget speed formatting
        Assert(FormatUtils.IsNonThrottlableKernelProcess("Idle"), "Idle is non-throttlable");
        Assert(FormatUtils.IsNonThrottlableKernelProcess("System"), "System is non-throttlable");
        Assert(!FormatUtils.IsNonThrottlableKernelProcess("QQLive.exe"), "QQLive.exe is throttlable");
        Assert(FormatUtils.FormatCompactDockSpeed(43300) == "42K", "Compact dock speed 42K");
        Assert(FormatUtils.FormatWidgetTotalBytes(1_224_065_679L) == "1.14GB", "Widget total 1.14GB");

        // Capsule floating opacity persistence & clamping tests
        string tmpDir = Path.Combine(Path.GetTempPath(), "NetFlow_CapsuleOpacityTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigAndHistoryStore(tmpDir);
            Assert(Math.Abs(store.GetSettings().FloatingOpacity - 0.86) < 0.001, "Default capsule opacity 0.86");
            store.UpdateSettings(s => s.FloatingOpacity = 0.42);
            var reloaded = new ConfigAndHistoryStore(tmpDir);
            Assert(Math.Abs(reloaded.GetSettings().FloatingOpacity - 0.42) < 0.001, "Persisted capsule opacity 0.42");
            reloaded.UpdateSettings(s => s.FloatingOpacity = 0.02);
            var clampedLow = new ConfigAndHistoryStore(tmpDir);
            Assert(Math.Abs(clampedLow.GetSettings().FloatingOpacity - 0.15) < 0.001, "Clamped minimum capsule opacity 0.15");
            clampedLow.UpdateSettings(s => s.FloatingOpacity = 2.5);
            var clampedHigh = new ConfigAndHistoryStore(tmpDir);
            Assert(Math.Abs(clampedHigh.GetSettings().FloatingOpacity - 1.0) < 0.001, "Clamped maximum capsule opacity 1.0");

            // Tri-Fold mode persistence & backward-compatible default=true on legacy settings.json
            Assert(clampedHigh.GetSettings().FloatingTriFoldMode, "Default FloatingTriFoldMode is true");
            clampedHigh.UpdateSettings(s => s.FloatingTriFoldMode = false);
            var classicReloaded = new ConfigAndHistoryStore(tmpDir);
            Assert(!classicReloaded.GetSettings().FloatingTriFoldMode, "Persisted Classic Dual-Fold (false)");
            classicReloaded.UpdateSettings(s => s.FloatingTriFoldMode = true);
            var triReloaded = new ConfigAndHistoryStore(tmpDir);
            Assert(triReloaded.GetSettings().FloatingTriFoldMode, "Persisted Tri-Fold (true)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // Legacy settings.json without FloatingTriFoldMode property defaults to Tri-Fold enabled
        string legacyDir = Path.Combine(Path.GetTempPath(), "NetFlow_LegacyTriFoldTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"IsDarkMode\":true,\"FloatingDockEdge\":2,\"FloatingOpacity\":0.88}");
            var legacyStore = new ConfigAndHistoryStore(legacyDir);
            Assert(legacyStore.GetSettings().FloatingTriFoldMode, "Legacy settings.json upgrades cleanly to FloatingTriFoldMode=true");
        }
        finally
        {
            try { Directory.Delete(legacyDir, recursive: true); } catch { }
        }

        // Logarithmic 5-tick micro-gauge assertions
        Assert(FormatUtils.ComputeGaugeTickCount(0) == 0, "0 B/s => 0 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(200) == 0, "200 B/s => 0 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(12 * 1024) == 1, "12 KB/s => 1 tick");
        Assert(FormatUtils.ComputeGaugeTickCount(150 * 1024) == 2, "150 KB/s throttled upload => 2 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(800 * 1024) == 3, "800 KB/s => 3 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(4 * 1024 * 1024) == 4, "4 MB/s => 4 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(18 * 1024 * 1024) == 5, "18 MB/s => 5 ticks");

        double op0 = FormatUtils.ComputeGaugeTickOpacity(150 * 1024, 0, 0.18);
        double op1Low = FormatUtils.ComputeGaugeTickOpacity(40 * 1024, 1, 0.18);
        double op1High = FormatUtils.ComputeGaugeTickOpacity(220 * 1024, 1, 0.18);
        double op2Unlit = FormatUtils.ComputeGaugeTickOpacity(150 * 1024, 2, 0.18);
        Assert(Math.Abs(op0 - 1.0) < 0.001, "Lower bracket tick 0 is full 1.0 opacity at 150 KB/s");
        Assert(op1Low > 0.60 && op1High > op1Low && op1High <= 1.0, "Intra-bracket logarithmic brightness modulation");
        Assert(Math.Abs(op2Unlit - 0.18) < 0.001, "Higher unreached tick stays at unlit opacity");
    }

    private static void TestUpdateServiceHardening()
    {
        // 1. ForceUpdate & MinRequiredVersion manifest deserialization & mandatory logic
        const string manifestJson = "{\"version\":\"1.2.0\",\"displayVersion\":\"v1.2.0\",\"forceUpdate\":true,\"minRequiredVersion\":\"1.1.0\",\"downloadUrl\":\"https://github.com/xy714490423-creator/traffic-monitor/releases/download/v1.2.0/pkg.zip\",\"sha256\":\"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\",\"notes\":[\"Mandatory security fix\"]}";
        var parsedManifest = JsonSerializer.Deserialize<ReleaseManifest>(manifestJson);
        Assert(parsedManifest != null, "ReleaseManifest deserialized");
        Assert(parsedManifest!.ForceUpdate, "ReleaseManifest.ForceUpdate deserialized as true");
        Assert(parsedManifest.MinRequiredVersion == "1.1.0", "ReleaseManifest.MinRequiredVersion deserialized");

        bool mandatoryByFlag = UpdateService.IsRemoteNewer("1.0.7", parsedManifest.Version) && parsedManifest.ForceUpdate;
        bool mandatoryByMinVerForOld = UpdateService.IsRemoteNewer("1.0.7", parsedManifest.Version) &&
                                       UpdateService.IsRemoteNewer("1.0.7", parsedManifest.MinRequiredVersion);
        bool mandatoryByMinVerForCurrent = UpdateService.IsRemoteNewer("1.1.0", parsedManifest.Version) &&
                                           UpdateService.IsRemoteNewer("1.1.0", parsedManifest.MinRequiredVersion);
        Assert(mandatoryByFlag, "forceUpdate=true triggers mandatory update");
        Assert(mandatoryByMinVerForOld, "Current 1.0.7 < minRequiredVersion 1.1.0 triggers mandatory update");
        Assert(!mandatoryByMinVerForCurrent, "Current 1.1.0 == minRequiredVersion 1.1.0 does not trigger minRequiredVersion force");

        var mandatoryResult = new UpdateCheckResult(true, true, "v1.0.7", parsedManifest, "", IsMandatoryUpdate: true);
        Assert(mandatoryResult.IsMandatoryUpdate, "UpdateCheckResult.IsMandatoryUpdate carries mandatory flag");

        // 2. 3-part vs 4-part & SemVer pre-release comparison
        Assert(!UpdateService.IsRemoteNewer("1.0.7", "1.0.7.0"), "1.0.7 == 1.0.7.0");
        Assert(!UpdateService.IsRemoteNewer("1.0.7.0", "1.0.7"), "1.0.7.0 == 1.0.7");
        Assert(UpdateService.IsRemoteNewer("1.0.7.0", "1.0.7.1"), "1.0.7.1 > 1.0.7.0");
        Assert(!UpdateService.IsRemoteNewer("1.0.7.1", "1.0.7.0"), "1.0.7.0 is not newer than 1.0.7.1");
        Assert(UpdateService.IsRemoteNewer("1.0.8-rc.1", "1.0.8"), "Stable 1.0.8 > pre-release 1.0.8-rc.1");
        Assert(!UpdateService.IsRemoteNewer("1.0.8", "1.0.8-rc.1"), "Pre-release 1.0.8-rc.1 is not newer than stable 1.0.8");
        Assert(UpdateService.IsRemoteNewer("1.0.8-alpha.1", "1.0.8-beta.1"), "SemVer pre-release ordering");

        // 3. Mandatory 64-hex SHA-256 enforcement & HTTPS + host allowlist enforcement (offline validation)
        const string validHexSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string validGithubUrl = "https://github.com/xy714490423-creator/traffic-monitor/releases/download/v1.1.0/pkg.zip";

        var missingShaRes = UpdateService.DownloadAndStageUpdateAsync(
            new ReleaseManifest { DownloadUrl = validGithubUrl, Sha256 = "" }, null).GetAwaiter().GetResult();
        Assert(!missingShaRes.Ok, "Empty SHA-256 must be rejected");

        var badShaRes = UpdateService.DownloadAndStageUpdateAsync(
            new ReleaseManifest { DownloadUrl = validGithubUrl, Sha256 = "deadbeef" }, null).GetAwaiter().GetResult();
        Assert(!badShaRes.Ok, "Short non-64-hex SHA-256 must be rejected");

        var nonHexShaRes = UpdateService.DownloadAndStageUpdateAsync(
            new ReleaseManifest { DownloadUrl = validGithubUrl, Sha256 = new string('z', 64) }, null).GetAwaiter().GetResult();
        Assert(!nonHexShaRes.Ok, "Non-hex 64-char SHA-256 must be rejected");

        var httpUrlRes = UpdateService.DownloadAndStageUpdateAsync(
            new ReleaseManifest { DownloadUrl = "http://github.com/xy714490423-creator/traffic-monitor/releases/download/v1.1.0/pkg.zip", Sha256 = validHexSha }, null).GetAwaiter().GetResult();
        Assert(!httpUrlRes.Ok, "Plain HTTP download URL must be rejected");

        var evilHostRes = UpdateService.DownloadAndStageUpdateAsync(
            new ReleaseManifest { DownloadUrl = "https://evil.example.com/pkg.zip", Sha256 = validHexSha }, null).GetAwaiter().GetResult();
        Assert(!evilHostRes.Ok, "Non-allowlisted download host must be rejected");

        // 4. Canonical ./data/ bypass blocked, ZipSlip throws InvalidDataException, and driver SHA-256 skip check
        string tmpRoot = Path.Combine(Path.GetTempPath(), "NetFlow_OtaHardening_" + Guid.NewGuid().ToString("N"));
        try
        {
            string appDir = Path.Combine(tmpRoot, "app");
            string extractCanonical = Path.Combine(tmpRoot, "extract_canonical");
            string extractZipSlip = Path.Combine(tmpRoot, "extract_zipslip");
            string extractDriverDiff = Path.Combine(tmpRoot, "extract_driver_diff");
            Directory.CreateDirectory(appDir);

            byte[] localDriverBytes = new byte[16_384];
            Array.Fill(localDriverBytes, (byte)0x42);
            File.WriteAllBytes(Path.Combine(appDir, "WinDivert64.sys"), localDriverBytes);
            byte[] localDriverHash = SHA256.HashData(localDriverBytes);

            byte[] updatedDriverBytes = new byte[16_384];
            Array.Fill(updatedDriverBytes, (byte)0x99);
            byte[] updatedDriverHash = SHA256.HashData(updatedDriverBytes);

            Assert(UpdateService.ShouldSkipExtractingDriverEntry("WinDivert64.sys", appDir, localDriverHash),
                "Identical driver SHA-256 must be skipped");
            Assert(!UpdateService.ShouldSkipExtractingDriverEntry("WinDivert64.sys", appDir, updatedDriverHash),
                "Different driver SHA-256 must NOT be skipped");

            // Canonical ./data/ & sub/../data/ bypass defense
            using (var canonicalZip = new MemoryStream())
            {
                using (var za = new ZipArchive(canonicalZip, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var s = za.CreateEntry("./data/rules.json").Open()) s.Write(new byte[] { 1, 2 });
                    using (var s = za.CreateEntry("sub/../data/settings.json").Open()) s.Write(new byte[] { 3, 4 });
                    using (var s = za.CreateEntry("NetFlowMonitor.exe").Open()) s.Write(new byte[] { 5, 6 });
                }
                canonicalZip.Position = 0;
                int extracted = UpdateService.ExtractUpdateArchiveSmart(canonicalZip, extractCanonical, appDir);
                Assert(extracted == 1, $"Canonical ./data/ entries must be blocked (extracted={extracted})");
                Assert(!Directory.Exists(Path.Combine(extractCanonical, "data")), "No data directory created");
            }

            // ZipSlip must throw InvalidDataException
            using (var slipZip = new MemoryStream())
            {
                using (var za = new ZipArchive(slipZip, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var s = za.CreateEntry("../evil.txt").Open()) s.Write(new byte[] { 0x41 });
                }
                slipZip.Position = 0;
                bool threwInvalidData = false;
                try
                {
                    UpdateService.ExtractUpdateArchiveSmart(slipZip, extractZipSlip, appDir);
                }
                catch (InvalidDataException)
                {
                    threwInvalidData = true;
                }
                Assert(threwInvalidData, "ZipSlip entry '../evil.txt' must throw InvalidDataException");
            }

            // Wave-2 regression: NTFS trailing-space/dot path segment bypasses must be rejected or skipped without touching data/
            foreach (string ntfsBypassEntry in new[] { "data /rules.json", "data../rules.json", "foo /bar.txt" })
            {
                string extractNtfs = Path.Combine(tmpRoot, "extract_ntfs_" + Guid.NewGuid().ToString("N"));
                using var ntfsZip = new MemoryStream();
                using (var za = new ZipArchive(ntfsZip, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var s = za.CreateEntry(ntfsBypassEntry).Open()) s.Write(new byte[] { 0x41, 0x42 });
                }
                ntfsZip.Position = 0;

                bool rejected = false;
                int extractedNtfs = -1;
                try
                {
                    extractedNtfs = UpdateService.ExtractUpdateArchiveSmart(ntfsZip, extractNtfs, appDir);
                }
                catch (InvalidDataException)
                {
                    rejected = true;
                }

                Assert(rejected || extractedNtfs == 0,
                    $"NTFS trailing-space/dot entry '{ntfsBypassEntry}' must be rejected or skipped (rejected={rejected}, extracted={extractedNtfs})");
                Assert(!Directory.Exists(Path.Combine(extractNtfs, "data")),
                    $"NTFS bypass entry '{ntfsBypassEntry}' must never write into data/");
                Assert(!File.Exists(Path.Combine(extractNtfs, "data", "rules.json")),
                    $"NTFS bypass entry '{ntfsBypassEntry}' must never create data/rules.json");
                Assert(!File.Exists(Path.Combine(extractNtfs, "foo", "bar.txt")),
                    $"NTFS bypass entry '{ntfsBypassEntry}' must never create foo/bar.txt");
            }

            // Updated driver bytes must be extracted even when local WinDivert64.sys exists
            using (var drvZip = new MemoryStream())
            {
                using (var za = new ZipArchive(drvZip, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using (var s = za.CreateEntry("WinDivert64.sys").Open()) s.Write(updatedDriverBytes);
                }
                drvZip.Position = 0;
                int drvCount = UpdateService.ExtractUpdateArchiveSmart(drvZip, extractDriverDiff, appDir);
                Assert(drvCount == 1 && File.Exists(Path.Combine(extractDriverDiff, "WinDivert64.sys")),
                    "Updated WinDivert64.sys with different SHA-256 must be extracted");
            }
        }
        finally
        {
            try { Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }

    private static void TestStartupTaskMatching()
    {
        const string spacedExe = @"C:\Program Files\TrafficMonitor\NetFlowMonitor.exe";
        const string simpleExe = @"C:\TrafficMonitor\NetFlowMonitor.exe";

        Assert(StartupTaskHelper.ReferencesExactExecutable($"\"{spacedExe}\" --minimized", spacedExe),
            "Quoted path with args matches");
        Assert(StartupTaskHelper.ReferencesExactExecutable($"\"{spacedExe}\"", spacedExe),
            "Quoted path alone matches");
        Assert(StartupTaskHelper.ReferencesExactExecutable(spacedExe, spacedExe),
            "Unquoted full path matches");
        Assert(StartupTaskHelper.ReferencesExactExecutable($"{simpleExe} --minimized", simpleExe),
            "Unquoted path with args matches");

        Assert(!StartupTaskHelper.ReferencesExactExecutable($"cmd.exe /c \"{spacedExe}\" --minimized", spacedExe),
            "Non-start-anchored command must be rejected");
        Assert(!StartupTaskHelper.ReferencesExactExecutable($"\"{spacedExe}\"evil.exe", spacedExe),
            "Missing whitespace after closing quote must be rejected");
        Assert(!StartupTaskHelper.ReferencesExactExecutable($"\"{spacedExe}.bak\" --minimized", spacedExe),
            "Quoted suffix collision must be rejected");
        Assert(!StartupTaskHelper.ReferencesExactExecutable($"{simpleExe}.bak --minimized", simpleExe),
            "Unquoted suffix collision must be rejected");
        Assert(!StartupTaskHelper.ReferencesExactExecutable(null, simpleExe), "Null command rejected");
        Assert(!StartupTaskHelper.ReferencesExactExecutable("   ", simpleExe), "Whitespace command rejected");
    }

    private static void TestSpeedLimitInputParser()
    {
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("NaN", 0, out _), "Reject NaN");
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("Infinity", 0, out _), "Reject Infinity");
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("-Infinity", 0, out _), "Reject -Infinity");
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("1e20", 0, out _), "Reject 1e20 overflow");
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("20000", 1, out _), "Reject > 10 GB/s in MB/s");
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("-50", 0, out _), "Reject negative speed");
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("0.0001", 0, out _), "Reject sub-1KB/s positive speed");
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("0.5", 0, out _), "Reject 0.5 KB/s (< 1 KB/s)");
        Assert(!EditSpeedLimitDialog.TryParseBytesPerSec("abc", 0, out _), "Reject non-numeric input");

        Assert(EditSpeedLimitDialog.TryParseBytesPerSec("", 0, out long emptyVal) && emptyVal == 0, "Empty => unlimited (0)");
        Assert(EditSpeedLimitDialog.TryParseBytesPerSec(null, 0, out long nullVal) && nullVal == 0, "Null => unlimited (0)");
        Assert(EditSpeedLimitDialog.TryParseBytesPerSec("0", 0, out long zeroVal) && zeroVal == 0, "0 => unlimited (0)");
        Assert(EditSpeedLimitDialog.TryParseBytesPerSec("无限制", 0, out long labelVal) && labelVal == 0, "无限制 => 0");

        Assert(EditSpeedLimitDialog.TryParseBytesPerSec("1", 0, out long minKb) && minKb == 1024L, "1 KB/s => 1024 B/s");
        Assert(EditSpeedLimitDialog.TryParseBytesPerSec("150", 0, out long kb150) && kb150 == 150L * 1024, "150 KB/s => 153600 B/s");
        Assert(EditSpeedLimitDialog.TryParseBytesPerSec("1.5", 1, out long mb15) && mb15 == (long)Math.Round(1.5 * 1024 * 1024),
            "1.5 MB/s parsed cleanly");
        Assert(EditSpeedLimitDialog.TryParseBytesPerSec("10240", 1, out long maxGb) && maxGb == 10L * 1024 * 1024 * 1024,
            "10 GB/s upper boundary accepted");
    }

    private static void TestEmbeddedWin32Manifest()
    {
        string exePath = Path.Combine(AppContext.BaseDirectory, "NetFlowMonitor.exe");
        Assert(File.Exists(exePath), $"Compiled executable must exist at {exePath}");

        string winDivertDll = Path.Combine(AppContext.BaseDirectory, "WinDivert.dll");
        string winDivertSys = Path.Combine(AppContext.BaseDirectory, "WinDivert64.sys");
        Assert(File.Exists(winDivertDll), $"WinDivert.dll must exist alongside NetFlowMonitor.exe at {winDivertDll}");
        Assert(File.Exists(winDivertSys), $"WinDivert64.sys must exist alongside NetFlowMonitor.exe at {winDivertSys}");

        IntPtr hModule = LoadLibraryEx(exePath, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE);
        Assert(hModule != IntPtr.Zero, "LoadLibraryEx loaded NetFlowMonitor.exe as datafile");
        try
        {
            IntPtr hResInfo = FindResource(hModule, CREATEPROCESS_MANIFEST_RESOURCE_ID, RT_MANIFEST);
            Assert(hResInfo != IntPtr.Zero, "Embedded RT_MANIFEST resource (ID=1, Type=24) must exist in NetFlowMonitor.exe");

            uint size = SizeofResource(hModule, hResInfo);
            Assert(size > 0, "RT_MANIFEST resource size > 0");

            IntPtr hResData = LoadResource(hModule, hResInfo);
            Assert(hResData != IntPtr.Zero, "LoadResource succeeded");

            IntPtr ptr = LockResource(hResData);
            Assert(ptr != IntPtr.Zero, "LockResource succeeded");

            byte[] manifestBytes = new byte[size];
            Marshal.Copy(ptr, manifestBytes, 0, (int)size);
            string manifestXml = Encoding.UTF8.GetString(manifestBytes);

            Assert(manifestXml.Contains("PerMonitorV2", StringComparison.Ordinal),
                "Embedded manifest must declare PerMonitorV2 DPI awareness");
            Assert(manifestXml.Contains("{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}", StringComparison.OrdinalIgnoreCase),
                "Embedded manifest must declare Win10/11 compatibility GUID");
            Assert(manifestXml.Contains("longPathAware", StringComparison.Ordinal),
                "Embedded manifest must declare longPathAware");
        }
        finally
        {
            FreeLibrary(hModule);
        }
    }

    private static void TestFloatingCapsuleAltTabStealth()
    {
        Exception? staError = null;
        var thread = new Thread(() =>
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "NetFlow_AltTabStealthTest_" + Guid.NewGuid().ToString("N"));
            Window? normalWin = null;
            FloatingSpeedWindow? capsule = null;
            try
            {
                // 1. Verify a plain unowned visible window WITHOUT WS_EX_TOOLWINDOW IS eligible for Alt+Tab
                normalWin = new Window
                {
                    Title = "NormalVisibleWindow",
                    Width = 120,
                    Height = 80,
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                };
                normalWin.Show();
                IntPtr normalHwnd = new WindowInteropHelper(normalWin).Handle;
                Assert(normalHwnd != IntPtr.Zero, "Normal test HWND created");
                Assert(DwmBackdropHelper.IsWindowEligibleForAltTab(normalHwnd),
                    "Unmodified visible window must be eligible for Alt+Tab before stealth style");

                // Applying tool-window stealth must immediately disqualify it from Alt+Tab
                Assert(DwmBackdropHelper.ApplyToolWindowStealth(normalHwnd),
                    "ApplyToolWindowStealth sets WS_EX_TOOLWINDOW and clears WS_EX_APPWINDOW");
                Assert(!DwmBackdropHelper.IsWindowEligibleForAltTab(normalHwnd),
                    "Stealth tool window must NOT be eligible for Alt+Tab");
                normalWin.Close();
                normalWin = null;

                // 2. Verify actual FloatingSpeedWindow instance automatically applies WS_EX_TOOLWINDOW on Show()
                // and remains excluded from Alt+Tab even across Hide() -> Show() toggles!
                var store = new ConfigAndHistoryStore(tmpDir);
                store.UpdateSettings(s => s.ShowFloatingWidget = true);

                capsule = new FloatingSpeedWindow(store, () => { }, () => { })
                {
                    Left = -32000,
                    Top = -32000,
                };
                capsule.Show();
                IntPtr capsuleHwnd = new WindowInteropHelper(capsule).Handle;
                Assert(capsuleHwnd != IntPtr.Zero, "FloatingSpeedWindow HWND created");
                Assert(!capsule.ShowActivated, "FloatingSpeedWindow has ShowActivated=false");
                Assert(!DwmBackdropHelper.IsWindowEligibleForAltTab(capsuleHwnd),
                    "FloatingSpeedWindow must be invisible to Alt+Tab immediately on Show()");

                capsule.Hide();
                capsule.Show();
                Assert(!DwmBackdropHelper.IsWindowEligibleForAltTab(capsuleHwnd),
                    "FloatingSpeedWindow must stay invisible to Alt+Tab after Hide/Show cycle");

                // Plain Close() (e.g., Alt+F4) must hide and persist ShowFloatingWidget=false instead of closing
                capsule.Close();
                Assert(!capsule.IsVisible, "Plain Close() hides FloatingSpeedWindow");
                Assert(!store.GetSettings().ShowFloatingWidget, "Plain Close() syncs ShowFloatingWidget=false");

                capsule.CloseForShutdown();
                capsule = null;
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                try { normalWin?.Close(); } catch { }
                try { capsule?.CloseForShutdown(); } catch { }
                try { Dispatcher.CurrentDispatcher.InvokeShutdown(); } catch { }
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        bool joined = thread.Join(TimeSpan.FromSeconds(15));
        Assert(joined, "STA Alt+Tab stealth test completed cleanly without hanging");

        if (staError != null)
            throw new Exception("STA Alt+Tab stealth test failed", staError);
    }
}
