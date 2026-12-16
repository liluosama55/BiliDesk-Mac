using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace BiliDesk.Services;

public sealed record BiliInputTarget(string Kind, string Value, int Part = 1);
public static class BiliInputRouter
{
    public const string LinkPattern = @"(?i)(?:(?:https?:)?//|(?:[\w-]+\.)*bilibili\.com/|(?:b23\.tv|bili2233\.cn)/)[a-z0-9._~:/?#@!$&'()*+=%\-]+|(?<![a-z0-9])(?:BV[a-z0-9]{10}|(?:av|cv|ep|ss)\d+)(?:\?p=\d+)?(?![a-z0-9])";
    private static readonly Regex Id = new(@"^(?:video/|bangumi/play/|read/)?(BV[a-z0-9]{10}|(?:av|ep|ss|cv)\d+)/?$", RegexOptions.IgnoreCase);
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly ConcurrentDictionary<string, Lazy<Task<Uri?>>> Redirects = new();
    private static bool Short(Uri u) => u.IsDefaultPort && u.UserInfo.Length == 0 && u.Host is "b23.tv" or "bili2233.cn";

    private static async Task<Uri?> FollowAsync(Uri uri)
    {
        try
        {
            for (int i = 0; i < 5 && Short(uri); i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.TryAddWithoutValidation("User-Agent", Helpers.HttpDefaults.UserAgent);
                using var response = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location) return null;
                uri = new Uri(uri, location);
                if (uri.Scheme is not ("http" or "https")) return null;
            }
            return Short(uri) ? null : uri;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException) { return null; }
    }

    private static int Part(string query) => int.TryParse(Regex.Match(query, @"[?&]p=(\d+)(?:&|$)").Groups[1].Value, out int p) && p > 0 ? p : 1;

    public static async Task<BiliInputTarget> ResolveAsync(string input)
    {
        input = input.Trim();
        var fallback = new BiliInputTarget("search", input);
        int part = Part(input);
        var match = Id.Match(input.Split('?', '#')[0]);
        if (!match.Success)
        {
            var url = input.StartsWith("//") ? "https:" + input : input.Contains("://") ? input : "https://" + input;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return fallback;
            if (Short(uri))
            {
                if (Redirects.Count >= 512) Redirects.Clear();
                var key = uri.AbsoluteUri;
                var redirect = Redirects.GetOrAdd(key, _ => new(() => FollowAsync(new Uri(key))));
                uri = await redirect.Value;
                if (uri == null) { Redirects.TryRemove(key, out _); return fallback; }
                if (uri.Query.Contains("p=")) part = Part(uri.Query);
            }
            if (uri.Host != "bilibili.com" && !uri.Host.EndsWith(".bilibili.com", StringComparison.Ordinal)) return fallback;
            var path = uri.AbsolutePath.Trim('/');
            if (long.TryParse(path, out long number) && number > 0)
            {
                if (uri.Host == "live.bilibili.com") return new("live", path);
                if (uri.Host == "space.bilibili.com") return new("space", path);
            }
            if (uri.Host == "search.bilibili.com")
                foreach (var pair in uri.Query.TrimStart('?').Split('&'))
                    if (pair.StartsWith("keyword=")) return new("search", Uri.UnescapeDataString(pair[8..].Replace('+',' ')));
            match = Id.Match(path);
            if (!match.Success) return fallback;
        }
        var id = match.Groups[1].Value;
        var kind = id[..2].ToLowerInvariant();
        if (kind == "bv") return new("video", "BV" + id[2..], part);
        if (!long.TryParse(id[2..], out var value) || value <= 0) return fallback;
        return new(kind == "cv" ? "article" : kind, id[2..], part);
    }
}
