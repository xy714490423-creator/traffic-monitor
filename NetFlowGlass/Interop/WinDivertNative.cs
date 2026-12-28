using System.Runtime.InteropServices;

namespace NetFlowGlass.Interop;

public enum WinDivertLayer : int
{
    Network = 0,
    NetworkForward = 1,
    Flow = 2,
    Socket = 3,
    Reflect = 4,
}

public enum WinDivertEvent : byte
{
    NetworkPacket = 0,
    FlowEstablished = 1,
    FlowDeleted = 2,
    SocketBind = 3,
    SocketConnect = 4,
    SocketListen = 5,
    SocketAccept = 6,
    SocketClose = 7,
    ReflectOpen = 8,
    ReflectClose = 9,
}

public enum WinDivertParam : int
{
    QueueLength = 0,
    QueueTime = 1,
    QueueSize = 2,
    VersionMajor = 3,
    VersionMinor = 4,
}

public enum WinDivertShutdown : int
{
    Recv = 0x1,
    Send = 0x2,
    Both = 0x3,
}

[StructLayout(LayoutKind.Explicit, Size = 64)]
public unsafe struct WinDivertDataFlow
{
    [FieldOffset(0)]  public ulong EndpointId;
    [FieldOffset(8)]  public ulong ParentEndpointId;
    [FieldOffset(16)] public uint ProcessId;
    [FieldOffset(20)] public fixed uint LocalAddr[4];
    [FieldOffset(36)] public fixed uint RemoteAddr[4];
    [FieldOffset(52)] public ushort LocalPort;
    [FieldOffset(54)] public ushort RemotePort;
    [FieldOffset(56)] public byte Protocol;
}

[StructLayout(LayoutKind.Explicit, Size = 8)]
public struct WinDivertDataNetwork
{
    [FieldOffset(0)] public uint IfIdx;
    [FieldOffset(4)] public uint SubIfIdx;
}

/// <summary>
/// Exact 80-byte ABI match for WinDivert 2.2 WINDIVERT_ADDRESS on x64 Windows.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 80)]
public struct WinDivertAddress
{
    [FieldOffset(0)]  public long Timestamp;
    [FieldOffset(8)]  public uint FlagsBitfield;
    [FieldOffset(12)] public uint Reserved2;
    [FieldOffset(16)] public WinDivertDataNetwork Network;
    [FieldOffset(16)] public WinDivertDataFlow Flow;

    public readonly byte Layer => (byte)(FlagsBitfield & 0xFFu);
    public readonly WinDivertEvent Event => (WinDivertEvent)((FlagsBitfield >> 8) & 0xFFu);
    public readonly bool Sniffed => ((FlagsBitfield >> 16) & 1u) != 0;
    public readonly bool Outbound => ((FlagsBitfield >> 17) & 1u) != 0;
    public readonly bool Loopback => ((FlagsBitfield >> 18) & 1u) != 0;
    public readonly bool Impostor => ((FlagsBitfield >> 19) & 1u) != 0;
    public readonly bool IPv6 => ((FlagsBitfield >> 20) & 1u) != 0;

    public bool IPChecksum
    {
        readonly get => ((FlagsBitfield >> 21) & 1u) != 0;
        set => FlagsBitfield = value ? (FlagsBitfield | (1u << 21)) : (FlagsBitfield & ~(1u << 21));
    }

    public bool TCPChecksum
    {
        readonly get => ((FlagsBitfield >> 22) & 1u) != 0;
        set => FlagsBitfield = value ? (FlagsBitfield | (1u << 22)) : (FlagsBitfield & ~(1u << 22));
    }

    public bool UDPChecksum
    {
        readonly get => ((FlagsBitfield >> 23) & 1u) != 0;
        set => FlagsBitfield = value ? (FlagsBitfield | (1u << 23)) : (FlagsBitfield & ~(1u << 23));
    }
}

public static class WinDivertNative
{
    /// <summary>
    /// WinDivert 2.2 WINDIVERT_MTU_MAX = (40 + 0xFFFF) = 65575 bytes (IPv6 header + max 64KB payload / LSOv2).
    /// </summary>
    public const int WindivertMtuMax = 65575;

    public const ulong WINDIVERT_FLAG_SNIFF = 0x0001;
    public const ulong WINDIVERT_FLAG_DROP = 0x0002;
    public const ulong WINDIVERT_FLAG_RECV_ONLY = 0x0004;
    public const ulong WINDIVERT_FLAG_SEND_ONLY = 0x0008;
    public const ulong WINDIVERT_FLAG_NO_INSTALL = 0x0010;
    public const ulong WINDIVERT_FLAG_FRAGMENTS = 0x0020;

    public const ulong WINDIVERT_HELPER_NO_IP_CHECKSUM = 1;
    public const ulong WINDIVERT_HELPER_NO_ICMP_CHECKSUM = 2;
    public const ulong WINDIVERT_HELPER_NO_ICMPV6_CHECKSUM = 4;
    public const ulong WINDIVERT_HELPER_NO_TCP_CHECKSUM = 8;
    public const ulong WINDIVERT_HELPER_NO_UDP_CHECKSUM = 16;

    public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern IntPtr WinDivertOpen(
        [MarshalAs(UnmanagedType.LPStr)] string filter,
        WinDivertLayer layer,
        short priority,
        ulong flags);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool WinDivertRecv(
        IntPtr handle,
        byte* pPacket,
        uint packetLen,
        out uint pRecvLen,
        out WinDivertAddress pAddr);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool WinDivertSend(
        IntPtr handle,
        byte* pPacket,
        uint packetLen,
        out uint pSendLen,
        in WinDivertAddress pAddr);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertShutdown(
        IntPtr handle,
        WinDivertShutdown how);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertClose(
        IntPtr handle);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool WinDivertSetParam(
        IntPtr handle,
        WinDivertParam param,
        ulong value);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool WinDivertHelperCalcChecksums(
        byte* pPacket,
        uint packetLen,
        ref WinDivertAddress pAddr,
        ulong flags);

    [DllImport("WinDivert.dll", CallingConvention = CallingConvention.Cdecl, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern unsafe bool WinDivertHelperCalcChecksums(
        byte* pPacket,
        uint packetLen,
        WinDivertAddress* pAddr,
        ulong flags);
}
