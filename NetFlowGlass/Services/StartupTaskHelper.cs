using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NetFlowGlass.Services;

public static class StartupTaskHelper
{
    private const string TaskName = "TrafficMonitor_AutoStart";
    private const string LegacyTaskName = "NetFlowGlass_AutoStart";
    private const string TaskXmlNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const long CacheTtlMs = 8_000;
    private const int DefaultSchtasksTimeoutMs = 4_000;

    // Strict lock hierarchy: AutoStartOperationLock -> AutoStartCacheLock
    private static readonly object AutoStartOperationLock = new();
    private static readonly object AutoStartCacheLock = new();

    private static bool _hasCache;
    private static bool _cachedEnabled;
    private static long _cacheTimestampTicks;
    private static string _cachedExePath = "";

    static StartupTaskHelper()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    private static string SchtasksExePath => Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    private static Encoding GetSchtasksEncoding()
    {
        try
        {
            int cp = unchecked((int)GetOEMCP());
            if (cp > 0)
                return Encoding.GetEncoding(cp);
        }
        catch
        {
            // Fallback to UTF-8 if OEM code page lookup fails
        }
        return Encoding.UTF8;
    }

    public static bool IsAutoStartEnabled() => IsAutoStartEnabled(false);

    public static bool IsAutoStartEnabled(bool forceRefresh)
    {
        string exePath = Environment.ProcessPath ?? "";
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        if (!forceRefresh && TryGetCachedEnabled(exePath, out bool fastCached))
            return fastCached;

        lock (AutoStartOperationLock)
        {
            if (!forceRefresh && TryGetCachedEnabled(exePath, out bool lockedCached))
                return lockedCached;

            bool active = IsScheduledTaskActiveForExe(exePath);
            UpdateCache(exePath, active);
            return active;
        }
    }

    public static Task<bool> IsAutoStartEnabledAsync(bool forceRefresh = false)
    {
        string exePath = Environment.ProcessPath ?? "";
        if (string.IsNullOrWhiteSpace(exePath))
            return Task.FromResult(false);

        if (!forceRefresh && TryGetCachedEnabled(exePath, out bool fastCached))
            return Task.FromResult(fastCached);

        return Task.Run(() => IsAutoStartEnabled(forceRefresh));
    }

    public static void RemoveLegacyTaskIfPresent()
    {
        lock (AutoStartOperationLock)
        {
            RemoveLegacyTaskIfPresentInternal();
        }
    }

    public static bool SetAutoStart(bool enable, out string errorMsg)
    {
        string exePath = Environment.ProcessPath ?? "";
        return SetAutoStart(enable, exePath, out errorMsg);
    }

    public static bool SetAutoStart(bool enable, string exePath, out string message)
    {
        lock (AutoStartOperationLock)
        {
            try
            {
                RemoveLegacyTaskIfPresentInternal();

                if (enable)
                {
                    if (string.IsNullOrWhiteSpace(exePath))
                    {
                        InvalidateCache();
                        message = "无法获取当前可执行文件路径";
                        return false;
                    }

                    if (TryCreateScheduledTask(exePath, out string err))
                    {
                        UpdateCache(exePath, true);
                        message = "已开启开机静默自启（免 UAC 弹窗）";
                        return true;
                    }

                    InvalidateCache();
                    message = string.IsNullOrWhiteSpace(err) ? "需要管理员权限才能设置计划任务" : err.Trim();
                    return false;
                }
                else
                {
                    var res = RunSchtasks($"/Delete /TN \"{TaskName}\" /F", DefaultSchtasksTimeoutMs);
                    if (res.ExitCode == 0 || IsTaskNotFoundOutput(res.StdErr, res.StdOut))
                    {
                        UpdateCache(exePath, false);
                        message = "已关闭开机自启";
                        return true;
                    }

                    InvalidateCache();
                    string err = !string.IsNullOrWhiteSpace(res.StdErr) ? res.StdErr : res.StdOut;
                    message = string.IsNullOrWhiteSpace(err) ? "需要管理员权限才能取消计划任务" : err.Trim();
                    return false;
                }
            }
            catch (Exception ex)
            {
                InvalidateCache();
                message = ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// Silently upgrades a legacy v1.0.7 CLI-created scheduled task (which defaults to stopping on batteries
    /// and terminating after 72 hours) to a Task Scheduler 1.2 XML definition when running elevated.
    /// </summary>
    public static void UpgradeLegacyScheduledTaskIfNeeded()
    {
        if (!Environment.IsPrivilegedProcess)
            return;

        string exePath = Environment.ProcessPath ?? "";
        if (string.IsNullOrWhiteSpace(exePath))
            return;

        lock (AutoStartOperationLock)
        {
            try
            {
                if (!TryQueryTaskXml(TaskName, out var doc) || doc == null)
                    return;

                if (!IsParsedTaskActiveForExe(doc, exePath))
                    return;

                var settings = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Settings");
                string? disallowBatteries = settings?.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "DisallowStartIfOnBatteries")
                    ?.Value.Trim();
                string? stopOnBatteries = settings?.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "StopIfGoingOnBatteries")
                    ?.Value.Trim();
                string? executionLimit = settings?.Elements()
                    .FirstOrDefault(e => e.Name.LocalName == "ExecutionTimeLimit")
                    ?.Value.Trim();

                bool hasBatteryFix = string.Equals(disallowBatteries, "false", StringComparison.OrdinalIgnoreCase) &&
                                     string.Equals(stopOnBatteries, "false", StringComparison.OrdinalIgnoreCase);
                bool hasUnlimitedDuration = string.Equals(executionLimit, "PT0S", StringComparison.OrdinalIgnoreCase);

                if (hasBatteryFix && hasUnlimitedDuration)
                {
                    UpdateCache(exePath, true);
                    return;
                }

                if (TryCreateScheduledTask(exePath, out _))
                {
                    UpdateCache(exePath, true);
                }
            }
            catch
            {
                // Non-fatal background upgrade; never disrupt app startup
            }
        }
    }

    /// <summary>
    /// Validates strictly from the start of commandText that it references the exact exePath,
    /// properly bounded by quotes, whitespace, or end-of-string.
    /// </summary>
    public static bool ReferencesExactExecutable(string? commandText, string exePath)
    {
        if (string.IsNullOrWhiteSpace(commandText) || string.IsNullOrWhiteSpace(exePath))
            return false;

        string expected = NormalizeFullPathSafe(exePath.Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(expected))
            return false;

        string trimmed = commandText.Trim();
        if (trimmed.Length == 0)
            return false;

        // Quoted path at start: "C:\Path With Spaces\NetFlowMonitor.exe" [args...]
        if (trimmed[0] == '"')
        {
            int closingQuote = trimmed.IndexOf('"', 1);
            if (closingQuote <= 1)
                return false;

            if (closingQuote < trimmed.Length - 1 && !char.IsWhiteSpace(trimmed[closingQuote + 1]))
                return false;

            string quotedCandidate = trimmed.Substring(1, closingQuote - 1);
            string normalizedCandidate = NormalizeFullPathSafe(quotedCandidate);
            return string.Equals(normalizedCandidate, expected, StringComparison.OrdinalIgnoreCase);
        }

        // Unquoted whole-string path (common in Task Scheduler <Command> elements even when path has spaces)
        if (string.Equals(NormalizeFullPathSafe(trimmed), expected, StringComparison.OrdinalIgnoreCase))
            return true;

        // Unquoted start-anchored path followed by whitespace and arguments
        string normalizedTrimmed = trimmed.Replace('/', Path.DirectorySeparatorChar);
        if (normalizedTrimmed.Length > expected.Length &&
            normalizedTrimmed.StartsWith(expected, StringComparison.OrdinalIgnoreCase) &&
            char.IsWhiteSpace(normalizedTrimmed[expected.Length]))
        {
            return true;
        }

        // Unquoted first whitespace-delimited token (e.g., relative / non-canonical slashes)
        int firstWs = -1;
        for (int i = 0; i < trimmed.Length; i++)
        {
            if (char.IsWhiteSpace(trimmed[i]))
            {
                firstWs = i;
                break;
            }
        }

        if (firstWs > 0)
        {
            string firstToken = trimmed.Substring(0, firstWs);
            if (string.Equals(NormalizeFullPathSafe(firstToken), expected, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool TryGetCachedEnabled(string exePath, out bool enabled)
    {
        lock (AutoStartCacheLock)
        {
            if (_hasCache &&
                string.Equals(_cachedExePath, exePath, StringComparison.OrdinalIgnoreCase) &&
                (Environment.TickCount64 - _cacheTimestampTicks) < CacheTtlMs)
            {
                enabled = _cachedEnabled;
                return true;
            }
        }
        enabled = false;
        return false;
    }

    private static void UpdateCache(string exePath, bool enabled)
    {
        lock (AutoStartCacheLock)
        {
            _cachedExePath = exePath ?? "";
            _cachedEnabled = enabled;
            _cacheTimestampTicks = Environment.TickCount64;
            _hasCache = true;
        }
    }

    private static void InvalidateCache()
    {
        lock (AutoStartCacheLock)
        {
            _hasCache = false;
        }
    }

    private static void RemoveLegacyTaskIfPresentInternal()
    {
        try
        {
            RunSchtasks($"/Delete /TN \"{LegacyTaskName}\" /F", 2500);
        }
        catch
        {
            // Ignore cleanup failure for legacy task
        }
    }

    private static bool IsScheduledTaskActiveForExe(string exePath)
    {
        if (!TryQueryTaskXml(TaskName, out var doc) || doc == null)
            return false;

        return IsParsedTaskActiveForExe(doc, exePath);
    }

    private static bool IsParsedTaskActiveForExe(XDocument doc, string exePath)
    {
        var root = doc.Root;
        if (root == null)
            return false;

        var settings = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Settings");
        var settingsEnabled = settings?.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled");
        if (settingsEnabled != null &&
            string.Equals(settingsEnabled.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool hasEnabledLogonTrigger = root.Descendants()
            .Where(e => e.Name.LocalName == "LogonTrigger")
            .Any(trigger =>
            {
                var triggerEnabled = trigger.Elements().FirstOrDefault(e => e.Name.LocalName == "Enabled");
                return triggerEnabled == null ||
                       !string.Equals(triggerEnabled.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase);
            });

        if (!hasEnabledLogonTrigger)
            return false;

        bool hasMatchingExec = root.Descendants()
            .Where(e => e.Name.LocalName == "Exec")
            .Any(exec =>
            {
                var cmd = exec.Elements().FirstOrDefault(e => e.Name.LocalName == "Command");
                return cmd != null && ReferencesExactExecutable(cmd.Value, exePath);
            });

        return hasMatchingExec;
    }

    private static bool TryQueryTaskXml(string taskName, out XDocument? doc)
    {
        doc = null;
        var res = RunSchtasks($"/Query /TN \"{taskName}\" /XML", DefaultSchtasksTimeoutMs);
        if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
            return false;

        try
        {
            string xml = res.StdOut.Trim();
            int firstLt = xml.IndexOf('<');
            if (firstLt > 0)
                xml = xml[firstLt..];
            doc = XDocument.Parse(xml, LoadOptions.None);
            return doc.Root != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryCreateScheduledTask(string exePath, out string errorMsg)
    {
        errorMsg = "";
        string fullExePath = NormalizeFullPathSafe(exePath);
        string workDir = Path.GetDirectoryName(fullExePath) ?? AppContext.BaseDirectory;
        string userId = GetCurrentUserId();

        XNamespace ns = TaskXmlNamespace;
        var logonTrigger = new XElement(ns + "LogonTrigger",
            new XElement(ns + "Enabled", "true"));
        if (!string.IsNullOrWhiteSpace(userId))
        {
            logonTrigger.Add(new XElement(ns + "UserId", userId));
        }

        var principal = new XElement(ns + "Principal", new XAttribute("id", "Author"));
        if (!string.IsNullOrWhiteSpace(userId))
        {
            principal.Add(new XElement(ns + "UserId", userId));
        }
        principal.Add(
            new XElement(ns + "LogonType", "InteractiveToken"),
            new XElement(ns + "RunLevel", "HighestAvailable"));

        string commandValue = fullExePath.Contains(' ') ? $"\"{fullExePath}\"" : fullExePath;

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-16", null),
            new XElement(ns + "Task",
                new XAttribute("version", "1.2"),
                new XElement(ns + "Triggers", logonTrigger),
                new XElement(ns + "Principals", principal),
                new XElement(ns + "Settings",
                    new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                    new XElement(ns + "StopIfGoingOnBatteries", "false"),
                    new XElement(ns + "AllowHardTerminate", "true"),
                    new XElement(ns + "StartWhenAvailable", "true"),
                    new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                    new XElement(ns + "AllowStartOnDemand", "true"),
                    new XElement(ns + "Enabled", "true"),
                    new XElement(ns + "Hidden", "false"),
                    new XElement(ns + "RunOnlyIfIdle", "false"),
                    new XElement(ns + "WakeToRun", "false"),
                    new XElement(ns + "ExecutionTimeLimit", "PT0S"),
                    new XElement(ns + "Priority", "7")),
                new XElement(ns + "Actions",
                    new XAttribute("Context", "Author"),
                    new XElement(ns + "Exec",
                        new XElement(ns + "Command", commandValue),
                        new XElement(ns + "Arguments", "--minimized"),
                        new XElement(ns + "WorkingDirectory", workDir)))));

        string tmpXml = Path.Combine(
            Path.GetTempPath(),
            $"TrafficMonitor_Task_{Environment.ProcessId}_{Guid.NewGuid():N}.xml");

        try
        {
            var writerSettings = new XmlWriterSettings
            {
                Encoding = Encoding.Unicode,
                Indent = true,
                OmitXmlDeclaration = false,
            };
            using (var fs = new FileStream(tmpXml, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var xw = XmlWriter.Create(fs, writerSettings))
            {
                doc.Save(xw);
            }

            var res = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tmpXml}\" /F", DefaultSchtasksTimeoutMs);
            if (res.ExitCode == 0)
                return true;

            errorMsg = !string.IsNullOrWhiteSpace(res.StdErr) ? res.StdErr : res.StdOut;
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tmpXml))
                    File.Delete(tmpXml);
            }
            catch
            {
                // Best-effort temp XML cleanup
            }
        }
    }

    private static string GetCurrentUserId()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User != null && !string.IsNullOrWhiteSpace(identity.User.Value))
                return identity.User.Value;
            if (!string.IsNullOrWhiteSpace(identity.Name))
                return identity.Name;
        }
        catch
        {
            // Fallback below
        }

        return string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";
    }

    private static string NormalizeFullPathSafe(string path)
    {
        string trimmed = (path ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
            return "";
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return trimmed.Replace('/', Path.DirectorySeparatorChar);
        }
    }

    private static bool IsTaskNotFoundOutput(string? stdErr, string? stdOut)
    {
        string combined = (stdErr ?? "") + "\n" + (stdOut ?? "");
        return combined.Contains("cannot find", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("does not exist", StringComparison.OrdinalIgnoreCase) ||
               combined.Contains("找不到", StringComparison.Ordinal) ||
               combined.Contains("不存在", StringComparison.Ordinal);
    }

    private readonly record struct SchtasksResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

    private static SchtasksResult RunSchtasks(string arguments, int timeoutMs)
    {
        try
        {
            Encoding oemEncoding = GetSchtasksEncoding();
            var psi = new ProcessStartInfo
            {
                FileName = SchtasksExePath,
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = oemEncoding,
                StandardErrorEncoding = oemEncoding,
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return new SchtasksResult(-1, "", "无法启动系统计划任务工具 (schtasks.exe)", false);
            }

            // Drain both stdout and stderr concurrently to eliminate pipe buffer deadlocks.
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> errTask = proc.StandardError.ReadToEndAsync();

            bool exited = proc.WaitForExit(timeoutMs);
            if (!exited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { proc.WaitForExit(500); } catch { }
                try { Task.WhenAll(outTask, errTask).Wait(250); } catch { }
                return new SchtasksResult(-1, "", "计划任务操作超时", true);
            }

            try { Task.WhenAll(outTask, errTask).Wait(1000); } catch { }
            string stdout = outTask.IsCompletedSuccessfully ? outTask.Result : "";
            string stderr = errTask.IsCompletedSuccessfully ? errTask.Result : "";

            return new SchtasksResult(proc.ExitCode, stdout, stderr, false);
        }
        catch (Exception ex)
        {
            return new SchtasksResult(-1, "", ex.Message, false);
        }
    }
}
