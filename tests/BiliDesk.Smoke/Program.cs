using System.Text.Json;
using BiliDesk.Services;

var testDir = Path.Combine(Path.GetTempPath(), "bilidesk-smoke-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("BILIDESK_DATA_DIR", testDir);
AppPaths.Init(); SettingsStore.Instance.Load(); SessionManager.Instance.Load();
var results = new List<object>();
int failures = 0;
void Check(string name, bool ok, object? detail = null) { results.Add(new { name, ok, detail }); if (!ok) failures++; }
try
{
    var codecRank = typeof(ApiClient).GetMethod("CodecRank", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    int Rank(string value) => (int)codecRank.Invoke(null, new object[] { value })!;
    Check("avkit-codec-preference", Rank("avc1.640028") > Rank("hvc1.1.6.L120.90") && Rank("hvc1.1.6.L120.90") > 0);
    Check("avkit-excludes-hev1-av1", Rank("hev1.1.6.L120.90") == 0 && Rank("av01.0.08M.08") == 0 && Rank("unknown") == 0);
    Check("isolated-data-directory", AppPaths.DataDir == testDir);
    SessionManager.Instance.UpdateFromCookies(new Dictionary<string,string> { ["SESSDATA"] = "synthetic-fixture", ["DedeUserID"] = "123", ["bili_jct"] = "fixture" });
    SessionManager.Instance.Load();
    Check("session-roundtrip", SessionManager.Instance.HasLogin && SessionManager.Instance.Current.SessData == "synthetic-fixture");
    Check("session-permissions", File.GetUnixFileMode(Path.Combine(AppPaths.DataDir,"session.json")) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
    SessionManager.Instance.Clear(); SessionManager.Instance.Load(); Check("session-logout", !SessionManager.Instance.HasLogin);
    if (args.Contains("--live"))
    {
        using var api = new ApiClient();
        var home = await api.GetPopularAsync(1); Check("live-popular", home.ok && home.items?.Count > 0, new { home.err, count = home.items?.Count });
        await Task.Delay(1200);
        var search = await api.SearchAsync("哔哩哔哩", 1); Check("live-search", search.Ok && search.Items.Count > 0, new { search.Error, count = search.Items.Count });
        await Task.Delay(1200);
        var qr = await PassportService.Instance.CreateQrAsync(); Check("live-qr-generate", qr.ok && qr.url?.StartsWith("https://") == true && !string.IsNullOrEmpty(qr.key), qr.err);
        var bvid = home.items?.FirstOrDefault()?.Bvid;
        if (args.Contains("--repro"))
        {
            var affected = await api.SearchAsync("Moonlight Cottage 皇家沐浴", 1);
            bvid = affected.Items.FirstOrDefault(v => v.Title.Contains("皇家沐浴"))?.Bvid;
            Check("affected-video-found", !string.IsNullOrEmpty(bvid), bvid);
        }
        if (!string.IsNullOrWhiteSpace(bvid))
        {
            await Task.Delay(1200);
            var detail = await api.GetVideoAsync(bvid); Check("live-video-detail", detail.ok && detail.data?.Cid > 0, new { bvid, detail.err });
            if (detail.data is not null)
            {
                var play = await api.GetPlayUrlAsync(bvid, detail.data.Cid, args.Contains("--repro") ? 80 : 64);
                Check("live-play-url", play.ok && Uri.TryCreate(play.url, UriKind.Absolute, out _), new { play.err, play.actualQn, split = play.audioUrl is not null });
                var output = Environment.GetEnvironmentVariable("BILIDESK_TEST_DESCRIPTOR");
                if (play.ok && output is not null)
                {
                    File.WriteAllText(output, JsonSerializer.Serialize(new { title = detail.data.Title, videoUrl = play.url, audioUrl = play.audioUrl, referer = "https://www.bilibili.com/", userAgent = BiliDesk.Helpers.HttpDefaults.UserAgent }));
                    File.SetUnixFileMode(output, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
        }
    }
}
catch (Exception ex) { Check("unexpected-exception", false, ex.Message); }
finally { Directory.Delete(testDir, true); }
Console.WriteLine(JsonSerializer.Serialize(new { failures, results }, new JsonSerializerOptions { WriteIndented = true }));
return failures > 0 ? 1 : 0;
