using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetFlowGlass.Services;

public sealed class ReleaseManifest
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

    [JsonPropertyName("displayVersion")]
    public string DisplayVersion { get; set; } = "v1.0";

    [JsonPropertyName("tagName")]
    public string TagName { get; set; } = "v1.0";

    [JsonPropertyName("publishedAt")]
    public string PublishedAt { get; set; } = "";

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = "";

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    [JsonPropertyName("notes")]
    public List<string> Notes { get; set; } = new();
}

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentDisplayVersion,
    ReleaseManifest? Manifest,
    string ErrorMessage);

public static class UpdateService
{
    public static readonly string CurrentVersionString = ResolveAssemblyVersionString();
    public static readonly string CurrentDisplayVersion = $"v{CurrentVersionString}";

    private static string ResolveAssemblyVersionString()
    {
        var v = typeof(UpdateService).Assembly.GetName().Version;
        if (v == null) return "1.0.6";
        return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    /// <summary>
    /// Returns true when a kernel driver entry (WinDivert64.sys / WinDivert32.sys) in an OTA archive
    /// is already present and intact in the application directory, allowing OTA staging to skip
    /// writing any .sys file into %TEMP% (preventing duplicate antivirus RiskTool notifications and SCM locks).
    /// </summary>
    public static bool ShouldSkipExtractingDriverEntry(string entryFullName, string appBaseDirectory)
    {
        string fileName = Path.GetFileName(entryFullName);
        if (string.IsNullOrWhiteSpace(fileName))
            return true;

        if (!string.Equals(fileName, "WinDivert64.sys", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(fileName, "WinDivert32.sys", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(appBaseDirectory))
            return false;

        try
        {
            string localDriverPath = Path.Combine(appBaseDirectory, fileName);
            var info = new FileInfo(localDriverPath);
            return info.Exists && info.Length > 10_240;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Selectively extracts an OTA zip stream into extractDir while never touching user data/
    /// and skipping WinDivert*.sys when already present in appBaseDirectory.
    /// </summary>
    public static int ExtractUpdateArchiveSmart(Stream zipStream, string extractDir, string appBaseDirectory)
    {
        Directory.CreateDirectory(extractDir);
        string fullExtractRoot = Path.GetFullPath(extractDir);
        if (!fullExtractRoot.EndsWith(Path.DirectorySeparatorChar))
            fullExtractRoot += Path.DirectorySeparatorChar;

        int extractedCount = 0;
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            string normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (normalized.StartsWith("data/", StringComparison.OrdinalIgnoreCase))
                continue;

            if (ShouldSkipExtractingDriverEntry(normalized, appBaseDirectory))
                continue;

            string destPath = Path.GetFullPath(Path.Combine(extractDir, normalized));
            if (!destPath.StartsWith(fullExtractRoot, StringComparison.OrdinalIgnoreCase))
                continue;

            string? parentDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            entry.ExtractToFile(destPath, overwrite: true);
            extractedCount++;
        }

        return extractedCount;
    }

    public const string ManifestUrl =
        "https://raw.githubusercontent.com/xy714490423-creator/traffic-monitor/main/release-manifest.json";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TrafficMonitor-Updater/1.0");
        client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
        {
            NoCache = true,
        };
        return client;
    }

    public static Version ParseNormalizedVersion(string? raw)
    {
        string s = (raw ?? "1.0.0").Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];

        var parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) s = $"{parts[0]}.0.0";
        else if (parts.Length == 2) s = $"{parts[0]}.{parts[1]}.0";

        return Version.TryParse(s, out var v) ? v : new Version(1, 0, 0);
    }

    public static bool IsRemoteNewer(string currentVersion, string remoteVersion)
    {
        return ParseNormalizedVersion(remoteVersion) > ParseNormalizedVersion(currentVersion);
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            string urlWithBust = $"{ManifestUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            using var resp = await Http.GetAsync(urlWithBust, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    false,
                    false,
                    CurrentDisplayVersion,
                    null,
                    $"连接更新服务器返回状态码 {(int)resp.StatusCode}");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<ReleaseManifest>(json);
            if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version))
            {
                return new UpdateCheckResult(false, false, CurrentDisplayVersion, null, "未能解析在线版本清单");
            }

            bool hasNew = IsRemoteNewer(CurrentVersionString, manifest.Version);
            return new UpdateCheckResult(true, hasNew, CurrentDisplayVersion, manifest, "");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(false, false, CurrentDisplayVersion, null, $"网络请求失败：{ex.Message}");
        }
    }

    public static async Task<(bool Ok, string ScriptPath, string Error)> DownloadAndStageUpdateAsync(
        ReleaseManifest manifest,
        IProgress<double>? progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(manifest.DownloadUrl))
            return (false, "", "更新清单中未包含下载地址");

        string stagingRoot = Path.Combine(Path.GetTempPath(), "TrafficMonitor_OTA_" + Guid.NewGuid().ToString("N"));
        string extractDir = Path.Combine(stagingRoot, "extracted");
        string appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        try
        {
            using var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            dlClient.DefaultRequestHeaders.UserAgent.ParseAdd("TrafficMonitor-Updater/1.0");

            using var resp = await dlClient.GetAsync(manifest.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long? totalLen = resp.Content.Headers.ContentLength;
            using var zipMemory = new MemoryStream(totalLen.HasValue && totalLen.Value > 0 ? (int)Math.Min(totalLen.Value, 16 * 1024 * 1024) : 512 * 1024);
            await using (var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            {
                byte[] buf = new byte[65536];
                long readTotal = 0;
                int read;
                while ((read = await netStream.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await zipMemory.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                    readTotal += read;
                    if (totalLen.HasValue && totalLen.Value > 0)
                    {
                        progress?.Report(Math.Clamp((double)readTotal * 100.0 / totalLen.Value, 0, 98));
                    }
                }
            }

            byte[] fileBytes = zipMemory.ToArray();

            // Verify SHA-256 integrity purely in memory before extracting anything to disk
            if (!string.IsNullOrWhiteSpace(manifest.Sha256))
            {
                string actualHash = Convert.ToHexString(SHA256.HashData(fileBytes));
                if (!string.Equals(actualHash, manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "", $"安装包 SHA-256 校验未通过（预期 {manifest.Sha256[..8]}...，实际 {actualHash[..8]}...）");
                }
            }

            Directory.CreateDirectory(stagingRoot);
            zipMemory.Position = 0;
            ExtractUpdateArchiveSmart(zipMemory, extractDir, appDir);

            string exePath = Environment.ProcessPath ?? Path.Combine(appDir, "NetFlowMonitor.exe");
            int currentPid = Environment.ProcessId;

            string scriptPath = Path.Combine(stagingRoot, "apply_update.ps1");
            string psScript = $@"
$ErrorActionPreference = 'SilentlyContinue'
for ($i = 0; $i -lt 40; $i++) {{
    if (-not (Get-Process -Id {currentPid} -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 250
}}
Start-Sleep -Milliseconds 300
Copy-Item -Path '{extractDir}\*' -Destination '{appDir}' -Recurse -Force
Start-Process -FilePath '{exePath}' -ArgumentList '--no-elevate' -WorkingDirectory '{appDir}'
Start-Sleep -Seconds 2
Remove-Item -Path '{stagingRoot}' -Recurse -Force
";
            await File.WriteAllTextAsync(scriptPath, psScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct).ConfigureAwait(false);
            progress?.Report(100);
            return (true, scriptPath, "");
        }
        catch (Exception ex)
        {
            return (false, "", $"下载或解压更新包失败：{ex.Message}");
        }
    }

    public static void LaunchStagedUpdaterScript(string scriptPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{scriptPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        Process.Start(psi);
    }
}
