using System.IO;
using System.Text.Json;
using NetFlowGlass.Models;

namespace NetFlowGlass.Services;

public sealed class ConfigAndHistoryStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
    };

    private readonly string _dataDir;
    private readonly string _settingsPath;
    private readonly string _rulesPath;
    private readonly string _historyPath;

    private readonly object _historyLock = new();
    private readonly object _rulesLock = new();
    private readonly object _settingsLock = new();

    // Key: "yyyy-MM-dd" -> (AppKey -> DailyAppTrafficEntry)
    private Dictionary<string, Dictionary<string, DailyAppTrafficEntry>> _historyByDate = new(StringComparer.Ordinal);
    private List<SpeedLimitRule> _rules = new();
    private AppSettings _settings = new();
    private bool _historyDirty;

    public event Action? RulesChanged;
    public event Action? SettingsChanged;

    public ConfigAndHistoryStore(string? customDataDir = null)
    {
        _dataDir = customDataDir ?? ResolveWritableDataDirectory();
        Directory.CreateDirectory(_dataDir);

        _settingsPath = Path.Combine(_dataDir, "settings.json");
        _rulesPath = Path.Combine(_dataDir, "rules.json");
        _historyPath = Path.Combine(_dataDir, "history.json");

        LoadAll();
    }

    public string DataDirectory => _dataDir;

    private static string ResolveWritableDataDirectory()
    {
        string localDir = Path.Combine(AppContext.BaseDirectory, "data");
        try
        {
            Directory.CreateDirectory(localDir);
            string probe = Path.Combine(localDir, ".write_test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return localDir;
        }
        catch
        {
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TrafficMonitor",
                "data");
            Directory.CreateDirectory(appData);
            return appData;
        }
    }

    private void LoadAll()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath), JsonOpts);
                if (loaded != null) _settings = loaded;
            }
        }
        catch { /* defaults */ }

        try
        {
            if (File.Exists(_rulesPath))
            {
                var loaded = JsonSerializer.Deserialize<List<SpeedLimitRule>>(File.ReadAllText(_rulesPath), JsonOpts);
                if (loaded != null) _rules = loaded;
            }
        }
        catch { /* defaults */ }

        try
        {
            if (File.Exists(_historyPath))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, DailyAppTrafficEntry>>>(
                    File.ReadAllText(_historyPath), JsonOpts);
                if (loaded != null) _historyByDate = loaded;
            }
        }
        catch { /* defaults */ }
    }

    public AppSettings GetSettings()
    {
        lock (_settingsLock)
        {
            return new AppSettings
            {
                IsDarkMode = _settings.IsDarkMode,
                EngineEnabled = _settings.EngineEnabled,
                ShowFloatingWidget = _settings.ShowFloatingWidget,
                FloatingLeft = _settings.FloatingLeft,
                FloatingTop = _settings.FloatingTop,
                FloatingDockEdge = _settings.FloatingDockEdge,
                FloatingPinExpanded = _settings.FloatingPinExpanded,
                FloatingTriFoldMode = _settings.FloatingTriFoldMode,
                FloatingOpacity = _settings.FloatingOpacity <= 0 ? 0.86 : Math.Clamp(_settings.FloatingOpacity, 0.15, 1.0),
                HideLocalConnections = _settings.HideLocalConnections,
                MinimizeToTrayOnClose = _settings.MinimizeToTrayOnClose,
            };
        }
    }

    public void UpdateSettings(Action<AppSettings> mutator)
    {
        lock (_settingsLock)
        {
            mutator(_settings);
            AtomicWriteJson(_settingsPath, _settings);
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
        rule.Id = SpeedLimitRule.ComputeId(rule.ExeName, rule.ExePath, rule.MatchByFileName);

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
            AtomicWriteJson(_rulesPath, _rules);
        }
        RulesChanged?.Invoke();
    }

    public void RemoveRule(string ruleId)
    {
        bool removed;
        lock (_rulesLock)
        {
            removed = _rules.RemoveAll(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
                AtomicWriteJson(_rulesPath, _rules);
        }
        if (removed)
            RulesChanged?.Invoke();
    }

    public int AddCommonPcdnUploadPresets()
    {
        var presets = new (string Exe, string Desc, long UploadKb)[]
        {
            ("QQLive.exe", "腾讯视频", 150),
            ("QQLiveService.exe", "腾讯视频后台服务", 10),
            ("QQLiveLCService.exe", "腾讯视频连接服务", 25),
            ("TMPThumbHD.exe", "腾讯视频高清缩略图组件", 25),
            ("hardwarecheck.exe", "腾讯视频硬件检测辅助", 10),
            ("Autoupdate.exe", "BaiduNetdiskUpdate", 100),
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

        int added = 0;
        lock (_rulesLock)
        {
            foreach (var p in presets)
            {
                string id = SpeedLimitRule.ComputeId(p.Exe, "", matchByFileName: true);
                if (_rules.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)))
                    continue;

                _rules.Add(new SpeedLimitRule
                {
                    Id = id,
                    ExeName = p.Exe,
                    DisplayName = p.Desc,
                    ExePath = "",
                    MatchByFileName = true,
                    DownloadLimitBytesPerSec = 0,
                    UploadLimitBytesPerSec = p.UploadKb * 1024L,
                    IsBlocked = false,
                    Enabled = true,
                });
                added++;
            }

            if (added > 0)
                AtomicWriteJson(_rulesPath, _rules);
        }

        if (added > 0)
            RulesChanged?.Invoke();
        return added;
    }

    public void RecordTraffic(string appKey, string exeName, string displayName, string exePath, long downloadBytes, long uploadBytes, DateOnly? dateOverride = null)
    {
        if (downloadBytes <= 0 && uploadBytes <= 0) return;

        string dateKey = (dateOverride ?? DateOnly.FromDateTime(DateTime.Now)).ToString("yyyy-MM-dd");
        lock (_historyLock)
        {
            if (!_historyByDate.TryGetValue(dateKey, out var dayMap))
            {
                dayMap = new Dictionary<string, DailyAppTrafficEntry>(StringComparer.OrdinalIgnoreCase);
                _historyByDate[dateKey] = dayMap;
            }

            if (!dayMap.TryGetValue(appKey, out var entry))
            {
                entry = new DailyAppTrafficEntry
                {
                    AppKey = appKey,
                    ExeName = exeName,
                    DisplayName = displayName,
                    ExePath = exePath,
                };
                dayMap[appKey] = entry;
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
            _historyDirty = true;
        }
    }

    public (long TodayDownload, long TodayUpload) QueryTodayTotals(DateOnly? dateOverride = null)
    {
        string todayKey = (dateOverride ?? DateOnly.FromDateTime(DateTime.Now)).ToString("yyyy-MM-dd");
        lock (_historyLock)
        {
            if (!_historyByDate.TryGetValue(todayKey, out var dayMap))
                return (0, 0);

            long down = 0;
            long up = 0;
            foreach (var item in dayMap.Values)
            {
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
                if (!DateOnly.TryParseExact(dateStr, "yyyy-MM-dd", out var d))
                    continue;
                if (startDate.HasValue && d < startDate.Value)
                    continue;
                if (endDate.HasValue && d > endDate.Value)
                    continue;

                foreach (var (_, item) in dayMap)
                {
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
                    }
                }
            }
        }

        return (totalDown, totalUp, merged.Values.ToList());
    }

    public void ClearHistory()
    {
        lock (_historyLock)
        {
            _historyByDate.Clear();
            _historyDirty = false;
            AtomicWriteJson(_historyPath, _historyByDate);
        }
    }

    public void FlushHistoryIfDirty()
    {
        lock (_historyLock)
        {
            if (!_historyDirty) return;
            _historyDirty = false;
            AtomicWriteJson(_historyPath, _historyByDate);
        }
    }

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

    private static void AtomicWriteJson<T>(string targetPath, T value)
    {
        try
        {
            string tmp = targetPath + ".tmp";
            string json = JsonSerializer.Serialize(value, JsonOpts);
            File.WriteAllText(tmp, json);
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
            // Ignore transient disk write contention
        }
    }
}
