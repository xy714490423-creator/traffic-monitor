using System.Buffers.Binary;

namespace NetFlowGlass.Services;

public readonly record struct ParsedPacketInfo(
    bool IsIPv6,
    UInt128 SrcIp,
    UInt128 DstIp,
    byte Protocol,
    ushort SrcPort,
    ushort DstPort,
    bool IsPureTcpControl,
    bool IsFragment,
    bool IsFirstFragment,
    uint FragmentId);

public static class PacketParser
{
    public const byte PROTO_TCP = 6;
    public const byte PROTO_UDP = 17;

    /// <summary>
    /// Zero-allocation IPv4 &amp; IPv6 packet parser extracting 5-tuple endpoints, fragment metadata,
    /// and pure TCP control classification (SYN/RST or zero-payload non-FIN ACK).
    /// For IPv4, SrcIp and DstIp store the 32-bit host-order address in the lower 32 bits of UInt128.
    /// For non-initial fragments, returns true with SrcPort = 0, DstPort = 0, IsFragment = true, IsFirstFragment = false.
    /// </summary>
    public static bool TryParsePacketInfo(ReadOnlySpan<byte> packet, out ParsedPacketInfo info)
    {
        info = default;
        if (packet.Length < 20)
            return false;

        int version = packet[0] >> 4;
        bool isIPv6;
        UInt128 srcIp;
        UInt128 dstIp;
        byte protocol;
        int ipTotalLen;
        int l4Offset;
        bool isFragment = false;
        bool isFirstFragment = false;
        uint fragmentId = 0;

        if (version == 4)
        {
            isIPv6 = false;
            int ihl = (packet[0] & 0x0F) * 4;
            if (ihl < 20 || packet.Length < ihl)
                return false;

            int headerTotalLen = (packet[2] << 8) | packet[3];
            if (headerTotalLen == 0)
            {
                // Outbound LSOv2 / TSO offloaded packets (and synthetic test frames) may carry TotalLength == 0
                ipTotalLen = packet.Length;
            }
            else
            {
                if (headerTotalLen < ihl || headerTotalLen > packet.Length)
                    return false;
                ipTotalLen = headerTotalLen;
            }

            uint ident = (uint)((packet[4] << 8) | packet[5]);
            ushort flagsAndFrag = (ushort)((packet[6] << 8) | packet[7]);
            int fragOffset = (flagsAndFrag & 0x1FFF) * 8;
            bool moreFragments = (flagsAndFrag & 0x2000) != 0;

            isFragment = moreFragments || fragOffset != 0;
            isFirstFragment = isFragment && fragOffset == 0;
            fragmentId = isFragment ? ident : 0u;

            protocol = packet[9];
            srcIp = new UInt128(0, BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(12, 4)));
            dstIp = new UInt128(0, BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(16, 4)));
            l4Offset = ihl;
        }
        else if (version == 6)
        {
            isIPv6 = true;
            if (packet.Length < 40)
                return false;

            int ipv6PayloadLen = (packet[4] << 8) | packet[5];
            if (ipv6PayloadLen == 0)
            {
                // Outbound IPv6 LSOv2 / jumbogram (and synthetic test frames) may carry PayloadLength == 0
                ipTotalLen = packet.Length;
            }
            else
            {
                int headerTotalLen = 40 + ipv6PayloadLen;
                if (headerTotalLen > packet.Length)
                    return false;
                ipTotalLen = headerTotalLen;
            }

            ulong srcUpper = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(8, 8));
            ulong srcLower = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(16, 8));
            ulong dstUpper = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(24, 8));
            ulong dstLower = BinaryPrimitives.ReadUInt64BigEndian(packet.Slice(32, 8));
            srcIp = new UInt128(srcUpper, srcLower);
            dstIp = new UInt128(dstUpper, dstLower);

            byte nextHdr = packet[6];
            int offset = 40;

            // Walk standard IPv6 extension headers: Hop-by-Hop (0), Routing (43), Fragment (44), AH (51), DestOpts (60)
            for (int hop = 0; hop < 8; hop++)
            {
                if (nextHdr == PROTO_TCP || nextHdr == PROTO_UDP)
                    break;

                if (nextHdr == 0 || nextHdr == 43 || nextHdr == 60)
                {
                    if (ipTotalLen < offset + 8)
                        return false;
                    byte hdrNext = packet[offset];
                    int extLen = (packet[offset + 1] + 1) * 8;
                    if (offset + extLen > ipTotalLen)
                        return false;
                    offset += extLen;
                    nextHdr = hdrNext;
                }
                else if (nextHdr == 51) // IPsec Authentication Header (RFC 4302): length = (HdrExtLen + 2) * 4
                {
                    if (ipTotalLen < offset + 8)
                        return false;
                    byte hdrNext = packet[offset];
                    int extLen = (packet[offset + 1] + 2) * 4;
                    if (extLen < 8 || offset + extLen > ipTotalLen)
                        return false;
                    offset += extLen;
                    nextHdr = hdrNext;
                }
                else if (nextHdr == 44) // Fragment Header (8 bytes, RFC 8200)
                {
                    if (ipTotalLen < offset + 8)
                        return false;
                    byte hdrNext = packet[offset];
                    ushort fragOffAndFlags = (ushort)((packet[offset + 2] << 8) | packet[offset + 3]);
                    int fragOffset = fragOffAndFlags & 0xFFF8;
                    bool moreFragments = (fragOffAndFlags & 0x0001) != 0;
                    uint fragId = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset + 4, 4));

                    isFragment = moreFragments || fragOffset != 0;
                    isFirstFragment = isFragment && fragOffset == 0;
                    fragmentId = isFragment ? fragId : 0u;

                    offset += 8;
                    nextHdr = hdrNext;

                    // Non-initial fragments contain raw payload bytes after the Fragment Header, not L4 headers
                    if (isFragment && !isFirstFragment)
                        break;
                }
                else
                {
                    return false;
                }
            }

            protocol = nextHdr;
            l4Offset = offset;
        }
        else
        {
            return false;
        }

        if (protocol != PROTO_TCP && protocol != PROTO_UDP)
            return false;

        // Non-initial fragment: valid TCP/UDP IP datagram fragment without L4 port header
        if (isFragment && !isFirstFragment)
        {
            info = new ParsedPacketInfo(
                isIPv6,
                srcIp,
                dstIp,
                protocol,
                SrcPort: 0,
                DstPort: 0,
                IsPureTcpControl: false,
                IsFragment: true,
                IsFirstFragment: false,
                FragmentId: fragmentId);
            return true;
        }

        if (ipTotalLen < l4Offset + 4)
            return false;

        ushort srcPort = (ushort)((packet[l4Offset] << 8) | packet[l4Offset + 1]);
        ushort dstPort = (ushort)((packet[l4Offset + 2] << 8) | packet[l4Offset + 3]);

        bool isPureTcpControl = false;
        if (protocol == PROTO_TCP && ipTotalLen >= l4Offset + 20)
        {
            int tcpHeaderLen = (packet[l4Offset + 12] >> 4) * 4;
            if (tcpHeaderLen >= 20 && l4Offset + tcpHeaderLen <= ipTotalLen)
            {
                byte tcpFlags = packet[l4Offset + 13];
                int payloadLength = ipTotalLen - l4Offset - tcpHeaderLen;
                // TCP FIN consumes 1 sequence byte and must stay ordered behind earlier queued payload segments.
                if ((tcpFlags & 0x06 /* SYN | RST */) != 0 ||
                    (!isFragment && (tcpFlags & 0x10 /* ACK */) != 0 && (tcpFlags & 0x01 /* FIN */) == 0 && payloadLength == 0))
                {
                    isPureTcpControl = true;
                }
            }
        }

        info = new ParsedPacketInfo(
            isIPv6,
            srcIp,
            dstIp,
            protocol,
            srcPort,
            dstPort,
            isPureTcpControl,
            isFragment,
            isFirstFragment,
            fragmentId);
        return true;
    }

    /// <summary>
    /// Fast zero-allocation IPv4 &amp; IPv6 TCP/UDP source/destination port parser.
    /// Returns false for non-initial fragments which lack L4 headers.
    /// </summary>
    public static bool TryParsePorts(
        ReadOnlySpan<byte> packet,
        out byte protocol,
        out ushort srcPort,
        out ushort dstPort)
    {
        if (!TryParsePacketInfo(packet, out var info) || (info.IsFragment && !info.IsFirstFragment))
        {
            protocol = 0;
            srcPort = 0;
            dstPort = 0;
            return false;
        }

        protocol = info.Protocol;
        srcPort = info.SrcPort;
        dstPort = info.DstPort;
        return true;
    }

    /// <summary>
    /// Fast zero-allocation IPv4 &amp; IPv6 TCP/UDP port parser from raw IP packet bytes.
    /// Maps SrcPort/DstPort to LocalPort/RemotePort based on packet direction.
    /// </summary>
    public static bool TryParsePorts(
        ReadOnlySpan<byte> packet,
        bool isOutbound,
        out byte protocol,
        out ushort localPort,
        out ushort remotePort)
    {
        if (!TryParsePorts(packet, out protocol, out ushort srcPort, out ushort dstPort))
        {
            localPort = 0;
            remotePort = 0;
            return false;
        }

        if (isOutbound)
        {
            localPort = srcPort;
            remotePort = dstPort;
        }
        else
        {
            localPort = dstPort;
            remotePort = srcPort;
        }
        return true;
    }
}
