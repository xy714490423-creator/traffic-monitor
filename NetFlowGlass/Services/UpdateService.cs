using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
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

    [JsonPropertyName("forceUpdate")]
    public bool ForceUpdate { get; set; } = false;

    [JsonPropertyName("minRequiredVersion")]
    public string MinRequiredVersion { get; set; } = "";

    [JsonPropertyName("notes")]
    public List<string> Notes { get; set; } = new();
}

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentDisplayVersion,
    ReleaseManifest? Manifest,
    string ErrorMessage,
    bool IsMandatoryUpdate = false);

public static class UpdateService
{
    public const string ManifestUrl =
        "https://raw.githubusercontent.com/xy714490423-creator/traffic-monitor/main/release-manifest.json";

    private const int MaxRedirects = 5;
    private const long MaxManifestBytes = 2L * 1024 * 1024;           // 2 MB
    private const long MaxDownloadBytes = 100L * 1024 * 1024;         // 100 MB
    private const int MaxArchiveEntries = 500;
    private const long MaxSingleEntryBytes = 100L * 1024 * 1024;      // 100 MB
    private const long MaxTotalUncompressedBytes = 256L * 1024 * 1024;// 256 MB

    private static readonly HashSet<string> AllowedUpdateHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "raw.githubusercontent.com",
    };

    public static readonly string CurrentVersionString = ResolveAssemblyVersionString();
    public static readonly string CurrentDisplayVersion = $"v{CurrentVersionString}";

    private static readonly HttpClient Http = CreateHttpClient();

    private static string ResolveAssemblyVersionString()
    {
        var v = typeof(UpdateService).Assembly.GetName().Version;
        if (v == null) return "1.0.7";
        return v.Revision > 0
            ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}.{v.Revision}"
            : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TrafficMonitor-Updater/1.1");
        client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
        {
            NoCache = true,
        };
        return client;
    }

    private readonly struct ParsedSemVer : IComparable<ParsedSemVer>
    {
        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public int Revision { get; }
        public string[]? Prerelease { get; }

        public ParsedSemVer(int major, int minor, int patch, int revision, string[]? prerelease)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            Revision = revision;
            Prerelease = prerelease;
        }

        public int CompareTo(ParsedSemVer other)
        {
            int c = Major.CompareTo(other.Major);
            if (c != 0) return c;
            c = Minor.CompareTo(other.Minor);
            if (c != 0) return c;
            c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;
            c = Revision.CompareTo(other.Revision);
            if (c != 0) return c;

            bool thisHasPre = Prerelease is { Length: > 0 };
            bool otherHasPre = other.Prerelease is { Length: > 0 };

            if (!thisHasPre && !otherHasPre) return 0;
            if (!thisHasPre) return 1;  // Stable release > prerelease (e.g., 1.0.8 > 1.0.8-rc.1)
            if (!otherHasPre) return -1;

            int minLen = Math.Min(Prerelease!.Length, other.Prerelease!.Length);
            for (int i = 0; i < minLen; i++)
            {
                string a = Prerelease[i];
                string b = other.Prerelease[i];
                if (string.Equals(a, b, StringComparison.Ordinal))
                    continue;

                bool aNum = IsAsciiDigits(a);
                bool bNum = IsAsciiDigits(b);

                if (aNum && bNum)
                {
                    int numCmp = CompareNumericStrings(a, b);
                    if (numCmp != 0) return numCmp;
                }
                else if (aNum)
                {
                    return -1; // SemVer 2.0: numeric identifiers always have lower precedence than non-numeric
                }
                else if (bNum)
                {
                    return 1;
                }
                else
                {
                    int lexCmp = StringComparer.Ordinal.Compare(a, b);
                    if (lexCmp != 0) return lexCmp;
                }
            }

            return Prerelease.Length.CompareTo(other.Prerelease.Length);
        }

        private static bool IsAsciiDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char ch in s)
            {
                if (ch < '0' || ch > '9') return false;
            }
            return true;
        }

        private static int CompareNumericStrings(string a, string b)
        {
            string aTrim = a.TrimStart('0');
            string bTrim = b.TrimStart('0');
            if (aTrim.Length != bTrim.Length)
                return aTrim.Length.CompareTo(bTrim.Length);
            return StringComparer.Ordinal.Compare(aTrim, bTrim);
        }
    }

    private static bool IsValidSemVerIdentifier(string id)
    {
        if (string.IsNullOrEmpty(id)) return false;
        foreach (char ch in id)
        {
            bool ok = (ch >= '0' && ch <= '9') ||
                      (ch >= 'A' && ch <= 'Z') ||
                      (ch >= 'a' && ch <= 'z') ||
                      ch == '-';
            if (!ok) return false;
        }
        return true;
    }

    private static bool TryParseSemVer(string? raw, out ParsedSemVer parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        if (s.Length == 0)
            return false;

        // 1. Strip & validate +build metadata BEFORE -prerelease (SemVer 2.0 §10)
        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            string buildMeta = s[(plusIdx + 1)..];
            if (string.IsNullOrEmpty(buildMeta))
                return false;

            string[] buildParts = buildMeta.Split('.', StringSplitOptions.None);
            foreach (string bp in buildParts)
            {
                if (!IsValidSemVerIdentifier(bp))
                    return false;
            }
            s = s[..plusIdx];
        }

        // 2. Strip & validate -prerelease
        string[]? prerelease = null;
        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            string pre = s[(dashIdx + 1)..];
            if (string.IsNullOrEmpty(pre))
                return false;

            string[] preParts = pre.Split('.', StringSplitOptions.None);
            foreach (string pp in preParts)
            {
                if (!IsValidSemVerIdentifier(pp))
                    return false;
            }
            prerelease = preParts;
            s = s[..dashIdx];
        }

        if (string.IsNullOrEmpty(s))
            return false;

        // 3. Parse 1..4 numeric parts using NumberStyles.None & CultureInfo.InvariantCulture
        string[] parts = s.Split('.', StringSplitOptions.None);
        if (parts.Length < 1 || parts.Length > 4)
            return false;

        Span<int> nums = stackalloc int[4];
        nums.Clear();
        for (int i = 0; i < parts.Length; i++)
        {
            if (string.IsNullOrEmpty(parts[i]) ||
                !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int val) ||
                val < 0)
            {
                return false;
            }
            nums[i] = val;
        }

        parsed = new ParsedSemVer(nums[0], nums[1], nums[2], nums[3], prerelease);
        return true;
    }

    public static Version ParseNormalizedVersion(string? raw)
    {
        if (TryParseSemVer(raw, out var parsed))
            return new Version(parsed.Major, parsed.Minor, parsed.Patch, parsed.Revision);
        return new Version(0, 0, 0, 0);
    }

    public static bool IsRemoteNewer(string currentVersion, string remoteVersion)
    {
        if (!TryParseSemVer(currentVersion, out var current))
            return false;
        if (!TryParseSemVer(remoteVersion, out var remote))
            return false;
        return remote.CompareTo(current) > 0;
    }

    private static bool IsWinDivertDriverFileName(string fileName)
    {
        return string.Equals(fileName, "WinDivert64.sys", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fileName, "WinDivert32.sys", StringComparison.OrdinalIgnoreCase);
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

        if (!IsWinDivertDriverFileName(fileName))
            return false;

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
    /// SHA-256 verified variant: skips extracting WinDivert*.sys ONLY if the local file exists
    /// AND its SHA-256 identically matches the zip entry's SHA-256 digest.
    /// </summary>
    public static bool ShouldSkipExtractingDriverEntry(
        string entryFullName,
        string appBaseDirectory,
        byte[]? archiveEntrySha256)
    {
        string fileName = Path.GetFileName(entryFullName);
        if (string.IsNullOrWhiteSpace(fileName))
            return true;

        if (!IsWinDivertDriverFileName(fileName))
            return false;

        if (string.IsNullOrWhiteSpace(appBaseDirectory))
            return false;

        if (archiveEntrySha256 == null || archiveEntrySha256.Length != 32)
            return false;

        try
        {
            string localDriverPath = Path.Combine(appBaseDirectory, fileName);
            var info = new FileInfo(localDriverPath);
            if (!info.Exists || info.Length == 0)
                return false;

            using var fs = new FileStream(
                localDriverPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            byte[] localHash = SHA256.HashData(fs);
            return CryptographicOperations.FixedTimeEquals(localHash, archiveEntrySha256);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Selectively extracts an OTA zip stream into extractDir with strict ZipSlip/ADS defense,
    /// entry/size budgets, user data/ protection, and SHA-256 verified WinDivert driver skipping.
    /// </summary>
    public static int ExtractUpdateArchiveSmart(Stream zipStream, string extractDir, string appBaseDirectory)
    {
        Directory.CreateDirectory(extractDir);
        string fullExtractRoot = Path.GetFullPath(extractDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        int extractedCount = 0;
        long totalUncompressedBytes = 0;
        byte[] copyBuffer = new byte[65536];

        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > MaxArchiveEntries)
        {
            throw new InvalidDataException($"更新包条目数量 ({archive.Entries.Count}) 超出安全上限 ({MaxArchiveEntries})");
        }

        foreach (var entry in archive.Entries)
        {
            string rawName = entry.FullName;
            if (string.IsNullOrEmpty(rawName))
                continue;

            if (rawName.IndexOf('\0') >= 0 || rawName.IndexOf(':') >= 0)
            {
                throw new InvalidDataException($"更新包包含非法路径或 ADS 流: {rawName}");
            }

            string candidateRel = rawName.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(candidateRel))
            {
                throw new InvalidDataException($"更新包包含绝对路径条目: {rawName}");
            }

            string destPath = Path.GetFullPath(Path.Combine(fullExtractRoot, candidateRel));
            string rel = Path.GetRelativePath(fullExtractRoot, destPath);

            bool isDirectoryEntry = string.IsNullOrEmpty(entry.Name) &&
                                    (rawName.EndsWith('/') || rawName.EndsWith('\\'));

            if (string.IsNullOrEmpty(rel) ||
                rel == ".." ||
                rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                Path.IsPathRooted(rel) ||
                rel.IndexOf(':') >= 0 ||
                (rel == "." && !isDirectoryEntry))
            {
                throw new InvalidDataException($"检测到更新包路径穿越风险 (ZipSlip): {rawName}");
            }

            if (isDirectoryEntry)
                continue;

            // Block any canonical path touching user data/ (including ./data/rules.json, data /..., data../...)
            string[] segments = rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0 &&
                segments[0].TrimEnd(' ', '.').Equals("data", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (string seg in segments)
            {
                if (seg.EndsWith(' ') || seg.EndsWith('.'))
                {
                    throw new InvalidDataException($"更新包包含非法尾部空格或点号路径段: {rawName}");
                }
            }

            if (!string.IsNullOrEmpty(entry.Name) &&
                entry.Name != "." &&
                entry.Name != ".." &&
                (entry.Name.EndsWith(' ') || entry.Name.EndsWith('.')))
            {
                throw new InvalidDataException($"更新包包含非法尾部空格或点号路径段: {rawName}");
            }

            if (entry.Length < 0 || entry.Length > MaxSingleEntryBytes)
            {
                throw new InvalidDataException($"更新包单文件体积超出安全限制: {rel}");
            }

            if (entry.Length > MaxTotalUncompressedBytes - totalUncompressedBytes)
            {
                throw new InvalidDataException("更新包解压总体积超出 256 MB 安全限制");
            }

            string fileName = Path.GetFileName(rel);
            if (IsWinDivertDriverFileName(fileName))
            {
                using var driverMs = new MemoryStream(entry.Length > 0 && entry.Length <= 4 * 1024 * 1024 ? (int)entry.Length : 131072);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long entryBytes = 0;

                using (var entryStream = entry.Open())
                {
                    int read;
                    while ((read = entryStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                    {
                        entryBytes += read;
                        totalUncompressedBytes += read;
                        if (entryBytes > MaxSingleEntryBytes)
                            throw new InvalidDataException($"更新包驱动文件体积超出安全限制: {rel}");
                        if (totalUncompressedBytes > MaxTotalUncompressedBytes)
                            throw new InvalidDataException("更新包解压总体积超出 256 MB 安全限制");

                        hasher.AppendData(copyBuffer, 0, read);
                        driverMs.Write(copyBuffer, 0, read);
                    }
                }

                byte[] entrySha256 = hasher.GetHashAndReset();
                if (ShouldSkipExtractingDriverEntry(rel, appBaseDirectory, entrySha256))
                    continue;

                string? driverParentDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(driverParentDir))
                    Directory.CreateDirectory(driverParentDir);

                using (var outFs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    driverMs.Position = 0;
                    driverMs.CopyTo(outFs);
                }
                extractedCount++;
                continue;
            }

            string? parentDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            long writtenEntryBytes = 0;
            using (var entryStream = entry.Open())
            using (var outFs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                int read;
                while ((read = entryStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                {
                    writtenEntryBytes += read;
                    totalUncompressedBytes += read;
                    if (writtenEntryBytes > MaxSingleEntryBytes)
                        throw new InvalidDataException($"更新包单文件实际体积超出安全限制: {rel}");
                    if (totalUncompressedBytes > MaxTotalUncompressedBytes)
                        throw new InvalidDataException("更新包解压总体积超出 256 MB 安全限制");

                    outFs.Write(copyBuffer, 0, read);
                }
            }
            extractedCount++;
        }

        return extractedCount;
    }

    private static bool TryValidateUpdateUri(string? rawUrl, out Uri? uri, out string error)
    {
        uri = null;
        error = "";
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed))
        {
            error = "更新地址格式无效";
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "安全策略已拒绝非 HTTPS 更新连接";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo) || !parsed.IsDefaultPort)
        {
            error = "安全策略已拒绝包含自定义端口或凭据的更新地址";
            return false;
        }

        if (!AllowedUpdateHosts.Contains(parsed.Host))
        {
            error = $"安全策略已拒绝未知更新主机：{parsed.Host}";
            return false;
        }

        uri = parsed;
        return true;
    }

    private static bool IsRedirectStatusCode(HttpStatusCode code)
    {
        int n = (int)code;
        return n is 301 or 302 or 303 or 307 or 308;
    }

    private static async Task<(HttpResponseMessage? Response, string Error)> SendWithValidatedRedirectsAsync(
        string initialUrl,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        if (!TryValidateUpdateUri(initialUrl, out var currentUri, out string initErr) || currentUri == null)
            return (null, initErr);

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var resp = await Http.SendAsync(req, completionOption, ct).ConfigureAwait(false);

            if (!IsRedirectStatusCode(resp.StatusCode))
            {
                return (resp, "");
            }

            Uri? location = resp.Headers.Location;
            resp.Dispose();

            if (hop == MaxRedirects)
                return (null, "更新请求重定向次数超出安全限制");

            if (location == null)
                return (null, "更新服务器返回了无效的重定向位置");

            if (!Uri.TryCreate(currentUri, location, out var nextUri) || nextUri == null)
                return (null, "更新服务器返回了无效的重定向位置");

            if (!TryValidateUpdateUri(nextUri.AbsoluteUri, out var validatedNext, out string hopErr) || validatedNext == null)
                return (null, hopErr);

            currentUri = validatedNext;
        }

        return (null, "更新请求重定向次数超出安全限制");
    }

    private static bool TryParseSha256Hex(string? raw, out byte[] expectedBytes, out string normalizedHex)
    {
        expectedBytes = Array.Empty<byte>();
        normalizedHex = (raw ?? "").Trim();
        if (normalizedHex.Length != 64)
            return false;

        foreach (char ch in normalizedHex)
        {
            bool isHex = (ch >= '0' && ch <= '9') ||
                         (ch >= 'a' && ch <= 'f') ||
                         (ch >= 'A' && ch <= 'F');
            if (!isHex)
                return false;
        }

        try
        {
            expectedBytes = Convert.FromHexString(normalizedHex);
            return expectedBytes.Length == 32;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));
        CancellationToken opCt = timeoutCts.Token;

        try
        {
            string urlWithBust = $"{ManifestUrl}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            var (resp, reqErr) = await SendWithValidatedRedirectsAsync(
                urlWithBust,
                HttpCompletionOption.ResponseHeadersRead,
                opCt).ConfigureAwait(false);

            if (resp == null)
                return new UpdateCheckResult(false, false, CurrentDisplayVersion, null, reqErr);

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    return new UpdateCheckResult(
                        false,
                        false,
                        CurrentDisplayVersion,
                        null,
                        $"连接更新服务器返回状态码 {(int)resp.StatusCode}");
                }

                long? contentLen = resp.Content.Headers.ContentLength;
                if (contentLen.HasValue && contentLen.Value > MaxManifestBytes)
                {
                    return new UpdateCheckResult(false, false, CurrentDisplayVersion, null, "在线版本清单体积超出 2 MB 安全限制");
                }

                using var ms = new MemoryStream(contentLen.HasValue && contentLen.Value > 0 ? (int)Math.Min(contentLen.Value, MaxManifestBytes) : 4096);
                await using (var netStream = await resp.Content.ReadAsStreamAsync(opCt).ConfigureAwait(false))
                {
                    byte[] buf = new byte[16384];
                    long total = 0;
                    int read;
                    while ((read = await netStream.ReadAsync(buf, opCt).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > MaxManifestBytes)
                        {
                            return new UpdateCheckResult(false, false, CurrentDisplayVersion, null, "在线版本清单体积超出 2 MB 安全限制");
                        }
                        await ms.WriteAsync(buf.AsMemory(0, read), opCt).ConfigureAwait(false);
                    }
                }

                ms.Position = 0;
                var manifest = await JsonSerializer.DeserializeAsync<ReleaseManifest>(ms, cancellationToken: opCt).ConfigureAwait(false);
                if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version))
                {
                    return new UpdateCheckResult(false, false, CurrentDisplayVersion, null, "未能解析在线版本清单");
                }

                if (!TryParseSemVer(manifest.Version, out _))
                {
                    return new UpdateCheckResult(false, false, CurrentDisplayVersion, null, $"在线版本清单包含无效版本号：{manifest.Version}");
                }

                bool hasNew = IsRemoteNewer(CurrentVersionString, manifest.Version);
                bool isMandatory = hasNew && (
                    manifest.ForceUpdate ||
                    (!string.IsNullOrWhiteSpace(manifest.MinRequiredVersion) &&
                     IsRemoteNewer(CurrentVersionString, manifest.MinRequiredVersion)));

                return new UpdateCheckResult(true, hasNew, CurrentDisplayVersion, manifest, "", isMandatory);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UpdateCheckResult(false, false, CurrentDisplayVersion, null, "检查更新超时，请稍后重试");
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

        if (!TryValidateUpdateUri(manifest.DownloadUrl, out _, out string urlErr))
            return (false, "", urlErr);

        if (!TryParseSha256Hex(manifest.Sha256, out byte[] expectedHashBytes, out string normalizedSha256))
            return (false, "", "更新清单缺少有效的 64 位 SHA-256 校验值，已拒绝安装");

        string stagingRoot = Path.Combine(Path.GetTempPath(), "TrafficMonitor_OTA_" + Guid.NewGuid().ToString("N"));
        string extractDir = Path.Combine(stagingRoot, "extracted");
        string appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(5));
        CancellationToken opCt = timeoutCts.Token;

        try
        {
            var (resp, reqErr) = await SendWithValidatedRedirectsAsync(
                manifest.DownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                opCt).ConfigureAwait(false);

            if (resp == null)
                return (false, "", reqErr);

            using var zipMemory = new MemoryStream(512 * 1024);
            byte[] actualHashBytes;

            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                    return (false, "", $"下载更新包失败，服务器返回状态码 {(int)resp.StatusCode}");

                long? totalLen = resp.Content.Headers.ContentLength;
                if (totalLen.HasValue && totalLen.Value > MaxDownloadBytes)
                    return (false, "", "安装包体积超出 100 MB 安全限制");

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var netStream = await resp.Content.ReadAsStreamAsync(opCt).ConfigureAwait(false);

                byte[] buf = new byte[65536];
                long readTotal = 0;
                while (true)
                {
                    int read;
                    using (var readIdleCts = CancellationTokenSource.CreateLinkedTokenSource(opCt))
                    {
                        readIdleCts.CancelAfter(TimeSpan.FromSeconds(30));
                        read = await netStream.ReadAsync(buf, readIdleCts.Token).ConfigureAwait(false);
                    }

                    if (read <= 0)
                        break;

                    readTotal += read;
                    if (readTotal > MaxDownloadBytes)
                        return (false, "", "安装包体积超出 100 MB 安全限制");

                    hasher.AppendData(buf, 0, read);
                    await zipMemory.WriteAsync(buf.AsMemory(0, read), opCt).ConfigureAwait(false);

                    if (totalLen.HasValue && totalLen.Value > 0)
                    {
                        progress?.Report(Math.Clamp((double)readTotal * 100.0 / totalLen.Value, 0, 98));
                    }
                }

                if (readTotal == 0)
                    return (false, "", "下载的更新包为空");

                actualHashBytes = hasher.GetHashAndReset();
            }

            // Mandatory constant-time SHA-256 integrity check before touching disk
            if (!CryptographicOperations.FixedTimeEquals(actualHashBytes, expectedHashBytes))
            {
                string actualHex = Convert.ToHexString(actualHashBytes);
                string expectedPreview = normalizedSha256[..Math.Min(8, normalizedSha256.Length)];
                string actualPreview = actualHex[..Math.Min(8, actualHex.Length)];
                return (false, "", $"安装包 SHA-256 校验未通过（预期 {expectedPreview}...，实际 {actualPreview}...）");
            }

            Directory.CreateDirectory(stagingRoot);
            zipMemory.Position = 0;
            int extractedCount = ExtractUpdateArchiveSmart(zipMemory, extractDir, appDir);
            if (extractedCount <= 0)
            {
                TryDeleteStagingDirectory(stagingRoot);
                return (false, "", "更新包中不包含可安装的有效程序文件");
            }

            string exePath = Environment.ProcessPath ?? Path.Combine(appDir, "NetFlowMonitor.exe");
            int currentPid = Environment.ProcessId;
            bool hasStagedDriver = File.Exists(Path.Combine(extractDir, "WinDivert64.sys")) ||
                                   File.Exists(Path.Combine(extractDir, "WinDivert32.sys"));
            bool passNoElevate = Environment.IsPrivilegedProcess;

            string scriptPath = Path.Combine(stagingRoot, "apply_update.ps1");
            string psScript = BuildStagedUpdaterScript(
                stagingRoot,
                extractDir,
                appDir,
                exePath,
                currentPid,
                hasStagedDriver,
                passNoElevate);

            await File.WriteAllTextAsync(scriptPath, psScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct).ConfigureAwait(false);
            progress?.Report(100);
            return (true, scriptPath, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryDeleteStagingDirectory(stagingRoot);
            return (false, "", "下载更新包超时（连接无响应或传输中断），请检查网络后重试");
        }
        catch (Exception ex)
        {
            TryDeleteStagingDirectory(stagingRoot);
            return (false, "", $"下载或解压更新包失败：{ex.Message}");
        }
    }

    private static string ToUtf8Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? ""));

    private static string BuildStagedUpdaterScript(
        string stagingRoot,
        string extractDir,
        string appDir,
        string exePath,
        int targetPid,
        bool hasStagedDriver,
        bool passNoElevate)
    {
        string stagingRootB64 = ToUtf8Base64(stagingRoot);
        string extractDirB64 = ToUtf8Base64(extractDir);
        string appDirB64 = ToUtf8Base64(appDir);
        string exePathB64 = ToUtf8Base64(exePath);
        string hasStagedDriverB64 = ToUtf8Base64(hasStagedDriver ? "1" : "0");
        string passNoElevateB64 = ToUtf8Base64(passNoElevate ? "1" : "0");

        return $@"$ErrorActionPreference = 'Stop'

function Decode-Utf8Base64([string]$b64) {{
    return [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String($b64))
}}

$stagingRoot = Decode-Utf8Base64 '{stagingRootB64}'
$extractDir = Decode-Utf8Base64 '{extractDirB64}'
$appDir = Decode-Utf8Base64 '{appDirB64}'
$exePath = Decode-Utf8Base64 '{exePathB64}'
$hasStagedDriver = (Decode-Utf8Base64 '{hasStagedDriverB64}') -eq '1'
$passNoElevate = (Decode-Utf8Base64 '{passNoElevateB64}') -eq '1'
$targetPid = {targetPid}

$logDir = Join-Path -Path $appDir -ChildPath 'data'
$logPath = Join-Path -Path $logDir -ChildPath 'ota_update.log'

function Write-OtaLog([string]$msg) {{
    try {{
        [System.IO.Directory]::CreateDirectory($logDir) | Out-Null
        $ts = [DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss')
        Add-Content -LiteralPath $logPath -Value ""[$ts] $msg"" -Encoding UTF8 -ErrorAction SilentlyContinue
    }} catch {{ }}
}}

try {{
    # 1. Wait up to 30 seconds for target process to exit cleanly
    $exited = $false
    for ($i = 0; $i -lt 120; $i++) {{
        $p = Get-Process -Id $targetPid -ErrorAction SilentlyContinue
        if (-not $p) {{
            $exited = $true
            break
        }}
        Start-Sleep -Milliseconds 250
    }}

    if (-not $exited) {{
        Write-OtaLog ""ERROR: Target process PID=$targetPid did not exit within 30s; aborting OTA update.""
        exit 1
    }}

    Start-Sleep -Milliseconds 300

    # 2. Stop WinDivert kernel driver service if a driver update is staged and wait up to 5s for unlock
    if ($hasStagedDriver) {{
        try {{
            $scExe = Join-Path -Path $env:SystemRoot -ChildPath 'System32\sc.exe'
            & $scExe stop WinDivert 2>&1 | Out-Null
        }} catch {{ }}

        foreach ($drvName in @('WinDivert64.sys', 'WinDivert32.sys')) {{
            $stagedDrv = Join-Path -Path $extractDir -ChildPath $drvName
            $targetDrv = Join-Path -Path $appDir -ChildPath $drvName
            if ((Test-Path -LiteralPath $stagedDrv) -and (Test-Path -LiteralPath $targetDrv)) {{
                for ($w = 0; $w -lt 20; $w++) {{
                    try {{
                        $fs = [System.IO.File]::Open($targetDrv, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
                        $fs.Close()
                        $fs.Dispose()
                        break
                    }} catch {{
                        Start-Sleep -Milliseconds 250
                    }}
                }}
            }}
        }}
    }}

    # 3. Copy staged files with canonical long path prefix, bracket-safe File.Copy, and 10 retries x 300ms AV-lock backoff
    $stagedFiles = @(Get-ChildItem -LiteralPath $extractDir -Recurse -File -Force)
    $extractPrefix = (Get-Item -LiteralPath $extractDir -Force).FullName.TrimEnd('\', '/') + '\'
    $copiedCount = 0
    foreach ($file in $stagedFiles) {{
        if ($null -eq $file) {{ continue }}
        $full = $file.FullName
        if (-not $full.StartsWith($extractPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {{
            continue
        }}
        $relPath = $full.Substring($extractPrefix.Length)
        $destFile = Join-Path -Path $appDir -ChildPath $relPath
        $destParent = Split-Path -Path $destFile -Parent
        if ($destParent) {{
            [System.IO.Directory]::CreateDirectory($destParent) | Out-Null
        }}

        $copied = $false
        $lastErr = ''
        for ($attempt = 1; $attempt -le 10; $attempt++) {{
            try {{
                [System.IO.File]::Copy($full, $destFile, $true)
                $copied = $true
                break
            }} catch {{
                $lastErr = $_.Exception.Message
                Start-Sleep -Milliseconds 300
            }}
        }}

        if (-not $copied) {{
            Write-OtaLog ""ERROR: Failed to copy '${{relPath}}' after 10 attempts: $lastErr""
            throw ""Copy failed for ${{relPath}}: $lastErr""
        }}

        $copiedCount++
    }}

    if ($stagedFiles.Count -gt 0 -and $copiedCount -eq 0) {{
        Write-OtaLog ""ERROR: Staged $($stagedFiles.Count) file(s) under '$extractDir' but copied 0 files (prefix='$extractPrefix'). Aborting OTA update.""
        throw ""OTA update copied 0 of $($stagedFiles.Count) staged files.""
    }}

    # 4. Relaunch updated executable
    if (Test-Path -LiteralPath $exePath) {{
        if ($passNoElevate) {{
            Start-Process -FilePath $exePath -ArgumentList '--no-elevate' -WorkingDirectory $appDir
        }} else {{
            Start-Process -FilePath $exePath -WorkingDirectory $appDir
        }}
    }} else {{
        Write-OtaLog ""ERROR: Updated executable not found at $exePath""
    }}
}}
catch {{
    Write-OtaLog ""ERROR: OTA update failed: $($_.Exception.Message)""
}}
finally {{
    Start-Sleep -Seconds 2
    try {{
        if (Test-Path -LiteralPath $stagingRoot) {{
            Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
        }}
    }} catch {{ }}
}}
";
    }

    public static bool LaunchStagedUpdaterScript(string scriptPath)
    {
        string? stagingDir = null;
        try
        {
            if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath))
                return false;

            stagingDir = Path.GetDirectoryName(scriptPath);
            string powerShellExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

            var psi = new ProcessStartInfo
            {
                FileName = powerShellExe,
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                TryDeleteStagingDirectoryIfSafe(stagingDir);
                return false;
            }
            return true;
        }
        catch
        {
            TryDeleteStagingDirectoryIfSafe(stagingDir);
            return false;
        }
    }

    private static void TryDeleteStagingDirectory(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return;
        try
        {
            if (Directory.Exists(dirPath))
                Directory.Delete(dirPath, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static void TryDeleteStagingDirectoryIfSafe(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return;
        try
        {
            string fullDir = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? folderName = Path.GetFileName(fullDir);
            if (fullDir.StartsWith(tempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(folderName) &&
                folderName.StartsWith("TrafficMonitor_OTA_", StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteStagingDirectory(fullDir);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
