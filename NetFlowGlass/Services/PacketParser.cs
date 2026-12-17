namespace NetFlowGlass.Services;

public static class PacketParser
{
    public const byte PROTO_TCP = 6;
    public const byte PROTO_UDP = 17;

    /// <summary>
    /// Fast zero-allocation IPv4 & IPv6 TCP/UDP port parser from raw IP packet bytes.
    /// Maps SrcPort/DstPort to LocalPort/RemotePort based on packet direction.
    /// </summary>
    public static bool TryParsePorts(
        ReadOnlySpan<byte> packet,
        bool isOutbound,
        out byte protocol,
        out ushort localPort,
        out ushort remotePort)
    {
        protocol = 0;
        localPort = 0;
        remotePort = 0;

        if (packet.Length < 20) return false;

        int version = packet[0] >> 4;
        int transportOffset;

        if (version == 4)
        {
            int ihl = (packet[0] & 0x0F) * 4;
            if (ihl < 20 || packet.Length < ihl + 4) return false;

            // Check IPv4 fragment offset (lower 13 bits of bytes 6..7 in network order).
            // Non-initial fragments do not contain the TCP/UDP port header.
            ushort flagsAndFrag = (ushort)((packet[6] << 8) | packet[7]);
            if ((flagsAndFrag & 0x1FFF) != 0) return false;

            protocol = packet[9];
            transportOffset = ihl;
        }
        else if (version == 6)
        {
            if (packet.Length < 44) return false;
            byte nextHdr = packet[6];
            int offset = 40;

            // Walk up to 6 standard IPv6 extension headers if present
            for (int hop = 0; hop < 6; hop++)
            {
                if (nextHdr == PROTO_TCP || nextHdr == PROTO_UDP)
                    break;

                if (nextHdr == 0 || nextHdr == 43 || nextHdr == 60) // Hop-by-Hop, Routing, DestOpts
                {
                    if (packet.Length < offset + 8) return false;
                    byte hdrNext = packet[offset];
                    int extLen = (packet[offset + 1] + 1) * 8;
                    offset += extLen;
                    nextHdr = hdrNext;
                }
                else if (nextHdr == 44) // Fragment header (8 bytes)
                {
                    if (packet.Length < offset + 8) return false;
                    byte hdrNext = packet[offset];
                    ushort fragOffAndFlags = (ushort)((packet[offset + 2] << 8) | packet[offset + 3]);
                    // Upper 13 bits are fragment offset
                    if ((fragOffAndFlags & 0xFFF8) != 0) return false;
                    offset += 8;
                    nextHdr = hdrNext;
                }
                else
                {
                    return false;
                }
            }

            protocol = nextHdr;
            transportOffset = offset;
        }
        else
        {
            return false;
        }

        if (protocol != PROTO_TCP && protocol != PROTO_UDP)
            return false;

        if (packet.Length < transportOffset + 4)
            return false;

        ushort srcPort = (ushort)((packet[transportOffset] << 8) | packet[transportOffset + 1]);
        ushort dstPort = (ushort)((packet[transportOffset + 2] << 8) | packet[transportOffset + 3]);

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
