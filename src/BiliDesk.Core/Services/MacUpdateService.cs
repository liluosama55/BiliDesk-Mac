using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BiliDesk.Services;

public sealed record MacUpdateResult(bool Available,string Version,string Message,string? ReleaseUrl = null,string? ReleaseNotes = null,string? PublishedAt = null);

/// <summary>Anonymous release checks only. Never downloads or launches an installer.</summary>
public sealed class MacUpdateService
{
    public const string CurrentVersion = "1.2.1";
    private readonly HttpClient client;
    public MacUpdateService(HttpClient client) { this.client = client; }
    public async Task<MacUpdateResult> CheckAsync(string repository,string channel,CancellationToken cancellation = default)
    {
        if (!Regex.IsMatch(repository,@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")) throw new ArgumentException("更新仓库格式应为 owner/repo");
        using var request = new HttpRequestMessage(HttpMethod.Get,$"https://api.github.com/repos/{repository}/releases?per_page=20"); request.Headers.UserAgent.ParseAdd("BiliDeskMac/" + CurrentVersion); request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await client.SendAsync(request,cancellation); response.EnsureSuccessStatusCode(); using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
        return Parse(document.RootElement,repository,channel,CurrentVersion,System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString());
    }
    public static MacUpdateResult Parse(JsonElement releases,string repository,string channel,string currentVersion,string architecture)
    {
        if (releases.ValueKind != JsonValueKind.Array) throw new InvalidDataException("更新服务器返回格式错误");
        bool sawRelease = false;
        foreach (var release in releases.EnumerateArray())
        {
            if (release.TryGetProperty("draft",out var draft) && draft.ValueKind == JsonValueKind.True) continue;
            if (channel != "preview" && release.TryGetProperty("prerelease",out var preview) && preview.ValueKind == JsonValueKind.True) continue;
            sawRelease = true; string version = release.TryGetProperty("tag_name",out var tag) ? tag.GetString() ?? "" : "";
            string address = release.TryGetProperty("html_url",out var html) ? html.GetString() ?? "" : "";
            if (!Uri.TryCreate(address,UriKind.Absolute,out var url) || url.Scheme != "https" || url.Host != "github.com" || !url.AbsolutePath.StartsWith("/" + repository + "/releases/",StringComparison.OrdinalIgnoreCase)) continue;
            bool hasMac = release.TryGetProperty("assets",out var assets) && assets.ValueKind == JsonValueKind.Array && assets.EnumerateArray().Any(asset => asset.TryGetProperty("name",out var name) && IsMacAsset(name.GetString() ?? "",architecture));
            if (!hasMac) continue;
            if (!Version.TryParse(version.TrimStart('v','V').Split('-')[0],out var offered) || !Version.TryParse(currentVersion.TrimStart('v','V').Split('-')[0],out var current)) continue;
            bool newer = offered > current;
            string? releaseNotes = release.TryGetProperty("body",out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String ? bodyProp.GetString() : null;
            string? publishedAt = release.TryGetProperty("published_at",out var pubProp) && pubProp.ValueKind == JsonValueKind.String ? pubProp.GetString() : null;
            return new(newer,version,newer ? $"发现 Mac 版本 {version}。请在发布页核对架构与校验值后安装。" : $"当前 Mac 版本 {currentVersion}，发布源暂无更新。",address,releaseNotes,publishedAt);
        }
        return new(false,"",sawRelease ? "发布源目前没有适配本机架构的 Mac 安装包；Windows 安装器已忽略。当前移植版继续正常使用。" : "发布源尚无该渠道的发布记录。当前移植版继续正常使用。");
    }
    public static bool IsMacAsset(string name,string architecture)
    {
        string lower = name.ToLowerInvariant(); bool universal = lower.Contains("universal");
        if (!universal && architecture.Equals("Arm64",StringComparison.OrdinalIgnoreCase) && (lower.Contains("x64") || lower.Contains("x86_64") || lower.Contains("intel"))) return false;
        if (!universal && architecture.Equals("X64",StringComparison.OrdinalIgnoreCase) && (lower.Contains("arm64") || lower.Contains("aarch64"))) return false;
        return lower.EndsWith(".dmg") || lower.EndsWith(".pkg") || lower.EndsWith(".zip") && (lower.Contains("macos") || lower.Contains("osx") || lower.Contains("darwin") || lower.Contains(".app"));
    }
}
