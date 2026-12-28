using System.Globalization;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using NetFlowGlass.Models;

namespace NetFlowGlass.Services;

public sealed class ConfigAndHistoryStore
{
    public const int MaxHistoryRetentionDays = 365;
    public const string PhysicalTotalMetaKey = "__sys_physical_total__";

    private const double MinFloatingOpacity = 0.15;
    private const double MaxFloatingOpacity = 1.0;
    private const double DefaultFloatingOpacity = 0.86;

    private static readonly int[] FileRetryDelaysMs = { 30, 60, 120, 240, 400 };

    private static readonly JsonSerializerOptions PrettyJsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions CompactHistoryJsonOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _dataDir;
    private readonly string _settingsPath;
    private readonly string _rulesPath;
    private readonly string _legacyHistoryPath;
    private readonly string _historyDir;

    // Strict lock hierarchy: _fileIoLock -> (_settingsLock | _rulesLock | _historyLock).
    // Memory state locks are NEVER held while performing disk I/O.
    private readonly object _fileIoLock = new();
    private readonly object _historyLock = new();
    private readonly object _rulesLock = new();
    private readonly object _settingsLock = new();

    // Key: "yyyy-MM-dd" -> (AppKey -> DailyAppTrafficEntry)
    private readonly Dictionary<string, Dictionary<string, DailyAppTrafficEntry>> _historyByDate = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirtyDateKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _dateVersions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedHistoryDateKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reconciledDateKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Down, long Up)> _legacyPrePhysicalTotals = new(StringComparer.OrdinalIgnoreCase);
    private bool _historyDirEnumFailed;

    private List<SpeedLimitRule> _rules = new();
    private AppSettings _settings = new();
    private bool _settingsLoadFailed;
    private bool _rulesLoadFailed;
    private DateOnly _lastPrunedWallDate;

    public event Action? RulesChanged;
    public event Action? SettingsChanged;

    public ConfigAndHistoryStore(string? customDataDir = null)
    {
        _dataDir = customDataDir ?? ResolveWritableDataDirectory();
        Directory.CreateDirectory(_dataDir);

        _settingsPath = Path.Combine(_dataDir, "settings.json");
        _rulesPath = Path.Combine(_dataDir, "rules.json");
        _legacyHistoryPath = Path.Combine(_dataDir, "history.json");
        _historyDir = Path.Combine(_dataDir, "history");
        Directory.CreateDirectory(_historyDir);

        LoadAll();
    }

    public string DataDirectory => _dataDir;

    public string HistoryDirectory => _historyDir;

    private static string ResolveWritableDataDirectory()
    {
        string localDir = Path.Combine(AppContext.BaseDirectory, "data");
        try
        {
            Directory.CreateDirectory(localDir);
            string probe = Path.Combine(localDir, $".write_test_{Environment.ProcessId}_{Guid.NewGuid():N}");
            using (new FileStream(
                probe,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose))
            {
            }
            return localDir;
        }
        catch (UnauthorizedAccessException)
        {
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrafficMonitor",
                "data");
            Directory.CreateDirectory(appData);
            return appData;
        }
        catch (IOException)
        {
            // Keep local data directory on transient I/O errors so existing user data is not silently abandoned.
            return localDir;
        }
    }

    private void LoadAll()
    {
        lock (_fileIoLock)
        {
            // 1. Load settings.json
            if (TryReadJsonFile<AppSettings>(_settingsPath, PrettyJsonOpts, out var loadedSettings, out bool settingsIoFailed, moveCorruptInsteadOfCopy: false))
            {
                if (loadedSettings != null)
                {
                    if (!double.IsFinite(loadedSettings.FloatingLeft)) loadedSettings.FloatingLeft = -1;
                    if (!double.IsFinite(loadedSettings.FloatingTop)) loadedSettings.FloatingTop = -1;

                    if (!loadedSettings.HasSavedFloatingPosition &&
                        (loadedSettings.FloatingLeft != -1 || loadedSettings.FloatingTop != -1))
                    {
                        loadedSettings.HasSavedFloatingPosition = true;
                    }

                    SanitizeSettings(loadedSettings);
                    lock (_settingsLock)
                    {
                        _settings = loadedSettings;
                    }
                }
            }
            else if (settingsIoFailed)
            {
                lock (_settingsLock)
                {
                    _settingsLoadFailed = true;
                }
            }

            // 2. Load rules.json
            if (TryReadJsonFile<List<SpeedLimitRule>>(_rulesPath, PrettyJsonOpts, out var loadedRules, out bool rulesIoFailed, moveCorruptInsteadOfCopy: false))
            {
                if (loadedRules != null)
                {
                    var sanitized = new List<SpeedLimitRule>(loadedRules.Count);
                    foreach (var r in loadedRules)
                    {
                        if (r == null) continue;
                        r.ExeName ??= "";
                        r.DisplayName ??= "";
                        r.ExePath ??= "";
                        if (string.IsNullOrWhiteSpace(r.Id))
                            r.Id = SpeedLimitRule.ComputeId(r.ExeName, r.ExePath, r.MatchByFileName);
                        sanitized.Add(r);
                    }
                    lock (_rulesLock)
                    {
                        _rules = sanitized;
                    }
                }
            }
            else if (rulesIoFailed)
            {
                lock (_rulesLock)
                {
                    _rulesLoadFailed = true;
                }
            }

            // 3. Load daily history shards (data\history\yyyy-MM-dd.json)
            LoadDailyHistoryShardsLocked();

            // 4. One-time legacy migration from monolithic data\history.json
            MigrateLegacyHistoryIfNeededLocked();

            // 5. Automatic retention pruning (> 365 days)
            _lastPrunedWallDate = DateOnly.FromDateTime(DateTime.Now);
            PruneExpiredHistoryShardsLocked(_lastPrunedWallDate);
        }
    }

    private void LoadDailyHistoryShardsLocked()
    {
        if (!Directory.Exists(_historyDir))
            return;

        string[] shardFiles;
        try
        {
            shardFiles = Directory.GetFiles(_historyDir, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_historyLock)
            {
                _historyDirEnumFailed = true;
            }
            return;
        }
        catch
        {
            return;
        }

        foreach (string shardPath in shardFiles)
        {
            string fileStem = Path.GetFileNameWithoutExtension(shardPath);
            if (!DateOnly.TryParseExact(fileStem, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var shardDate))
                continue;

            string dateKey = shardDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!TryReadJsonFile<Dictionary<string, DailyAppTrafficEntry>>(
                    shardPath,
                    CompactHistoryJsonOpts,
                    out var rawDay,
                    out bool shardIoFailed,
                    moveCorruptInsteadOfCopy: true) ||
                rawDay == null)
            {
                if (shardIoFailed)
                {
                    lock (_historyLock)
                    {
                        _failedHistoryDateKeys.Add(dateKey);
                    }
                }
                continue;
            }

            var cleanedDay = new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
            bool purgedGarbage = MergeRawShardIntoDayMap(cleanedDay, rawDay);

            bool hasPhysicalTotal = cleanedDay.ContainsKey(PhysicalTotalMetaKey);
            (long legacyDown, long legacyUp) = hasPhysicalTotal
                ? (0L, 0L)
                : SumNonMetaDayMap(cleanedDay);

            lock (_historyLock)
            {
                _historyByDate[dateKey] = cleanedDay;
                if (!hasPhysicalTotal && (legacyDown > 0 || legacyUp > 0))
                {
                    _legacyPrePhysicalTotals[dateKey] = (legacyDown, legacyUp);
                }
                else
                {
                    _legacyPrePhysicalTotals.Remove(dateKey);
                }
                if (purgedGarbage)
                {
                    _dirtyDateKeys.Add(dateKey);
                    _dateVersions[dateKey] = _dateVersions.TryGetValue(dateKey, out long v) ? v + 1 : 1;
                }
            }
        }
    }

    private void MigrateLegacyHistoryIfNeededLocked()
    {
        if (!File.Exists(_legacyHistoryPath))
            return;

        lock (_historyLock)
        {
            if (_historyDirEnumFailed)
                return;
        }

        if (!TryReadJsonFile<Dictionary<string, Dictionary<string, DailyAppTrafficEntry>>>(
                _legacyHistoryPath,
                PrettyJsonOpts,
                out var legacyHistory,
                out _,
                moveCorruptInsteadOfCopy: true))
        {
            // Keep legacy file untouched on transient I/O error so a later launch can retry.
            return;
        }

        var datesToWrite = new Dictionary<string, Dictionary<string, DailyAppTrafficEntry>>(StringComparer.Ordinal);
        DateOnly cutoff = DateOnly.FromDateTime(DateTime.Now).AddDays(-MaxHistoryRetentionDays);
        bool allShardsWritten = true;

        if (legacyHistory != null)
        {
            lock (_historyLock)
            {
                foreach (var (rawDateKey, rawDayMap) in legacyHistory)
                {
                    if (rawDayMap == null) continue;
                    if (!DateOnly.TryParseExact(rawDateKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedDate))
                        continue;
                    if (parsedDate < cutoff)
                        continue;

                    string dateKey = parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if (_failedHistoryDateKeys.Contains(dateKey))
                    {
                        allShardsWritten = false;
                        continue;
                    }

                    bool hadExistingShard = _historyByDate.TryGetValue(dateKey, out var targetDay);
                    HashSet<string>? preExistingKeys = hadExistingShard && targetDay != null
                        ? new HashSet<string>(targetDay.Keys, StringComparer.OrdinalIgnoreCase)
                        : null;
                    if (targetDay == null)
                    {
                        targetDay = new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
                    }

                    bool changed = false;
                    foreach (var (rawAppKey, entry) in rawDayMap)
                    {
                        if (entry == null) continue;
                        string effectiveKey = !string.IsNullOrWhiteSpace(entry.AppKey) ? entry.AppKey.Trim() : (rawAppKey ?? "").Trim();
                        if (IsUnresolvedPidAppKey(effectiveKey) ||
                            (rawAppKey?.Trim().StartsWith("name:pid_", StringComparison.OrdinalIgnoreCase) == true))
                            continue;

                        // If a daily shard already existed (e.g., partial prior migration), only add apps missing from it
                        // to guarantee idempotency without double-counting traffic.
                        if (preExistingKeys != null && preExistingKeys.Contains(effectiveKey))
                            continue;

                        MergeEntryCaseInsensitive(targetDay, effectiveKey, entry);
                        changed = true;
                    }

                    if (changed && targetDay.Count > 0)
                    {
                        _historyByDate[dateKey] = targetDay;
                        if (!targetDay.ContainsKey(PhysicalTotalMetaKey))
                        {
                            var (sumDown, sumUp) = SumNonMetaDayMap(targetDay);
                            if (sumDown > 0 || sumUp > 0)
                            {
                                _legacyPrePhysicalTotals[dateKey] = (sumDown, sumUp);
                            }
                        }
                        else
                        {
                            _legacyPrePhysicalTotals.Remove(dateKey);
                        }
                        datesToWrite[dateKey] = CloneDayMap(targetDay);
                    }
                }
            }
        }

        foreach (var (dateKey, daySnapshot) in datesToWrite)
        {
            string shardPath = GetHistoryShardPath(dateKey);
            if (!AtomicWriteJson(shardPath, daySnapshot, CompactHistoryJsonOpts))
            {
                allShardsWritten = false;
            }
        }

        if (allShardsWritten)
        {
            TryMoveFileWithRetry(_legacyHistoryPath, _legacyHistoryPath + ".migrated.bak", overwrite: true);
        }
    }

    private void PruneExpiredHistoryShardsLocked(DateOnly referenceDate)
    {
        DateOnly cutoff = referenceDate.AddDays(-MaxHistoryRetentionDays);
        var expiredKeys = new List<string>();

        lock (_historyLock)
        {
            foreach (string dateKey in _historyByDate.Keys)
            {
                if (DateOnly.TryParseExact(dateKey, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
                    d < cutoff)
                {
                    expiredKeys.Add(dateKey);
                }
            }

            foreach (string expired in expiredKeys)
            {
                _historyByDate.Remove(expired);
                _dirtyDateKeys.Remove(expired);
                _dateVersions.Remove(expired);
                _failedHistoryDateKeys.Remove(expired);
                _reconciledDateKeys.Remove(expired);
                _legacyPrePhysicalTotals.Remove(expired);
            }

            _failedHistoryDateKeys.RemoveWhere(k =>
                DateOnly.TryParseExact(k, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
                d < cutoff);
            _reconciledDateKeys.RemoveWhere(k =>
                DateOnly.TryParseExact(k, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
                d < cutoff);
            var expiredLegacyKeys = _legacyPrePhysicalTotals.Keys
                .Where(k => DateOnly.TryParseExact(k, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
                            d < cutoff)
                .ToList();
            foreach (string expired in expiredLegacyKeys)
            {
                _legacyPrePhysicalTotals.Remove(expired);
            }
        }

        if (!Directory.Exists(_historyDir))
            return;

        string[] files;
        try
        {
            files = Directory.GetFiles(_historyDir, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return;
        }

        foreach (string filePath in files)
        {
            string stem = Path.GetFileNameWithoutExtension(filePath);
            if (DateOnly.TryParseExact(stem, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) &&
                d < cutoff)
            {
                TryDeleteFileWithRetry(filePath);
            }
        }
    }

    public AppSettings GetSettings()
    {
        lock (_settingsLock)
        {
            return CloneSettings(_settings);
        }
    }

    public void UpdateSettings(Action<AppSettings> mutator)
    {
        lock (_fileIoLock)
        {
            AppSettings snapshot;
            bool canWrite;

            lock (_settingsLock)
            {
                mutator(_settings);
                SanitizeSettings(_settings);
                snapshot = CloneSettings(_settings);
                canWrite = !_settingsLoadFailed;
            }

            if (canWrite)
            {
                AtomicWriteJson(_settingsPath, snapshot, PrettyJsonOpts);
            }
        }
        SettingsChanged?.Invoke();
    }

    public List<SpeedLimitRule> GetRulesSnapshot()
    {
        lock (_rulesLock)
        {
            return _rules.Select(CloneRule).ToList();
        }
    }

    public SpeedLimitRule? FindMatchingRule(string exeName, string exePath)
    {
        lock (_rulesLock)
        {
            // Prefer exact path rule first if present, then filename match rule
            foreach (var r in _rules)
            {
                if (r.Enabled && !r.MatchByFileName && r.Matches(exeName, exePath))
                    return CloneRule(r);
            }
            foreach (var r in _rules)
            {
                if (r.Enabled && r.MatchByFileName && r.Matches(exeName, exePath))
                    return CloneRule(r);
            }
            return null;
        }
    }

    public void UpsertRule(SpeedLimitRule rule)
    {
        rule.ExeName ??= "";
        rule.DisplayName ??= "";
        rule.ExePath ??= "";
        rule.Id = SpeedLimitRule.ComputeId(rule.ExeName, rule.ExePath, rule.MatchByFileName);

        lock (_fileIoLock)
        {
            List<SpeedLimitRule> snapshot;
            bool canWrite;

            lock (_rulesLock)
            {
                // If neither upload limit, download limit, nor blocked is set, remove the rule
                if (rule.DownloadLimitBytesPerSec <= 0 && rule.UploadLimitBytesPerSec <= 0 && !rule.IsBlocked)
                {
                    _rules.RemoveAll(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
                }
                else
                {
                    int idx = _rules.FindIndex(r => string.Equals(r.Id, rule.Id, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0)
                        _rules[idx] = CloneRule(rule);
                    else
                        _rules.Add(CloneRule(rule));
                }

                snapshot = _rules.Select(CloneRule).ToList();
                canWrite = !_rulesLoadFailed;
            }

            if (canWrite)
            {
                AtomicWriteJson(_rulesPath, snapshot, PrettyJsonOpts);
            }
        }
        RulesChanged?.Invoke();
    }

    public void RemoveRule(string ruleId)
    {
        bool removed;
        lock (_fileIoLock)
        {
            List<SpeedLimitRule>? snapshot = null;
            bool canWrite = false;

            lock (_rulesLock)
            {
                removed = _rules.RemoveAll(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase)) > 0;
                if (removed)
                {
                    snapshot = _rules.Select(CloneRule).ToList();
                    canWrite = !_rulesLoadFailed;
                }
            }

            if (removed && canWrite && snapshot != null)
            {
                AtomicWriteJson(_rulesPath, snapshot, PrettyJsonOpts);
            }
        }
        if (removed)
            RulesChanged?.Invoke();
    }

    /// <summary>
    /// Refreshes a rule's stale ExePath (for example after an app upgrades its versioned install folder)
    /// only when the path actually changed and the previously recorded ExePath no longer exists on disk.
    /// </summary>
    public bool TryRefreshRuleExePath(string ruleId, string liveExePath)
    {
        if (string.IsNullOrWhiteSpace(ruleId) || string.IsNullOrWhiteSpace(liveExePath))
            return false;

        string trimmedLivePath = liveExePath.Trim();
        string? existingExePath;

        lock (_rulesLock)
        {
            var existing = _rules.FirstOrDefault(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
                return false;

            if (string.Equals(existing.ExePath, trimmedLivePath, StringComparison.OrdinalIgnoreCase))
                return false;

            existingExePath = existing.ExePath;
        }

        // Perform File.Exists outside all locks: only heal if the recorded path is empty or no longer exists.
        if (!string.IsNullOrWhiteSpace(existingExePath))
        {
            try
            {
                if (File.Exists(existingExePath))
                    return false;
            }
            catch
            {
                // Treat inaccessible/invalid stored path as stale.
            }
        }

        bool updated = false;
        lock (_fileIoLock)
        {
            List<SpeedLimitRule>? snapshot = null;
            bool canWrite = false;

            lock (_rulesLock)
            {
                int idx = _rules.FindIndex(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    var rule = _rules[idx];
                    if (string.Equals(rule.ExePath, existingExePath ?? "", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(rule.ExePath, trimmedLivePath, StringComparison.OrdinalIgnoreCase))
                    {
                        string newId = SpeedLimitRule.ComputeId(rule.ExeName, trimmedLivePath, rule.MatchByFileName);
                        bool idConflict = !string.Equals(rule.Id, newId, StringComparison.OrdinalIgnoreCase) &&
                                          _rules.Any(r => string.Equals(r.Id, newId, StringComparison.OrdinalIgnoreCase));
                        if (!idConflict)
                        {
                            rule.ExePath = trimmedLivePath;
                            rule.Id = newId;
                            updated = true;
                            snapshot = _rules.Select(CloneRule).ToList();
                            canWrite = !_rulesLoadFailed;
                        }
                    }
                }
            }

            if (updated && canWrite && snapshot != null)
            {
                AtomicWriteJson(_rulesPath, snapshot, PrettyJsonOpts);
            }
        }

        if (updated)
            RulesChanged?.Invoke();

        return updated;
    }

    public static List<SpeedLimitRule> CreateDefaultPcdnPresetRules()
    {
        // Note: overly broad bare filenames ("Autoupdate.exe", "hardwarecheck.exe") are intentionally excluded
        // so unrelated third-party software is never accidentally throttled.
        var presets = new (string Exe, string Desc, long UploadKb)[]
        {
            ("QQLive.exe", "腾讯视频", 150),
            ("QQLiveService.exe", "腾讯视频后台服务", 10),
            ("QQLiveLCService.exe", "腾讯视频连接服务", 25),
            ("TMPThumbHD.exe", "腾讯视频高清缩略图组件", 25),
            ("ZMDownload.exe", "ZMDownload 下载组件", 40),
            ("QyClient.exe", "爱奇艺客户端", 150),
            ("QyKernel.exe", "爱奇艺 P2P 核心", 20),
            ("GeePlayer.exe", "爱奇艺万能联播", 50),
            ("YoukuDesktop.exe", "优酷客户端", 150),
            ("ikuacc.exe", "优酷 P2P 加速服务", 20),
            ("BaiduNetdisk.exe", "百度网盘", 200),
            ("Thunder.exe", "迅雷主程序", 200),
            ("DownloadSDKServer.exe", "迅雷后台下载引擎", 50),
        };

        var result = new List<SpeedLimitRule>(presets.Length);
        foreach (var p in presets)
        {
            result.Add(new SpeedLimitRule
            {
                Id = SpeedLimitRule.ComputeId(p.Exe, "", matchByFileName: true),
                ExeName = p.Exe,
                DisplayName = p.Desc,
                ExePath = "",
                MatchByFileName = true,
                DownloadLimitBytesPerSec = 0,
                UploadLimitBytesPerSec = p.UploadKb * 1024L,
                IsBlocked = false,
                Enabled = true,
            });
        }
        return result;
    }

    public int AddCommonPcdnUploadPresets()
    {
        var presets = CreateDefaultPcdnPresetRules();
        int added = 0;

        lock (_fileIoLock)
        {
            List<SpeedLimitRule>? snapshot = null;
            bool canWrite = false;

            lock (_rulesLock)
            {
                foreach (var preset in presets)
                {
                    if (_rules.Any(r => string.Equals(r.Id, preset.Id, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    _rules.Add(CloneRule(preset));
                    added++;
                }

                if (added > 0)
                {
                    snapshot = _rules.Select(CloneRule).ToList();
                    canWrite = !_rulesLoadFailed;
                }
            }

            if (added > 0 && canWrite && snapshot != null)
            {
                AtomicWriteJson(_rulesPath, snapshot, PrettyJsonOpts);
            }
        }

        if (added > 0)
            RulesChanged?.Invoke();
        return added;
    }

    public void RecordTraffic(
        string appKey,
        string exeName,
        string displayName,
        string exePath,
        long downloadBytes,
        long uploadBytes,
        DateOnly? dateOverride = null)
    {
        if (downloadBytes <= 0 && uploadBytes <= 0) return;
        if (IsUnresolvedPidAppKey(appKey)) return;

        string normalizedKey = appKey.Trim();
        string dateKey = (dateOverride ?? DateOnly.FromDateTime(DateTime.Now))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        lock (_historyLock)
        {
            if (!_historyByDate.TryGetValue(dateKey, out var dayMap))
            {
                dayMap = new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
                _historyByDate[dateKey] = dayMap;
            }

            if (!dayMap.TryGetValue(normalizedKey, out var entry))
            {
                entry = new DailyAppTrafficEntry
                {
                    AppKey = normalizedKey,
                    ExeName = exeName ?? "",
                    DisplayName = displayName ?? "",
                    ExePath = exePath ?? "",
                };
                dayMap[normalizedKey] = entry;
            }
            else
            {
                if (string.IsNullOrWhiteSpace(entry.ExePath) && !string.IsNullOrWhiteSpace(exePath))
                    entry.ExePath = exePath;
                if ((string.IsNullOrWhiteSpace(entry.DisplayName) || entry.DisplayName == entry.ExeName) && !string.IsNullOrWhiteSpace(displayName))
                    entry.DisplayName = displayName;
            }

            entry.DownloadBytes += Math.Max(0, downloadBytes);
            entry.UploadBytes += Math.Max(0, uploadBytes);

            _dirtyDateKeys.Add(dateKey);
            _dateVersions[dateKey] = _dateVersions.TryGetValue(dateKey, out long ver) ? ver + 1 : 1;
        }
    }

    public void RecordPhysicalDailyTotals(long downBytes, long upBytes, DateOnly? dateOverride = null)
    {
        if (downBytes <= 0 && upBytes <= 0) return;

        string todayKey = (dateOverride ?? DateOnly.FromDateTime(DateTime.Now))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        lock (_historyLock)
        {
            if (!_historyByDate.TryGetValue(todayKey, out var todayMap))
            {
                todayMap = new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
                _historyByDate[todayKey] = todayMap;
            }

            if (!todayMap.TryGetValue(PhysicalTotalMetaKey, out var entry) || entry == null)
            {
                entry = new DailyAppTrafficEntry
                {
                    AppKey = PhysicalTotalMetaKey,
                    ExeName = PhysicalTotalMetaKey,
                };
                if (_legacyPrePhysicalTotals.Remove(todayKey, out var legacyBase))
                {
                    entry.DownloadBytes = legacyBase.Down;
                    entry.UploadBytes = legacyBase.Up;
                }
                todayMap[PhysicalTotalMetaKey] = entry;
            }

            entry.DownloadBytes += Math.Max(0, downBytes);
            entry.UploadBytes += Math.Max(0, upBytes);

            _dirtyDateKeys.Add(todayKey);
            _dateVersions[todayKey] = _dateVersions.TryGetValue(todayKey, out long ver) ? ver + 1 : 1;
        }
    }

    public (long TodayDownload, long TodayUpload) QueryTodayTotals(DateOnly? dateOverride = null)
    {
        string todayKey = (dateOverride ?? DateOnly.FromDateTime(DateTime.Now))
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (_historyLock)
        {
            if (!_historyByDate.TryGetValue(todayKey, out var dayMap))
                return (0, 0);

            if (dayMap.TryGetValue(PhysicalTotalMetaKey, out var physTotal) &&
                physTotal != null &&
                (physTotal.DownloadBytes > 0 || physTotal.UploadBytes > 0))
            {
                return (physTotal.DownloadBytes, physTotal.UploadBytes);
            }

            long down = 0;
            long up = 0;
            foreach (var (key, item) in dayMap)
            {
                if (item == null || IsPhysicalTotalMetaKey(key) || IsPhysicalTotalMetaKey(item.AppKey))
                    continue;
                down += item.DownloadBytes;
                up += item.UploadBytes;
            }
            return (down, up);
        }
    }

    public (long TotalDownload, long TotalUpload, List<DailyAppTrafficEntry> Apps) QueryHistory(DateOnly? startDate, DateOnly? endDate)
    {
        var merged = new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
        long totalDown = 0;
        long totalUp = 0;

        lock (_historyLock)
        {
            foreach (var (dateStr, dayMap) in _historyByDate)
            {
                if (!DateOnly.TryParseExact(dateStr, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                    continue;
                if (startDate.HasValue && d < startDate.Value)
                    continue;
                if (endDate.HasValue && d > endDate.Value)
                    continue;

                foreach (var (key, item) in dayMap)
                {
                    if (item == null ||
                        IsPhysicalTotalMetaKey(key) ||
                        IsPhysicalTotalMetaKey(item.AppKey) ||
                        IsUnresolvedPidAppKey(item.AppKey))
                        continue;

                    totalDown += item.DownloadBytes;
                    totalUp += item.UploadBytes;

                    if (!merged.TryGetValue(item.AppKey, out var agg))
                    {
                        agg = new DailyAppTrafficEntry
                        {
                            AppKey = item.AppKey,
                            ExeName = item.ExeName,
                            DisplayName = item.DisplayName,
                            ExePath = item.ExePath,
                            DownloadBytes = item.DownloadBytes,
                            UploadBytes = item.UploadBytes,
                        };
                        merged[item.AppKey] = agg;
                    }
                    else
                    {
                        agg.DownloadBytes += item.DownloadBytes;
                        agg.UploadBytes += item.UploadBytes;
                        if (string.IsNullOrWhiteSpace(agg.ExePath) && !string.IsNullOrWhiteSpace(item.ExePath))
                            agg.ExePath = item.ExePath;
                        if ((string.IsNullOrWhiteSpace(agg.DisplayName) || agg.DisplayName == agg.ExeName) && !string.IsNullOrWhiteSpace(item.DisplayName))
                            agg.DisplayName = item.DisplayName;
                    }
                }
            }
        }

        return (totalDown, totalUp, merged.Values.ToList());
    }

    public void ClearHistory()
    {
        lock (_fileIoLock)
        {
            lock (_historyLock)
            {
                _historyByDate.Clear();
                _dirtyDateKeys.Clear();
                _dateVersions.Clear();
                _failedHistoryDateKeys.Clear();
                _reconciledDateKeys.Clear();
                _legacyPrePhysicalTotals.Clear();
                _historyDirEnumFailed = false;
            }

            if (Directory.Exists(_historyDir))
            {
                try
                {
                    foreach (string shard in Directory.GetFiles(_historyDir, "*.json", SearchOption.TopDirectoryOnly))
                    {
                        TryDeleteFileWithRetry(shard);
                    }
                }
                catch
                {
                    // Best-effort cleanup
                }
            }

            if (File.Exists(_legacyHistoryPath))
            {
                TryDeleteFileWithRetry(_legacyHistoryPath);
            }
        }
    }

    public void FlushHistoryIfDirty()
    {
        lock (_fileIoLock)
        {
            DateOnly wallToday = DateOnly.FromDateTime(DateTime.Now);
            if (wallToday > _lastPrunedWallDate)
            {
                _lastPrunedWallDate = wallToday;
                PruneExpiredHistoryShardsLocked(wallToday);
            }

            List<(string DateKey, long Version, Dictionary<string, DailyAppTrafficEntry> Snapshot, bool InFailedSet, bool EnumFailedUnreconciled)> pendingWrites;

            lock (_historyLock)
            {
                if (_dirtyDateKeys.Count == 0)
                    return;

                pendingWrites = new List<(string, long, Dictionary<string, DailyAppTrafficEntry>, bool, bool)>(_dirtyDateKeys.Count);
                foreach (string dateKey in _dirtyDateKeys)
                {
                    long ver = _dateVersions.TryGetValue(dateKey, out long v) ? v : 0;
                    var snapshot = _historyByDate.TryGetValue(dateKey, out var dayMap)
                        ? CloneDayMap(dayMap)
                        : new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
                    bool inFailedSet = _failedHistoryDateKeys.Contains(dateKey);
                    bool enumFailedUnreconciled = _historyDirEnumFailed && !_reconciledDateKeys.Contains(dateKey);
                    pendingWrites.Add((dateKey, ver, snapshot, inFailedSet, enumFailedUnreconciled));
                }
            }

            var writeResults = new List<(string DateKey, long Version, bool Ok, bool MarkReconciled)>(pendingWrites.Count);
            foreach (var item in pendingWrites)
            {
                string dateKey = item.DateKey;
                long version = item.Version;
                var snapshot = item.Snapshot;
                string shardPath = GetHistoryShardPath(dateKey);
                bool markReconciled = false;

                if (item.InFailedSet || (item.EnumFailedUnreconciled && File.Exists(shardPath)))
                {
                    bool readOk = TryReadJsonFile<Dictionary<string, DailyAppTrafficEntry>>(
                        shardPath,
                        CompactHistoryJsonOpts,
                        out var diskDay,
                        out bool ioFailed,
                        moveCorruptInsteadOfCopy: true);

                    if (ioFailed)
                    {
                        // Shard is still locked/inaccessible; skip overwriting and keep dateKey in _dirtyDateKeys.
                        continue;
                    }

                    Dictionary<string, DailyAppTrafficEntry>? cleanedDiskDay = null;
                    bool diskHasPhysicalTotal = false;
                    (long Down, long Up) diskNonMetaTotals = (0L, 0L);
                    if (readOk && diskDay != null)
                    {
                        cleanedDiskDay = new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
                        MergeRawShardIntoDayMap(cleanedDiskDay, diskDay);
                        diskHasPhysicalTotal = cleanedDiskDay.ContainsKey(PhysicalTotalMetaKey);
                        if (!diskHasPhysicalTotal)
                        {
                            diskNonMetaTotals = SumNonMetaDayMap(cleanedDiskDay);
                        }
                    }

                    lock (_historyLock)
                    {
                        if (!_historyByDate.TryGetValue(dateKey, out var liveDay))
                        {
                            liveDay = new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
                            _historyByDate[dateKey] = liveDay;
                        }

                        if (cleanedDiskDay != null)
                        {
                            foreach (var (appKey, diskEntry) in cleanedDiskDay)
                            {
                                MergeEntryCaseInsensitive(liveDay, appKey, diskEntry);
                            }

                            if (diskHasPhysicalTotal)
                            {
                                _legacyPrePhysicalTotals.Remove(dateKey);
                            }
                            else if (diskNonMetaTotals.Down > 0 || diskNonMetaTotals.Up > 0)
                            {
                                if (liveDay.TryGetValue(PhysicalTotalMetaKey, out var livePhys) && livePhys != null)
                                {
                                    livePhys.DownloadBytes += diskNonMetaTotals.Down;
                                    livePhys.UploadBytes += diskNonMetaTotals.Up;
                                }
                                else
                                {
                                    var prev = _legacyPrePhysicalTotals.TryGetValue(dateKey, out var existingBase)
                                        ? existingBase
                                        : (Down: 0L, Up: 0L);
                                    _legacyPrePhysicalTotals[dateKey] = (prev.Down + diskNonMetaTotals.Down, prev.Up + diskNonMetaTotals.Up);
                                }
                            }
                        }

                        _failedHistoryDateKeys.Remove(dateKey);
                        _reconciledDateKeys.Add(dateKey);

                        long mergedVer = _dateVersions.TryGetValue(dateKey, out long curVer) ? curVer + 1 : 1;
                        _dateVersions[dateKey] = mergedVer;
                        version = mergedVer;
                        snapshot = CloneDayMap(liveDay);
                    }
                }
                else if (item.EnumFailedUnreconciled)
                {
                    markReconciled = true;
                }

                bool ok = AtomicWriteJson(shardPath, snapshot, CompactHistoryJsonOpts);
                writeResults.Add((dateKey, version, ok, markReconciled));
            }

            lock (_historyLock)
            {
                foreach (var (dateKey, writtenVersion, ok, markReconciled) in writeResults)
                {
                    if (!ok)
                        continue;

                    if (markReconciled)
                    {
                        _reconciledDateKeys.Add(dateKey);
                    }

                    long currentVersion = _dateVersions.TryGetValue(dateKey, out long v) ? v : 0;
                    if (currentVersion == writtenVersion)
                    {
                        _dirtyDateKeys.Remove(dateKey);
                    }
                }
            }
        }
    }

    private string GetHistoryShardPath(string dateKey) => Path.Combine(_historyDir, dateKey + ".json");

    private static bool IsPhysicalTotalMetaKey(string? key) =>
        string.Equals(key?.Trim(), PhysicalTotalMetaKey, StringComparison.OrdinalIgnoreCase);

    private static (long Down, long Up) SumNonMetaDayMap(Dictionary<string, DailyAppTrafficEntry> dayMap)
    {
        long down = 0;
        long up = 0;
        foreach (var (key, item) in dayMap)
        {
            if (item == null || IsPhysicalTotalMetaKey(key) || IsPhysicalTotalMetaKey(item.AppKey))
                continue;
            down += Math.Max(0, item.DownloadBytes);
            up += Math.Max(0, item.UploadBytes);
        }
        return (down, up);
    }

    private static bool IsUnresolvedPidAppKey(string? appKey)
    {
        return string.IsNullOrWhiteSpace(appKey) ||
               appKey.Trim().StartsWith("name:pid_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MergeRawShardIntoDayMap(
        Dictionary<string, DailyAppTrafficEntry> targetDay,
        Dictionary<string, DailyAppTrafficEntry> rawDay)
    {
        bool purgedGarbage = false;
        foreach (var (rawKey, entry) in rawDay)
        {
            if (entry == null)
            {
                purgedGarbage = true;
                continue;
            }

            string effectiveKey = !string.IsNullOrWhiteSpace(entry.AppKey) ? entry.AppKey.Trim() : (rawKey ?? "").Trim();
            if (IsUnresolvedPidAppKey(effectiveKey) ||
                (rawKey?.Trim().StartsWith("name:pid_", StringComparison.OrdinalIgnoreCase) == true))
            {
                purgedGarbage = true;
                continue;
            }

            MergeEntryCaseInsensitive(targetDay, effectiveKey, entry);
        }
        return purgedGarbage;
    }

    private static void MergeEntryCaseInsensitive(
        Dictionary<string, DailyAppTrafficEntry> targetDay,
        string appKey,
        DailyAppTrafficEntry source)
    {
        long down = Math.Max(0, source.DownloadBytes);
        long up = Math.Max(0, source.UploadBytes);

        if (!targetDay.TryGetValue(appKey, out var existing))
        {
            targetDay[appKey] = new DailyAppTrafficEntry
            {
                AppKey = appKey,
                ExeName = source.ExeName ?? "",
                DisplayName = source.DisplayName ?? "",
                ExePath = source.ExePath ?? "",
                DownloadBytes = down,
                UploadBytes = up,
            };
        }
        else
        {
            existing.DownloadBytes += down;
            existing.UploadBytes += up;
            if (string.IsNullOrWhiteSpace(existing.ExePath) && !string.IsNullOrWhiteSpace(source.ExePath))
                existing.ExePath = source.ExePath;
            if (string.IsNullOrWhiteSpace(existing.ExeName) && !string.IsNullOrWhiteSpace(source.ExeName))
                existing.ExeName = source.ExeName;
            if ((string.IsNullOrWhiteSpace(existing.DisplayName) || existing.DisplayName == existing.ExeName) &&
                !string.IsNullOrWhiteSpace(source.DisplayName))
            {
                existing.DisplayName = source.DisplayName;
            }
        }
    }

    private static Dictionary<string, DailyAppTrafficEntry> CloneDayMap(Dictionary<string, DailyAppTrafficEntry> source)
    {
        var clone = new Dictionary<string, DailyAppTrafficEntry>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, entry) in source)
        {
            clone[key] = new DailyAppTrafficEntry
            {
                AppKey = entry.AppKey,
                ExeName = entry.ExeName,
                DisplayName = entry.DisplayName,
                ExePath = entry.ExePath,
                DownloadBytes = entry.DownloadBytes,
                UploadBytes = entry.UploadBytes,
            };
        }
        return clone;
    }

    private static void SanitizeSettings(AppSettings s)
    {
        if (!double.IsFinite(s.FloatingLeft))
            s.FloatingLeft = -1;
        if (!double.IsFinite(s.FloatingTop))
            s.FloatingTop = -1;
        s.FloatingDockEdge = Math.Clamp(s.FloatingDockEdge, 0, 3);
        s.FloatingOpacity = (!double.IsFinite(s.FloatingOpacity) || s.FloatingOpacity <= 0)
            ? DefaultFloatingOpacity
            : Math.Clamp(s.FloatingOpacity, MinFloatingOpacity, MaxFloatingOpacity);
    }

    private static AppSettings CloneSettings(AppSettings s) => new()
    {
        IsDarkMode = s.IsDarkMode,
        EngineEnabled = s.EngineEnabled,
        ShowFloatingWidget = s.ShowFloatingWidget,
        FloatingLeft = double.IsFinite(s.FloatingLeft) ? s.FloatingLeft : -1,
        FloatingTop = double.IsFinite(s.FloatingTop) ? s.FloatingTop : -1,
        HasSavedFloatingPosition = s.HasSavedFloatingPosition,
        FloatingPositionIsPhysicalPx = s.FloatingPositionIsPhysicalPx,
        FloatingDockEdge = Math.Clamp(s.FloatingDockEdge, 0, 3),
        FloatingPinExpanded = s.FloatingPinExpanded,
        FloatingTriFoldMode = s.FloatingTriFoldMode,
        FloatingOpacity = (!double.IsFinite(s.FloatingOpacity) || s.FloatingOpacity <= 0)
            ? DefaultFloatingOpacity
            : Math.Clamp(s.FloatingOpacity, MinFloatingOpacity, MaxFloatingOpacity),
        HideLocalConnections = s.HideLocalConnections,
        MinimizeToTrayOnClose = s.MinimizeToTrayOnClose,
    };

    private static SpeedLimitRule CloneRule(SpeedLimitRule r) => new()
    {
        Id = r.Id,
        ExeName = r.ExeName,
        DisplayName = r.DisplayName,
        ExePath = r.ExePath,
        MatchByFileName = r.MatchByFileName,
        DownloadLimitBytesPerSec = r.DownloadLimitBytesPerSec,
        UploadLimitBytesPerSec = r.UploadLimitBytesPerSec,
        IsBlocked = r.IsBlocked,
        Enabled = r.Enabled,
    };

    private static bool TryReadJsonFile<T>(
        string path,
        JsonSerializerOptions options,
        out T? value,
        out bool ioAccessFailed,
        bool moveCorruptInsteadOfCopy)
    {
        value = default;
        ioAccessFailed = false;

        if (!File.Exists(path))
            return false;

        for (int attempt = 0; attempt <= FileRetryDelaysMs.Length; attempt++)
        {
            try
            {
                using var fs = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                value = JsonSerializer.Deserialize<T>(fs, options);
                return value != null;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                BackupCorruptFile(path, moveCorruptInsteadOfCopy);
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == FileRetryDelaysMs.Length)
                {
                    ioAccessFailed = true;
                    return false;
                }
                Thread.Sleep(FileRetryDelaysMs[attempt]);
            }
        }

        ioAccessFailed = true;
        return false;
    }

    private static void BackupCorruptFile(string path, bool moveFile)
    {
        try
        {
            string stamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            string backupPath = $"{path}.corrupt.{stamp}.bak";
            if (moveFile)
                TryMoveFileWithRetry(path, backupPath, overwrite: true);
            else
                File.Copy(path, backupPath, overwrite: true);
        }
        catch
        {
            // Best-effort corrupt backup
        }
    }

    private static bool AtomicWriteJson<T>(string targetPath, T value, JsonSerializerOptions options)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch
            {
                return false;
            }
        }

        string tmp = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(
                tmp,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 16384,
                FileOptions.SequentialScan))
            {
                JsonSerializer.Serialize(fs, value, options);
                fs.Flush(flushToDisk: true);
            }

            return TryMoveFileWithRetry(tmp, targetPath, overwrite: true);
        }
        catch
        {
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }

    private static bool TryMoveFileWithRetry(string sourcePath, string destPath, bool overwrite)
    {
        for (int attempt = 0; attempt <= FileRetryDelaysMs.Length; attempt++)
        {
            try
            {
                File.Move(sourcePath, destPath, overwrite);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == FileRetryDelaysMs.Length)
                    return false;
                Thread.Sleep(FileRetryDelaysMs[attempt]);
            }
        }
        return false;
    }

    private static void TryDeleteFileWithRetry(string path)
    {
        for (int attempt = 0; attempt <= FileRetryDelaysMs.Length; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == FileRetryDelaysMs.Length)
                    return;
                Thread.Sleep(FileRetryDelaysMs[attempt]);
            }
        }
    }
}
