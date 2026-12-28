using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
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
    private const int PacketBufferSize = 65600; // >= WinDivertNative.WindivertMtuMax (65575)
    private const int MaxFragmentCacheEntries = 512;
    private const long FragmentCacheTtlMs = 5_000;
    private const long FlowDeletedGraceMs = 3_000;
    private const long FlowStaleTtlMs = 90_000;
    private const long LocalPortStaleTtlMs = 15_000;
    private const int MaxPidRuleCacheEntries = 4096;
    private const long PruneIntervalMs = 15_000;
    private const long ActivePidTtlMs = 30_000;
    private const int ShaperIdleSleepSeconds = 15;
    private const long ShaperRetryBackoffMs = 10_000;

    private static readonly IReadOnlyList<ActiveConnectionInfo> EmptyConnections = Array.Empty<ActiveConnectionInfo>();

    private readonly ConfigAndHistoryStore _store;
    private readonly ProcessMetadataCache _metaCache;

    // Zero-allocation 5-tuple & local-endpoint flow tables
    private readonly record struct FlowFiveTupleKey(
        byte Protocol,
        bool IsIPv6,
        UInt128 LocalIp,
        ushort LocalPort,
        UInt128 RemoteIp,
        ushort RemotePort);

    private readonly record struct LocalEndpointKey(
        byte Protocol,
        bool IsIPv6,
        UInt128 LocalIp,
        ushort LocalPort);

    private readonly record struct FlowEntry(int Pid, long SeenTick, long ExpireTick);

    private readonly record struct FragmentCacheKey(
        bool IsIPv6,
        UInt128 SrcIp,
        UInt128 DstIp,
        byte Protocol,
        uint FragmentId);

    private readonly record struct FragmentCacheEntry(
        int Pid,
        RuntimeRuleShaper? Rule,
        long RuleTableVersion,
        long SeenTick);

    private readonly ConcurrentDictionary<FlowFiveTupleKey, FlowEntry> _exactFlows = new();
    private readonly ConcurrentDictionary<LocalEndpointKey, FlowEntry> _localPorts = new();
    private readonly ConcurrentDictionary<FragmentCacheKey, FragmentCacheEntry> _fragmentCache = new();
    private readonly ConcurrentDictionary<int, long> _activePids = new();

    // Real-time byte accumulators since last 1s tick, keyed by AppKey
    private sealed class AppByteCounter
    {
        public required ProcessMetadata Meta;
        public long DownBytes;
        public long UpBytes;
        public long LastActiveTick;
    }

    private readonly ConcurrentDictionary<string, AppByteCounter> _counters = new(StringComparer.OrdinalIgnoreCase);

    // Physical-NIC counters for Clash/Wintun TUN de-duplication
    private volatile HashSet<uint> _virtualIfIndices = new();
    private long _physicalDownBytes;
    private long _physicalUpBytes;

    // Compiled O(1) rule table + per-version PID rule cache
    private sealed class RuntimeRuleShaper
    {
        public required SpeedLimitRule Rule;
        public TokenBucketShaper? DownloadShaper;
        public TokenBucketShaper? UploadShaper;
        public volatile string LastRefreshedExePath = "";
    }

    private sealed class CompiledRuleTable
    {
        public static readonly CompiledRuleTable Empty = new(
            version: 0,
            all: Array.Empty<RuntimeRuleShaper>(),
            exactPathRules: new Dictionary<string, RuntimeRuleShaper>(StringComparer.OrdinalIgnoreCase),
            fileNameRules: new Dictionary<string, RuntimeRuleShaper>(StringComparer.OrdinalIgnoreCase),
            rulesById: new Dictionary<string, RuntimeRuleShaper>(StringComparer.OrdinalIgnoreCase),
            hasBlockedRule: false,
            anyDownOrBlock: false,
            anyUp: false);

        public long Version { get; }
        public RuntimeRuleShaper[] All { get; }
        public Dictionary<string, RuntimeRuleShaper> ExactPathRules { get; }
        public Dictionary<string, RuntimeRuleShaper> FileNameRules { get; }
        public Dictionary<string, RuntimeRuleShaper> RulesById { get; }
        public ConcurrentDictionary<int, RuntimeRuleShaper?> PidRuleCache { get; } = new();
        public bool HasBlockedRule { get; }
        public bool AnyDownOrBlock { get; }
        public bool AnyUp { get; }

        public CompiledRuleTable(
            long version,
            RuntimeRuleShaper[] all,
            Dictionary<string, RuntimeRuleShaper> exactPathRules,
            Dictionary<string, RuntimeRuleShaper> fileNameRules,
            Dictionary<string, RuntimeRuleShaper> rulesById,
            bool hasBlockedRule,
            bool anyDownOrBlock,
            bool anyUp)
        {
            Version = version;
            All = all;
            ExactPathRules = exactPathRules;
            FileNameRules = fileNameRules;
            RulesById = rulesById;
            HasBlockedRule = hasBlockedRule;
            AnyDownOrBlock = anyDownOrBlock;
            AnyUp = anyUp;
        }
    }

    private readonly record struct ShaperContext(
        bool IsBlocked,
        string? RuleId,
        TokenBucketShaper? Bucket);

    private volatile CompiledRuleTable _ruleTable = CompiledRuleTable.Empty;
    private long _ruleTableVersionCounter;

    private readonly object _engineLifecycleLock = new();
    private volatile MonitorSession? _monitorSession;
    private volatile ShaperSession? _shaperSession;
    private int _shaperActiveFlag;
    private long _shaperRetryAfterTick;
    private int _forceShaperRetry;
    private int _shaperIdleTicks;
    private int _rebuildState; // 0 = Idle, 1 = Running, 2 = RunningDirty
    private Timer? _tickTimer;
    private long _lastTickStopwatch;
    private long _lastPruneTick;
    private int _flushTickCounter;
    private int _metaPruneTickCounter;
    private int _nicRefreshTickCounter;
    private int _nicRefreshRequested;
    private int _networkChangeSubscribed;
    private int _tickInFlight;
    private int _disposeFlag;
    private volatile bool _disposed;
    private bool _lastKnownEngineEnabled;
    private volatile string _lastDriverError = "";

    public event Action<RealtimeTickEventArgs>? TickUpdated;

    public bool IsElevated { get; }

    public TrafficEngine(ConfigAndHistoryStore store, ProcessMetadataCache metaCache)
    {
        _store = store;
        _metaCache = metaCache;
        IsElevated = CheckIsAdministrator();
        Volatile.Write(ref _lastKnownEngineEnabled, _store.GetSettings().EngineEnabled);

        _store.RulesChanged += OnRulesChanged;
        _store.SettingsChanged += OnSettingsChanged;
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
        if (_disposed) return;

        if (Interlocked.CompareExchange(ref _networkChangeSubscribed, 1, 0) == 0)
        {
            try
            {
                System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            }
            catch
            {
                Interlocked.Exchange(ref _networkChangeSubscribed, 0);
            }

            if (_disposed)
            {
                Interlocked.Exchange(ref _networkChangeSubscribed, 0);
                try { System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
                return;
            }
        }

        RefreshVirtualInterfaces(forceRefresh: true);
        SyncConnectionsSnapshot();
        RebuildRuntimeRulesAndSessions();

        _lastPruneTick = Environment.TickCount64;
        _lastTickStopwatch = Stopwatch.GetTimestamp();

        if (_disposed) return;
        var timer = new Timer(_ => OnOneSecondTick(), null, 800, 1000);
        if (Interlocked.CompareExchange(ref _tickTimer, timer, null) != null)
        {
            timer.Dispose();
        }
        else if (_disposed)
        {
            var existing = Interlocked.Exchange(ref _tickTimer, null);
            existing?.Dispose();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        Volatile.Write(ref _nicRefreshRequested, 1);
    }

    private bool CanAttemptShaperWake(CompiledRuleTable table)
        => IsElevated &&
           Volatile.Read(ref _lastKnownEngineEnabled) &&
           (table.AnyDownOrBlock || table.AnyUp) &&
           Volatile.Read(ref _shaperActiveFlag) == 0 &&
           Environment.TickCount64 >= Volatile.Read(ref _shaperRetryAfterTick);

    private void OnRulesChanged()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _shaperRetryAfterTick, 0);
        Interlocked.Exchange(ref _forceShaperRetry, 1);
        RequestRebuildSessionsAsync();
    }

    private void OnSettingsChanged()
    {
        if (_disposed) return;
        bool engineEnabled = _store.GetSettings().EngineEnabled;
        if (engineEnabled == Volatile.Read(ref _lastKnownEngineEnabled))
            return;
        Volatile.Write(ref _lastKnownEngineEnabled, engineEnabled);
        Interlocked.Exchange(ref _shaperRetryAfterTick, 0);
        Interlocked.Exchange(ref _forceShaperRetry, 1);
        RequestRebuildSessionsAsync();
    }

    private void RequestRebuildSessionsAsync()
    {
        while (!_disposed)
        {
            int state = Volatile.Read(ref _rebuildState);
            if (state == 2)
                return;

            if (state == 1)
            {
                if (Interlocked.CompareExchange(ref _rebuildState, 2, 1) == 1)
                    return;
                continue;
            }

            if (Interlocked.CompareExchange(ref _rebuildState, 1, 0) == 0)
            {
                bool queued = false;
                try
                {
                    queued = ThreadPool.UnsafeQueueUserWorkItem(static engine =>
                    {
                        bool transitionedToIdle = false;
                        try
                        {
                            while (!engine._disposed)
                            {
                                try
                                {
                                    engine.RebuildRuntimeRulesAndSessions();
                                }
                                catch
                                {
                                    // Never allow background thread pool callbacks to crash the process;
                                    // exit this pass so finally resets _rebuildState to 0.
                                    break;
                                }

                                // If state is still 1 (no new request arrived while running), transition 1 -> 0 and exit.
                                if (Interlocked.CompareExchange(ref engine._rebuildState, 0, 1) == 1)
                                {
                                    transitionedToIdle = true;
                                    break;
                                }

                                // Otherwise state was 2 (dirty): reset 2 -> 1 and run one coalesced follow-up pass.
                                if (Interlocked.CompareExchange(ref engine._rebuildState, 1, 2) != 2)
                                    break;
                            }
                        }
                        finally
                        {
                            // Ensure state returns to 0 if _disposed exited the loop early or an exception occurred,
                            // without clobbering a new worker started after a clean 1 -> 0 transition.
                            if (!transitionedToIdle)
                                Volatile.Write(ref engine._rebuildState, 0);
                        }
                    }, this, preferLocal: false);
                }
                finally
                {
                    if (!queued)
                        Volatile.Write(ref _rebuildState, 0);
                }

                return;
            }
        }
    }

    private void RefreshVirtualInterfaces(bool forceRefresh = false)
    {
        try
        {
            var set = IpHelperNative.GetVirtualInterfaceIndices(forceRefresh);
            _virtualIfIndices = set ?? new HashSet<uint>();
        }
        catch
        {
            // Keep prior snapshot on transient IP helper failure
        }
    }

    private CompiledRuleTable BuildCompiledRuleTable(
        IReadOnlyList<SpeedLimitRule> rules,
        CompiledRuleTable oldTable,
        long nowTicks)
    {
        var built = new List<RuntimeRuleShaper>(rules.Count);
        var exactPathRules = new Dictionary<string, RuntimeRuleShaper>(StringComparer.OrdinalIgnoreCase);
        var fileNameRules = new Dictionary<string, RuntimeRuleShaper>(StringComparer.OrdinalIgnoreCase);
        var rulesById = new Dictionary<string, RuntimeRuleShaper>(StringComparer.OrdinalIgnoreCase);

        bool hasBlockedRule = false;
        bool anyDownOrBlock = false;
        bool anyUp = false;

        foreach (var r in rules)
        {
            if (!r.Enabled || (!r.IsBlocked && r.DownloadLimitBytesPerSec <= 0 && r.UploadLimitBytesPerSec <= 0))
                continue;

            if (r.IsBlocked)
            {
                hasBlockedRule = true;
                anyDownOrBlock = true;
                anyUp = true;
            }
            if (r.DownloadLimitBytesPerSec > 0) anyDownOrBlock = true;
            if (r.UploadLimitBytesPerSec > 0) anyUp = true;

            TokenBucketShaper? downShaper = null;
            TokenBucketShaper? upShaper = null;
            string prevRefreshedPath = "";

            if (oldTable.RulesById.TryGetValue(r.Id, out var prev))
            {
                prevRefreshedPath = prev.LastRefreshedExePath;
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

            var shaper = new RuntimeRuleShaper
            {
                Rule = r,
                DownloadShaper = downShaper,
                UploadShaper = upShaper,
                LastRefreshedExePath = prevRefreshedPath,
            };

            built.Add(shaper);
            rulesById[r.Id] = shaper;

            if (!r.MatchByFileName && !string.IsNullOrWhiteSpace(r.ExePath))
            {
                exactPathRules.TryAdd(r.ExePath.Trim(), shaper);
            }
            else if (!string.IsNullOrWhiteSpace(r.ExeName))
            {
                fileNameRules.TryAdd(r.ExeName.Trim(), shaper);
            }
        }

        long nextVersion = Interlocked.Increment(ref _ruleTableVersionCounter);
        return new CompiledRuleTable(
            nextVersion,
            built.ToArray(),
            exactPathRules,
            fileNameRules,
            rulesById,
            hasBlockedRule,
            anyDownOrBlock,
            anyUp);
    }

    private void RebuildRuntimeRulesAndSessions()
    {
        lock (_engineLifecycleLock)
        {
            if (_disposed) return;

            bool forceShaperRetry = Interlocked.Exchange(ref _forceShaperRetry, 0) != 0;

            var settings = _store.GetSettings();
            Volatile.Write(ref _lastKnownEngineEnabled, settings.EngineEnabled);

            var nextTable = BuildCompiledRuleTable(
                _store.GetRulesSnapshot(),
                _ruleTable,
                Stopwatch.GetTimestamp());
            _ruleTable = nextTable;

            if (!IsElevated || !settings.EngineEnabled)
            {
                var oldShaper = _shaperSession;
                _shaperSession = null;
                oldShaper?.Dispose();
                Volatile.Write(ref _shaperActiveFlag, 0);
                Volatile.Write(ref _shaperRetryAfterTick, 0);
                Volatile.Write(ref _shaperIdleTicks, 0);

                var oldMonitor = _monitorSession;
                _monitorSession = null;
                oldMonitor?.Dispose();
                _lastDriverError = "";
                return;
            }

            // Ensure passive FLOW + NETWORK sniff monitor session is open
            if (_monitorSession == null || !_monitorSession.IsRunning)
            {
                var oldMonitor = _monitorSession;
                _monitorSession = null;
                oldMonitor?.Dispose();
                _monitorSession = MonitorSession.TryStart(this, out string monErr);
                _lastDriverError = monErr;
            }

            // On-demand ShaperSession management:
            // Open immediately if any rule is Blocked OR any currently active process matches an active rule.
            // Keep closed (0.00ms kernel diversion overhead) when 0 blocked rules & 0 matching apps are running.
            bool hasEffectiveRules = nextTable.All.Length > 0 && (nextTable.AnyDownOrBlock || nextTable.AnyUp);
            bool needShaper = hasEffectiveRules && (nextTable.HasBlockedRule || HasAnyActiveProcessMatching(nextTable));

            if (!needShaper)
            {
                var oldShaper = _shaperSession;
                _shaperSession = null;
                oldShaper?.Dispose();
                Volatile.Write(ref _shaperActiveFlag, 0);
                Volatile.Write(ref _shaperIdleTicks, 0);
                if (_monitorSession?.IsRunning == true)
                    _lastDriverError = "";
            }
            else
            {
                string requiredFilter = (nextTable.AnyDownOrBlock && nextTable.AnyUp)
                    ? "!loopback and !impostor and (tcp or udp)"
                    : nextTable.AnyUp
                        ? "outbound and !loopback and !impostor and (tcp or udp)"
                        : "inbound and !loopback and !impostor and (tcp or udp)";

                if (_shaperSession == null || !_shaperSession.IsRunning || _shaperSession.Filter != requiredFilter)
                {
                    bool shaperNotRunning = _shaperSession == null || !_shaperSession.IsRunning;

                    var oldShaper = _shaperSession;
                    _shaperSession = null;
                    oldShaper?.Dispose();

                    if (!forceShaperRetry && shaperNotRunning && Environment.TickCount64 < Volatile.Read(ref _shaperRetryAfterTick))
                    {
                        Volatile.Write(ref _shaperActiveFlag, 0);
                        Volatile.Write(ref _shaperIdleTicks, 0);
                    }
                    else
                    {
                        var startedShaper = ShaperSession.TryStart(this, requiredFilter, out string shaperErr);
                        if (startedShaper != null && startedShaper.IsRunning)
                        {
                            _shaperSession = startedShaper;
                            Volatile.Write(ref _shaperActiveFlag, 1);
                            Volatile.Write(ref _shaperRetryAfterTick, 0);
                            Volatile.Write(ref _shaperIdleTicks, 0);
                            if (_monitorSession?.IsRunning == true)
                                _lastDriverError = "";
                        }
                        else
                        {
                            startedShaper?.Dispose();
                            _shaperSession = null;
                            Volatile.Write(ref _shaperActiveFlag, 0);
                            Volatile.Write(ref _shaperRetryAfterTick, Environment.TickCount64 + ShaperRetryBackoffMs);
                            if (!string.IsNullOrEmpty(shaperErr))
                                _lastDriverError = shaperErr;
                        }
                    }
                }
                else
                {
                    Volatile.Write(ref _shaperActiveFlag, 1);
                    Volatile.Write(ref _shaperRetryAfterTick, 0);
                    Volatile.Write(ref _shaperIdleTicks, 0);
                }
            }
        }
    }

    private bool HasAnyActiveProcessMatching(CompiledRuleTable table)
    {
        if (table.All.Length == 0)
            return false;

        foreach (var kv in _counters)
        {
            var meta = kv.Value.Meta;
            if (!FormatUtils.IsNonThrottlableKernelProcess(meta.ExeName, meta.AppKey) &&
                MatchRuleByMetadata(table, meta) != null)
            {
                return true;
            }
        }

        foreach (var kv in _activePids)
        {
            int pid = kv.Key;
            if (pid <= 4) continue;
            var meta = _metaCache.ResolvePidHotPath(pid);
            if (!FormatUtils.IsNonThrottlableKernelProcess(meta.ExeName, meta.AppKey) &&
                MatchRuleByMetadata(table, meta) != null)
            {
                return true;
            }
        }

        return false;
    }

    private static UInt128 IpAddressToUInt128(IPAddress addr, bool isIPv6)
    {
        Span<byte> buf = stackalloc byte[16];
        if (!addr.TryWriteBytes(buf, out int written))
            return UInt128.Zero;

        if (!isIPv6 && written == 4)
            return new UInt128(0, BinaryPrimitives.ReadUInt32BigEndian(buf[..4]));

        if (written == 16)
        {
            ulong upper = BinaryPrimitives.ReadUInt64BigEndian(buf[..8]);
            ulong lower = BinaryPrimitives.ReadUInt64BigEndian(buf[8..16]);
            return new UInt128(upper, lower);
        }

        if (written == 4)
            return new UInt128(0, BinaryPrimitives.ReadUInt32BigEndian(buf[..4]));

        return UInt128.Zero;
    }

    private static unsafe UInt128 ExtractFlowAddress(uint* addrWords, bool isIPv6)
    {
        if (!isIPv6)
        {
            // WinDivert 2.2 stores host-order IPv4 address in addrWords[0]
            return new UInt128(0, addrWords[0]);
        }

        // WinDivert 2.2 stores host-order 128-bit IPv6 address with addrWords[0]=LSW .. addrWords[3]=MSW
        ulong lower = ((ulong)addrWords[1] << 32) | addrWords[0];
        ulong upper = ((ulong)addrWords[3] << 32) | addrWords[2];
        return new UInt128(upper, lower);
    }

    private static bool IsActiveConnection(ActiveConnectionInfo c)
    {
        if (c.Protocol == PacketParser.PROTO_UDP)
            return true;
        return c.State != TcpState.TimeWait &&
               c.State != TcpState.Closed &&
               c.State != TcpState.DeleteTcb;
    }

    private static bool IsIdleProcess(ProcessMetadata meta)
        => string.Equals(meta.AppKey, "sys:idle", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(meta.ExeName, "Idle", StringComparison.OrdinalIgnoreCase);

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
        var table = _ruleTable;
        bool checkWakeShaper = CanAttemptShaperWake(table);
        bool shouldWakeShaper = checkWakeShaper && table.HasBlockedRule;

        foreach (var c in conns)
        {
            if (c.ProcessId <= 0) continue;

            if (c.ProcessId > 4 && IsActiveConnection(c))
            {
                _activePids[c.ProcessId] = nowTick;
                if (checkWakeShaper && !shouldWakeShaper)
                {
                    var meta = _metaCache.ResolvePidHotPath(c.ProcessId);
                    if (MatchRuleByMetadata(table, meta) != null)
                        shouldWakeShaper = true;
                }
            }

            if (!IsActiveConnection(c))
                continue;

            UInt128 localIp = IpAddressToUInt128(c.LocalAddress, c.IsIPv6);
            var entry = new FlowEntry(c.ProcessId, nowTick, ExpireTick: 0);

            _localPorts[new LocalEndpointKey(c.Protocol, c.IsIPv6, localIp, c.LocalPort)] = entry;
            _localPorts[new LocalEndpointKey(c.Protocol, c.IsIPv6, UInt128.Zero, c.LocalPort)] = entry;

            if (c.RemotePort > 0)
            {
                UInt128 remoteIp = IpAddressToUInt128(c.RemoteAddress, c.IsIPv6);
                _exactFlows[new FlowFiveTupleKey(c.Protocol, c.IsIPv6, localIp, c.LocalPort, remoteIp, c.RemotePort)] = entry;
            }
        }

        if (shouldWakeShaper && CanAttemptShaperWake(table))
        {
            RequestRebuildSessionsAsync();
        }

        // Unconditionally prune expired flow, endpoint, fragment, and PID caches every 15 seconds
        if (nowTick - _lastPruneTick >= PruneIntervalMs)
        {
            _lastPruneTick = nowTick;
            PruneFlowAndFragmentCaches(nowTick);
        }

        return conns;
    }

    private void PruneFlowAndFragmentCaches(long nowTick)
    {
        foreach (var kv in _exactFlows)
        {
            var v = kv.Value;
            if ((v.ExpireTick > 0 && nowTick > v.ExpireTick) ||
                (nowTick - v.SeenTick > FlowStaleTtlMs))
            {
                _exactFlows.TryRemove(kv);
            }
        }

        foreach (var kv in _localPorts)
        {
            var v = kv.Value;
            if ((v.ExpireTick > 0 && nowTick > v.ExpireTick) ||
                (nowTick - v.SeenTick > LocalPortStaleTtlMs))
            {
                _localPorts.TryRemove(kv);
            }
        }

        foreach (var kv in _fragmentCache)
        {
            if (nowTick - kv.Value.SeenTick > FragmentCacheTtlMs)
            {
                _fragmentCache.TryRemove(kv);
            }
        }

        foreach (var kv in _activePids)
        {
            if (nowTick - kv.Value > ActivePidTtlMs)
            {
                _activePids.TryRemove(kv);
            }
        }

        var table = _ruleTable;
        if (table.PidRuleCache.Count > MaxPidRuleCacheEntries)
        {
            table.PidRuleCache.Clear();
        }
    }

    private int LookupPid(
        byte proto,
        bool isIPv6,
        UInt128 localIp,
        ushort localPort,
        UInt128 remoteIp,
        ushort remotePort,
        long nowTick)
    {
        if (remotePort > 0 &&
            _exactFlows.TryGetValue(new FlowFiveTupleKey(proto, isIPv6, localIp, localPort, remoteIp, remotePort), out var exact) &&
            (exact.ExpireTick == 0 || nowTick <= exact.ExpireTick))
        {
            return exact.Pid;
        }

        if (_localPorts.TryGetValue(new LocalEndpointKey(proto, isIPv6, localIp, localPort), out var local) &&
            (local.ExpireTick == 0 || nowTick <= local.ExpireTick) &&
            (nowTick - local.SeenTick <= LocalPortStaleTtlMs))
        {
            return local.Pid;
        }

        if (_localPorts.TryGetValue(new LocalEndpointKey(proto, isIPv6, UInt128.Zero, localPort), out var anyLocal) &&
            (anyLocal.ExpireTick == 0 || nowTick <= anyLocal.ExpireTick) &&
            (nowTick - anyLocal.SeenTick <= LocalPortStaleTtlMs))
        {
            return anyLocal.Pid;
        }

        // Dual-stack IPv6 wildcard socket ([::]:port) handling IPv4 traffic
        if (!isIPv6 &&
            _localPorts.TryGetValue(new LocalEndpointKey(proto, true, UInt128.Zero, localPort), out var dualStack) &&
            (dualStack.ExpireTick == 0 || nowTick <= dualStack.ExpireTick) &&
            (nowTick - dualStack.SeenTick <= LocalPortStaleTtlMs))
        {
            return dualStack.Pid;
        }

        return 0;
    }

    private void OnFlowEvent(
        WinDivertEvent ev,
        byte proto,
        bool isIPv6,
        UInt128 localIp,
        ushort localPort,
        UInt128 remoteIp,
        ushort remotePort,
        int pid)
    {
        if (localPort == 0)
            return;

        long nowTick = Environment.TickCount64;

        if (ev == WinDivertEvent.FlowEstablished)
        {
            if (pid <= 0)
                return;

            // Detect and evict recycled PIDs immediately on new flow establishment
            _metaCache.VerifyOrRefreshPidOnNewFlow(pid);

            var table = _ruleTable;
            table.PidRuleCache.TryRemove(pid, out _);

            var entry = new FlowEntry(pid, nowTick, ExpireTick: 0);
            _localPorts[new LocalEndpointKey(proto, isIPv6, localIp, localPort)] = entry;
            _localPorts[new LocalEndpointKey(proto, isIPv6, UInt128.Zero, localPort)] = entry;
            if (remotePort > 0)
            {
                _exactFlows[new FlowFiveTupleKey(proto, isIPv6, localIp, localPort, remoteIp, remotePort)] = entry;
            }

            if (pid > 4)
            {
                _activePids[pid] = nowTick;
                if (CanAttemptShaperWake(table))
                {
                    var meta = _metaCache.ResolvePidHotPath(pid);
                    if (MatchRuleByMetadata(table, meta) != null)
                    {
                        RequestRebuildSessionsAsync();
                    }
                }
            }
        }
        else if (ev == WinDivertEvent.FlowDeleted)
        {
            long graceExpire = nowTick + FlowDeletedGraceMs;

            if (remotePort > 0)
            {
                var key = new FlowFiveTupleKey(proto, isIPv6, localIp, localPort, remoteIp, remotePort);
                if (_exactFlows.TryGetValue(key, out var existing) && (pid <= 0 || existing.Pid == pid))
                {
                    // Keep 3-second grace window for trailing FIN/ACK segments
                    _exactFlows.TryUpdate(key, existing with { ExpireTick = graceExpire }, existing);
                }
            }

            if (pid > 0)
            {
                // Expire matching _localPorts entries after grace window to prevent stale ephemeral port misattribution
                var exactLocalKey = new LocalEndpointKey(proto, isIPv6, localIp, localPort);
                if (_localPorts.TryGetValue(exactLocalKey, out var existingLocal) && existingLocal.Pid == pid)
                {
                    _localPorts.TryUpdate(exactLocalKey, existingLocal with { ExpireTick = graceExpire }, existingLocal);
                }

                if (localIp != UInt128.Zero)
                {
                    var anyLocalKey = new LocalEndpointKey(proto, isIPv6, UInt128.Zero, localPort);
                    if (_localPorts.TryGetValue(anyLocalKey, out var existingAny) && existingAny.Pid == pid)
                    {
                        _localPorts.TryUpdate(anyLocalKey, existingAny with { ExpireTick = graceExpire }, existingAny);
                    }
                }
            }
        }
    }

    private void StoreFragmentCacheEntry(
        in FragmentCacheKey key,
        int pid,
        RuntimeRuleShaper? rule,
        long ruleTableVersion,
        long nowTick,
        bool preserveExistingRule)
    {
        if (preserveExistingRule &&
            _fragmentCache.TryGetValue(key, out var existing) &&
            nowTick - existing.SeenTick <= FragmentCacheTtlMs &&
            existing.Pid == pid &&
            existing.RuleTableVersion > 0)
        {
            return;
        }

        if (_fragmentCache.Count >= MaxFragmentCacheEntries && !_fragmentCache.ContainsKey(key))
        {
            // Evict expired entries before accepting new fragment state
            foreach (var kv in _fragmentCache)
            {
                if (nowTick - kv.Value.SeenTick > FragmentCacheTtlMs)
                    _fragmentCache.TryRemove(kv.Key, out _);
            }

            if (_fragmentCache.Count >= MaxFragmentCacheEntries)
                return;
        }

        _fragmentCache[key] = new FragmentCacheEntry(pid, rule, ruleTableVersion, nowTick);
    }

    private RuntimeRuleShaper? MatchRuleByMetadata(CompiledRuleTable table, ProcessMetadata meta)
    {
        if (table.All.Length == 0 || FormatUtils.IsNonThrottlableKernelProcess(meta.ExeName, meta.AppKey))
            return null;

        if (!string.IsNullOrWhiteSpace(meta.ExePath) &&
            table.ExactPathRules.TryGetValue(meta.ExePath, out var exactRule))
        {
            return exactRule;
        }

        if (!string.IsNullOrWhiteSpace(meta.ExeName) &&
            table.FileNameRules.TryGetValue(meta.ExeName, out var nameRule))
        {
            if (nameRule.Rule.MatchByFileName &&
                !string.IsNullOrWhiteSpace(meta.ExePath) &&
                !string.Equals(nameRule.Rule.ExePath, meta.ExePath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nameRule.LastRefreshedExePath, meta.ExePath, StringComparison.OrdinalIgnoreCase))
            {
                nameRule.LastRefreshedExePath = meta.ExePath;
                string ruleId = nameRule.Rule.Id;
                string liveExePath = meta.ExePath;
                ThreadPool.QueueUserWorkItem(static state =>
                {
                    var args = ((ConfigAndHistoryStore Store, string RuleId, string LivePath))state!;
                    try
                    {
                        args.Store.TryRefreshRuleExePath(args.RuleId, args.LivePath);
                    }
                    catch
                    {
                        // Ignore best-effort background exe path refresh errors
                    }
                }, (_store, ruleId, liveExePath));
            }

            return nameRule;
        }

        return null;
    }

    private static bool IsStableProcessMetadata(ProcessMetadata meta)
    {
        if (!string.IsNullOrWhiteSpace(meta.ExePath))
            return true;
        if (string.IsNullOrWhiteSpace(meta.ExeName))
            return false;
        return !meta.ExeName.StartsWith("PID_", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(meta.ExeName, "Unknown", StringComparison.OrdinalIgnoreCase);
    }

    private RuntimeRuleShaper? ResolveRuleForPidHotPath(CompiledRuleTable table, int pid)
    {
        if (table.All.Length == 0 || pid <= 4)
            return null;

        if (table.PidRuleCache.TryGetValue(pid, out var cached))
            return cached;

        var meta = _metaCache.ResolvePidHotPath(pid);
        var matched = MatchRuleByMetadata(table, meta);

        // Cache only once metadata is stably resolved (or matched) so transient PID_xxx placeholders don't poison cache
        if (matched != null || IsStableProcessMetadata(meta))
        {
            table.PidRuleCache[pid] = matched;
        }

        return matched;
    }

    private void OnSniffedPacket(ReadOnlySpan<byte> packet, bool isOutbound, uint ifIdx)
    {
        if (!PacketParser.TryParsePacketInfo(packet, out var info))
            return;

        int len = packet.Length;

        // Track physical-NIC bytes separately from virtual TUN/TAP/Wintun NICs (eliminates 2x Clash TUN double-count)
        if (!_virtualIfIndices.Contains(ifIdx))
        {
            if (isOutbound)
                Interlocked.Add(ref _physicalUpBytes, len);
            else
                Interlocked.Add(ref _physicalDownBytes, len);
        }

        long nowTick = Environment.TickCount64;
        int pid;

        if (info.IsFragment && !info.IsFirstFragment)
        {
            var fragKey = new FragmentCacheKey(info.IsIPv6, info.SrcIp, info.DstIp, info.Protocol, info.FragmentId);
            if (!_fragmentCache.TryGetValue(fragKey, out var fragEntry) ||
                nowTick - fragEntry.SeenTick > FragmentCacheTtlMs)
            {
                return;
            }
            pid = fragEntry.Pid;
        }
        else
        {
            UInt128 localIp = isOutbound ? info.SrcIp : info.DstIp;
            UInt128 remoteIp = isOutbound ? info.DstIp : info.SrcIp;
            ushort localPort = isOutbound ? info.SrcPort : info.DstPort;
            ushort remotePort = isOutbound ? info.DstPort : info.SrcPort;

            pid = LookupPid(info.Protocol, info.IsIPv6, localIp, localPort, remoteIp, remotePort, nowTick);
            if (pid > 0 && info.IsFragment && info.IsFirstFragment)
            {
                var fragKey = new FragmentCacheKey(info.IsIPv6, info.SrcIp, info.DstIp, info.Protocol, info.FragmentId);
                StoreFragmentCacheEntry(in fragKey, pid, rule: null, ruleTableVersion: 0, nowTick, preserveExistingRule: true);
            }
        }

        if (pid <= 0)
            return;

        // 100% disk/Shell/WPF-free hot path lookup
        var meta = _metaCache.ResolvePidHotPath(pid);

        if (!_counters.TryGetValue(meta.AppKey, out var counter))
        {
            counter = _counters.GetOrAdd(meta.AppKey, static (_, arg) => new AppByteCounter
            {
                Meta = arg.Meta,
                LastActiveTick = arg.NowTick,
            }, (Meta: meta, NowTick: nowTick));
        }

        if (!ReferenceEquals(counter.Meta, meta) &&
            (!string.IsNullOrWhiteSpace(meta.ExePath) || string.IsNullOrWhiteSpace(counter.Meta.ExePath)))
        {
            counter.Meta = meta;
        }
        counter.LastActiveTick = nowTick;

        if (isOutbound)
            Interlocked.Add(ref counter.UpBytes, len);
        else
            Interlocked.Add(ref counter.DownBytes, len);

        // Wake on-demand ShaperSession immediately if an active rule matches while shaper is sleeping
        var table = _ruleTable;
        if (pid > 4 && CanAttemptShaperWake(table))
        {
            if (MatchRuleByMetadata(table, meta) != null)
            {
                _activePids[pid] = nowTick;
                RequestRebuildSessionsAsync();
            }
        }
    }

    private ShaperContext EvaluateShaperForPacket(ReadOnlySpan<byte> packet, bool isOutbound)
    {
        var table = _ruleTable;
        if (table.All.Length == 0)
            return default;

        if (!PacketParser.TryParsePacketInfo(packet, out var info))
            return default;

        long nowTick = Environment.TickCount64;
        RuntimeRuleShaper? matched = null;

        if (info.IsFragment && !info.IsFirstFragment)
        {
            var fragKey = new FragmentCacheKey(info.IsIPv6, info.SrcIp, info.DstIp, info.Protocol, info.FragmentId);
            if (!_fragmentCache.TryGetValue(fragKey, out var fragEntry) ||
                nowTick - fragEntry.SeenTick > FragmentCacheTtlMs)
            {
                return default;
            }

            matched = fragEntry.RuleTableVersion == table.Version
                ? fragEntry.Rule
                : ResolveRuleForPidHotPath(table, fragEntry.Pid);
        }
        else
        {
            UInt128 localIp = isOutbound ? info.SrcIp : info.DstIp;
            UInt128 remoteIp = isOutbound ? info.DstIp : info.SrcIp;
            ushort localPort = isOutbound ? info.SrcPort : info.DstPort;
            ushort remotePort = isOutbound ? info.DstPort : info.SrcPort;

            int pid = LookupPid(info.Protocol, info.IsIPv6, localIp, localPort, remoteIp, remotePort, nowTick);
            if (pid > 4)
            {
                matched = ResolveRuleForPidHotPath(table, pid);
            }

            if (pid > 0 && info.IsFragment && info.IsFirstFragment)
            {
                var fragKey = new FragmentCacheKey(info.IsIPv6, info.SrcIp, info.DstIp, info.Protocol, info.FragmentId);
                StoreFragmentCacheEntry(in fragKey, pid, matched, table.Version, nowTick, preserveExistingRule: false);
            }
        }

        if (matched == null)
            return default;

        // Blocked apps drop ALL packets (including SYN/ACK/FIN/RST!)
        if (matched.Rule.IsBlocked)
            return new ShaperContext(IsBlocked: true, RuleId: matched.Rule.Id, Bucket: null);

        // Exempt pure TCP control packets (SYN/RST or zero-payload non-FIN ACK) from rate-limiting
        // so outbound caps never choke inbound download ACK feedback!
        if (info.IsPureTcpControl)
            return default;

        var bucket = isOutbound ? matched.UploadShaper : matched.DownloadShaper;
        if (bucket == null)
            return default;

        return new ShaperContext(IsBlocked: false, RuleId: matched.Rule.Id, Bucket: bucket);
    }

    private bool IsPacketBlocked(ReadOnlySpan<byte> packet, bool isOutbound)
    {
        var table = _ruleTable;
        if (!table.HasBlockedRule)
            return false;

        return EvaluateShaperForPacket(packet, isOutbound).IsBlocked;
    }

    private bool IsRuleCurrentlyBlocked(string ruleId)
    {
        var table = _ruleTable;
        return table.RulesById.TryGetValue(ruleId, out var rule) && rule.Rule.IsBlocked;
    }

    private void OnOneSecondTick()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _tickInFlight, 1, 0) != 0)
            return;

        try
        {
            if (_disposed) return;

            long nowSw = Stopwatch.GetTimestamp();
            double elapsedSec = Math.Max(0.2, (double)(nowSw - _lastTickStopwatch) / Stopwatch.Frequency);
            _lastTickStopwatch = nowSw;

            if (Interlocked.Exchange(ref _nicRefreshRequested, 0) != 0)
            {
                _nicRefreshTickCounter = 0;
                RefreshVirtualInterfaces(forceRefresh: true);
            }
            else if (++_nicRefreshTickCounter >= 30)
            {
                _nicRefreshTickCounter = 0;
                RefreshVirtualInterfaces(forceRefresh: false);
            }

            var allConns = SyncConnectionsSnapshot();
            long nowTick = Environment.TickCount64;

            // Group active connections (excluding TimeWait / Closed / DeleteTcb and PID 0 Idle) by AppKey
            var connsByApp = new Dictionary<string, List<ActiveConnectionInfo>>(StringComparer.OrdinalIgnoreCase);
            var metaByApp = new Dictionary<string, ProcessMetadata>(StringComparer.OrdinalIgnoreCase);

            foreach (var c in allConns)
            {
                if (c.ProcessId <= 0) continue;
                if (!IsActiveConnection(c)) continue;

                var meta = _metaCache.ResolvePid(c.ProcessId);
                metaByApp[meta.AppKey] = meta;
                if (!connsByApp.TryGetValue(meta.AppKey, out var list))
                {
                    list = new List<ActiveConnectionInfo>(8);
                    connsByApp[meta.AppKey] = list;
                }
                list.Add(c);
            }

            long sumAppDownSpeed = 0;
            long sumAppUpSpeed = 0;
            long sumAppDownBytes = 0;
            long sumAppUpBytes = 0;
            var snapshots = new List<RealtimeAppSnapshot>(Math.Max(16, metaByApp.Count));
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in _counters)
            {
                string key = kv.Key;
                var cnt = kv.Value;
                if (metaByApp.TryGetValue(key, out var richMeta))
                {
                    cnt.Meta = richMeta;
                }

                long downDelta = Interlocked.Exchange(ref cnt.DownBytes, 0);
                long upDelta = Interlocked.Exchange(ref cnt.UpBytes, 0);

                if (downDelta > 0 || upDelta > 0)
                {
                    sumAppDownBytes += downDelta;
                    sumAppUpBytes += upDelta;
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
                sumAppDownSpeed += downSpeed;
                sumAppUpSpeed += upSpeed;

                var rule = _store.FindMatchingRule(cnt.Meta.ExeName, cnt.Meta.ExePath);
                IReadOnlyList<ActiveConnectionInfo> connList = appConns ?? EmptyConnections;

                // Hide Idle (PID 0) when it has 0 traffic, and hide inactive 0-connection entries
                if (connList.Count > 0 || downSpeed > 0 || upSpeed > 0)
                {
                    if (!IsIdleProcess(cnt.Meta) || downSpeed > 0 || upSpeed > 0)
                    {
                        snapshots.Add(new RealtimeAppSnapshot(
                            cnt.Meta,
                            downSpeed,
                            upSpeed,
                            connList.Count,
                            rule,
                            connList));
                    }
                }
                seenKeys.Add(key);
            }

            foreach (var (key, appConns) in connsByApp)
            {
                if (seenKeys.Contains(key) || appConns.Count == 0) continue;
                var meta = metaByApp[key];
                if (IsIdleProcess(meta)) continue;
                var rule = _store.FindMatchingRule(meta.ExeName, meta.ExePath);
                snapshots.Add(new RealtimeAppSnapshot(
                    meta,
                    0,
                    0,
                    appConns.Count,
                    rule,
                    appConns));
            }

            // Compute de-duplicated total speed & physical daily totals from physical NICs when physical traffic is present
            long physDownDelta = Interlocked.Exchange(ref _physicalDownBytes, 0);
            long physUpDelta = Interlocked.Exchange(ref _physicalUpBytes, 0);

            long effectiveDown = physDownDelta > 0 ? physDownDelta : sumAppDownBytes;
            long effectiveUp = physUpDelta > 0 ? physUpDelta : sumAppUpBytes;
            if (effectiveDown > 0 || effectiveUp > 0)
            {
                _store.RecordPhysicalDailyTotals(effectiveDown, effectiveUp);
            }

            long physDownSpeed = (long)Math.Round(physDownDelta / elapsedSec);
            long physUpSpeed = (long)Math.Round(physUpDelta / elapsedSec);

            long totalDownSpeed = physDownDelta > 0 ? physDownSpeed : sumAppDownSpeed;
            long totalUpSpeed = physUpDelta > 0 ? physUpSpeed : sumAppUpSpeed;

            // Flush history every 180 seconds (3 minutes) + immediate flush on Dispose()
            _flushTickCounter++;
            if (_flushTickCounter >= 180)
            {
                _flushTickCounter = 0;
                _store.FlushHistoryIfDirty();
            }

            // Prune stale ProcessMetadataCache entries every 60 seconds
            _metaPruneTickCounter++;
            if (_metaPruneTickCounter >= 60)
            {
                _metaPruneTickCounter = 0;
                _metaCache.PruneStaleEntries();
            }

            // Put on-demand ShaperSession back to sleep if no blocked rules & no matching apps remain active
            var table = _ruleTable;
            if (Volatile.Read(ref _shaperActiveFlag) != 0 && table.All.Length > 0 && !table.HasBlockedRule)
            {
                if (HasAnyActiveProcessMatching(table))
                {
                    Volatile.Write(ref _shaperIdleTicks, 0);
                }
                else if (Interlocked.Increment(ref _shaperIdleTicks) >= ShaperIdleSleepSeconds)
                {
                    Volatile.Write(ref _shaperIdleTicks, 0);
                    RequestRebuildSessionsAsync();
                }
            }
            else
            {
                Volatile.Write(ref _shaperIdleTicks, 0);
            }

            var settings = _store.GetSettings();
            var monSession = _monitorSession;
            var shaperSession = _shaperSession;
            bool monActive = monSession?.IsRunning == true;
            bool shaperActive = shaperSession?.IsRunning == true;
            if (Volatile.Read(ref _shaperActiveFlag) != 0 &&
                shaperSession != null &&
                !shaperActive &&
                Monitor.TryEnter(_engineLifecycleLock))
            {
                try
                {
                    if (!_disposed &&
                        ReferenceEquals(_shaperSession, shaperSession) &&
                        !_shaperSession.IsRunning &&
                        Interlocked.Exchange(ref _shaperActiveFlag, 0) != 0)
                    {
                        Volatile.Write(ref _shaperRetryAfterTick, Environment.TickCount64 + ShaperRetryBackoffMs);
                    }
                }
                finally
                {
                    Monitor.Exit(_engineLifecycleLock);
                }
            }

            int ruleCount = table.All.Length;
            string driverErr = _lastDriverError;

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
                statusText = string.IsNullOrEmpty(driverErr)
                    ? "正在初始化内核引擎..."
                    : $"驱动加载失败: {driverErr}";
            }
            else if (ruleCount > 0 && shaperActive)
            {
                statusText = $"内核监控与限速运行中（{ruleCount} 条规则生效）";
            }
            else if (ruleCount > 0)
            {
                statusText = !string.IsNullOrEmpty(driverErr)
                    ? $"内核监控运行中 · 限速驱动异常: {driverErr}"
                    : $"内核实时监控运行中（{ruleCount} 条规则按需待命）";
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
        catch
        {
            // Keep background 1s tick resilient against transient errors
        }
        finally
        {
            Volatile.Write(ref _tickInFlight, 0);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeFlag, 1) != 0)
            return;
        _disposed = true;

        _store.RulesChanged -= OnRulesChanged;
        _store.SettingsChanged -= OnSettingsChanged;
        if (Interlocked.Exchange(ref _networkChangeSubscribed, 0) != 0)
        {
            try
            {
                System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            }
            catch
            {
                // Ignore best-effort unsubscribe errors during shutdown
            }
        }

        var timer = Interlocked.Exchange(ref _tickTimer, null);
        if (timer != null)
        {
            var done = new ManualResetEvent(false);
            if (!timer.Dispose(done) || done.WaitOne(2000))
            {
                done.Dispose();
            }
        }

        lock (_engineLifecycleLock)
        {
            var oldShaper = _shaperSession;
            _shaperSession = null;
            oldShaper?.Dispose();
            Volatile.Write(ref _shaperActiveFlag, 0);

            var oldMonitor = _monitorSession;
            _monitorSession = null;
            oldMonitor?.Dispose();
        }

        // Drain remaining sub-second per-app and physical NIC counters before final history flush
        try
        {
            long sumAppDownBytes = 0;
            long sumAppUpBytes = 0;
            foreach (var kv in _counters)
            {
                var cnt = kv.Value;
                long downDelta = Interlocked.Exchange(ref cnt.DownBytes, 0);
                long upDelta = Interlocked.Exchange(ref cnt.UpBytes, 0);
                if (downDelta > 0 || upDelta > 0)
                {
                    sumAppDownBytes += downDelta;
                    sumAppUpBytes += upDelta;
                    _store.RecordTraffic(
                        cnt.Meta.AppKey,
                        cnt.Meta.ExeName,
                        cnt.Meta.DisplayName,
                        cnt.Meta.ExePath,
                        downDelta,
                        upDelta);
                }
            }

            long physDownDelta = Interlocked.Exchange(ref _physicalDownBytes, 0);
            long physUpDelta = Interlocked.Exchange(ref _physicalUpBytes, 0);
            long effectiveDown = physDownDelta > 0 ? physDownDelta : sumAppDownBytes;
            long effectiveUp = physUpDelta > 0 ? physUpDelta : sumAppUpBytes;
            if (effectiveDown > 0 || effectiveUp > 0)
            {
                _store.RecordPhysicalDailyTotals(effectiveDown, effectiveUp);
            }
        }
        catch
        {
            // Never let shutdown counter drain block final history persistence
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
        private readonly Thread _flowThread;
        private readonly Thread _sniffThread;
        private volatile bool _closed;
        private int _disposeStarted;
        private int _workerExited;

        public bool IsRunning => !_closed && Volatile.Read(ref _workerExited) == 0;

        private MonitorSession(TrafficEngine owner, IntPtr flowHandle, IntPtr sniffHandle)
        {
            _owner = owner;
            _flowHandle = flowHandle;
            _sniffHandle = sniffHandle;

            _flowThread = new Thread(FlowLoop) { IsBackground = true, Name = "WinDivert-Flow", Priority = ThreadPriority.Highest };
            _sniffThread = new Thread(SniffLoop) { IsBackground = true, Name = "WinDivert-Sniff", Priority = ThreadPriority.AboveNormal };
            _flowThread.Start();
            _sniffThread.Start();
        }

        public static MonitorSession? TryStart(TrafficEngine owner, out string error)
        {
            error = "";
            ulong sniffFlags = WinDivertNative.WINDIVERT_FLAG_SNIFF | WinDivertNative.WINDIVERT_FLAG_RECV_ONLY;
            IntPtr flowHandle = IntPtr.Zero;
            IntPtr sniffHandle = IntPtr.Zero;

            try
            {
                flowHandle = WinDivertNative.WinDivertOpen(
                    "!loopback and (protocol == 6 or protocol == 17)",
                    WinDivertLayer.Flow,
                    0,
                    sniffFlags);
                if (flowHandle == IntPtr.Zero || flowHandle == WinDivertNative.INVALID_HANDLE_VALUE)
                {
                    int err = Marshal.GetLastWin32Error();
                    error = $"WinDivert Flow 错误码 {err}";
                    return null;
                }

                WinDivertNative.WinDivertSetParam(flowHandle, WinDivertParam.QueueLength, 16384);

                sniffHandle = WinDivertNative.WinDivertOpen(
                    "!loopback and !impostor and (tcp or udp)",
                    WinDivertLayer.Network,
                    -100,
                    sniffFlags);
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
            catch (Exception ex)
            {
                if (sniffHandle != IntPtr.Zero && sniffHandle != WinDivertNative.INVALID_HANDLE_VALUE)
                {
                    try { WinDivertNative.WinDivertClose(sniffHandle); } catch { }
                }
                if (flowHandle != IntPtr.Zero && flowHandle != WinDivertNative.INVALID_HANDLE_VALUE)
                {
                    try { WinDivertNative.WinDivertClose(flowHandle); } catch { }
                }
                error = $"WinDivert 加载异常: {ex.GetType().Name} ({ex.Message})";
                return null;
            }
        }

        private unsafe void FlowLoop()
        {
            try
            {
                while (!_closed)
                {
                    if (!WinDivertNative.WinDivertRecv(_flowHandle, null, 0, out _, out var addr))
                    {
                        if (_closed) break;
                        int err = Marshal.GetLastWin32Error();
                        if (err == 995 || err == 6 || err == 232) break;
                        continue;
                    }

                    bool isIPv6 = addr.IPv6;
                    WinDivertDataFlow* pFlow = &addr.Flow;
                    UInt128 localIp = ExtractFlowAddress(pFlow->LocalAddr, isIPv6);
                    UInt128 remoteIp = ExtractFlowAddress(pFlow->RemoteAddr, isIPv6);

                    _owner.OnFlowEvent(
                        addr.Event,
                        pFlow->Protocol,
                        isIPv6,
                        localIp,
                        pFlow->LocalPort,
                        remoteIp,
                        pFlow->RemotePort,
                        (int)pFlow->ProcessId);
                }
            }
            catch (Exception ex)
            {
                if (!_closed)
                    _owner._lastDriverError = $"Flow 线程异常: {ex.GetType().Name}";
            }
            finally
            {
                Interlocked.Exchange(ref _workerExited, 1);
            }
        }

        private unsafe void SniffLoop()
        {
            try
            {
                byte[] buffer = new byte[PacketBufferSize];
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
                            _owner.OnSniffedPacket(
                                new ReadOnlySpan<byte>(buffer, 0, (int)recvLen),
                                addr.Outbound,
                                addr.Network.IfIdx);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_closed)
                    _owner._lastDriverError = $"Sniff 线程异常: {ex.GetType().Name}";
            }
            finally
            {
                Interlocked.Exchange(ref _workerExited, 1);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
                return;

            _closed = true;
            try { WinDivertNative.WinDivertShutdown(_flowHandle, WinDivertShutdown.Recv); } catch { }
            try { WinDivertNative.WinDivertShutdown(_sniffHandle, WinDivertShutdown.Recv); } catch { }

            _flowThread.Join(2000);
            _sniffThread.Join(2000);

            try { WinDivertNative.WinDivertShutdown(_flowHandle, WinDivertShutdown.Both); } catch { }
            try { WinDivertNative.WinDivertShutdown(_sniffHandle, WinDivertShutdown.Both); } catch { }
            try { WinDivertNative.WinDivertClose(_flowHandle); } catch { }
            try { WinDivertNative.WinDivertClose(_sniffHandle); } catch { }
        }
    }

    // =========================================================================
    // Active Packet Shaper / Blocker Session (Per-Rule FIFO Pacer + Graceful Drain)
    // =========================================================================
    private sealed class ShaperSession : IDisposable
    {
        private const int MaxPerRuleQueue = 512;
        private const int MaxTotalQueuedPackets = 4096;
        private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x00000002;
        private const uint TIMER_ALL_ACCESS = 0x001F0003;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeWaitHandle CreateWaitableTimerExW(
            IntPtr lpTimerAttributes,
            string? lpTimerName,
            uint dwFlags,
            uint dwDesiredAccess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWaitableTimer(
            SafeWaitHandle hTimer,
            ref long pDueTime,
            int lPeriod,
            IntPtr pfnCompletionRoutine,
            IntPtr lpArgToCompletionRoutine,
            [MarshalAs(UnmanagedType.Bool)] bool fResume);

        private sealed class NativeWaitHandle : WaitHandle
        {
            public NativeWaitHandle(SafeWaitHandle handle)
            {
                SafeWaitHandle = handle;
            }
        }

        private readonly struct RuleQueueKey : IEquatable<RuleQueueKey>
        {
            public readonly string RuleId;
            public readonly bool IsOutbound;

            public RuleQueueKey(string ruleId, bool isOutbound)
            {
                RuleId = ruleId;
                IsOutbound = isOutbound;
            }

            public bool Equals(RuleQueueKey other)
                => IsOutbound == other.IsOutbound &&
                   string.Equals(RuleId, other.RuleId, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object? obj)
                => obj is RuleQueueKey other && Equals(other);

            public override int GetHashCode()
                => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(RuleId), IsOutbound);
        }

        private readonly struct DelayedPacket
        {
            public readonly byte[] RentedBuffer;
            public readonly int Length;
            public readonly WinDivertAddress Addr;
            public readonly long ReleaseTicks;

            public DelayedPacket(byte[] rentedBuffer, int length, WinDivertAddress addr, long releaseTicks)
            {
                RentedBuffer = rentedBuffer;
                Length = length;
                Addr = addr;
                ReleaseTicks = releaseTicks;
            }
        }

        private sealed class RuleFifoQueue
        {
            public readonly Queue<DelayedPacket> Packets = new(32);
            public long TailReleaseTicks;
            public int InFlightSendCount;
        }

        private readonly TrafficEngine _owner;
        private readonly IntPtr _handle;
        private readonly object _sendGate = new();
        private readonly object _queueGate = new();
        private readonly Dictionary<RuleQueueKey, RuleFifoQueue> _ruleQueues = new();
        private int _totalQueuedCount;
        private long _nextWakeTicks = long.MaxValue;

        private readonly AutoResetEvent _pacerWake = new(false);
        private readonly NativeWaitHandle? _highResTimer;
        private readonly WaitHandle[]? _pacerWaitHandles;

        private readonly Thread _recvThread;
        private readonly Thread _pacerThread;
        private volatile bool _draining;
        private volatile bool _closed;
        private int _disposeStarted;
        private int _handleClosed;
        private int _abnormalShutdown;
        private int _recvExited;
        private int _pacerExited;
        private int _workerExited;

        public string Filter { get; }
        public bool IsRunning => !_draining && !_closed && Volatile.Read(ref _workerExited) == 0;

        private ShaperSession(TrafficEngine owner, IntPtr handle, string filter)
        {
            _owner = owner;
            _handle = handle;
            Filter = filter;

            try
            {
                var hTimer = CreateWaitableTimerExW(IntPtr.Zero, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
                if (!hTimer.IsInvalid)
                {
                    _highResTimer = new NativeWaitHandle(hTimer);
                    _pacerWaitHandles = new WaitHandle[] { _pacerWake, _highResTimer };
                }
                else
                {
                    hTimer.Dispose();
                }
            }
            catch
            {
                // Fallback transparently to AutoResetEvent on older Windows builds
                _highResTimer = null;
                _pacerWaitHandles = null;
            }

            _recvThread = new Thread(RecvLoop) { IsBackground = true, Name = "WinDivert-ShaperRecv", Priority = ThreadPriority.Highest };
            _pacerThread = new Thread(PacerLoop) { IsBackground = true, Name = "WinDivert-ShaperPacer", Priority = ThreadPriority.AboveNormal };
            _recvThread.Start();
            _pacerThread.Start();
        }

        public static ShaperSession? TryStart(TrafficEngine owner, string filter, out string error)
        {
            error = "";
            IntPtr handle = IntPtr.Zero;
            try
            {
                handle = WinDivertNative.WinDivertOpen(filter, WinDivertLayer.Network, 100, 0);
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
            catch (Exception ex)
            {
                if (handle != IntPtr.Zero && handle != WinDivertNative.INVALID_HANDLE_VALUE)
                {
                    try { WinDivertNative.WinDivertClose(handle); } catch { }
                }
                error = $"WinDivert Shaper 加载异常: {ex.GetType().Name} ({ex.Message})";
                return null;
            }
        }

        private unsafe void SafeSend(byte* pData, uint len, in WinDivertAddress addr)
        {
            lock (_sendGate)
            {
                if (_closed || Volatile.Read(ref _handleClosed) != 0)
                    return;
                WinDivertNative.WinDivertSend(_handle, pData, len, out _, in addr);
            }
        }

        private void CloseHandleSafely()
        {
            if (Interlocked.Exchange(ref _handleClosed, 1) == 0)
            {
                try { WinDivertNative.WinDivertShutdown(_handle, WinDivertShutdown.Both); } catch { }
                lock (_sendGate)
                {
                    try { WinDivertNative.WinDivertClose(_handle); } catch { }
                }
            }
        }

        private void DrainRuleQueuesUnderLock()
        {
            lock (_queueGate)
            {
                foreach (var q in _ruleQueues.Values)
                {
                    while (q.Packets.Count > 0)
                    {
                        var pkt = q.Packets.Dequeue();
                        ArrayPool<byte>.Shared.Return(pkt.RentedBuffer);
                    }
                }
                _ruleQueues.Clear();
                _totalQueuedCount = 0;
            }
        }

        private unsafe void RecvLoop()
        {
            try
            {
                byte[] buffer = new byte[PacketBufferSize];
                fixed (byte* pBuf = buffer)
                {
                    while (!_closed)
                    {
                        if (!WinDivertNative.WinDivertRecv(_handle, pBuf, (uint)buffer.Length, out uint recvLen, out var addr))
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == 232 || err == 995 || err == 6 || _closed) // ERROR_NO_DATA / ABORTED / INVALID_HANDLE
                                break;
                            if (_draining)
                                break;
                            continue;
                        }

                        if (recvLen == 0)
                            continue;

                        var packetSpan = new ReadOnlySpan<byte>(buffer, 0, (int)recvLen);

                        // Graceful drain: reinject every remaining non-blocked packet immediately until ERROR_NO_DATA
                        if (_draining)
                        {
                            if (!_owner.IsPacketBlocked(packetSpan, addr.Outbound))
                            {
                                SafeSend(pBuf, recvLen, in addr);
                            }
                            continue;
                        }

                        var ctx = _owner.EvaluateShaperForPacket(packetSpan, addr.Outbound);
                        if (ctx.IsBlocked)
                        {
                            // Intentionally dropped (blocked app)
                            continue;
                        }

                        if (ctx.Bucket == null || ctx.RuleId == null)
                        {
                            // Unthrottled packet or pure TCP control packet -> send immediately
                            SafeSend(pBuf, recvLen, in addr);
                            continue;
                        }

                        var queueKey = new RuleQueueKey(ctx.RuleId, addr.Outbound);

                        // Check per-rule FIFO backlog (queued OR currently in-flight in PacerLoop) & capacity BEFORE debiting tokens
                        bool hasBacklog;
                        bool queueFull;
                        lock (_queueGate)
                        {
                            if (_ruleQueues.TryGetValue(queueKey, out var existingQ))
                            {
                                hasBacklog = existingQ.Packets.Count > 0 || existingQ.InFlightSendCount > 0;
                                queueFull = existingQ.Packets.Count >= MaxPerRuleQueue || _totalQueuedCount >= MaxTotalQueuedPackets;
                            }
                            else
                            {
                                hasBacklog = false;
                                queueFull = _totalQueuedCount >= MaxTotalQueuedPackets;
                            }
                        }

                        if (queueFull)
                        {
                            // Queue full: tail-drop without debiting tokens
                            continue;
                        }

                        long nowTicks = Stopwatch.GetTimestamp();
                        var decision = ctx.Bucket.EvaluatePacket((int)recvLen, nowTicks);
                        if (decision.Action == ShaperAction.Drop)
                        {
                            continue;
                        }

                        // Send directly ONLY when bucket says SendNow AND this rule's FIFO queue is empty
                        // (prevents out-of-order TCP overtaking!)
                        if (decision.Action == ShaperAction.SendNow && !hasBacklog)
                        {
                            SafeSend(pBuf, recvLen, in addr);
                            continue;
                        }

                        // Enqueue behind per-rule FIFO using ArrayPool<byte>.Shared (zero per-packet heap churn)
                        byte[] rented = ArrayPool<byte>.Shared.Rent((int)recvLen);
                        Buffer.BlockCopy(buffer, 0, rented, 0, (int)recvLen);

                        bool shouldWake = false;
                        bool enqueued = false;
                        bool sendImmediatelyDuringDrain = false;

                        lock (_queueGate)
                        {
                            if (_draining || _closed)
                            {
                                sendImmediatelyDuringDrain = !_closed;
                            }
                            else
                            {
                                if (!_ruleQueues.TryGetValue(queueKey, out var q))
                                {
                                    q = new RuleFifoQueue();
                                    _ruleQueues[queueKey] = q;
                                }

                                if (q.Packets.Count < MaxPerRuleQueue && _totalQueuedCount < MaxTotalQueuedPackets)
                                {
                                    long releaseTicks = decision.ReleaseTimestampTicks;
                                    if (q.Packets.Count > 0 && releaseTicks < q.TailReleaseTicks)
                                    {
                                        releaseTicks = q.TailReleaseTicks;
                                    }

                                    q.Packets.Enqueue(new DelayedPacket(rented, (int)recvLen, addr, releaseTicks));
                                    q.TailReleaseTicks = releaseTicks;
                                    _totalQueuedCount++;
                                    enqueued = true;

                                    if (_totalQueuedCount == 1 || releaseTicks < _nextWakeTicks)
                                    {
                                        _nextWakeTicks = releaseTicks;
                                        shouldWake = true;
                                    }
                                }
                            }
                        }

                        if (!enqueued)
                        {
                            ArrayPool<byte>.Shared.Return(rented);
                            if (sendImmediatelyDuringDrain)
                            {
                                SafeSend(pBuf, recvLen, in addr);
                            }
                            else
                            {
                                ctx.Bucket.RefundTokens((int)recvLen);
                            }
                        }
                        else if (shouldWake)
                        {
                            try { _pacerWake.Set(); } catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_draining && !_closed)
                    _owner._lastDriverError = $"Shaper Recv 异常: {ex.GetType().Name}";
            }
            finally
            {
                bool abnormalExit = !_draining && !_closed;
                if (abnormalExit)
                {
                    // Abort WinDivert so kernel packets are never trapped if RecvLoop dies unexpectedly
                    Interlocked.Exchange(ref _abnormalShutdown, 1);
                    _closed = true;
                    try { _pacerWake.Set(); } catch { }
                    try { WinDivertNative.WinDivertShutdown(_handle, WinDivertShutdown.Both); } catch { }
                }

                Interlocked.Exchange(ref _recvExited, 1);
                Interlocked.Exchange(ref _workerExited, 1);

                // Only close the handle once PacerLoop has also exited; otherwise Dispose() closes after joins
                if (Volatile.Read(ref _abnormalShutdown) != 0 && Volatile.Read(ref _pacerExited) != 0)
                {
                    CloseHandleSafely();
                }
            }
        }

        private unsafe void PacerLoop()
        {
            var readyBatch = new List<DelayedPacket>(64);
            var inFlightByKey = new List<(RuleQueueKey Key, int Count)>(16);
            var emptyKeys = new List<RuleQueueKey>(8);

            try
            {
                while (!_closed)
                {
                    readyBatch.Clear();
                    inFlightByKey.Clear();
                    emptyKeys.Clear();

                    bool drainingNow = _draining;
                    long earliestReleaseTicks = long.MaxValue;
                    long now = Stopwatch.GetTimestamp();

                    lock (_queueGate)
                    {
                        foreach (var (key, q) in _ruleQueues)
                        {
                            bool blockedNow = _owner.IsRuleCurrentlyBlocked(key.RuleId);
                            int movedCount = 0;

                            if (drainingNow)
                            {
                                while (q.Packets.Count > 0)
                                {
                                    var pkt = q.Packets.Dequeue();
                                    _totalQueuedCount--;
                                    if (blockedNow)
                                    {
                                        ArrayPool<byte>.Shared.Return(pkt.RentedBuffer);
                                    }
                                    else
                                    {
                                        readyBatch.Add(pkt);
                                        movedCount++;
                                    }
                                }
                            }
                            else if (blockedNow)
                            {
                                // Rule was switched to Block while packets were queued: drop immediately
                                while (q.Packets.Count > 0)
                                {
                                    var pkt = q.Packets.Dequeue();
                                    _totalQueuedCount--;
                                    ArrayPool<byte>.Shared.Return(pkt.RentedBuffer);
                                }
                            }
                            else
                            {
                                while (q.Packets.Count > 0 && q.Packets.Peek().ReleaseTicks <= now)
                                {
                                    readyBatch.Add(q.Packets.Dequeue());
                                    _totalQueuedCount--;
                                    movedCount++;
                                }

                                if (q.Packets.Count > 0)
                                {
                                    long headTicks = q.Packets.Peek().ReleaseTicks;
                                    if (headTicks < earliestReleaseTicks)
                                        earliestReleaseTicks = headTicks;
                                }
                            }

                            if (movedCount > 0)
                            {
                                q.InFlightSendCount += movedCount;
                                inFlightByKey.Add((key, movedCount));
                            }

                            if (q.Packets.Count == 0 && q.InFlightSendCount == 0)
                            {
                                emptyKeys.Add(key);
                            }
                        }

                        for (int i = 0; i < emptyKeys.Count; i++)
                        {
                            _ruleQueues.Remove(emptyKeys[i]);
                        }

                        _nextWakeTicks = earliestReleaseTicks;
                    }

                    // Reinject every ready packet outside _queueGate, guaranteeing buffer return
                    // and InFlightSendCount decrement even if an exception occurs mid-batch.
                    if (readyBatch.Count > 0)
                    {
                        int nextReturnIdx = 0;
                        try
                        {
                            for (int i = 0; i < readyBatch.Count; i++)
                            {
                                var pkt = readyBatch[i];
                                try
                                {
                                    if (!_closed)
                                    {
                                        fixed (byte* p = pkt.RentedBuffer)
                                        {
                                            SafeSend(p, (uint)pkt.Length, in pkt.Addr);
                                        }
                                    }
                                }
                                finally
                                {
                                    nextReturnIdx = i + 1;
                                    ArrayPool<byte>.Shared.Return(pkt.RentedBuffer);
                                }
                            }
                        }
                        finally
                        {
                            for (int j = nextReturnIdx; j < readyBatch.Count; j++)
                            {
                                ArrayPool<byte>.Shared.Return(readyBatch[j].RentedBuffer);
                            }

                            if (inFlightByKey.Count > 0)
                            {
                                lock (_queueGate)
                                {
                                    for (int i = 0; i < inFlightByKey.Count; i++)
                                    {
                                        var (key, count) = inFlightByKey[i];
                                        if (_ruleQueues.TryGetValue(key, out var q))
                                        {
                                            q.InFlightSendCount = Math.Max(0, q.InFlightSendCount - count);
                                            if (q.Packets.Count == 0 && q.InFlightSendCount == 0)
                                            {
                                                _ruleQueues.Remove(key);
                                            }
                                            else if (q.Packets.Count > 0)
                                            {
                                                long headTicks = q.Packets.Peek().ReleaseTicks;
                                                if (headTicks < earliestReleaseTicks)
                                                    earliestReleaseTicks = headTicks;
                                            }
                                        }
                                    }

                                    if (_nextWakeTicks < earliestReleaseTicks)
                                        earliestReleaseTicks = _nextWakeTicks;
                                    else if (earliestReleaseTicks < _nextWakeTicks)
                                        _nextWakeTicks = earliestReleaseTicks;
                                }
                            }
                        }
                    }

                    if (drainingNow)
                    {
                        // All queued packets flushed and reinjected cleanly
                        break;
                    }

                    if (earliestReleaseTicks == long.MaxValue)
                    {
                        _pacerWake.WaitOne(50);
                        continue;
                    }

                    long remTicks = earliestReleaseTicks - Stopwatch.GetTimestamp();
                    if (remTicks <= 0)
                        continue;

                    if (_highResTimer != null && _pacerWaitHandles != null)
                    {
                        // 100-nanosecond relative intervals (negative = relative), ~1ms precision without 15.6ms jitter
                        double rem100Ns = ((double)remTicks * 10_000_000.0) / Stopwatch.Frequency;
                        long dueTime = -Math.Clamp((long)rem100Ns, 1_000L, 500_000L);
                        if (SetWaitableTimer(_highResTimer.SafeWaitHandle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                        {
                            WaitHandle.WaitAny(_pacerWaitHandles, 60);
                            continue;
                        }
                    }

                    double remMs = ((double)remTicks * 1000.0) / Stopwatch.Frequency;
                    int waitMs = Math.Clamp((int)Math.Ceiling(remMs), 1, 50);
                    _pacerWake.WaitOne(waitMs);
                }
            }
            catch (Exception ex)
            {
                if (!_draining && !_closed)
                    _owner._lastDriverError = $"Shaper Pacer 异常: {ex.GetType().Name}";
            }
            finally
            {
                bool abnormalExit = !_draining && !_closed;
                if (abnormalExit)
                {
                    // Set _closed and shutdown WinDivert BEFORE draining _ruleQueues so RecvLoop cannot
                    // enqueue additional rented buffers after we drain.
                    Interlocked.Exchange(ref _abnormalShutdown, 1);
                    _closed = true;
                    try { WinDivertNative.WinDivertShutdown(_handle, WinDivertShutdown.Both); } catch { }
                }

                // Return any remaining rented buffers defensively on exit
                DrainRuleQueuesUnderLock();

                Interlocked.Exchange(ref _pacerExited, 1);
                Interlocked.Exchange(ref _workerExited, 1);

                // NEVER call WinDivertClose(_handle) while _recvThread may still be alive;
                // only close if _recvThread has already exited, otherwise Dispose() closes after joins.
                if (Volatile.Read(ref _abnormalShutdown) != 0 && Volatile.Read(ref _recvExited) != 0)
                {
                    CloseHandleSafely();
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
                return;

            // Step 1: Signal graceful drain and stop receiving new packets while keeping WinDivertSend open
            _draining = true;
            try { _pacerWake.Set(); } catch { }
            try { WinDivertNative.WinDivertShutdown(_handle, WinDivertShutdown.Recv); } catch { }

            // Step 2: Wait cleanly for RecvLoop to drain until ERROR_NO_DATA (232) and PacerLoop to flush all queues
            bool recvJoined = _recvThread.Join(2000);
            bool pacerJoined = _pacerThread.Join(2000);

            // Step 3: Abort both directions so any lagging worker unblocks before closing handle
            _closed = true;
            try { _pacerWake.Set(); } catch { }
            try { WinDivertNative.WinDivertShutdown(_handle, WinDivertShutdown.Both); } catch { }

            if (!recvJoined) recvJoined = _recvThread.Join(500);
            if (!pacerJoined) pacerJoined = _pacerThread.Join(500);

            // Step 4: Close WinDivert handle and defensively drain any remaining queued buffers
            CloseHandleSafely();
            DrainRuleQueuesUnderLock();

            // Step 5: Dispose wait handles ONLY when both worker threads have exited
            if (recvJoined && pacerJoined)
            {
                try { _pacerWake.Dispose(); } catch { }
                try { _highResTimer?.Dispose(); } catch { }
            }
        }
    }
}
