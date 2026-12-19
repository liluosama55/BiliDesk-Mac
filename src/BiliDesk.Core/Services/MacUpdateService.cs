using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BiliDesk.Services;

public sealed record MacUpdateResult(
    bool Available,
    string Version,
    string Message,
    string? ReleaseUrl = null,
    string? ReleaseNotes = null,
    string? PublishedAt = null,
    string? AssetName = null,
    string? AssetDownloadUrl = null,
    long? AssetSize = null,
    string? Sha256DownloadUrl = null);

public sealed record MacUpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double BytesPerSecond,
    TimeSpan? Remaining,
    string Phase = "下载中");

/// <summary>Anonymous release checks and user-initiated DMG downloads.</summary>
public sealed class MacUpdateService
{
    public const string CurrentVersion = "1.2.4";
    private readonly HttpClient client;
    public MacUpdateService(HttpClient client) { this.client = client; }

    public async Task<MacUpdateResult> CheckAsync(string repository, string channel, CancellationToken cancellation = default)
    {
        if (!Regex.IsMatch(repository, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")) throw new ArgumentException("更新仓库格式应为 owner/repo");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases?per_page=20");
        request.Headers.UserAgent.ParseAdd("BiliDeskMac/" + CurrentVersion);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await client.SendAsync(request, cancellation);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        return Parse(document.RootElement, repository, channel, CurrentVersion, System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString());
    }

    public static MacUpdateResult Parse(JsonElement releases, string repository, string channel, string currentVersion, string architecture)
    {
        if (releases.ValueKind != JsonValueKind.Array) throw new InvalidDataException("更新服务器返回格式错误");
        bool sawRelease = false;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            if (channel != "preview" && release.TryGetProperty("prerelease", out var preview) && preview.ValueKind == JsonValueKind.True) continue;
            sawRelease = true;
            string version = release.TryGetProperty("tag_name", out var tag) ? tag.GetString() ?? "" : "";
            string address = release.TryGetProperty("html_url", out var html) ? html.GetString() ?? "" : "";
            if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != "https" || url.Host != "github.com" || !url.AbsolutePath.StartsWith("/" + repository + "/releases/", StringComparison.OrdinalIgnoreCase)) continue;

            string? assetName = null;
            string? assetUrl = null;
            long? assetSize = null;
            string? sha256Url = null;

            if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                    if (!IsMacAsset(name, architecture)) continue;
                    assetName = name;
                    if (asset.TryGetProperty("browser_download_url", out var dl) && dl.ValueKind == JsonValueKind.String)
                    {
                        var candidate = dl.GetString();
                        if (IsAllowedDownloadUrl(candidate, repository)) assetUrl = candidate;
                    }
                    if (asset.TryGetProperty("size", out var sp) && sp.TryGetInt64(out var sz) && sz > 0) assetSize = sz;
                    break;
                }

                if (!string.IsNullOrEmpty(assetName))
                {
                    var expectedShaName = assetName + ".sha256";
                    foreach (var asset in assets.EnumerateArray())
                    {
                        var name = asset.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "";
                        if (!string.Equals(name, expectedShaName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (asset.TryGetProperty("browser_download_url", out var dl) && dl.ValueKind == JsonValueKind.String)
                        {
                            var candidate = dl.GetString();
                            if (IsAllowedDownloadUrl(candidate, repository)) sha256Url = candidate;
                        }
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(assetName)) continue;
            if (!Version.TryParse(version.TrimStart('v', 'V').Split('-')[0], out var offered) || !Version.TryParse(currentVersion.TrimStart('v', 'V').Split('-')[0], out var current)) continue;
            bool newer = offered > current;
            string? releaseNotes = release.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String ? bodyProp.GetString() : null;
            string? publishedAt = release.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String ? pubProp.GetString() : null;
            return new(
                newer,
                version,
                newer ? $"发现 Mac 版本 {version}，支持应用内直接下载安装包。" : $"当前 Mac 版本 {currentVersion}，发布源暂无更新。",
                address,
                releaseNotes,
                publishedAt,
                assetName,
                assetUrl,
                assetSize,
                sha256Url);
        }
        return new(false, "", sawRelease ? "发布源目前没有适配本机架构的 Mac 安装包；Windows 安装器已忽略。当前移植版继续正常使用。" : "发布源尚无该渠道的发布记录。当前移植版继续正常使用。");
    }

    public static bool IsAllowedDownloadUrl(string? url, string repository)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != "https") return false;
        return uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith("/" + repository + "/releases/download/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsMacAsset(string name, string architecture)
    {
        string lower = name.ToLowerInvariant();
        if (lower.EndsWith(".sha256") || lower.EndsWith(".sig") || lower.EndsWith(".asc")) return false;
        bool universal = lower.Contains("universal");
        if (!universal && architecture.Equals("Arm64", StringComparison.OrdinalIgnoreCase) && (lower.Contains("x64") || lower.Contains("x86_64") || lower.Contains("intel"))) return false;
        if (!universal && architecture.Equals("X64", StringComparison.OrdinalIgnoreCase) && (lower.Contains("arm64") || lower.Contains("aarch64"))) return false;
        return lower.EndsWith(".dmg") || lower.EndsWith(".pkg") || lower.EndsWith(".zip") && (lower.Contains("macos") || lower.Contains("osx") || lower.Contains("darwin") || lower.Contains(".app"));
    }
}

public static class MacUpdateDownloader
{
    private static readonly HttpClient DownloadClient = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BiliDeskMac/" + MacUpdateService.CurrentVersion);
        return http;
    }

    public static string GetDownloadDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = string.IsNullOrWhiteSpace(home) ? "" : Path.Combine(home, "Downloads");
        if (!string.IsNullOrWhiteSpace(downloads) && Directory.Exists(downloads)) return downloads;
        var fallback = Path.Combine(Path.GetTempPath(), "BiliDeskMac-Updates");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    public static string SanitizeFileName(string name)
    {
        var file = Path.GetFileName(name?.Trim() ?? "");
        if (string.IsNullOrWhiteSpace(file)) file = "BiliDesk-Mac-update.dmg";
        foreach (var ch in Path.GetInvalidFileNameChars()) file = file.Replace(ch, '_');
        return file;
    }

    public static async Task<string> DownloadAsync(
        MacUpdateResult update,
        Action<MacUpdateDownloadProgress>? onProgress,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl) || string.IsNullOrWhiteSpace(update.AssetName))
            throw new InvalidOperationException("当前发布记录未包含可下载的 Mac 安装包地址");

        var dir = GetDownloadDirectory();
        Directory.CreateDirectory(dir);
        var fileName = SanitizeFileName(update.AssetName);
        var targetPath = Path.Combine(dir, fileName);
        var partPath = targetPath + ".part";

        string? expectedSha256 = null;
        if (!string.IsNullOrWhiteSpace(update.Sha256DownloadUrl))
        {
            expectedSha256 = await TryFetchExpectedSha256Async(update.Sha256DownloadUrl, cancellation);
        }

        // Reuse already downloaded file when size (and optional SHA256) match
        if (File.Exists(targetPath))
        {
            var info = new FileInfo(targetPath);
            bool sizeMatches = update.AssetSize is long exp && exp > 0 && info.Length == exp;
            if (sizeMatches)
            {
                if (expectedSha256 is null || await VerifySha256Async(targetPath, expectedSha256, cancellation))
                {
                    onProgress?.Invoke(new MacUpdateDownloadProgress(info.Length, info.Length, 0, TimeSpan.Zero, "已就绪"));
                    return targetPath;
                }
            }
        }

        TryDelete(partPath);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, update.AssetDownloadUrl);
            req.Headers.AcceptEncoding.ParseAdd("identity");
            using var resp = await DownloadClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellation);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength ?? update.AssetSize;
            await using var netStream = await resp.Content.ReadAsStreamAsync(cancellation);
            await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                long received = 0;
                double emaSpeed = 0;
                var sw = Stopwatch.StartNew();
                long lastReportMs = 0;
                long lastReportBytes = 0;

                onProgress?.Invoke(new MacUpdateDownloadProgress(0, totalBytes, 0, null, "下载中"));

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellation);
                    if (read <= 0) break;
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellation);
                    received += read;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 150)
                    {
                        double dtSec = Math.Max(0.05, (nowMs - lastReportMs) / 1000.0);
                        double instSpeed = (received - lastReportBytes) / dtSec;
                        emaSpeed = emaSpeed <= 0 ? instSpeed : emaSpeed * 0.7 + instSpeed * 0.3;
                        TimeSpan? eta = (totalBytes is long tot && tot > received && emaSpeed > 1024)
                            ? TimeSpan.FromSeconds((tot - received) / emaSpeed)
                            : null;
                        onProgress?.Invoke(new MacUpdateDownloadProgress(received, totalBytes, emaSpeed, eta, "下载中"));
                        lastReportMs = nowMs;
                        lastReportBytes = received;
                    }
                }

                await fileStream.FlushAsync(cancellation);
                onProgress?.Invoke(new MacUpdateDownloadProgress(received, totalBytes ?? received, emaSpeed, TimeSpan.Zero, expectedSha256 is null ? "完成" : "校验中"));
            }

            if (expectedSha256 is not null)
            {
                bool ok = await VerifySha256Async(partPath, expectedSha256, cancellation);
                if (!ok)
                {
                    TryDelete(partPath);
                    throw new InvalidDataException("安装包 SHA256 校验失败，已自动清理损坏文件");
                }
            }

            File.Move(partPath, targetPath, overwrite: true);
            var finalLen = new FileInfo(targetPath).Length;
            onProgress?.Invoke(new MacUpdateDownloadProgress(finalLen, finalLen, 0, TimeSpan.Zero, "已就绪"));
            return targetPath;
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    private static async Task<string?> TryFetchExpectedSha256Async(string shaUrl, CancellationToken cancellation)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var text = await DownloadClient.GetStringAsync(shaUrl, cts.Token);
            var match = Regex.Match(text, @"\b([0-9a-fA-F]{64})\b");
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
        }
        catch { return null; }
    }

    private static async Task<bool> VerifySha256Async(string path, string expectedHex, CancellationToken cancellation)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, cancellation);
        var actual = Convert.ToHexString(hash).ToLowerInvariant();
        return string.Equals(actual, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (eta is null) return "";
        var secs = (int)Math.Ceiling(eta.Value.TotalSeconds);
        if (secs <= 0) return "";
        if (secs < 60) return $"剩余 {secs} 秒";
        if (secs < 3600) return $"剩余 {secs / 60} 分 {secs % 60} 秒";
        return $"剩余 {secs / 3600} 小时 {(secs % 3600) / 60} 分";
    }
}
