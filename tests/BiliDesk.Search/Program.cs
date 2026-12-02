using System.Net;
using System.Text;
using System.Text.Json;
using BiliDesk.Models;
using BiliDesk.Services;

var dir = Path.Combine(Path.GetTempPath(), "bilidesk-search-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("BILIDESK_DATA_DIR", dir);
AppPaths.Init();
var results = new List<object>();
int failures = 0;
void Check(string name, bool ok, object? detail = null) { results.Add(new { name, ok, detail }); if (!ok) failures++; }
try
{
    if (args.Contains("--live-session"))
    {
        // Read a private copy: never change the installed app's login data or print its cookies.
        var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "BiliDeskMac", "session.json");
        File.Copy(source, Path.Combine(dir, "session.json"));
        SessionManager.Instance.Load();
        using var api = new ApiClient();
        var search = await api.SearchAsync("1", 1);
        Check("live-current-session-search-1", search.Ok && search.Items.Count > 0,
            new { search.Ok, search.Blocked, count = search.Items.Count, search.Error });
    }
    else
    {
        SessionManager.Instance.Load();
        SessionManager.Instance.UpdateFromCookies(new Dictionary<string, string> { ["buvid3"] = "test3", ["buvid4"] = "test4" });
        foreach (var kind in new[] { ContentKind.Video, ContentKind.Live, ContentKind.Bangumi })
        {
            using var transport = new SearchTransport("{\"code\":0,\"data\":{\"result\":[],\"numResults\":0}}");
            using var api = new ApiClient(transport);
            var r = await api.SearchAsync("中文 & test", 1, kind);
            Check("search-referer-" + kind, transport.SearchRequests.All(x => x.referer == "https://search.bilibili.com/all?keyword=" + Uri.EscapeDataString("中文 & test")));
            Check("empty-is-not-blocked-" + kind, r.Ok && !r.Blocked);
            Check("endpoint-signing-" + kind, transport.SearchRequests.All(x => kind == ContentKind.Bangumi ? !x.url.Contains("w_rid=") : x.url.Contains("w_rid=")));
        }
        using (var transport = new SearchTransport("{\"code\":0,\"data\":{\"v_voucher\":\"challenge-fixture\"}}"))
        using (var api = new ApiClient(transport))
        {
            var r = await api.SearchAsync("1", 1);
            Check("voucher-prompts-human-verification", r.Blocked && !r.Ok && r.Error?.Contains("验证") == true);
            Check("no-registration-token-replay", transport.SearchRequests.Count == 1 && transport.PostCount == 0);
        }
        using (var transport = new SearchTransport("{\"code\":-404,\"message\":\"not found\"}"))
        using (var api = new ApiClient(transport))
        {
            var r = await api.SearchAsync("1", 1);
            Check("not-found-is-not-risk-control", !r.Ok && !r.Blocked && r.Error == "not found");
        }
        using (var transport = new SearchTransport("{\"code\":-412,\"message\":\"request was banned\"}"))
        using (var api = new ApiClient(transport))
        {
            var r = await api.SearchAsync("1", 1);
            Check("rate-limit-actionable", !r.Ok && r.Blocked && r.Error?.Contains("稍后") == true);
            Check("rate-limit-retries-bounded", transport.SearchRequests.Count == 3);
            Check("rate-limit-keeps-search-referer", transport.SearchRequests.All(x => x.referer == "https://search.bilibili.com/all?keyword=1"));
        }
    }
}
catch (Exception ex) { Check("exception", false, ex.Message); }
finally { Directory.Delete(dir, true); }
Console.WriteLine(JsonSerializer.Serialize(new { failures, results }, new JsonSerializerOptions { WriteIndented = true }));
return failures == 0 ? 0 : 1;

sealed class SearchTransport(string response) : HttpMessageHandler
{
    public List<(string url, string? referer)> SearchRequests { get; } = [];
    public int PostCount { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post) PostCount++;
        var path = request.RequestUri!.AbsolutePath;
        string json;
        if (path.EndsWith("/nav"))
            json = "{\"code\":-101,\"data\":{\"wbi_img\":{\"img_url\":\"https://i.invalid/abcdefghijklmnopqrstuvwxyz012345.png\",\"sub_url\":\"https://i.invalid/abcdefghijklmnopqrstuvwxyz012345.png\"}}}";
        else if (path.Contains("/search/type"))
        {
            SearchRequests.Add((request.RequestUri.AbsoluteUri, request.Headers.Referrer?.AbsoluteUri));
            json = response;
        }
        else throw new InvalidOperationException("Unexpected request: " + path);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
