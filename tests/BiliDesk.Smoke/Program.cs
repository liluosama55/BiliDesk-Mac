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

    // 1. CDN: when all candidates are PCDN, prefer hosted edge nodes over mcdn./pcdn. peer nodes
    {
        var oldMode = SettingsStore.Instance.CdnMode;
        var oldPcdn = SettingsStore.Instance.BlockPcdn;
        try
        {
            SettingsStore.Instance.CdnMode = BiliDesk.Models.CdnSelectMode.ServerDefault;
            var peer = "https://xy113x142x213x86xy.mcdn.bilivideo.cn:8082/upgcxcode/23/02/1/1-1-30077.m4s?os=mcdn&e=x";
            var edge = "https://b-baaa91c775bhperp2d2ww0x3v6j8a.edge.mountaintoys.cn:4483/upgcxcode/23/02/1/1-1-30077.m4s?os=mcdn&e=y";
            foreach (var block in new[] { true, false })
            {
                SettingsStore.Instance.BlockPcdn = block;
                var pickedV = await CdnService.Instance.SelectUrlAsync(peer, new[] { peer, edge });
                var pickedA = CdnService.Instance.SelectSecondaryUrl(peer, new[] { peer, edge });
                var onlyPeer = await CdnService.Instance.SelectUrlAsync(peer, new[] { peer });
                Check($"cdn-pcdn-edge-priority-{block}", pickedV == edge && pickedA == edge && onlyPeer == peer);
            }
        }
        finally
        {
            SettingsStore.Instance.CdnMode = oldMode;
            SettingsStore.Instance.BlockPcdn = oldPcdn;
        }
    }

    // 2. Live default quality requests Original (10000)
    Check("live-quality-default-original",
        BiliDesk.Helpers.LiveQualityPreference.RequestQn(0) == 10000 &&
        BiliDesk.Helpers.LiveQualityPreference.RequestQn(-1) == 10000 &&
        BiliDesk.Helpers.LiveQualityPreference.RequestQn(400) == 400);

    // 3. Mp4AudioTagWriter iTunes udta/meta/ilst box structure & WebP guard
    {
        var fakeJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0xFF, 0xD9 };
        var fakeWebp = new byte[] { 0x52, 0x49, 0x46, 0x46, 20, 0, 0, 0, 0x57, 0x45, 0x42, 0x50, 0, 0, 0, 0 };
        var udta = BiliDesk.Helpers.Mp4AudioTagWriter.BuildMetadataUdta(new BiliDesk.Helpers.Mp4AudioTags
        {
            Title = "测试歌曲",
            Artist = "测试UP",
            Album = "测试合集",
            Year = "2026",
            Comment = "https://www.bilibili.com/video/BV1test",
            TrackNumber = 2,
            TrackCount = 5,
            CoverBytes = fakeJpeg
        });
        var udtaWebpOnly = BiliDesk.Helpers.Mp4AudioTagWriter.BuildMetadataUdta(new BiliDesk.Helpers.Mp4AudioTags
        {
            CoverBytes = fakeWebp
        });
        uint topLen = udta is { Length: >= 8 }
            ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(udta.AsSpan(0, 4))
            : 0;
        string topType = udta is { Length: >= 8 } ? System.Text.Encoding.ASCII.GetString(udta, 4, 4) : "";
        bool hasMacRomanNam = udta != null && udta.AsSpan().IndexOf(new byte[] { 0xA9, (byte)'n', (byte)'a', (byte)'m' }) >= 0;
        bool hasCovr = udta != null && udta.AsSpan().IndexOf(new byte[] { (byte)'c', (byte)'o', (byte)'v', (byte)'r' }) >= 0;
        Check("mp4-audio-tag-writer", udta != null && topLen == udta.Length && topType == "udta" && hasMacRomanNam && hasCovr && udtaWebpOnly == null);
    }

    // 4. OfflineFiles .m4a audio-only must not treat itself as a companion split audio track
    {
        var m4aPath = Path.Combine(testDir, "test_song.m4a");
        File.WriteAllBytes(m4aPath, new byte[] { 0, 0, 0, 8, (byte)'f', (byte)'t', (byte)'y', (byte)'p' });
        var desc = BiliDesk.Helpers.OfflineFiles.Open(m4aPath, "测试音频", author: "UP主");
        Check("offline-m4a-no-self-sibling", desc.audioUrl == null && desc.audioOnly && desc.author == "UP主");
    }

    // 5. SettingsStore DownloadSaveFormat accepts mp4 / split / audio / cover
    {
        SettingsStore.Instance.DownloadSaveFormat = "audio";
        SettingsStore.Instance.Sanitize();
        bool audioOk = SettingsStore.Instance.DownloadSaveFormat == "audio";
        SettingsStore.Instance.DownloadSaveFormat = "cover";
        SettingsStore.Instance.Sanitize();
        bool coverOk = SettingsStore.Instance.DownloadSaveFormat == "cover";
        SettingsStore.Instance.DownloadSaveFormat = "mp4";
        SettingsStore.Instance.Sanitize();
        Check("settings-download-formats", audioOk && coverOk && SettingsStore.Instance.DownloadSaveFormat == "mp4");
    }

    // 6. CdnService.SortRankedCandidates prioritizes non-peer CDN over mcdn/pcdn even when peer is faster
    {
        var peer = "https://xy123.mcdn.bilivideo.cn:4483/test.m4s";
        var edge = "https://abc.edge.mountaintoys.cn/test.m4s?os=mcdn";
        var std = "https://upos-sz-mirrorcos.bilivideo.com/test.m4s";
        var ranked = new List<(string Url, long BytesPerSecond, long ElapsedMs)>
        {
            (peer, 9_000_000, 100),
            (edge, 5_000_000, 120),
            (std, 2_000_000, 150)
        };
        CdnService.SortRankedCandidates(ranked, new[] { peer, edge, std });
        Check("cdn-sort-ranked-auto-priority", ranked[0].Url == std && ranked[1].Url == edge && ranked[2].Url == peer);
    }

    // 7. ApiClient.GetVideoAsync true single-flight + deep-clone isolation
    {
        int viewRequests = 0;
        var handler = new MockViewHandler(() => Interlocked.Increment(ref viewRequests));
        using var mockApi = new ApiClient(handler);
        var t1 = mockApi.GetVideoAsync("BV1MOCKSINGLE1");
        var t2 = mockApi.GetVideoAsync("BV1MOCKSINGLE1");
        await Task.WhenAll(t1, t2);
        var r1 = await t1;
        var r2 = await t2;
        bool clonedOk = false;
        if (r1.ok && r2.ok && r1.data != null && r2.data != null)
        {
            r1.data.Pages.Clear();
            r1.data.Season?.Episodes.Clear();
            clonedOk = r2.data.Pages.Count == 1 && (r2.data.Season?.Episodes.Count ?? 0) == 1;
        }
        Check("get-video-single-flight-and-clone", viewRequests == 1 && clonedOk, new { viewRequests, clonedOk });
    }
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

sealed class MockViewHandler(Action onView) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri?.AbsolutePath ?? "";
        if (path.Contains("/x/frontend/finger/spi"))
        {
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":0,"data":{"b_3":"mock3","b_4":"mock4"}}""", System.Text.Encoding.UTF8, "application/json")
            };
        }
        if (path.Contains("/x/web-interface/view"))
        {
            onView();
            await Task.Delay(80, ct);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"code":0,"data":{"bvid":"BV1MOCKSINGLE1","aid":12345,"cid":67890,"title":"Mock","pic":"https://i0.hdslb.com/a.jpg","duration":60,"owner":{"name":"UP","mid":1,"face":""},"stat":{"view":1,"like":1,"danmaku":1,"coin":1,"favorite":1,"share":1},"pages":[{"page":1,"cid":67890,"part":"P1","duration":60}],"ugc_season":{"id":10,"title":"Season","cover":"","mid":1,"intro":"","ep_count":1,"sections":[{"id":1,"title":"S1","episodes":[{"aid":12345,"bvid":"BV1MOCKSINGLE1","cid":67890,"title":"Ep1","arc":{"pic":"","duration":60,"pubdate":1,"stat":{"view":1}}}]}]}}}""", System.Text.Encoding.UTF8, "application/json")
            };
        }
        return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
    }
}
