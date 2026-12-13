using System.Net;
using System.Text.RegularExpressions;

namespace BiliDesk.Services;

public sealed record BiliInputTarget(string Kind, string Value);
public static class BiliInputRouter
{
    private static readonly Regex Bvid = new(@"BV[0-9A-Za-z]{10}",RegexOptions.Compiled);
    private static readonly Regex CvId = new(@"^cv(\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ReadCvPath = new(@"/read/cv(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    public static async Task<BiliInputTarget> ResolveAsync(string input)
    {
        input = input.Trim();
        var match = Bvid.Match(input); if (match.Success) return new("video",match.Value);
        var cvMatch = CvId.Match(input); if (cvMatch.Success) return new("article", cvMatch.Groups[1].Value);
        var candidate = input.StartsWith("//") ? "https:" + input : input.StartsWith("http",StringComparison.OrdinalIgnoreCase) ? input : "https://" + input;
        if (!Uri.TryCreate(candidate,UriKind.Absolute,out var uri) || uri.Scheme is not ("http" or "https")) return new("search",input);
        if (uri.Host.Equals("b23.tv",StringComparison.OrdinalIgnoreCase)) {
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(10) };
            for (int hop = 0; hop < 5; hop++) {
                if (uri.Host != "b23.tv") break;
                using var req = new HttpRequestMessage(HttpMethod.Get,uri); req.Headers.TryAddWithoutValidation("User-Agent",Helpers.HttpDefaults.UserAgent);
                using var response = await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is null) break;
                uri = new Uri(uri,response.Headers.Location);
                if (uri.Scheme is not ("http" or "https")) return new("search",input);
                match = Bvid.Match(uri.AbsolutePath); if (match.Success && (uri.Host == "bilibili.com" || uri.Host.EndsWith(".bilibili.com",StringComparison.OrdinalIgnoreCase))) return new("video",match.Value);
            }
        }
        if (uri.Host.Equals("live.bilibili.com",StringComparison.OrdinalIgnoreCase) && long.TryParse(uri.AbsolutePath.Trim('/'),out var room) && room > 0) return new("live",room.ToString());
        if (uri.Host.Equals("space.bilibili.com",StringComparison.OrdinalIgnoreCase) && long.TryParse(uri.AbsolutePath.Trim('/'),out var mid) && mid > 0) return new("space",mid.ToString());
        if (uri.Host == "bilibili.com" || uri.Host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase))
        {
            var rcv = ReadCvPath.Match(uri.AbsolutePath);
            if (rcv.Success) return new("article", rcv.Groups[1].Value);
        }
        if (uri.Host.Equals("search.bilibili.com",StringComparison.OrdinalIgnoreCase)) foreach (var pair in uri.Query.TrimStart('?').Split('&')) {
            var parts = pair.Split('=',2); if (parts.Length == 2 && parts[0] == "keyword") return new("search",Uri.UnescapeDataString(parts[1].Replace('+',' ')));
        }
        return new("search",input);
    }
}
