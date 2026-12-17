using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;

namespace NetFlowGlass.Services;

public sealed record RealtimeAppSnapshot(
    ProcessMetadata Metadata,
    long DownloadSpeedBytesPerSec,
    long UploadSpeedBytesPerSec,
    int ConnectionCount,
    SpeedLimitRule? ActiveRule,
    IReadOnlyList<ActiveConnectionInfo> Connections);

public sealed record RealtimeTickEventArgs(
    long TotalDownloadSpeed,
    long TotalUploadSpeed,
    long TodayTotalDownloadBytes,
    long TodayTotalUploadBytes,
    bool IsElevated,
    bool IsKernelMonitorActive,
    bool IsShaperActive,
    string EngineStatusText,
    IReadOnlyList<RealtimeAppSnapshot> Apps,
    IReadOnlyList<ActiveConnectionInfo> AllConnections);

public sealed class TrafficEngine : IDisposable
{
    private readonly ConfigAndHistoryStore _store;
    private readonly ProcessMetadataCache _metaCache;

    // Flow -> PID lookup tables (host-order ports)
    private readonly ConcurrentDictionary<(byte Proto, ushort LocalPort, ushort RemotePort), (int Pid, long SeenTick)> _exactFlows = new();
    private readonly ConcurrentDictionary<(byte Proto, ushort LocalPort), (int Pid, long SeenTick)> _localPorts = new();

    // Real-time byte accumulators since last 1s tick, keyed by AppKey
    private sealed class AppByteCounter
    {
        public required ProcessMetadata Meta;
        public long DownBytes;
        public long UpBytes;
        public long LastActiveTick;
    }

    private readonly ConcurrentDictionary<string, AppByteCounter> _counters = new(StringComparer.OrdinalIgnoreCase);

    // Compiled rule cache + token buckets
    private sealed class RuntimeRuleShaper
    {
        public required SpeedLimitRule Rule;
        public TokenBucketShaper? DownloadShaper;
        public TokenBucketShaper? UploadShaper;
    }

    private volatile RuntimeRuleShaper[] _activeShapers = Array.Empty<RuntimeRuleShaper>();

    private readonly object _engineLifecycleLock = new();
    private MonitorSession? _monitorSession;
    private ShaperSession? _shaperSession;
    private Timer? _tickTimer;
    private long _lastTickStopwatch;
    private int _flushTickCounter;
    private bool _disposed;
    private string _lastDriverError = "";

    public event Action<RealtimeTickEventArgs>? TickUpdated;

    public bool IsElevated { get; }

    public TrafficEngine(ConfigAndHistoryStore store, ProcessMetadataCache metaCache)
    {
        _store = store;
        _metaCache = metaCache;
        IsElevated = CheckIsAdministrator();

        _store.RulesChanged += OnRulesOrSettingsChanged;
        _store.SettingsChanged += OnRulesOrSettingsChanged;
    }

    public static bool CheckIsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public void Start()
    {
        SyncConnectionsSnapshot();
        RebuildRuntimeRulesAndSessions();

        _lastTickStopwatch = Stopwatch.GetTimestamp();
        _tickTimer = new Timer(_ => OnOneSecondTick(), null, 800, 1000);
    }

    private void OnRulesOrSettingsChanged()
    {
        if (_disposed) return;
        Task.Run(RebuildRuntimeRulesAndSessions);
    }

    private void RebuildRuntimeRulesAndSessions()
    {
        lock (_engineLifecycleLock)
        {
            if (_disposed) return;

            var settings = _store.GetSettings();
            var rules = _store.GetRulesSnapshot().Where(r => r.Enabled).ToList();

            var oldMap = _activeShapers.ToDictionary(s => s.Rule.Id, StringComparer.OrdinalIgnoreCase);
            long nowTicks = Stopwatch.GetTimestamp();
            var built = new List<RuntimeRuleShaper>(rules.Count);

            bool anyDownOrBlock = false;
            bool anyUp = false;

            foreach (var r in rules)
            {
                if (r.IsBlocked)
                {
                    anyDownOrBlock = true;
                    anyUp = true;
                }
                if (r.DownloadLimitBytesPerSec > 0) anyDownOrBlock = true;
                if (r.UploadLimitBytesPerSec > 0) anyUp = true;

                TokenBucketShaper? downShaper = null;
                TokenBucketShaper? upShaper = null;

                if (oldMap.TryGetValue(r.Id, out var prev))
                {
                    if (r.DownloadLimitBytesPerSec > 0)
                    {
                        downShaper = prev.DownloadShaper ?? new TokenBucketShaper(r.DownloadLimitBytesPerSec);
                        downShaper.UpdateLimit(r.DownloadLimitBytesPerSec, nowTicks);
                    }
                    if (r.UploadLimitBytesPerSec > 0)
                    {
                        upShaper = prev.UploadShaper ?? new TokenBucketShaper(r.UploadLimitBytesPerSec);
                        upShaper.UpdateLimit(r.UploadLimitBytesPerSec, nowTicks);
                    }
                }
                else
                {
                    if (r.DownloadLimitBytesPerSec > 0)
                        downShaper = new TokenBucketShaper(r.DownloadLimitBytesPerSec);
                    if (r.UploadLimitBytesPerSec > 0)
                        upShaper = new TokenBucketShaper(r.UploadLimitBytesPerSec);
                }

                built.Add(new RuntimeRuleShaper
                {
                    Rule = r,
                    DownloadShaper = downShaper,
                    UploadShaper = upShaper,
                });
            }

            _activeShapers = built.ToArray();

            if (!IsElevated || !settings.EngineEnabled)
            {
                _shaperSession?.Dispose();
                _shaperSession = null;
                _monitorSession?.Dispose();
                _monitorSession = null;
                return;
            }

            // Ensure passive FLOW + NETWORK sniff monitor session is open
            if (_monitorSession == null || !_monitorSession.IsRunning)
            {
                _monitorSession?.Dispose();
                _monitorSession = MonitorSession.TryStart(this, out _lastDriverError);
            }

            // Manage active shaper session (only open when active rules exist!)
            if (built.Count == 0 || (!anyDownOrBlock && !anyUp))
            {
                _shaperSession?.Dispose();
                _shaperSession = null;
            }
            else
            {
                string requiredFilter = (anyDownOrBlock && anyUp)
                    ? "!loopback and !impostor and (tcp or udp)"
                    : anyUp
                        ? "outbound and !loopback and !impostor and (tcp or udp)"
                        : "inbound and !loopback and !impostor and (tcp or udp)";

                if (_shaperSession == null || !_shaperSession.IsRunning || _shaperSession.Filter != requiredFilter)
                {
                    _shaperSession?.Dispose();
                    _shaperSession = ShaperSession.TryStart(this, requiredFilter, out string shaperErr);
                    if (!string.IsNullOrEmpty(shaperErr))
                        _lastDriverError = shaperErr;
                }
            }
        }
    }

    private List<ActiveConnectionInfo> SyncConnectionsSnapshot()
    {
        List<ActiveConnectionInfo> conns;
        try
        {
            conns = IpHelperNative.GetAllConnections();
        }
        catch
        {
            conns = new List<ActiveConnectionInfo>();
        }

        long nowTick = Environment.TickCount64;
        foreach (var c in conns)
        {
            if (c.ProcessId <= 0) continue;
            _localPorts[(c.Protocol, c.LocalPort)] = (c.ProcessId, nowTick);
            if (c.RemotePort > 0)
            {
                _exactFlows[(c.Protocol, c.LocalPort, c.RemotePort)] = (c.ProcessId, nowTick);
            }
        }

        // Prune stale flow mappings older than 90 seconds
        if (_exactFlows.Count > 4096)
        {
            foreach (var kv in _exactFlows)
            {
                if (nowTick - kv.Value.SeenTick > 90_000)
                    _exactFlows.TryRemove(kv.Key, out _);
            }
        }
        if (_localPorts.Count > 4096)
        {
            foreach (var kv in _localPorts)
            {
                if (nowTick - kv.Value.SeenTick > 90_000)
                    _localPorts.TryRemove(kv.Key, out _);
            }
        }

        return conns;
    }

    private int LookupPid(byte proto, ushort localPort, ushort remotePort)
    {
        if (remotePort > 0 && _exactFlows.TryGetValue((proto, localPort, remotePort), out var exact))
            return exact.Pid;
        if (_localPorts.TryGetValue((proto, localPort), out var local))
            return local.Pid;
        return 0;
    }

    private void OnFlowEvent(WinDivertEvent ev, byte proto, ushort localPort, ushort remotePort, int pid)
    {
        if (pid <= 0 || localPort == 0) return;
        long nowTick = Environment.TickCount64;
        if (ev == WinDivertEvent.FlowEstablished)
        {
            _localPorts[(proto, localPort)] = (pid, nowTick);
            if (remotePort > 0)
                _exactFlows[(proto, localPort, remotePort)] = (pid, nowTick);
        }
    }

    private void OnSniffedPacket(ReadOnlySpan<byte> packet, bool isOutbound)
    {
        if (!PacketParser.TryParsePorts(packet, isOutbound, out byte proto, out ushort localPort, out ushort remotePort))
            return;

        int pid = LookupPid(proto, localPort, remotePort);
        if (pid <= 0) return;

        var meta = _metaCache.ResolvePid(pid);
        long nowTick = Environment.TickCount64;
        int len = packet.Length;

        var counter = _counters.GetOrAdd(meta.AppKey, _ => new AppByteCounter
        {
            Meta = meta,
            LastActiveTick = nowTick,
        });

        counter.Meta = meta;
        counter.LastActiveTick = nowTick;

        if (isOutbound)
            Interlocked.Add(ref counter.UpBytes, len);
        else
            Interlocked.Add(ref counter.DownBytes, len);
    }

    private ShaperDecision EvaluateShaperForPacket(ReadOnlySpan<byte> packet, bool isOutbound)
    {
        var shapers = _activeShapers;
        if (shapers.Length == 0)
            return new ShaperDecision(ShaperAction.SendNow, 0);

        if (!PacketParser.TryParsePorts(packet, isOutbound, out byte proto, out ushort localPort, out ushort remotePort))
            return new ShaperDecision(ShaperAction.SendNow, 0);

        int pid = LookupPid(proto, localPort, remotePort);
        if (pid <= 4)
            return new ShaperDecision(ShaperAction.SendNow, 0);

        var meta = _metaCache.ResolvePid(pid);

        RuntimeRuleShaper? matched = null;
        for (int i = 0; i < shapers.Length; i++)
        {
            var s = shapers[i];
            if (!s.Rule.MatchByFileName && s.Rule.Matches(meta.ExeName, meta.ExePath))
            {
                matched = s;
                break;
            }
        }
        if (matched == null)
        {
            for (int i = 0; i < shapers.Length; i++)
            {
                var s = shapers[i];
                if (s.Rule.MatchByFileName && s.Rule.Matches(meta.ExeName, meta.ExePath))
                {
                    matched = s;
                    break;
                }
            }
        }

        if (matched == null)
            return new ShaperDecision(ShaperAction.SendNow, 0);

        if (matched.Rule.IsBlocked)
            return new ShaperDecision(ShaperAction.Drop, 0);

        var bucket = isOutbound ? matched.UploadShaper : matched.DownloadShaper;
        if (bucket == null)
            return new ShaperDecision(ShaperAction.SendNow, 0);

        return bucket.EvaluatePacket(packet.Length, Stopwatch.GetTimestamp());
    }

    private void OnOneSecondTick()
    {
        if (_disposed) return;

        long nowSw = Stopwatch.GetTimestamp();
        double elapsedSec = Math.Max(0.2, (double)(nowSw - _lastTickStopwatch) / Stopwatch.Frequency);
        _lastTickStopwatch = nowSw;

        var allConns = SyncConnectionsSnapshot();
        long nowTick = Environment.TickCount64;

        // Group active non-loopback (or all) connections by AppKey
        var connsByApp = new Dictionary<string, List<ActiveConnectionInfo>>(StringComparer.OrdinalIgnoreCase);
        var metaByApp = new Dictionary<string, ProcessMetadata>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in allConns)
        {
            if (c.ProcessId < 0) continue;
            // Include PID 0 (Idle) and PID 4 (System) just like Huorong so active/closing sockets are visible
            var meta = _metaCache.ResolvePid(c.ProcessId);
            metaByApp[meta.AppKey] = meta;
            if (!connsByApp.TryGetValue(meta.AppKey, out var list))
            {
                list = new List<ActiveConnectionInfo>(8);
                connsByApp[meta.AppKey] = list;
            }
            list.Add(c);
        }

        long totalDownSpeed = 0;
        long totalUpSpeed = 0;
        var snapshots = new List<RealtimeAppSnapshot>(Math.Max(16, metaByApp.Count));
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var kv in _counters)
        {
            string key = kv.Key;
            var cnt = kv.Value;
            long downDelta = Interlocked.Exchange(ref cnt.DownBytes, 0);
            long upDelta = Interlocked.Exchange(ref cnt.UpBytes, 0);

            if (downDelta > 0 || upDelta > 0)
            {
                _store.RecordTraffic(cnt.Meta.AppKey, cnt.Meta.ExeName, cnt.Meta.DisplayName, cnt.Meta.ExePath, downDelta, upDelta);
            }

            bool hasConns = connsByApp.TryGetValue(key, out var appConns) && appConns.Count > 0;
            if (!hasConns && downDelta == 0 && upDelta == 0 && (nowTick - cnt.LastActiveTick > 15_000))
            {
                _counters.TryRemove(key, out _);
                continue;
            }

            long downSpeed = (long)Math.Round(downDelta / elapsedSec);
            long upSpeed = (long)Math.Round(upDelta / elapsedSec);
            totalDownSpeed += downSpeed;
            totalUpSpeed += upSpeed;

            var rule = _store.FindMatchingRule(cnt.Meta.ExeName, cnt.Meta.ExePath);
            var connList = appConns ?? new List<ActiveConnectionInfo>();
            // Match Huorong: hide pure Idle/0-connection background entries that have 0 traffic
            if (connList.Count > 0 || downSpeed > 0 || upSpeed > 0)
            {
                snapshots.Add(new RealtimeAppSnapshot(
                    cnt.Meta,
                    downSpeed,
                    upSpeed,
                    connList.Count,
                    rule,
                    connList));
            }
            seenKeys.Add(key);
        }

        foreach (var (key, appConns) in connsByApp)
        {
            if (seenKeys.Contains(key)) continue;
            var meta = metaByApp[key];
            var rule = _store.FindMatchingRule(meta.ExeName, meta.ExePath);
            snapshots.Add(new RealtimeAppSnapshot(
                meta,
                0,
                0,
                appConns.Count,
                rule,
                appConns));
        }

        _flushTickCounter++;
        if (_flushTickCounter >= 12)
        {
            _flushTickCounter = 0;
            _store.FlushHistoryIfDirty();
        }

        var settings = _store.GetSettings();
        bool monActive = _monitorSession?.IsRunning == true;
        bool shaperActive = _shaperSession?.IsRunning == true;
        int ruleCount = _activeShapers.Length;

        string statusText;
        if (!IsElevated)
        {
            statusText = "当前为普通权限（仅连接查看）· 点击右侧提权开启测速与限速";
        }
        else if (!settings.EngineEnabled)
        {
            statusText = "内核限速引擎已手动暂停（游戏免打扰模式）";
        }
        else if (!monActive)
        {
            statusText = string.IsNullOrEmpty(_lastDriverError)
                ? "正在初始化内核引擎..."
                : $"驱动加载失败: {_lastDriverError}";
        }
        else if (ruleCount > 0 && shaperActive)
        {
            statusText = $"内核监控与限速运行中（{ruleCount} 条规则生效）";
        }
        else
        {
            statusText = "内核实时监控运行中（当前无限速规则）";
        }

        var (todayDown, todayUp) = _store.QueryTodayTotals();

        TickUpdated?.Invoke(new RealtimeTickEventArgs(
            totalDownSpeed,
            totalUpSpeed,
            todayDown,
            todayUp,
            IsElevated,
            monActive,
            shaperActive,
            statusText,
            snapshots,
            allConns));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _store.RulesChanged -= OnRulesOrSettingsChanged;
        _store.SettingsChanged -= OnRulesOrSettingsChanged;

        _tickTimer?.Dispose();
        lock (_engineLifecycleLock)
        {
            _shaperSession?.Dispose();
            _shaperSession = null;
            _monitorSession?.Dispose();
            _monitorSession = null;
        }
        _store.FlushHistoryIfDirty();
    }

    // =========================================================================
    // Passive FLOW + NETWORK Sniff Session (Zero Packet Delay)
    // =========================================================================
    private sealed class MonitorSession : IDisposable
    {
        private readonly TrafficEngine _owner;
        private readonly IntPtr _flowHandle;
        private readonly IntPtr _sniffHandle;
        private volatile bool _closed;

        public bool IsRunning => !_closed;

        private MonitorSession(TrafficEngine owner, IntPtr flowHandle, IntPtr sniffHandle)
        {
            _owner = owner;
            _flowHandle = flowHandle;
            _sniffHandle = sniffHandle;

            var flowThread = new Thread(FlowLoop) { IsBackground = true, Name = "WinDivert-Flow", Priority = ThreadPriority.AboveNormal };
            var sniffThread = new Thread(SniffLoop) { IsBackground = true, Name = "WinDivert-Sniff", Priority = ThreadPriority.AboveNormal };
            flowThread.Start();
            sniffThread.Start();
        }

        public static MonitorSession? TryStart(TrafficEngine owner, out string error)
        {
            error = "";
            ulong sniffFlags = WinDivertNative.WINDIVERT_FLAG_SNIFF | WinDivertNative.WINDIVERT_FLAG_RECV_ONLY;

            IntPtr flowHandle = WinDivertNative.WinDivertOpen("true", WinDivertLayer.Flow, 0, sniffFlags);
            if (flowHandle == IntPtr.Zero || flowHandle == WinDivertNative.INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                error = $"WinDivert Flow 错误码 {err}";
                return null;
            }

            IntPtr sniffHandle = WinDivertNative.WinDivertOpen("!loopback and (tcp or udp)", WinDivertLayer.Network, -100, sniffFlags);
            if (sniffHandle == IntPtr.Zero || sniffHandle == WinDivertNative.INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                WinDivertNative.WinDivertClose(flowHandle);
                error = $"WinDivert Network 错误码 {err}";
                return null;
            }

            WinDivertNative.WinDivertSetParam(sniffHandle, WinDivertParam.QueueLength, 8192);
            WinDivertNative.WinDivertSetParam(sniffHandle, WinDivertParam.QueueSize, 8 * 1024 * 1024);

            return new MonitorSession(owner, flowHandle, sniffHandle);
        }

        private unsafe void FlowLoop()
        {
            while (!_closed)
            {
                if (!WinDivertNative.WinDivertRecv(_flowHandle, null, 0, out _, out var addr))
                {
                    if (_closed) break;
                    int err = Marshal.GetLastWin32Error();
                    if (err == 995 || err == 6 || err == 232) break; // Aborted / Invalid handle / No data (shutdown)
                    continue;
                }

                _owner.OnFlowEvent(
                    addr.Event,
                    addr.Flow.Protocol,
                    addr.Flow.LocalPort,
                    addr.Flow.RemotePort,
                    (int)addr.Flow.ProcessId);
            }
        }

        private unsafe void SniffLoop()
        {
            byte[] buffer = new byte[65536];
            fixed (byte* pBuf = buffer)
            {
                while (!_closed)
                {
                    if (!WinDivertNative.WinDivertRecv(_sniffHandle, pBuf, (uint)buffer.Length, out uint recvLen, out var addr))
                    {
                        if (_closed) break;
                        int err = Marshal.GetLastWin32Error();
                        if (err == 995 || err == 6 || err == 232) break;
                        continue;
                    }

                    if (recvLen > 0)
                    {
                        _owner.OnSniffedPacket(new ReadOnlySpan<byte>(buffer, 0, (int)recvLen), addr.Outbound);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            WinDivertNative.WinDivertShutdown(_flowHandle, WinDivertShutdown.Both);
            WinDivertNative.WinDivertShutdown(_sniffHandle, WinDivertShutdown.Both);
            WinDivertNative.WinDivertClose(_flowHandle);
            WinDivertNative.WinDivertClose(_sniffHandle);
        }
    }

    // =========================================================================
    // Active Packet Shaper / Blocker Session (Non-blocking Pacer + Tail-Drop)
    // =========================================================================
    private sealed class ShaperSession : IDisposable
    {
        private sealed class DelayedPacket
        {
            public required byte[] Data;
            public required int Length;
            public required WinDivertAddress Addr;
        }

        private readonly TrafficEngine _owner;
        private readonly IntPtr _handle;
        private readonly object _sendGate = new();
        private readonly object _queueGate = new();
        private readonly PriorityQueue<DelayedPacket, long> _delayQueue = new();
        private readonly AutoResetEvent _pacerWake = new(false);
        private readonly Thread _recvThread;
        private readonly Thread _pacerThread;
        private volatile bool _closed;

        public string Filter { get; }
        public bool IsRunning => !_closed;

        private ShaperSession(TrafficEngine owner, IntPtr handle, string filter)
        {
            _owner = owner;
            _handle = handle;
            Filter = filter;

            _recvThread = new Thread(RecvLoop) { IsBackground = true, Name = "WinDivert-ShaperRecv", Priority = ThreadPriority.Highest };
            _pacerThread = new Thread(PacerLoop) { IsBackground = true, Name = "WinDivert-ShaperPacer", Priority = ThreadPriority.AboveNormal };
            _recvThread.Start();
            _pacerThread.Start();
        }

        public static ShaperSession? TryStart(TrafficEngine owner, string filter, out string error)
        {
            error = "";
            IntPtr handle = WinDivertNative.WinDivertOpen(filter, WinDivertLayer.Network, 100, 0);
            if (handle == IntPtr.Zero || handle == WinDivertNative.INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                error = $"WinDivert Shaper 错误码 {err}";
                return null;
            }

            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueLength, 8192);
            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueSize, 16 * 1024 * 1024);
            WinDivertNative.WinDivertSetParam(handle, WinDivertParam.QueueTime, 2000);

            return new ShaperSession(owner, handle, filter);
        }

        private unsafe void SafeSend(byte* pData, uint len, in WinDivertAddress addr)
        {
            lock (_sendGate)
            {
                if (_closed) return;
                WinDivertNative.WinDivertSend(_handle, pData, len, out _, in addr);
            }
        }

        private unsafe void RecvLoop()
        {
            byte[] buffer = new byte[65536];
            fixed (byte* pBuf = buffer)
            {
                while (!_closed)
                {
                    if (!WinDivertNative.WinDivertRecv(_handle, pBuf, (uint)buffer.Length, out uint recvLen, out var addr))
                    {
                        if (_closed) break;
                        int err = Marshal.GetLastWin32Error();
                        if (err == 995 || err == 6 || err == 232) break;
                        continue;
                    }

                    if (recvLen == 0) continue;

                    var decision = _owner.EvaluateShaperForPacket(new ReadOnlySpan<byte>(buffer, 0, (int)recvLen), addr.Outbound);
                    if (decision.Action == ShaperAction.SendNow)
                    {
                        SafeSend(pBuf, recvLen, in addr);
                    }
                    else if (decision.Action == ShaperAction.Delay)
                    {
                        byte[] copy = new byte[recvLen];
                        Buffer.BlockCopy(buffer, 0, copy, 0, (int)recvLen);
                        bool shouldWake = false;
                        lock (_queueGate)
                        {
                            if (_delayQueue.Count < 4096)
                            {
                                shouldWake = _delayQueue.Count == 0 ||
                                             (_delayQueue.TryPeek(out _, out long topTicks) && decision.ReleaseTimestampTicks < topTicks);
                                _delayQueue.Enqueue(new DelayedPacket
                                {
                                    Data = copy,
                                    Length = (int)recvLen,
                                    Addr = addr,
                                }, decision.ReleaseTimestampTicks);
                            }
                        }
                        if (shouldWake)
                            _pacerWake.Set();
                    }
                    // ShaperAction.Drop -> intentionally dropped!
                }
            }
        }

        private unsafe void PacerLoop()
        {
            while (!_closed)
            {
                DelayedPacket? ready = null;
                int waitMs = 25;

                lock (_queueGate)
                {
                    if (_delayQueue.TryPeek(out _, out long releaseTicks))
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (now >= releaseTicks)
                        {
                            ready = _delayQueue.Dequeue();
                            waitMs = 0;
                        }
                        else
                        {
                            double remMs = ((double)(releaseTicks - now) * 1000.0) / Stopwatch.Frequency;
                            waitMs = Math.Clamp((int)Math.Ceiling(remMs), 1, 50);
                        }
                    }
                }

                if (ready != null)
                {
                    fixed (byte* p = ready.Data)
                    {
                        SafeSend(p, (uint)ready.Length, in ready.Addr);
                    }
                    continue;
                }

                _pacerWake.WaitOne(waitMs);
            }
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            _pacerWake.Set();
            WinDivertNative.WinDivertShutdown(_handle, WinDivertShutdown.Both);

            _recvThread.Join(150);
            _pacerThread.Join(150);

            lock (_sendGate)
            {
                WinDivertNative.WinDivertClose(_handle);
            }
            _pacerWake.Dispose();
        }
    }
}
