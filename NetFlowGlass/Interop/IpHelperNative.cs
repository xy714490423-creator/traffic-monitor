using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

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

    private static bool IsLoopbackAddress(IPAddress addr)
        => addr.IsIPv4MappedToIPv6
            ? IPAddress.IsLoopback(addr.MapToIPv4())
            : IPAddress.IsLoopback(addr);

    public bool IsLoopback =>
        IsLoopbackAddress(LocalAddress) ||
        (!RemoteAddress.Equals(IPAddress.Any) &&
         !RemoteAddress.Equals(IPAddress.IPv6Any) &&
         IsLoopbackAddress(RemoteAddress));
}

public static class IpHelperNative
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const int UDP_TABLE_OWNER_PID = 1;

    private const uint NO_ERROR = 0;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;
    private const int TableBufferHeadroom = 8192;
    private const int MaxTableAttempts = 5;
    private const int MinTableBufferSize = 16384;
    private const int MaxTableBufferSize = 64 * 1024 * 1024;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int SystemProcessIdInformation = 88;
    private const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);
    private const int STATUS_BUFFER_TOO_SMALL = unchecked((int)0xC0000023);

    private static int _tcpV4SizeHint = MinTableBufferSize;
    private static int _tcpV6SizeHint = MinTableBufferSize;
    private static int _udpV4SizeHint = MinTableBufferSize;
    private static int _udpV6SizeHint = MinTableBufferSize;

    // Cached NT device prefix -> DOS drive letter mapping (e.g. "\Device\HarddiskVolume3" -> "C:")
    private static readonly object DosDeviceLock = new();
    private static (string DevicePrefix, string DriveLetter)[] _dosDeviceMap = Array.Empty<(string, string)>();
    private static long _dosDeviceLastRefreshTick = long.MinValue;
    private const long DosDeviceMinRefreshIntervalMs = 5_000;

    // Cached virtual/TUN interface indices (15s TTL, immutable HashSet snapshot swap)
    private const int IF_TYPE_PROP_VIRTUAL = 53;
    private static readonly object VirtualIfLock = new();
    private static HashSet<uint> _cachedVirtualIfIndices = new();
    private static long _virtualIfCacheTick = long.MinValue;
    private const long VirtualIfCacheTtlMs = 15_000;

    // Unambiguous virtual/TUN/VPN adapter signatures matched across all non-loopback interface types
    private static readonly string[] VirtualAdapterKeywords =
    {
        "Wintun",
        "WireGuard",
        "TAP-Windows",
        "Clash",
        "Mihomo",
        "Sing-Box",
        "Nekoray",
        "NekoBox",
        "FlClash",
        "V2Ray",
        "OpenVPN",
        "Tailscale",
        "ZeroTier",
    };

    // Short/generic keywords gated on IF_TYPE_PROP_VIRTUAL (53) or Unknown so physical Ethernet/Wi-Fi NICs never false-match
    private static readonly string[] PropVirtualOrUnknownKeywords =
    {
        "TUN",
        "Meta",
        "VPN",
        "Virtual",
        "Tunnel",
        "Proxy",
        "utun",
        "WARP",
        "AnyConnect",
        "SoftEther",
        "TAP",
    };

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

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESS_ID_INFORMATION
    {
        public IntPtr ProcessId;
        public UNICODE_STRING ImageName;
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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        IntPtr hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", SetLastError = true, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern unsafe uint QueryDosDeviceW(
        string lpDeviceName,
        char* lpTargetPath,
        uint ucchMax);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQuerySystemInformation(
        int SystemInformationClass,
        ref SYSTEM_PROCESS_ID_INFORMATION SystemInformation,
        uint SystemInformationLength,
        out uint ReturnLength);

    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    public static extern uint PrivateExtractIconsCount(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        IntPtr phicon,
        IntPtr piconid,
        uint nIcons,
        uint flags);

    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    public static extern uint PrivateExtractIconsW(
        string szFileName,
        int nIconIndex,
        int cxIcon,
        int cyIcon,
        out IntPtr phicon,
        out uint piconid,
        uint nIcons,
        uint flags);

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

    /// <summary>
    /// Zero-allocation (stackalloc fast path) process identity lookup returning Win32 executable path
    /// and 64-bit FILETIME creation timestamp for PID-reuse detection.
    /// </summary>
    public static unsafe bool TryGetProcessIdentity(
        int pid,
        out string? exePath,
        out long creationTimeFt,
        out int win32Error)
    {
        exePath = null;
        creationTimeFt = 0;
        win32Error = 0;

        if (pid <= 4)
            return false;

        IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            if (GetProcessTimes(hProc, out long ct, out _, out _, out _))
            {
                creationTimeFt = ct;
            }

            char* stackBuf = stackalloc char[1024];
            uint size = 1024;
            if (QueryFullProcessImageNameW(hProc, 0, stackBuf, ref size))
            {
                exePath = size > 0 ? new string(stackBuf, 0, (int)size) : null;
                win32Error = 0;
                return !string.IsNullOrEmpty(exePath);
            }

            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_INSUFFICIENT_BUFFER)
            {
                int cap = 2048;
                while (cap <= 32768)
                {
                    int reqLen = Math.Min(cap, 32767);
                    char[] rented = ArrayPool<char>.Shared.Rent(reqLen);
                    try
                    {
                        uint len = (uint)Math.Min(rented.Length, 32767);
                        fixed (char* pBuf = rented)
                        {
                            if (QueryFullProcessImageNameW(hProc, 0, pBuf, ref len))
                            {
                                exePath = len > 0 ? new string(pBuf, 0, (int)len) : null;
                                win32Error = 0;
                                return !string.IsNullOrEmpty(exePath);
                            }
                        }

                        err = Marshal.GetLastWin32Error();
                        if (err != ERROR_INSUFFICIENT_BUFFER || reqLen >= 32767)
                            break;
                    }
                    finally
                    {
                        ArrayPool<char>.Shared.Return(rented);
                    }

                    cap *= 2;
                }
            }

            win32Error = err;
            return false;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    public static string? TryGetProcessExecutablePath(int pid)
    {
        return TryGetProcessIdentity(pid, out string? path, out _, out _) ? path : null;
    }

    /// <summary>
    /// O(1) kernel fallback for Protected Process Light (PPL) and antivirus processes (e.g. avp.exe, HipsDaemon.exe)
    /// using NtQuerySystemInformation(SystemProcessIdInformation = 88) without OpenProcess or OS-wide snapshots.
    /// </summary>
    public static unsafe string? TryGetProcessPathViaNtQuery(int pid)
    {
        if (pid <= 4)
            return null;

        try
        {
            const int stackChars = 512;
            char* stackBuf = stackalloc char[stackChars];

            var info = new SYSTEM_PROCESS_ID_INFORMATION
            {
                ProcessId = (IntPtr)pid,
                ImageName = new UNICODE_STRING
                {
                    Length = 0,
                    MaximumLength = (ushort)(stackChars * sizeof(char)),
                    Buffer = (IntPtr)stackBuf,
                },
            };

            int status = NtQuerySystemInformation(
                SystemProcessIdInformation,
                ref info,
                (uint)sizeof(SYSTEM_PROCESS_ID_INFORMATION),
                out _);

            if (status >= 0)
            {
                int charLen = Math.Min(info.ImageName.Length / sizeof(char), stackChars);
                if (charLen <= 0)
                    return null;
                return ConvertNtDevicePathToDosPath(new string(stackBuf, 0, charLen));
            }

            if (status == STATUS_INFO_LENGTH_MISMATCH || status == STATUS_BUFFER_TOO_SMALL)
            {
                int reqBytes = info.ImageName.MaximumLength;
                if (reqBytes < 2048) reqBytes = 2048;
                if ((reqBytes & 1) != 0) reqBytes++;
                if (reqBytes > 65534) reqBytes = 65534;

                byte[] rented = ArrayPool<byte>.Shared.Rent(reqBytes);
                try
                {
                    int allocBytes = Math.Min(rented.Length & ~1, 65534);
                    fixed (byte* pBuf = rented)
                    {
                        info.ProcessId = (IntPtr)pid;
                        info.ImageName.Length = 0;
                        info.ImageName.MaximumLength = (ushort)allocBytes;
                        info.ImageName.Buffer = (IntPtr)pBuf;

                        status = NtQuerySystemInformation(
                            SystemProcessIdInformation,
                            ref info,
                            (uint)sizeof(SYSTEM_PROCESS_ID_INFORMATION),
                            out _);

                        if (status >= 0 && info.ImageName.Length > 0)
                        {
                            int charLen = Math.Min(info.ImageName.Length / sizeof(char), allocBytes / sizeof(char));
                            if (charLen <= 0)
                                return null;
                            return ConvertNtDevicePathToDosPath(new string((char*)pBuf, 0, charLen));
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
        catch
        {
            // Ignore kernel query failures
        }

        return null;
    }

    private static string ConvertNtDevicePathToDosPath(string ntPath)
    {
        if (string.IsNullOrWhiteSpace(ntPath))
            return ntPath;

        if (ntPath.StartsWith(@"\??\", StringComparison.Ordinal))
            return ntPath[4..];

        if (ntPath.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(winDir))
                return string.Concat(winDir.TrimEnd('\\'), ntPath.AsSpan(@"\SystemRoot".Length));
        }

        if (ntPath.StartsWith(@"\Device\Mup\", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat(@"\\", ntPath.AsSpan(@"\Device\Mup\".Length));
        }

        if (!ntPath.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            return ntPath;

        var map = GetDosDeviceMap(forceRefresh: false);
        if (TryMapNtDevicePrefix(ntPath, map, out string mapped))
            return mapped;

        // Unknown device prefix (e.g. newly mounted USB/VHD): lazily refresh drive map (throttled)
        var refreshed = GetDosDeviceMap(forceRefresh: true);
        if (!ReferenceEquals(refreshed, map) && TryMapNtDevicePrefix(ntPath, refreshed, out mapped))
            return mapped;

        return ntPath;
    }

    private static bool TryMapNtDevicePrefix(
        string ntPath,
        (string DevicePrefix, string DriveLetter)[] map,
        out string dosPath)
    {
        for (int i = 0; i < map.Length; i++)
        {
            string prefix = map[i].DevicePrefix;
            if (ntPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                (ntPath.Length == prefix.Length || ntPath[prefix.Length] == '\\'))
            {
                dosPath = string.Concat(map[i].DriveLetter, ntPath.AsSpan(prefix.Length));
                return true;
            }
        }

        dosPath = ntPath;
        return false;
    }

    private static (string DevicePrefix, string DriveLetter)[] GetDosDeviceMap(bool forceRefresh)
    {
        // Acquire-read timestamp before reading the map array (mirrors release-write order on publish)
        long lastTick = Volatile.Read(ref _dosDeviceLastRefreshTick);
        var current = Volatile.Read(ref _dosDeviceMap);
        long now = Environment.TickCount64;

        if (!forceRefresh && lastTick != long.MinValue && current.Length > 0)
            return current;

        if (forceRefresh && lastTick != long.MinValue && (now - lastTick) < DosDeviceMinRefreshIntervalMs)
            return current;

        lock (DosDeviceLock)
        {
            now = Environment.TickCount64;
            if (!forceRefresh && _dosDeviceLastRefreshTick != long.MinValue && _dosDeviceMap.Length > 0)
                return _dosDeviceMap;
            if (forceRefresh && _dosDeviceLastRefreshTick != long.MinValue && (now - _dosDeviceLastRefreshTick) < DosDeviceMinRefreshIntervalMs)
                return _dosDeviceMap;

            var built = BuildDosDeviceMap();
            Volatile.Write(ref _dosDeviceMap, built);
            Volatile.Write(ref _dosDeviceLastRefreshTick, now);
            return built;
        }
    }

    private static unsafe (string DevicePrefix, string DriveLetter)[] BuildDosDeviceMap()
    {
        var entries = new List<(string DevicePrefix, string DriveLetter)>(16);
        uint driveMask = GetLogicalDrives();
        char* stackBuf = stackalloc char[1024];

        for (int i = 0; i < 26; i++)
        {
            if ((driveMask & (1u << i)) == 0)
                continue;

            string drive = $"{(char)('A' + i)}:";
            string? target = QueryDosDevicePrimaryTarget(drive, stackBuf, 1024);
            if (!string.IsNullOrEmpty(target) && target.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
            {
                entries.Add((target.TrimEnd('\\'), drive));
            }
        }

        // Longest device prefix first to avoid partial prefix ambiguity (e.g. HarddiskVolume10 vs HarddiskVolume1)
        entries.Sort((a, b) => b.DevicePrefix.Length.CompareTo(a.DevicePrefix.Length));
        return entries.ToArray();
    }

    private static unsafe string? QueryDosDevicePrimaryTarget(string drive, char* stackBuf, uint stackCap)
    {
        uint len = QueryDosDeviceW(drive, stackBuf, stackCap);
        if (len > 0)
        {
            return ExtractFirstNullTerminatedString(stackBuf, (int)Math.Min(len, stackCap));
        }

        if (Marshal.GetLastWin32Error() == ERROR_INSUFFICIENT_BUFFER)
        {
            char[] rented = ArrayPool<char>.Shared.Rent(4096);
            try
            {
                fixed (char* pBuf = rented)
                {
                    len = QueryDosDeviceW(drive, pBuf, (uint)rented.Length);
                    if (len > 0)
                    {
                        return ExtractFirstNullTerminatedString(pBuf, (int)Math.Min(len, (uint)rented.Length));
                    }
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }

        return null;
    }

    private static unsafe string? ExtractFirstNullTerminatedString(char* buf, int maxLen)
    {
        int end = 0;
        while (end < maxLen && buf[end] != '\0')
            end++;
        return end > 0 ? new string(buf, 0, end) : null;
    }

    /// <summary>
    /// Returns IPv4/IPv6 interface indices of virtual TUN/VPN adapters (Wintun, Clash/Mihomo, WireGuard, TAP, etc.),
    /// cached for 15 seconds and safe for lock-free concurrent reads from packet threads.
    /// </summary>
    public static HashSet<uint> GetVirtualInterfaceIndices(bool forceRefresh = false)
    {
        long now = Environment.TickCount64;
        if (!forceRefresh)
        {
            long lastTick = Volatile.Read(ref _virtualIfCacheTick);
            if (lastTick != long.MinValue && (now - lastTick) < VirtualIfCacheTtlMs)
            {
                return Volatile.Read(ref _cachedVirtualIfIndices);
            }
        }

        lock (VirtualIfLock)
        {
            now = Environment.TickCount64;
            if (!forceRefresh && _virtualIfCacheTick != long.MinValue && (now - _virtualIfCacheTick) < VirtualIfCacheTtlMs)
            {
                return _cachedVirtualIfIndices;
            }

            var fresh = EnumerateVirtualInterfaceIndices();
            Volatile.Write(ref _cachedVirtualIfIndices, fresh);
            Volatile.Write(ref _virtualIfCacheTick, now);
            return fresh;
        }
    }

    private static HashSet<uint> EnumerateVirtualInterfaceIndices()
    {
        var indices = new HashSet<uint>();
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();
            foreach (var ni in interfaces)
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                if (!IsVirtualTunAdapter(ni))
                    continue;

                try
                {
                    var ipProps = ni.GetIPProperties();
                    if (ni.Supports(NetworkInterfaceComponent.IPv4))
                    {
                        try
                        {
                            var v4 = ipProps.GetIPv4Properties();
                            if (v4 != null && v4.Index > 0)
                                indices.Add((uint)v4.Index);
                        }
                        catch
                        {
                            // Interface may not have IPv4 properties initialized
                        }
                    }

                    if (ni.Supports(NetworkInterfaceComponent.IPv6))
                    {
                        try
                        {
                            var v6 = ipProps.GetIPv6Properties();
                            if (v6 != null && v6.Index > 0)
                                indices.Add((uint)v6.Index);
                        }
                        catch
                        {
                            // Interface may not have IPv6 properties initialized
                        }
                    }
                }
                catch
                {
                    // Skip transient adapter state changes
                }
            }
        }
        catch
        {
            // Ignore NetworkInterface enumeration failures
        }

        return indices;
    }

    private static bool IsVirtualTunAdapter(NetworkInterface ni)
    {
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            return true;

        string name = ni.Name ?? "";
        string desc = ni.Description ?? "";

        for (int i = 0; i < VirtualAdapterKeywords.Length; i++)
        {
            string kw = VirtualAdapterKeywords[i];
            if (name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                desc.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Wintun / Clash / custom TUN drivers commonly report IF_TYPE_PROP_VIRTUAL (53) or Unknown (1)
        if ((int)ni.NetworkInterfaceType == IF_TYPE_PROP_VIRTUAL ||
            ni.NetworkInterfaceType == NetworkInterfaceType.Unknown)
        {
            for (int i = 0; i < PropVirtualOrUnknownKeywords.Length; i++)
            {
                string kw = PropVirtualOrUnknownKeywords[i];
                if (desc.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                    name.Contains(kw, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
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
        int targetSize = Math.Clamp(Volatile.Read(ref _tcpV4SizeHint), MinTableBufferSize, MaxTableBufferSize);
        for (int attempt = 0; attempt < MaxTableAttempts; attempt++)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(targetSize);
            try
            {
                int bufLen = rented.Length;
                uint res;
                fixed (byte* pBuf = rented)
                {
                    res = GetExtendedTcpTable((IntPtr)pBuf, ref bufLen, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                    if (res == NO_ERROR)
                    {
                        if (rented.Length < 4) return;
                        int count = *(int*)pBuf;
                        int maxRows = (rented.Length - 4) / sizeof(MIB_TCPROW_OWNER_PID);
                        if (count <= 0) return;
                        if (count > maxRows) count = maxRows;

                        int usedSize = Math.Clamp(4 + count * sizeof(MIB_TCPROW_OWNER_PID) + TableBufferHeadroom, MinTableBufferSize, MaxTableBufferSize);
                        Volatile.Write(ref _tcpV4SizeHint, usedSize);

                        var rowPtr = (MIB_TCPROW_OWNER_PID*)(pBuf + 4);
                        for (int i = 0; i < count; i++)
                        {
                            MIB_TCPROW_OWNER_PID* r = rowPtr + i;
                            bool isListen = r->state == (uint)TcpState.Listen;
                            dest.Add(new ActiveConnectionInfo(
                                Protocol: 6,
                                IsIPv6: false,
                                LocalAddress: new IPAddress(r->localAddr),
                                LocalPort: NetworkDwordToPort(r->localPort),
                                RemoteAddress: isListen ? IPAddress.Any : new IPAddress(r->remoteAddr),
                                RemotePort: isListen ? (ushort)0 : NetworkDwordToPort(r->remotePort),
                                State: (TcpState)r->state,
                                ProcessId: (int)r->owningPid));
                        }
                        return;
                    }
                }

                if (res == ERROR_INSUFFICIENT_BUFFER)
                {
                    long nextSize = (long)Math.Max(bufLen, rented.Length) + TableBufferHeadroom;
                    if (nextSize > MaxTableBufferSize)
                        return;
                    targetSize = (int)nextSize;
                    Volatile.Write(ref _tcpV4SizeHint, targetSize);
                    continue;
                }

                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static unsafe void ReadTcpV6(List<ActiveConnectionInfo> dest)
    {
        int targetSize = Math.Clamp(Volatile.Read(ref _tcpV6SizeHint), MinTableBufferSize, MaxTableBufferSize);
        for (int attempt = 0; attempt < MaxTableAttempts; attempt++)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(targetSize);
            try
            {
                int bufLen = rented.Length;
                uint res;
                fixed (byte* pBuf = rented)
                {
                    res = GetExtendedTcpTable((IntPtr)pBuf, ref bufLen, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
                    if (res == NO_ERROR)
                    {
                        if (rented.Length < 4) return;
                        int count = *(int*)pBuf;
                        int maxRows = (rented.Length - 4) / sizeof(MIB_TCP6ROW_OWNER_PID);
                        if (count <= 0) return;
                        if (count > maxRows) count = maxRows;

                        int usedSize = Math.Clamp(4 + count * sizeof(MIB_TCP6ROW_OWNER_PID) + TableBufferHeadroom, MinTableBufferSize, MaxTableBufferSize);
                        Volatile.Write(ref _tcpV6SizeHint, usedSize);

                        var rowPtr = (MIB_TCP6ROW_OWNER_PID*)(pBuf + 4);
                        for (int i = 0; i < count; i++)
                        {
                            MIB_TCP6ROW_OWNER_PID* r = rowPtr + i;
                            bool isListen = r->state == (uint)TcpState.Listen;
                            dest.Add(new ActiveConnectionInfo(
                                Protocol: 6,
                                IsIPv6: true,
                                LocalAddress: new IPAddress(new ReadOnlySpan<byte>(r->localAddr, 16), r->localScopeId),
                                LocalPort: NetworkDwordToPort(r->localPort),
                                RemoteAddress: isListen
                                    ? IPAddress.IPv6Any
                                    : new IPAddress(new ReadOnlySpan<byte>(r->remoteAddr, 16), r->remoteScopeId),
                                RemotePort: isListen ? (ushort)0 : NetworkDwordToPort(r->remotePort),
                                State: (TcpState)r->state,
                                ProcessId: (int)r->owningPid));
                        }
                        return;
                    }
                }

                if (res == ERROR_INSUFFICIENT_BUFFER)
                {
                    long nextSize = (long)Math.Max(bufLen, rented.Length) + TableBufferHeadroom;
                    if (nextSize > MaxTableBufferSize)
                        return;
                    targetSize = (int)nextSize;
                    Volatile.Write(ref _tcpV6SizeHint, targetSize);
                    continue;
                }

                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static unsafe void ReadUdpV4(List<ActiveConnectionInfo> dest)
    {
        int targetSize = Math.Clamp(Volatile.Read(ref _udpV4SizeHint), MinTableBufferSize, MaxTableBufferSize);
        for (int attempt = 0; attempt < MaxTableAttempts; attempt++)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(targetSize);
            try
            {
                int bufLen = rented.Length;
                uint res;
                fixed (byte* pBuf = rented)
                {
                    res = GetExtendedUdpTable((IntPtr)pBuf, ref bufLen, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
                    if (res == NO_ERROR)
                    {
                        if (rented.Length < 4) return;
                        int count = *(int*)pBuf;
                        int maxRows = (rented.Length - 4) / sizeof(MIB_UDPROW_OWNER_PID);
                        if (count <= 0) return;
                        if (count > maxRows) count = maxRows;

                        int usedSize = Math.Clamp(4 + count * sizeof(MIB_UDPROW_OWNER_PID) + TableBufferHeadroom, MinTableBufferSize, MaxTableBufferSize);
                        Volatile.Write(ref _udpV4SizeHint, usedSize);

                        var rowPtr = (MIB_UDPROW_OWNER_PID*)(pBuf + 4);
                        for (int i = 0; i < count; i++)
                        {
                            MIB_UDPROW_OWNER_PID* r = rowPtr + i;
                            dest.Add(new ActiveConnectionInfo(
                                Protocol: 17,
                                IsIPv6: false,
                                LocalAddress: new IPAddress(r->localAddr),
                                LocalPort: NetworkDwordToPort(r->localPort),
                                RemoteAddress: IPAddress.Any,
                                RemotePort: 0,
                                State: TcpState.Established,
                                ProcessId: (int)r->owningPid));
                        }
                        return;
                    }
                }

                if (res == ERROR_INSUFFICIENT_BUFFER)
                {
                    long nextSize = (long)Math.Max(bufLen, rented.Length) + TableBufferHeadroom;
                    if (nextSize > MaxTableBufferSize)
                        return;
                    targetSize = (int)nextSize;
                    Volatile.Write(ref _udpV4SizeHint, targetSize);
                    continue;
                }

                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static unsafe void ReadUdpV6(List<ActiveConnectionInfo> dest)
    {
        int targetSize = Math.Clamp(Volatile.Read(ref _udpV6SizeHint), MinTableBufferSize, MaxTableBufferSize);
        for (int attempt = 0; attempt < MaxTableAttempts; attempt++)
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(targetSize);
            try
            {
                int bufLen = rented.Length;
                uint res;
                fixed (byte* pBuf = rented)
                {
                    res = GetExtendedUdpTable((IntPtr)pBuf, ref bufLen, false, AF_INET6, UDP_TABLE_OWNER_PID, 0);
                    if (res == NO_ERROR)
                    {
                        if (rented.Length < 4) return;
                        int count = *(int*)pBuf;
                        int maxRows = (rented.Length - 4) / sizeof(MIB_UDP6ROW_OWNER_PID);
                        if (count <= 0) return;
                        if (count > maxRows) count = maxRows;

                        int usedSize = Math.Clamp(4 + count * sizeof(MIB_UDP6ROW_OWNER_PID) + TableBufferHeadroom, MinTableBufferSize, MaxTableBufferSize);
                        Volatile.Write(ref _udpV6SizeHint, usedSize);

                        var rowPtr = (MIB_UDP6ROW_OWNER_PID*)(pBuf + 4);
                        for (int i = 0; i < count; i++)
                        {
                            MIB_UDP6ROW_OWNER_PID* r = rowPtr + i;
                            dest.Add(new ActiveConnectionInfo(
                                Protocol: 17,
                                IsIPv6: true,
                                LocalAddress: new IPAddress(new ReadOnlySpan<byte>(r->localAddr, 16), r->localScopeId),
                                LocalPort: NetworkDwordToPort(r->localPort),
                                RemoteAddress: IPAddress.IPv6Any,
                                RemotePort: 0,
                                State: TcpState.Established,
                                ProcessId: (int)r->owningPid));
                        }
                        return;
                    }
                }

                if (res == ERROR_INSUFFICIENT_BUFFER)
                {
                    long nextSize = (long)Math.Max(bufLen, rented.Length) + TableBufferHeadroom;
                    if (nextSize > MaxTableBufferSize)
                        return;
                    targetSize = (int)nextSize;
                    Volatile.Write(ref _udpV6SizeHint, targetSize);
                    continue;
                }

                return;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
