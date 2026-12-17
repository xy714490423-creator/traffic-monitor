using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace NetFlowGlass.Interop;

public enum TcpState : uint
{
    Closed = 1,
    Listen = 2,
    SynSent = 3,
    SynRcvd = 4,
    Established = 5,
    FinWait1 = 6,
    FinWait2 = 7,
    CloseWait = 8,
    Closing = 9,
    LastAck = 10,
    TimeWait = 11,
    DeleteTcb = 12,
}

public sealed record ActiveConnectionInfo(
    byte Protocol, // 6 = TCP, 17 = UDP
    bool IsIPv6,
    IPAddress LocalAddress,
    ushort LocalPort,
    IPAddress RemoteAddress,
    ushort RemotePort,
    TcpState State,
    int ProcessId)
{
    public string ProtocolName => Protocol == 6 ? (IsIPv6 ? "TCP6" : "TCP") : (IsIPv6 ? "UDP6" : "UDP");

    public string StateText => Protocol == 17 ? "活跃" : State switch
    {
        TcpState.Listen => "监听 (LISTEN)",
        TcpState.Established => "已连接 (ESTABLISHED)",
        TcpState.SynSent => "请求连接 (SYN_SENT)",
        TcpState.SynRcvd => "收到握手 (SYN_RCVD)",
        TcpState.FinWait1 => "等待关闭 (FIN_WAIT1)",
        TcpState.FinWait2 => "等待关闭 (FIN_WAIT2)",
        TcpState.CloseWait => "被动关闭 (CLOSE_WAIT)",
        TcpState.Closing => "正在关闭 (CLOSING)",
        TcpState.LastAck => "最后确认 (LAST_ACK)",
        TcpState.TimeWait => "等待释放 (TIME_WAIT)",
        TcpState.Closed => "已关闭",
        _ => State.ToString(),
    };

    public bool IsLoopback =>
        IPAddress.IsLoopback(LocalAddress) ||
        (!RemoteAddress.Equals(IPAddress.Any) && !RemoteAddress.Equals(IPAddress.IPv6Any) && IPAddress.IsLoopback(RemoteAddress));
}

public static class IpHelperNative
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const int UDP_TABLE_OWNER_PID = 1;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MIB_TCP6ROW_OWNER_PID
    {
        public fixed byte localAddr[16];
        public uint localScopeId;
        public uint localPort;
        public fixed byte remoteAddr[16];
        public uint remoteScopeId;
        public uint remotePort;
        public uint state;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint localAddr;
        public uint localPort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MIB_UDP6ROW_OWNER_PID
    {
        public fixed byte localAddr[16];
        public uint localScopeId;
        public uint localPort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint SetTcpEntry(ref MIB_TCPROW pTcpRow);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    public const uint SHGFI_ICON = 0x000000100;
    public const uint SHGFI_LARGEICON = 0x000000000;
    public const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SHGetFileInfo(
        string pszPath,
        uint dwFileAttributes,
        ref SHFILEINFO psfi,
        uint cbFileInfo,
        uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyIcon(IntPtr hIcon);

    private static ushort NetworkDwordToPort(uint networkPortDword)
    {
        return (ushort)(((networkPortDword & 0xFF) << 8) | ((networkPortDword >> 8) & 0xFF));
    }

    private static uint PortToNetworkDword(ushort hostPort)
    {
        return (uint)(((hostPort & 0xFF) << 8) | ((hostPort >> 8) & 0xFF));
    }

    public static string? TryGetProcessExecutablePath(int pid)
    {
        if (pid <= 4) return null;
        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            if (QueryFullProcessImageName(hProc, 0, sb, ref size))
            {
                return sb.ToString(0, (int)size);
            }
            return null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    public static bool TryCloseTcpConnection(ActiveConnectionInfo conn)
    {
        if (conn.Protocol != 6 || conn.IsIPv6) return false;
        var localBytes = conn.LocalAddress.GetAddressBytes();
        var remoteBytes = conn.RemoteAddress.GetAddressBytes();
        if (localBytes.Length != 4 || remoteBytes.Length != 4) return false;

        var row = new MIB_TCPROW
        {
            dwState = (uint)TcpState.DeleteTcb,
            dwLocalAddr = BitConverter.ToUInt32(localBytes, 0),
            dwLocalPort = PortToNetworkDword(conn.LocalPort),
            dwRemoteAddr = BitConverter.ToUInt32(remoteBytes, 0),
            dwRemotePort = PortToNetworkDword(conn.RemotePort),
        };
        return SetTcpEntry(ref row) == 0;
    }

    public static List<ActiveConnectionInfo> GetAllConnections()
    {
        var list = new List<ActiveConnectionInfo>(256);
        ReadTcpV4(list);
        ReadTcpV6(list);
        ReadUdpV4(list);
        ReadUdpV6(list);
        return list;
    }

    private static unsafe void ReadTcpV4(List<ActiveConnectionInfo> dest)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            var rowPtr = (MIB_TCPROW_OWNER_PID*)(buf + 4);
            for (int i = 0; i < count; i++)
            {
                var r = rowPtr[i];
                dest.Add(new ActiveConnectionInfo(
                    Protocol: 6,
                    IsIPv6: false,
                    LocalAddress: new IPAddress(r.localAddr),
                    LocalPort: NetworkDwordToPort(r.localPort),
                    RemoteAddress: new IPAddress(r.remoteAddr),
                    RemotePort: r.state == (uint)TcpState.Listen ? (ushort)0 : NetworkDwordToPort(r.remotePort),
                    State: (TcpState)r.state,
                    ProcessId: (int)r.owningPid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static unsafe void ReadTcpV6(List<ActiveConnectionInfo> dest)
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buf, ref size, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            var rowPtr = (MIB_TCP6ROW_OWNER_PID*)(buf + 4);
            Span<byte> localSpan = stackalloc byte[16];
            Span<byte> remoteSpan = stackalloc byte[16];
            for (int i = 0; i < count; i++)
            {
                var r = rowPtr[i];
                for (int b = 0; b < 16; b++)
                {
                    localSpan[b] = r.localAddr[b];
                    remoteSpan[b] = r.remoteAddr[b];
                }
                dest.Add(new ActiveConnectionInfo(
                    Protocol: 6,
                    IsIPv6: true,
                    LocalAddress: new IPAddress(localSpan, r.localScopeId),
                    LocalPort: NetworkDwordToPort(r.localPort),
                    RemoteAddress: new IPAddress(remoteSpan, r.remoteScopeId),
                    RemotePort: r.state == (uint)TcpState.Listen ? (ushort)0 : NetworkDwordToPort(r.remotePort),
                    State: (TcpState)r.state,
                    ProcessId: (int)r.owningPid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static unsafe void ReadUdpV4(List<ActiveConnectionInfo> dest)
    {
        int size = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buf, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            var rowPtr = (MIB_UDPROW_OWNER_PID*)(buf + 4);
            for (int i = 0; i < count; i++)
            {
                var r = rowPtr[i];
                dest.Add(new ActiveConnectionInfo(
                    Protocol: 17,
                    IsIPv6: false,
                    LocalAddress: new IPAddress(r.localAddr),
                    LocalPort: NetworkDwordToPort(r.localPort),
                    RemoteAddress: IPAddress.Any,
                    RemotePort: 0,
                    State: TcpState.Established,
                    ProcessId: (int)r.owningPid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static unsafe void ReadUdpV6(List<ActiveConnectionInfo> dest)
    {
        int size = 0;
        GetExtendedUdpTable(IntPtr.Zero, ref size, false, AF_INET6, UDP_TABLE_OWNER_PID, 0);
        if (size <= 0) return;

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedUdpTable(buf, ref size, false, AF_INET6, UDP_TABLE_OWNER_PID, 0) != 0)
                return;

            int count = Marshal.ReadInt32(buf);
            var rowPtr = (MIB_UDP6ROW_OWNER_PID*)(buf + 4);
            Span<byte> localSpan = stackalloc byte[16];
            for (int i = 0; i < count; i++)
            {
                var r = rowPtr[i];
                for (int b = 0; b < 16; b++)
                {
                    localSpan[b] = r.localAddr[b];
                }
                dest.Add(new ActiveConnectionInfo(
                    Protocol: 17,
                    IsIPv6: true,
                    LocalAddress: new IPAddress(localSpan, r.localScopeId),
                    LocalPort: NetworkDwordToPort(r.localPort),
                    RemoteAddress: IPAddress.IPv6Any,
                    RemotePort: 0,
                    State: TcpState.Established,
                    ProcessId: (int)r.owningPid));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
