using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;

namespace NetFlowGlass.Services;

public sealed class ProcessMetadataCache : IDisposable
{
    private const int ERROR_ACCESS_DENIED = 5;
    private const int ERROR_INVALID_PARAMETER = 87;
    private const int ERROR_RESOURCE_DATA_NOT_FOUND = 1812;
    private const int ERROR_RESOURCE_TYPE_NOT_FOUND = 1813;
    private const int ERROR_RESOURCE_NAME_NOT_FOUND = 1814;

    private const long PidCacheTtlMs = 20_000;
    private const long ExitedGraceCacheTtlMs = 2_000;
    private const long ExitedGraceWindowMs = 5_000;
    private const long PathExistsTtlMs = 60_000;
    private const long LivePathGraceMs = 60_000;
    private const long NegativeIconRetryMs = 30_000;
    private const long PidPruneStaleMs = 5 * 60 * 1000;
    private const long LastKnownPidPruneMs = 15_000;
    private const int MaxCachedPathsAndIcons = 512;
    private const int EnrichQueueCapacity = 256;

    private sealed record PidCacheEntry(
        ProcessMetadata Meta,
        long CreationTimeFt,
        long CachedTickMs,
        bool ExitedGrace);

    private sealed record PathCacheEntry(
        ProcessMetadata Meta,
        bool IsEnriched,
        bool FileExists,
        long ExistsCheckedTickMs,
        long LastUsedTickMs,
        long IconRetryAfterTickMs,
        long LastLiveTickMs);

    private sealed record IconCacheEntry(
        ImageSource Icon,
        bool IsNegative,
        long CachedTickMs,
        long LastUsedTickMs);

    private readonly ConcurrentDictionary<int, PidCacheEntry> _pidCache = new();
    private readonly ConcurrentDictionary<int, (ProcessMetadata Meta, long LastSeenTickMs)> _lastKnownPidMeta = new();
    private readonly ConcurrentDictionary<string, PathCacheEntry> _pathCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IconCacheEntry> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _enqueuedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly BlockingCollection<string> _enrichQueue = new(EnrichQueueCapacity);
    private readonly Thread _enrichWorker;

    private readonly ImageSource _defaultAppIcon;
    private readonly ImageSource _systemKernelIcon;
    private readonly ImageSource _serviceAppIcon;
    private readonly ImageSource _invalidAppIcon;

    private readonly ProcessMetadata _idleMeta;
    private readonly ProcessMetadata _systemMeta;
    private readonly ProcessMetadata _unknownMeta;

    private int _disposeFlag;

    public ProcessMetadataCache()
    {
        _defaultAppIcon = CreateDefaultWindowIcon();
        _systemKernelIcon = CreateSystemKernelIcon();
        _serviceAppIcon = CreateServiceAppIcon();
        _invalidAppIcon = CreateInvalidDocIcon();

        _idleMeta = new ProcessMetadata("sys:idle", "Idle", "Idle", "", AppCategory.SystemApp, _systemKernelIcon);
        _systemMeta = new ProcessMetadata("sys:system", "System", "System", "", AppCategory.SystemApp, _systemKernelIcon);
        _unknownMeta = new ProcessMetadata("name:unknown", "Unknown", "未知程序", "", AppCategory.InvalidApp, _invalidAppIcon);

        _enrichWorker = new Thread(EnrichmentWorkerLoop)
        {
            IsBackground = true,
            Name = "ProcessMetadata-Enrich",
            Priority = ThreadPriority.BelowNormal,
        };
        _enrichWorker.Start();
    }

    public ImageSource DefaultAppIcon => _defaultAppIcon;
    public ImageSource SystemKernelIcon => _systemKernelIcon;
    public ImageSource ServiceAppIcon => _serviceAppIcon;
    public ImageSource InvalidAppIcon => _invalidAppIcon;

    /// <summary>
    /// 100% Disk-Free, Shell-Free, FileVersionInfo-Free, and Icon-Free hot-path PID resolver.
    /// Safe to invoke directly from highest-priority WinDivert packet threads.
    /// </summary>
    public ProcessMetadata ResolvePidHotPath(int pid)
    {
        if (pid == 0) return _idleMeta;
        if (pid == 4) return _systemMeta;
        if (pid < 0) return _unknownMeta;

        long now = Environment.TickCount64;
        if (_pidCache.TryGetValue(pid, out var cached))
        {
            long ttl = cached.ExitedGrace ? ExitedGraceCacheTtlMs : PidCacheTtlMs;
            if ((now - cached.CachedTickMs) < ttl)
            {
                var currentMeta = OverlayPathCacheInMemory(cached.Meta, now, isLive: !cached.ExitedGrace);
                if (!cached.ExitedGrace && !string.IsNullOrEmpty(currentMeta.ExePath))
                {
                    TouchLastKnownPid(pid, currentMeta, now);
                }
                return currentMeta;
            }
        }

        return ResolveAndCachePidHotPath(pid, now);
    }

    /// <summary>
    /// Called once per WinDivertEvent.FlowEstablished to detect PID reuse (~0ms latency)
    /// without touching disk or Shell APIs.
    /// </summary>
    public void VerifyOrRefreshPidOnNewFlow(int pid)
    {
        if (pid <= 4 || Volatile.Read(ref _disposeFlag) != 0)
            return;

        long now = Environment.TickCount64;
        bool ok = IpHelperNative.TryGetProcessIdentity(pid, out string? exePath, out long creationFt, out int err);
        if (!ok && err == ERROR_ACCESS_DENIED)
        {
            exePath = IpHelperNative.TryGetProcessPathViaNtQuery(pid);
        }

        bool processDead = !ok && string.IsNullOrWhiteSpace(exePath) && err == ERROR_INVALID_PARAMETER;
        bool confirmedAlive = ok || !string.IsNullOrWhiteSpace(exePath);

        if (_pidCache.TryGetValue(pid, out var cached))
        {
            if (processDead)
            {
                // Process already exited: never extend a dead PID with ExitedGrace=false / fresh 20s TTL.
                // Mark ExitedGrace=true (2s TTL) if it was still live, or leave existing short TTL untouched.
                if (!cached.ExitedGrace)
                {
                    var currentMeta = OverlayPathCacheInMemory(cached.Meta, now, isLive: false);
                    _pidCache.TryUpdate(
                        pid,
                        new PidCacheEntry(currentMeta, cached.CreationTimeFt, now, ExitedGrace: true),
                        cached);
                }
                return;
            }

            bool creationChanged = creationFt != 0 && cached.CreationTimeFt != 0 && cached.CreationTimeFt != creationFt;
            bool pathChanged = !string.IsNullOrWhiteSpace(exePath) &&
                               !string.Equals(cached.Meta.ExePath, exePath, StringComparison.OrdinalIgnoreCase);

            if (creationChanged || pathChanged)
            {
                // PID was reused by a different process: evict both caches so trailing grace never credits the old app
                _pidCache.TryRemove(pid, out _);
                _lastKnownPidMeta.TryRemove(pid, out _);
            }
            else if (!cached.ExitedGrace && confirmedAlive)
            {
                // Same process confirmed alive; refresh timestamps cleanly
                var currentMeta = OverlayPathCacheInMemory(cached.Meta, now, isLive: true);
                _pidCache[pid] = new PidCacheEntry(
                    currentMeta,
                    creationFt != 0 ? creationFt : cached.CreationTimeFt,
                    now,
                    ExitedGrace: false);
                if (!string.IsNullOrEmpty(currentMeta.ExePath))
                    TouchLastKnownPid(pid, currentMeta, now);
                return;
            }
            else if (!confirmedAlive)
            {
                // Inconclusive transient lookup error: preserve existing entry without extending or dropping it
                return;
            }
            else
            {
                // Exited->reborn PID: clear stale grace records before caching the new process
                _pidCache.TryRemove(pid, out _);
                _lastKnownPidMeta.TryRemove(pid, out _);
            }
        }
        else if (processDead)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var meta = GetOrBuildLightweightPathMeta(exePath, now);
            _pidCache[pid] = new PidCacheEntry(meta, creationFt, now, ExitedGrace: false);
            _lastKnownPidMeta[pid] = (meta, now);
        }
    }

    /// <summary>
    /// Resolves a PID for UI / 1s ticks / diagnostics by running the non-blocking hot path
    /// and overlaying any enriched metadata/icon already available in _pathCache.
    /// </summary>
    public ProcessMetadata ResolvePid(int pid)
    {
        var meta = ResolvePidHotPath(pid);
        if (string.IsNullOrWhiteSpace(meta.ExePath))
            return meta;

        long now = Environment.TickCount64;
        if (_pathCache.TryGetValue(meta.ExePath, out var entry))
        {
            if (now - entry.LastUsedTickMs > 5_000)
            {
                _pathCache.TryUpdate(meta.ExePath, entry with { LastUsedTickMs = now }, entry);
            }

            if (!entry.IsEnriched ||
                (entry.IconRetryAfterTickMs != 0 && now >= entry.IconRetryAfterTickMs))
            {
                EnqueueForEnrichment(meta.ExePath);
            }

            return entry.Meta;
        }

        return meta;
    }

    public ProcessMetadata ResolveByPath(string exePath, bool checkFileExists)
    {
        if (string.IsNullOrWhiteSpace(exePath))
            return _unknownMeta;

        long now = Environment.TickCount64;
        _pathCache.TryGetValue(exePath, out var cached);
        bool hasLivePid = HasLivePidForPath(exePath, now);
        bool inLiveGrace = IsWithinLiveGrace(cached, now);
        bool protectAsLive = hasLivePid || inLiveGrace;

        if (cached != null && cached.IsEnriched)
        {
            bool existsValid = !checkFileExists || (now - cached.ExistsCheckedTickMs) < PathExistsTtlMs;

            if (cached.FileExists && existsValid)
            {
                if (hasLivePid && (cached.LastLiveTickMs == long.MinValue || (now - cached.LastLiveTickMs) > 5_000))
                {
                    var touched = cached with { LastLiveTickMs = now, LastUsedTickMs = now };
                    if (_pathCache.TryUpdate(exePath, touched, cached))
                        cached = touched;
                }
                MaybeTouchOrRetryNegativePath(exePath, cached, now);
                return cached.Meta;
            }

            if (!cached.FileExists && !protectAsLive && existsValid)
            {
                MaybeTouchOrRetryNegativePath(exePath, cached, now);
                return cached.Meta;
            }

            // Existence TTL expired (>60s) OR a previously-missing entry now has a live PID:
            // Live ACL-restricted binaries (e.g. verge-mihomo.exe, avp.exe) must NEVER be downgraded to InvalidApp.
            bool existsNow = protectAsLive || SafeFileExists(exePath);
            if (existsNow == cached.FileExists)
            {
                var refreshed = cached with
                {
                    ExistsCheckedTickMs = now,
                    LastUsedTickMs = now,
                    LastLiveTickMs = hasLivePid ? now : cached.LastLiveTickMs,
                };
                if (_pathCache.TryUpdate(exePath, refreshed, cached))
                    cached = refreshed;
                MaybeTouchOrRetryNegativePath(exePath, cached, now);
                return cached.Meta;
            }

            // File existence flipped (deleted or restored)
            if (!existsNow)
            {
                long finishTick = Environment.TickCount64;
                if (HasLivePidForPath(exePath, finishTick))
                {
                    return cached.Meta;
                }

                var catMissing = FormatUtils.ClassifyExecutable(
                    exeName: cached.Meta.ExeName,
                    exePath: exePath,
                    checkFileExists: true,
                    knownFileExists: false);
                var missingIcon = GetFallbackIcon(catMissing, isMissingFile: true);
                var missingMeta = cached.Meta with { Category = catMissing, Icon = missingIcon };
                var missingEntry = new PathCacheEntry(
                    missingMeta,
                    IsEnriched: true,
                    FileExists: false,
                    ExistsCheckedTickMs: finishTick,
                    LastUsedTickMs: finishTick,
                    IconRetryAfterTickMs: 0,
                    LastLiveTickMs: cached.LastLiveTickMs);
                if (!_pathCache.TryUpdate(exePath, missingEntry, cached) &&
                    _pathCache.TryGetValue(exePath, out var concurrent) &&
                    concurrent.FileExists)
                {
                    return concurrent.Meta;
                }
                return missingMeta;
            }
        }

        return BuildEnrichedPathMetadata(
            exePath,
            checkFileExists,
            protectAsLive: protectAsLive,
            refreshLiveTick: hasLivePid,
            now);
    }

    public ProcessMetadata ResolveFromStored(
        string appKey,
        string exeName,
        string displayName,
        string exePath,
        bool checkFileExists = true)
    {
        if (string.Equals(appKey, "sys:idle", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "Idle", StringComparison.OrdinalIgnoreCase))
        {
            return _idleMeta;
        }

        if (string.Equals(appKey, "sys:system", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(exeName, "System", StringComparison.OrdinalIgnoreCase))
        {
            return _systemMeta;
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var resolved = ResolveByPath(exePath, checkFileExists);
            string finalDesc = !string.IsNullOrWhiteSpace(displayName) &&
                               string.Equals(resolved.DisplayName, resolved.ExeName, StringComparison.OrdinalIgnoreCase)
                ? displayName
                : resolved.DisplayName;

            return resolved with
            {
                AppKey = string.IsNullOrWhiteSpace(appKey) ? resolved.AppKey : appKey,
                DisplayName = finalDesc,
            };
        }

        string safeExeName = string.IsNullOrWhiteSpace(exeName) ? "Unknown" : exeName;
        var cat = FormatUtils.ClassifyExecutable(
            exeName: safeExeName,
            exePath: "",
            checkFileExists: false,
            knownFileExists: null);

        ImageSource icon = cat switch
        {
            AppCategory.SystemApp => _systemKernelIcon,
            AppCategory.InvalidApp => _invalidAppIcon,
            _ => _defaultAppIcon,
        };

        return new ProcessMetadata(
            string.IsNullOrWhiteSpace(appKey) ? "name:" + safeExeName.ToLowerInvariant() : appKey,
            safeExeName,
            string.IsNullOrWhiteSpace(displayName) ? safeExeName : displayName,
            "",
            cat,
            icon);
    }

    /// <summary>
    /// Evicts stale PID entries (>5 min), expired exited-PID grace records (>15s),
    /// expired negative icon entries, and enforces the 512-entry cap on path and icon caches.
    /// </summary>
    public void PruneStaleEntries()
    {
        long now = Environment.TickCount64;

        foreach (var kv in _pidCache)
        {
            long maxAge = kv.Value.ExitedGrace ? LastKnownPidPruneMs : PidPruneStaleMs;
            if ((now - kv.Value.CachedTickMs) > maxAge)
            {
                _pidCache.TryRemove(kv);
            }
        }

        foreach (var kv in _lastKnownPidMeta)
        {
            if ((now - kv.Value.LastSeenTickMs) > LastKnownPidPruneMs)
            {
                _lastKnownPidMeta.TryRemove(kv);
            }
        }

        foreach (var kv in _iconCache)
        {
            if (kv.Value.IsNegative && (now - kv.Value.CachedTickMs) >= NegativeIconRetryMs)
            {
                _iconCache.TryRemove(kv);
            }
        }

        TrimDictionaryToCap(_pathCache, MaxCachedPathsAndIcons, static e => e.LastUsedTickMs);
        TrimDictionaryToCap(_iconCache, MaxCachedPathsAndIcons, static e => e.LastUsedTickMs);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeFlag, 1) != 0)
            return;

        try
        {
            _enrichQueue.CompleteAdding();
        }
        catch
        {
            // Already completed
        }

        try
        {
            if (_enrichWorker.IsAlive)
                _enrichWorker.Join(500);
        }
        catch
        {
            // Ignore join interruptions during shutdown
        }

        try
        {
            _enrichQueue.Dispose();
        }
        catch
        {
            // Ignore dispose errors
        }
    }

    // =========================================================================
    // Hot-Path Helpers (Strictly Zero Disk / Shell / PE / Icon I/O)
    // =========================================================================
    private ProcessMetadata ResolveAndCachePidHotPath(int pid, long now)
    {
        bool ok = IpHelperNative.TryGetProcessIdentity(pid, out string? exePath, out long creationFt, out int err);

        if (!ok || string.IsNullOrWhiteSpace(exePath))
        {
            if (err == ERROR_ACCESS_DENIED)
            {
                // O(1) kernel lookup for PPL / antivirus processes (e.g. avp.exe, HipsDaemon.exe)
                exePath = IpHelperNative.TryGetProcessPathViaNtQuery(pid);
            }
            else if (err == ERROR_INVALID_PARAMETER)
            {
                // Process recently exited: credit trailing FIN/RST packets to last known app within 5s grace
                if (_lastKnownPidMeta.TryGetValue(pid, out var recent) &&
                    (now - recent.LastSeenTickMs) <= ExitedGraceWindowMs)
                {
                    var graceMeta = OverlayPathCacheInMemory(recent.Meta, now, isLive: false);
                    _pidCache[pid] = new PidCacheEntry(graceMeta, 0, now, ExitedGrace: true);
                    return graceMeta;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var meta = GetOrBuildLightweightPathMeta(exePath, now);
            _pidCache[pid] = new PidCacheEntry(meta, creationFt, now, ExitedGrace: false);
            _lastKnownPidMeta[pid] = (meta, now);
            return meta;
        }

        // Unresolved fallback without ever invoking Process.GetProcessById
        string procName = $"PID_{pid}";
        var cat = FormatUtils.ClassifyExecutable(
            exeName: procName,
            exePath: "",
            checkFileExists: false,
            knownFileExists: null);
        string key = "name:" + procName.ToLowerInvariant();
        var fallback = new ProcessMetadata(key, procName, procName, "", cat, _defaultAppIcon);
        _pidCache[pid] = new PidCacheEntry(fallback, 0, now, ExitedGrace: err == ERROR_INVALID_PARAMETER);
        return fallback;
    }

    private bool HasLivePidForPath(string exePath, long now)
    {
        if (string.IsNullOrEmpty(exePath))
            return false;

        foreach (var kv in _pidCache)
        {
            var entry = kv.Value;
            if (!entry.ExitedGrace &&
                (now - entry.CachedTickMs) < PidCacheTtlMs &&
                string.Equals(entry.Meta.ExePath, exePath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWithinLiveGrace(PathCacheEntry? entry, long now)
    {
        return entry != null &&
               entry.LastLiveTickMs != long.MinValue &&
               (now - entry.LastLiveTickMs) < LivePathGraceMs;
    }

    private PathCacheEntry CreateLightweightLivePathEntry(string exePath, long now)
    {
        string exeName = ExtractFileNameFast(exePath);
        // Live running processes always pass knownFileExists: true so ACL-restricted binaries (e.g. verge-mihomo.exe)
        // are NEVER misclassified as InvalidApp!
        var category = FormatUtils.ClassifyExecutable(
            exeName: exeName,
            exePath: exePath,
            checkFileExists: false,
            knownFileExists: true);

        ImageSource instantIcon = category == AppCategory.SystemApp ? _systemKernelIcon : _defaultAppIcon;
        string appKey = "path:" + exePath.ToLowerInvariant();
        var meta = new ProcessMetadata(appKey, exeName, exeName, exePath, category, instantIcon);

        return new PathCacheEntry(
            meta,
            IsEnriched: false,
            FileExists: true,
            ExistsCheckedTickMs: now,
            LastUsedTickMs: now,
            IconRetryAfterTickMs: 0,
            LastLiveTickMs: now);
    }

    private ProcessMetadata GetOrBuildLightweightPathMeta(string exePath, long now)
    {
        if (_pathCache.TryGetValue(exePath, out var existing))
        {
            if (!existing.FileExists)
            {
                // Previously cached as missing (e.g., History ran before an ACL-restricted or newly
                // reinstalled binary launched): replace with a live entry immediately and enqueue enrichment.
                var liveEntry = CreateLightweightLivePathEntry(exePath, now);
                if (!_pathCache.TryUpdate(exePath, liveEntry, existing))
                {
                    if (!_pathCache.TryGetValue(exePath, out var latest) || !latest.FileExists)
                    {
                        _pathCache[exePath] = liveEntry;
                    }
                    else
                    {
                        if (!latest.IsEnriched ||
                            (latest.IconRetryAfterTickMs != 0 && now >= latest.IconRetryAfterTickMs))
                        {
                            EnqueueForEnrichment(exePath);
                        }
                        return latest.Meta;
                    }
                }

                EnqueueForEnrichment(exePath);
                return liveEntry.Meta;
            }

            if (existing.LastLiveTickMs == long.MinValue ||
                (now - existing.LastLiveTickMs) > 5_000 ||
                (now - existing.LastUsedTickMs) > 5_000)
            {
                _pathCache.TryUpdate(
                    exePath,
                    existing with { LastUsedTickMs = now, LastLiveTickMs = now },
                    existing);
            }

            if (!existing.IsEnriched ||
                (existing.IconRetryAfterTickMs != 0 && now >= existing.IconRetryAfterTickMs))
            {
                EnqueueForEnrichment(exePath);
            }
            return existing.Meta;
        }

        var entry = CreateLightweightLivePathEntry(exePath, now);
        if (!_pathCache.TryAdd(exePath, entry))
        {
            if (_pathCache.TryGetValue(exePath, out var raced))
            {
                if (!raced.FileExists)
                {
                    _pathCache[exePath] = entry;
                    EnqueueForEnrichment(exePath);
                    return entry.Meta;
                }

                if (!raced.IsEnriched ||
                    (raced.IconRetryAfterTickMs != 0 && now >= raced.IconRetryAfterTickMs))
                {
                    EnqueueForEnrichment(exePath);
                }
                return raced.Meta;
            }
        }

        EnqueueForEnrichment(exePath);
        return entry.Meta;
    }

    private ProcessMetadata OverlayPathCacheInMemory(ProcessMetadata meta, long now, bool isLive = false)
    {
        if (string.IsNullOrEmpty(meta.ExePath))
            return meta;

        if (_pathCache.TryGetValue(meta.ExePath, out var entry))
        {
            if (isLive && !entry.FileExists)
            {
                return GetOrBuildLightweightPathMeta(meta.ExePath, now);
            }

            if (isLive && (entry.LastLiveTickMs == long.MinValue || (now - entry.LastLiveTickMs) > 5_000))
            {
                _pathCache.TryUpdate(
                    meta.ExePath,
                    entry with { LastLiveTickMs = now, LastUsedTickMs = now },
                    entry);
            }

            if (!entry.IsEnriched ||
                (entry.IconRetryAfterTickMs != 0 && now >= entry.IconRetryAfterTickMs))
            {
                EnqueueForEnrichment(meta.ExePath);
            }
            return entry.Meta;
        }

        return meta;
    }

    private void TouchLastKnownPid(int pid, ProcessMetadata meta, long now)
    {
        if (!_lastKnownPidMeta.TryGetValue(pid, out var existing) ||
            (now - existing.LastSeenTickMs) > 1_000 ||
            !ReferenceEquals(existing.Meta, meta))
        {
            _lastKnownPidMeta[pid] = (meta, now);
        }
    }

    private void MaybeTouchOrRetryNegativePath(string exePath, PathCacheEntry entry, long now)
    {
        if ((now - entry.LastUsedTickMs) > 5_000)
        {
            _pathCache.TryUpdate(exePath, entry with { LastUsedTickMs = now }, entry);
        }

        if (entry.IconRetryAfterTickMs != 0 && now >= entry.IconRetryAfterTickMs)
        {
            EnqueueForEnrichment(exePath);
        }
    }

    // =========================================================================
    // Single Background Enrichment Worker (Off the Packet Path)
    // =========================================================================
    private void EnqueueForEnrichment(string exePath)
    {
        if (Volatile.Read(ref _disposeFlag) != 0 || string.IsNullOrWhiteSpace(exePath))
            return;

        if (!_enqueuedPaths.TryAdd(exePath, 0))
            return;

        try
        {
            if (!_enrichQueue.TryAdd(exePath))
            {
                _enqueuedPaths.TryRemove(exePath, out _);
            }
        }
        catch
        {
            _enqueuedPaths.TryRemove(exePath, out _);
        }
    }

    private void EnrichmentWorkerLoop()
    {
        try
        {
            foreach (string exePath in _enrichQueue.GetConsumingEnumerable())
            {
                try
                {
                    if (Volatile.Read(ref _disposeFlag) != 0) break;
                    EnrichLivePathInBackground(exePath);
                }
                catch
                {
                    // Never crash background enrichment worker
                }
                finally
                {
                    _enqueuedPaths.TryRemove(exePath, out _);
                }
            }
        }
        catch (ObjectDisposedException)
        {
            // Normal during shutdown
        }
        catch (InvalidOperationException)
        {
            // Normal when queue completed
        }
    }

    private void EnrichLivePathInBackground(string exePath)
    {
        long now = Environment.TickCount64;
        if (_pathCache.TryGetValue(exePath, out var existing) &&
            existing.IsEnriched &&
            existing.FileExists &&
            (existing.IconRetryAfterTickMs == 0 || now < existing.IconRetryAfterTickMs))
        {
            return;
        }

        bool hasLivePid = HasLivePidForPath(exePath, now);
        bool inLiveGrace = IsWithinLiveGrace(existing, now);
        bool isInitialUnenrichedLive = existing != null && !existing.IsEnriched && existing.FileExists;
        bool protectAsLive = hasLivePid || inLiveGrace || isInitialUnenrichedLive;
        bool refreshLiveTick = hasLivePid || isInitialUnenrichedLive;
        bool isNegativeRetry = existing != null &&
                               existing.IsEnriched &&
                               existing.IconRetryAfterTickMs != 0 &&
                               now >= existing.IconRetryAfterTickMs;

        BuildEnrichedPathMetadata(
            exePath,
            checkFileExists: !protectAsLive,
            protectAsLive: protectAsLive,
            refreshLiveTick: refreshLiveTick,
            now,
            forceRetryNegativeIcon: isNegativeRetry);
    }

    private ProcessMetadata BuildEnrichedPathMetadata(
        string exePath,
        bool checkFileExists,
        bool protectAsLive,
        bool refreshLiveTick,
        long now,
        bool forceRetryNegativeIcon = false)
    {
        string exeName = ExtractFileNameFast(exePath);

        // Single File.Exists check (never called twice!)
        bool diskExists = SafeFileExists(exePath);
        bool effectiveExists = protectAsLive || diskExists;
        bool shouldCheckMissing = !protectAsLive && checkFileExists;
        bool? knownExists = protectAsLive
            ? true
            : (shouldCheckMissing ? diskExists : (diskExists ? true : (bool?)null));

        var category = FormatUtils.ClassifyExecutable(
            exeName: exeName,
            exePath: exePath,
            checkFileExists: shouldCheckMissing,
            knownFileExists: knownExists);

        string displayName = exeName;
        if (diskExists)
        {
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(vi.FileDescription))
                    displayName = vi.FileDescription.Trim();
                else if (!string.IsNullOrWhiteSpace(vi.ProductName))
                    displayName = vi.ProductName.Trim();
            }
            catch
            {
                // Ignore version info / ACL errors
            }
        }

        ImageSource icon;
        bool wasTransientIconFailure = false;
        if (effectiveExists)
        {
            icon = ExtractOrResolveIcon(
                exePath,
                category,
                diskExists,
                forceRetryNegativeIcon,
                out wasTransientIconFailure);
        }
        else
        {
            icon = GetFallbackIcon(category, isMissingFile: true);
        }

        string appKey = "path:" + exePath.ToLowerInvariant();
        var meta = new ProcessMetadata(appKey, exeName, displayName, exePath, category, icon);

        long finishTick = Environment.TickCount64;
        _pathCache.TryGetValue(exePath, out var priorEntry);
        long prevLiveTick = priorEntry != null ? priorEntry.LastLiveTickMs : long.MinValue;

        if (!effectiveExists)
        {
            bool livePidAtFinish = HasLivePidForPath(exePath, finishTick);
            if (priorEntry != null &&
                priorEntry.FileExists &&
                (livePidAtFinish || IsWithinLiveGrace(priorEntry, finishTick)))
            {
                // A live process arrived while disk check ran: never overwrite live metadata with InvalidApp
                return priorEntry.Meta;
            }

            if (livePidAtFinish)
            {
                // A live PID exists even though the path entry was absent or previously marked missing
                return GetOrBuildLightweightPathMeta(exePath, finishTick);
            }
        }

        long liveTick = refreshLiveTick
            ? Math.Max(Math.Max(now, finishTick), prevLiveTick)
            : prevLiveTick;

        long retryAfter = wasTransientIconFailure ? finishTick + NegativeIconRetryMs : 0;
        var newEntry = new PathCacheEntry(
            meta,
            IsEnriched: true,
            FileExists: effectiveExists,
            ExistsCheckedTickMs: finishTick,
            LastUsedTickMs: finishTick,
            IconRetryAfterTickMs: retryAfter,
            LastLiveTickMs: liveTick);

        if (!effectiveExists)
        {
            bool committed = priorEntry == null
                ? _pathCache.TryAdd(exePath, newEntry)
                : _pathCache.TryUpdate(exePath, newEntry, priorEntry);
            if (!committed &&
                _pathCache.TryGetValue(exePath, out var concurrent) &&
                concurrent.FileExists)
            {
                return concurrent.Meta;
            }
        }
        else
        {
            _pathCache[exePath] = newEntry;
        }

        if (_pathCache.Count > MaxCachedPathsAndIcons + 64)
        {
            TrimDictionaryToCap(_pathCache, MaxCachedPathsAndIcons, static e => e.LastUsedTickMs);
        }

        return meta;
    }

    // =========================================================================
    // STA-Free Pure GDI+ Pixel Icon Extraction + Companion UI + Vector Fallbacks
    // =========================================================================
    private ImageSource ExtractOrResolveIcon(
        string exePath,
        AppCategory category,
        bool diskExists,
        bool forceRetryNegativeIcon,
        out bool wasTransientFailure)
    {
        wasTransientFailure = false;
        long now = Environment.TickCount64;

        if (_iconCache.TryGetValue(exePath, out var cached))
        {
            if (!cached.IsNegative || (!forceRetryNegativeIcon && (now - cached.CachedTickMs) < NegativeIconRetryMs))
            {
                if ((now - cached.LastUsedTickMs) > 5_000)
                {
                    _iconCache.TryUpdate(exePath, cached with { LastUsedTickMs = now }, cached);
                }
                wasTransientFailure = cached.IsNegative;
                return cached.Icon;
            }
        }

        try
        {
            uint embeddedCount;
            if (diskExists)
            {
                embeddedCount = IpHelperNative.PrivateExtractIconsCount(
                    exePath, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, 0, 0);
                int lastErr = Marshal.GetLastWin32Error();
                if (embeddedCount == 0 &&
                    lastErr is not (0 or ERROR_RESOURCE_DATA_NOT_FOUND or ERROR_RESOURCE_TYPE_NOT_FOUND or ERROR_RESOURCE_NAME_NOT_FOUND))
                {
                    // PrivateExtractIconsW can return 0 on ERROR_ACCESS_DENIED (5) or sharing violation
                    // instead of 0xFFFFFFFF: treat as transient/ACL error so companion <stem>ui.exe fallback
                    // runs and negative cache schedules a 30s retry.
                    embeddedCount = uint.MaxValue;
                }
            }
            else
            {
                embeddedCount = uint.MaxValue;
            }

            // Case 1: Executable has embedded PE icons (> 0 and != 0xFFFFFFFF error sentinel)
            if (embeddedCount > 0 && embeddedCount != uint.MaxValue)
            {
                BitmapSource? extracted = TryExtractPeIcon48(exePath, allowExtractAssociatedFallback: true);
                if (extracted != null)
                {
                    StoreIconCache(exePath, extracted, isNegative: false, now);
                    return extracted;
                }

                // Transient failure despite embedded icons: negative cache with 30s retry
                wasTransientFailure = true;
                var transientFallback = GetFallbackIcon(category, isMissingFile: false);
                StoreIconCache(exePath, transientFallback, isNegative: true, now);
                return transientFallback;
            }

            // Case 2: Executable definitively has 0 embedded PE icons (e.g. avp.exe, svchost.exe, verge-mihomo.exe)
            // OR couldn't be opened due to ACL (0xFFFFFFFF): try companion <stem>ui.exe first (e.g. avp.exe -> avpui.exe)!
            BitmapSource? companionIcon = TryExtractCompanionUiIcon(exePath);
            if (companionIcon != null)
            {
                StoreIconCache(exePath, companionIcon, isNegative: false, now);
                return companionIcon;
            }

            if (embeddedCount == 0)
            {
                ImageSource headlessIcon = category switch
                {
                    AppCategory.SystemApp => _systemKernelIcon,
                    AppCategory.InvalidApp => _invalidAppIcon,
                    _ => _serviceAppIcon,
                };
                StoreIconCache(exePath, headlessIcon, isNegative: false, now);
                return headlessIcon;
            }

            // embeddedCount == uint.MaxValue (file locked / ACL inaccessible): retryable negative cache (30s)
            wasTransientFailure = true;
            var fallback = GetFallbackIcon(category, isMissingFile: false);
            StoreIconCache(exePath, fallback, isNegative: true, now);
            return fallback;
        }
        catch
        {
            wasTransientFailure = true;
            var fallback = GetFallbackIcon(category, isMissingFile: false);
            StoreIconCache(exePath, fallback, isNegative: true, now);
            return fallback;
        }
    }

    private static BitmapSource? TryExtractCompanionUiIcon(string exePath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(exePath);
            string stem = Path.GetFileNameWithoutExtension(exePath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(stem))
                return null;

            if (stem.EndsWith("ui", StringComparison.OrdinalIgnoreCase))
                return null;

            string companionPath = Path.Combine(dir, stem + "ui.exe");
            if (!SafeFileExists(companionPath))
                return null;

            uint companionCount = IpHelperNative.PrivateExtractIconsCount(companionPath, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, 0, 0);
            if (companionCount > 0 && companionCount != uint.MaxValue)
            {
                return TryExtractPeIcon48(companionPath, allowExtractAssociatedFallback: true);
            }
        }
        catch
        {
            // Ignore companion lookup errors
        }

        return null;
    }

    private static BitmapSource? TryExtractPeIcon48(string exePath, bool allowExtractAssociatedFallback)
    {
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            uint extracted = IpHelperNative.PrivateExtractIconsW(exePath, 0, 48, 48, out hIcon, out _, 1, 0);
            if (extracted > 0 && extracted != uint.MaxValue && hIcon != IntPtr.Zero)
            {
                return ConvertHIconToFrozenBitmapSource(hIcon);
            }
        }
        catch
        {
            // Fall through to ExtractAssociatedIcon if allowed
        }
        finally
        {
            if (hIcon != IntPtr.Zero)
            {
                IpHelperNative.DestroyIcon(hIcon);
            }
        }

        if (allowExtractAssociatedFallback)
        {
            try
            {
                using var assoc = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (assoc != null)
                {
                    return ConvertDrawingIconToFrozenBitmapSource(assoc);
                }
            }
            catch
            {
                // Ignore fallback failure
            }
        }

        return null;
    }

    /// <summary>
    /// Converts a Win32 HICON into a frozen WPF BitmapSource via pure GDI+ pixel lock + BitmapSource.Create.
    /// 100% MTA thread-safe with ZERO WPF Dispatcher / HwndWrapper creation.
    /// </summary>
    private static BitmapSource? ConvertHIconToFrozenBitmapSource(IntPtr hIcon)
    {
        if (hIcon == IntPtr.Zero) return null;
        using var ico = System.Drawing.Icon.FromHandle(hIcon);
        return ConvertDrawingIconToFrozenBitmapSource(ico);
    }

    private static unsafe BitmapSource? ConvertDrawingIconToFrozenBitmapSource(System.Drawing.Icon ico)
    {
        using var rawBmp = ico.ToBitmap();
        if (rawBmp.Width <= 0 || rawBmp.Height <= 0)
            return null;

        System.Drawing.Bitmap? convertedBmp = null;
        try
        {
            System.Drawing.Bitmap bmp = rawBmp;
            if (rawBmp.PixelFormat != System.Drawing.Imaging.PixelFormat.Format32bppArgb)
            {
                convertedBmp = new System.Drawing.Bitmap(
                    rawBmp.Width,
                    rawBmp.Height,
                    System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using var g = System.Drawing.Graphics.FromImage(convertedBmp);
                g.DrawImage(rawBmp, 0, 0, rawBmp.Width, rawBmp.Height);
                bmp = convertedBmp;
            }

            int width = bmp.Width;
            int height = bmp.Height;
            var rect = new System.Drawing.Rectangle(0, 0, width, height);
            var data = bmp.LockBits(
                rect,
                System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                if (stride <= 0) return null;

                BitmapSource source;
                if (data.Stride > 0)
                {
                    source = BitmapSource.Create(
                        width,
                        height,
                        96.0,
                        96.0,
                        PixelFormats.Bgra32,
                        null,
                        data.Scan0,
                        stride * height,
                        stride);
                }
                else
                {
                    byte[] pixels = new byte[stride * height];
                    byte* baseScan = (byte*)data.Scan0;
                    for (int y = 0; y < height; y++)
                    {
                        byte* srcRow = baseScan + ((long)y * data.Stride);
                        Marshal.Copy((IntPtr)srcRow, pixels, y * stride, stride);
                    }

                    source = BitmapSource.Create(
                        width,
                        height,
                        96.0,
                        96.0,
                        PixelFormats.Bgra32,
                        null,
                        pixels,
                        stride);
                }

                source.Freeze();
                return source;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }
        finally
        {
            convertedBmp?.Dispose();
        }
    }

    private void StoreIconCache(string exePath, ImageSource icon, bool isNegative, long now)
    {
        _iconCache[exePath] = new IconCacheEntry(icon, isNegative, now, now);
        if (_iconCache.Count > MaxCachedPathsAndIcons + 64)
        {
            TrimDictionaryToCap(_iconCache, MaxCachedPathsAndIcons, static e => e.LastUsedTickMs);
        }
    }

    private ImageSource GetFallbackIcon(AppCategory category, bool isMissingFile)
    {
        if (isMissingFile && category == AppCategory.InvalidApp)
            return _invalidAppIcon;

        return category switch
        {
            AppCategory.SystemApp => _systemKernelIcon,
            AppCategory.InvalidApp => _invalidAppIcon,
            _ => _defaultAppIcon,
        };
    }

    private static string ExtractFileNameFast(string exePath)
    {
        try
        {
            string name = Path.GetFileName(exePath);
            return string.IsNullOrWhiteSpace(name) ? exePath : name;
        }
        catch
        {
            int slash = exePath.LastIndexOfAny(new[] { '\\', '/' });
            return slash >= 0 && slash + 1 < exePath.Length ? exePath[(slash + 1)..] : exePath;
        }
    }

    private static bool SafeFileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static void TrimDictionaryToCap<TValue>(
        ConcurrentDictionary<string, TValue> dict,
        int maxEntries,
        Func<TValue, long> timestampSelector)
    {
        int count = dict.Count;
        if (count <= maxEntries)
            return;

        var snapshot = new List<(KeyValuePair<string, TValue> Entry, long LastUsed)>(count);
        foreach (var kv in dict)
        {
            snapshot.Add((kv, timestampSelector(kv.Value)));
        }

        if (snapshot.Count <= maxEntries)
            return;

        snapshot.Sort(static (a, b) => a.LastUsed.CompareTo(b.LastUsed));
        int toRemove = snapshot.Count - maxEntries;
        for (int i = 0; i < toRemove; i++)
        {
            dict.TryRemove(snapshot[i].Entry);
        }
    }

    // =========================================================================
    // Crisp Frozen Vector Icons (DPI-Independent DrawingImage)
    // =========================================================================
    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static Pen FreezePen(byte r, byte g, byte b, double thickness, byte a = 255)
    {
        var pen = new Pen(FreezeBrush(r, g, b, a), thickness);
        pen.Freeze();
        return pen;
    }

    private static ImageSource CreateDefaultWindowIcon()
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(235, 242, 250),
            FreezePen(142, 160, 184, 1.2),
            new RectangleGeometry(new Rect(2, 4, 28, 24), 3.5, 3.5)));
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(156, 176, 200),
            null,
            new RectangleGeometry(new Rect(2, 4, 28, 5.5), 2.5, 2.5)));
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(24, 132, 224),
            null,
            new RectangleGeometry(new Rect(8, 12, 16, 12.5), 2, 2)));

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    /// <summary>
    /// Crisp vector system/kernel chip icon for Idle, System, svchost.exe, and embedded-iconless SystemApp binaries.
    /// </summary>
    private static ImageSource CreateSystemKernelIcon()
    {
        var group = new DrawingGroup();

        // Outer metallic slate badge
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(30, 58, 95),
            FreezePen(96, 165, 250, 1.25),
            new RectangleGeometry(new Rect(4, 4, 24, 24), 5.5, 5.5)));

        // Circuit pins (top/bottom/left/right)
        var pinBrush = FreezeBrush(147, 197, 253);
        group.Children.Add(new GeometryDrawing(pinBrush, null, new RectangleGeometry(new Rect(10, 1.5, 2.4, 3), 0.8, 0.8)));
        group.Children.Add(new GeometryDrawing(pinBrush, null, new RectangleGeometry(new Rect(19.6, 1.5, 2.4, 3), 0.8, 0.8)));
        group.Children.Add(new GeometryDrawing(pinBrush, null, new RectangleGeometry(new Rect(10, 27.5, 2.4, 3), 0.8, 0.8)));
        group.Children.Add(new GeometryDrawing(pinBrush, null, new RectangleGeometry(new Rect(19.6, 27.5, 2.4, 3), 0.8, 0.8)));
        group.Children.Add(new GeometryDrawing(pinBrush, null, new RectangleGeometry(new Rect(1.5, 10, 3, 2.4), 0.8, 0.8)));
        group.Children.Add(new GeometryDrawing(pinBrush, null, new RectangleGeometry(new Rect(1.5, 19.6, 3, 2.4), 0.8, 0.8)));
        group.Children.Add(new GeometryDrawing(pinBrush, null, new RectangleGeometry(new Rect(27.5, 10, 3, 2.4), 0.8, 0.8)));
        group.Children.Add(new GeometryDrawing(pinBrush, null, new RectangleGeometry(new Rect(27.5, 19.6, 3, 2.4), 0.8, 0.8)));

        // Inner glowing kernel core
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(56, 189, 248),
            FreezePen(224, 242, 254, 1.0),
            new RectangleGeometry(new Rect(10.5, 10.5, 11, 11), 2.5, 2.5)));

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    /// <summary>
    /// Crisp vector daemon/service icon for headless third-party services (e.g. verge-mihomo.exe, language_server.exe).
    /// </summary>
    private static ImageSource CreateServiceAppIcon()
    {
        var group = new DrawingGroup();

        // Rounded teal-indigo service container
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(22, 78, 99),
            FreezePen(45, 212, 191, 1.25),
            new RectangleGeometry(new Rect(3, 3, 26, 26), 6.5, 6.5)));

        // Three stacked horizontal service bars with status dots
        var barBrush = FreezeBrush(153, 246, 228);
        var dotBrush = FreezeBrush(52, 211, 153);
        group.Children.Add(new GeometryDrawing(dotBrush, null, new EllipseGeometry(new Point(9.5, 10.5), 1.8, 1.8)));
        group.Children.Add(new GeometryDrawing(barBrush, null, new RectangleGeometry(new Rect(13.5, 9.2, 10.5, 2.6), 1.3, 1.3)));

        group.Children.Add(new GeometryDrawing(dotBrush, null, new EllipseGeometry(new Point(9.5, 16.0), 1.8, 1.8)));
        group.Children.Add(new GeometryDrawing(barBrush, null, new RectangleGeometry(new Rect(13.5, 14.7, 10.5, 2.6), 1.3, 1.3)));

        group.Children.Add(new GeometryDrawing(FreezeBrush(94, 234, 212), null, new EllipseGeometry(new Point(9.5, 21.5), 1.8, 1.8)));
        group.Children.Add(new GeometryDrawing(barBrush, null, new RectangleGeometry(new Rect(13.5, 20.2, 7.5, 2.6), 1.3, 1.3)));

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    /// <summary>
    /// Subtle faded document icon reserved exclusively for genuinely deleted/missing historical executables.
    /// </summary>
    private static ImageSource CreateInvalidDocIcon()
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(226, 232, 240),
            FreezePen(148, 163, 184, 1.2),
            new RectangleGeometry(new Rect(5, 3, 22, 26), 3, 3)));
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(148, 163, 184),
            null,
            new RectangleGeometry(new Rect(10, 10, 12, 2), 1, 1)));
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(148, 163, 184),
            null,
            new RectangleGeometry(new Rect(10, 15, 9, 2), 1, 1)));
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(248, 113, 113, 220),
            null,
            new EllipseGeometry(new Point(22.5, 22.5), 4.2, 4.2)));
        group.Children.Add(new GeometryDrawing(
            FreezeBrush(255, 255, 255),
            null,
            new RectangleGeometry(new Rect(20.1, 21.7, 4.8, 1.6), 0.7, 0.7)));

        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }
}
