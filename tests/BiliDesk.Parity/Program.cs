using System.Diagnostics;
using BiliDesk.Helpers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using BiliDesk.Models;
using BiliDesk.Services;

var data = Path.Combine(Path.GetTempPath(), "bilidesk-parity-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("BILIDESK_DATA_DIR",data); AppPaths.Init(); SessionManager.Instance.Load();
int failures = 0;
void Check(string name,bool ok) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}"); if (!ok) failures++; }
try {
    var parsed = ApiClient.ParseDownloadOptions(JsonDocument.Parse("""
        {"is_preview":1,"dash":{"video":[{"id":80,"codecs":"av01","baseUrl":"a"},{"id":80,"codecs":"hev1","baseUrl":"b"},{"id":80,"codecs":"avc1","baseUrl":"c"}],"audio":[{"id":30216,"baseUrl":"low"},{"id":30280,"baseUrl":"high"}]}}
        """).RootElement);
    Check("downloads-codecs-preview-192",parsed.IsPreview && parsed.Videos.Count == 3 && parsed.Audios[0].Id == 30280);
    string srt = "1\r\n00:00:01,100 --> 00:00:02,000\r\n甲\r\n \t \r\n2\r\n00:00:03,000 --> 00:00:04,000\r\n乙";
    string stem = Path.Combine(data,"sample");
    Directory.CreateDirectory(data);
    foreach (var ext in new[]{".mp4",".m4a",".zh.srt","2.srt",".other.srt"}) File.WriteAllText(stem+ext,srt);
    File.WriteAllText(stem+".xml","<i><d p='1,1,25,16777215,0,0,0,1'>测试</d></i>");
    var local = OfflineFiles.Open(stem+".mp4","test");
    Check("offline-srt-whitespace-split-xml",local.localSubtitles is [{ cues.Count:2 }] && local.localDanmaku?.items.Count == 1 && local.audioUrl != null);
    OfflineFiles.DeleteSidecars(stem+".mp4");
    Check("offline-exact-delete",File.Exists(stem+"2.srt") && File.Exists(stem+".other.srt") && !File.Exists(stem+".zh.srt"));
    foreach (int code in new[] { 200,206,416,999,998 })
    {
        string id = Guid.NewGuid().ToString("N"), folder = Path.Combine(data,id), store = folder+".json";
        Directory.CreateDirectory(folder);
        var item = new DownloadEntry(id,"BV",1,"resume",80,data,"下载中",Format:"split");
        File.WriteAllText(store,JsonSerializer.Serialize(new[]{item}));
        string part = Path.Combine(folder,"video.mp4.part");
        File.WriteAllText(part,code == 416 ? "abcdef" : "abc");
        File.WriteAllText(part+".resume.part","6\n\"v1\"");
        using var range = new ResumeHandler(code);
        using var client = new HttpClient(range);
        var queue = new DownloadManager(_ => Task.FromResult(new PlaybackDescriptor("t","https://fixture.invalid/v",null,"","")),client,store);
        Check("queue-paused-"+code,queue.Snapshot().Single().State == "暂停");
        queue.Retry(id);
        using var timeout = new CancellationTokenSource(5000);
        while (queue.IsRunning(id)) await Task.Delay(10,timeout.Token);
        if (code < 900)
            Check("range-"+code,range.Valid && File.ReadAllText(Path.Combine(folder,"video.mp4")) == "abcdef");
        else
        {
            File.WriteAllText(Path.Combine(folder,"other.part"),"keep");
            Check("bad-range-"+code,File.ReadAllText(part) == "abc");
            queue.Abandon(id);
            Check("abandon-"+code,!File.Exists(part) && File.Exists(Path.Combine(folder,"other.part")));
        }
    }
    using (var http = new HttpClient(new DownloadFixtureHandler()))
    {
        string root = AppPaths.DownloadDir;
        Directory.CreateDirectory(root);
        string collision = Path.Combine(root,"分轨_BV.m4a");
        File.WriteAllText(collision,"existing");
        string store = Path.Combine(data,"split.json");
        var queue = new DownloadManager(_ => Task.FromResult(new PlaybackDescriptor("t","https://fixture.invalid/v","https://fixture.invalid/a","","")),http,store);
        string id = queue.Add("BV",7,"分轨",80,format:"split");
        using var timeout = new CancellationTokenSource(5000);
        while (queue.IsRunning(id)) await Task.Delay(10,timeout.Token);
        var restored = new DownloadManager(_ => throw new Exception(),http,store);
        var entry = restored.Snapshot().Single();
        Check("split-unique-audio",File.ReadAllText(collision) == "existing" && File.Exists(entry.ExportAudioPath));
        Check("split-reregister-audio",restored.Offline(entry with { ExportAudioPath = null }).audioUrl == new Uri(entry.ExportAudioPath!).AbsoluteUri);
    }
    if (args.Contains("--downloads-only")) return failures == 0 ? 0 : 1;
    var indexBytes = new byte[72];
    void U32(int at,uint value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(indexBytes.AsSpan(at,4),value);
    U32(0,8); "ftyp"u8.CopyTo(indexBytes.AsSpan(4)); U32(8,8); "moov"u8.CopyTo(indexBytes.AsSpan(12)); U32(16,56); "sidx"u8.CopyTo(indexBytes.AsSpan(20)); U32(32,1000); indexBytes[47]=2; U32(48,10); U32(52,1000); U32(60,20); U32(64,2000);
    var index = Mp4Index.Parse(indexBytes);
    Check("hls-sidx-offset-duration",index.InitLength==16 && index.Segments.Count==2 && index.Segments[0].Offset==72 && index.Segments[1].Offset==82 && index.Segments[1].Seconds==2);
    Check("hls-playlist-init-and-byte-ranges",index.Playlist("video.mp4").Contains("BYTERANGE=\"16@0\"") && index.Playlist("video.mp4").Contains("#EXT-X-BYTERANGE:20@82") && index.Playlist("video.mp4").EndsWith("#EXT-X-ENDLIST\n"));
    bool truncated=false,nested=false; try { Mp4Index.Parse(indexBytes.AsSpan(0,60)); } catch (InvalidDataException) { truncated=true; } U32(48,0x80000001); try { Mp4Index.Parse(indexBytes); } catch (InvalidDataException) { nested=true; }
    Check("hls-invalid-index-falls-back",truncated && nested);
    var history = SearchHistoryService.Instance; history.Load(); history.Add(" Test "); history.Add("test");
    Check("history-trim-case-dedup",history.Items.Count == 1 && history.Items[0] == "test");
    for (int i = 0; i < 30; i++) history.Add("key"+i);
    Check("history-max-20-newest-first",history.Items.Count == 20 && history.Items[0] == "key29");
    history.Load(); history.Load(); Check("history-load-idempotent",history.Items.Count == 20);
    if (!OperatingSystem.IsWindows()) Check("history-private-permissions",File.GetUnixFileMode(Path.Combine(data,"search_history.json")) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
    history.Clear(); history.Load(); Check("history-clear-persisted",history.Items.Count == 0);
    Check("input-bvid",(await BiliInputRouter.ResolveAsync("BV1TgN8zdEim")).Kind == "video");
    Check("input-space-url",(await BiliInputRouter.ResolveAsync("https://space.bilibili.com/12345")).Value == "12345");
    Check("input-live-url",(await BiliInputRouter.ResolveAsync("live.bilibili.com/12345")).Kind == "live");
    Check("input-search-url",(await BiliInputRouter.ResolveAsync("https://search.bilibili.com/all?keyword=a+b")).Value == "a b");
    Check("input-query-no-url-fetch",(await BiliInputRouter.ResolveAsync("普通搜索关键词")).Kind == "search");
    using var live = JsonDocument.Parse("""{"playurl_info":{"playurl":{"stream":[{"protocol_name":"http_stream","format":[{"format_name":"flv","codec":[{"codec_name":"avc","base_url":"/video.flv","url_info":[{"host":"https://example.invalid","extra":"expires=1"}]}]}]},{"protocol_name":"http_hls","format":[{"format_name":"ts","codec":[{"codec_name":"avc","base_url":"/video.m3u8","url_info":[{"host":"https://example.invalid","extra":"expires=1"}]}]}]}]}}}""");
    var pick = typeof(ApiClient).GetMethod("PickLivePlayInfo",BindingFlags.Static | BindingFlags.NonPublic)!;
    Check("avkit-live-prefers-hls-not-flv",(pick.Invoke(null,new object[] { live.RootElement }) as ApiClient.LivePlayInfo)?.Url == "https://example.invalid/video.m3u8?expires=1");
    using var flv = JsonDocument.Parse("""{"playurl_info":{"playurl":{"stream":[{"protocol_name":"http_stream","format":[{"format_name":"flv","codec":[{"codec_name":"avc","base_url":"/video.flv","url_info":[{"host":"https://example.invalid","extra":"expires=1"}]}]}]}]}}}""");
    Check("avkit-live-rejects-flv-only",pick.Invoke(null,new object[] { flv.RootElement }) is null);
    var playback = new PlaybackSession(b => Task.FromResult(new VideoDetail { Bvid = b, Cid = 1, Title = "fixture" }), (b,c) => Task.FromResult(new PlaybackDescriptor("fixture","https://example.invalid/video.mp4",null,"","")), _ => Task.FromResult<SeasonInfo?>(null));
    await playback.StartAsync("BV1TgN8zdEim"); string? opened = null;
    using (var bridge = new PlaybackBridge(playback,b => { opened = b; return Task.CompletedTask; })) using (var http = new HttpClient()) {
        http.DefaultRequestHeaders.Add("X-BiliDesk-Token",bridge.Attach(new("","",null,"","")).bridgeToken);
        var r = await http.PostAsJsonAsync(bridge.Url + "open-info",new { }); Check("player-open-details-callback",r.IsSuccessStatusCode && opened == "BV1TgN8zdEim");
    }
    Check("dynamic-first-observation-no-badge",!DynamicSeenStore.Observe(1,7,"BVold")); DynamicSeenStore.Flush(); Check("dynamic-new-post-unread",DynamicSeenStore.Observe(1,7,"BVnew")); Check("dynamic-baseline-account-isolated",!DynamicSeenStore.Observe(2,7,"BVnew")); DynamicSeenStore.MarkSeen(1,7,"BVnew"); Check("dynamic-open-up-marks-seen",!DynamicSeenStore.Observe(1,7,"BVnew"));
    var settings = SettingsStore.Instance; settings.UiScalePercent = 125; settings.MacReduceMotion = true; settings.ThemeMode = AppTheme.Dark; settings.PlayerVolume = 27; settings.PreferredQualityQn = 120; settings.DanmakuBlockKeywords = "剧透\nre:^\\d+$"; settings.DownloadDir = Path.Combine(data,"Downloads"); settings.Save();
    settings.ThemeMode = AppTheme.Light; settings.PlayerVolume = 100; settings.DanmakuBlockKeywords = ""; settings.Load();
    Check("settings-ui-scale-motion-roundtrip",settings.UiScalePercent == 125 && settings.MacReduceMotion);
    Check("settings-theme-volume-rules-roundtrip",settings.ThemeMode == AppTheme.Dark && settings.PlayerVolume == 27 && settings.DanmakuBlockKeywords.Contains("剧透"));
    if (!OperatingSystem.IsWindows()) Check("settings-private-permissions",File.GetUnixFileMode(Path.Combine(data,"settings.json")) == (UnixFileMode.UserRead | UnixFileMode.UserWrite));
    var fixture = new[] { new RawDanmaku(1,"正常弹幕",1),new RawDanmaku(2,"含有剧透",1),new RawDanmaku(3,"12345",1),new RawDanmaku(4,"顶部弹幕",5),new RawDanmaku(5,"彩色弹幕",1,0xFF0000),new RawDanmaku(double.NaN,"无效",1) };
    var filtered = DanmakuService.Filter(fixture,settings); Check("danmaku-keywords-regex-and-invalid-time",filtered.Count == 3);
    settings.DanmakuFilterScroll = false; Check("danmaku-scroll-filter",DanmakuService.Filter(fixture,settings).Single().mode == 5); settings.DanmakuFilterScroll = true;
    settings.DanmakuFilterColorful = false; Check("danmaku-color-type-filter",DanmakuService.Filter(fixture,settings).Count == 2); settings.DanmakuFilterColorful = true;
    settings.DanmakuColorful = false; Check("danmaku-white-style-independent",DanmakuService.Filter(fixture,settings).All(d => d.color == 0xFFFFFF)); settings.DanmakuColorful = true;
    Check("danmaku-smart-repeat-cap",DanmakuService.Filter(Enumerable.Range(0,12).Select(n => new RawDanmaku(n,"重复",1)),settings).Count == 4);
    settings.DanmakuSmartFilter = false; Check("danmaku-smart-can-disable",DanmakuService.Filter(Enumerable.Range(0,12).Select(n => new RawDanmaku(n,"重复",1)),settings).Count == 12); settings.DanmakuSmartFilter = true;
    PlaybackProgressStore.Save("BV1TgN8zdEim",170,36); int reports = 0;
    var progressSession = new PlaybackSession(_ => Task.FromResult(new BiliDesk.Models.VideoDetail { Bvid = "BV1TgN8zdEim", Aid = 7, Cid = 170, DurationSec = 120 }),(_,_) => Task.FromResult(new PlaybackDescriptor("","https://fixture.invalid/movie",null,"","")),_ => Task.FromResult<BiliDesk.Models.SeasonInfo?>(null),report: (_,_,_) => { reports++; return Task.CompletedTask; });
    Check("progress-resume-descriptor",(await progressSession.StartAsync("BV1TgN8zdEim")).resumeSeconds == 36);
    await progressSession.ReportProgressAsync("BV1TgN8zdEim",999,60); Check("progress-reject-stale-part",reports == 0 && PlaybackProgressStore.Get("BV1TgN8zdEim",170) == 36);
    await progressSession.ReportProgressAsync("BV1TgN8zdEim",170,60); Check("progress-save-and-report",reports == 1 && PlaybackProgressStore.Get("BV1TgN8zdEim",170) == 60);
    await progressSession.ReportProgressAsync("BV1TgN8zdEim",170,119); Check("progress-completed-resets-resume",PlaybackProgressStore.Get("BV1TgN8zdEim",170) == 0);
    MacUpdateResult Release(string json,string channel = "stable") { using var doc = JsonDocument.Parse(json); return MacUpdateService.Parse(doc.RootElement,"ABING1111/BiliDesk",channel,"0.4.0","Arm64"); }
    const string releaseFixture = "[{\"tag_name\":\"v0.5.0\",\"html_url\":\"https://github.com/ABING1111/BiliDesk/releases/tag/v0.5.0\",\"prerelease\":false,\"assets\":[{\"name\":\"BiliDesk-macos-arm64.dmg\"}]}]";
    Check("update-mac-newer",Release(releaseFixture).Available);
    Check("update-windows-installer-ignored",!Release(releaseFixture.Replace("BiliDesk-macos-arm64.dmg","BiliDesk-windows-x64.exe")).Available);
    Check("update-foreign-release-url-rejected",!Release(releaseFixture.Replace("https://github.com/","https://example.invalid/")).Available);
    Check("update-intel-package-not-offered-on-arm",!Release(releaseFixture.Replace("arm64.dmg","x64.dmg")).Available);
    Check("update-stable-excludes-preview",!Release(releaseFixture.Replace("false","true")).Available && Release(releaseFixture.Replace("false","true"),"preview").Available);
    Check("update-older-release-not-offered",!Release(releaseFixture.Replace("0.5.0","0.3.0")).Available);
    int requestedQuality = -1; var qualitySession = new PlaybackSession(_ => Task.FromResult(new VideoDetail { Bvid = "BV1TgN8zdEim",Cid = 170,Title = "画质测试",DurationSec = 120 }),(_,_) => Task.FromResult(new PlaybackDescriptor("","fixture",null,"","")),_ => Task.FromResult<SeasonInfo?>(null),qualityResolver: (_,_,qn) => { requestedQuality = qn; return Task.FromResult(new PlaybackDescriptor("","quality-fixture",null,"","",qualityQn:qn)); });
    await qualitySession.StartAsync("BV1TgN8zdEim"); var qualityChanged = await qualitySession.ChangeQualityAsync("BV1TgN8zdEim",170,80,37); Check("quality-switch-preserves-position-and-part",qualityChanged.resumeSeconds == 37 && qualityChanged.cid == 170 && requestedQuality == 80 && qualityChanged.videoUrl == "quality-fixture");
    bool staleRejected = false; try { await qualitySession.ChangeQualityAsync("BV1TgN8zdEim",999,80,37); } catch (InvalidOperationException) { staleRejected = true; } Check("quality-rejects-stale-context",staleRejected);
    bool hdrRejected = false; try { await qualitySession.ChangeQualityAsync("BV1TgN8zdEim",170,127,37); } catch (ArgumentException) { hdrRejected = true; } Check("quality-caps-supported-four-k",hdrRejected);
    using (var handler = new DownloadFixtureHandler()) using (var http = new HttpClient(handler)) {
        var downloadStore = Path.Combine(data,"downloads-fixture.json");
        var downloads = new DownloadManager(d => Task.FromResult(new PlaybackDescriptor(d.Title,"https://fixture.invalid/video?secret=SIGNED","https://fixture.invalid/audio?secret=SIGNED","https://www.bilibili.com/","Fixture-Agent")),http,downloadStore);
        async Task<DownloadEntry> Wait(string id,Func<DownloadEntry,bool> completed) { using var limit = new CancellationTokenSource(10000); while (true) { var item = downloads.Snapshot().Single(d => d.Id == id); if (completed(item)) return item; await Task.Delay(20,limit.Token); } }
        var id = downloads.Add("BV1TgN8zdEim",17,"下载测试",64); var done = await Wait(id,d => d.State == "已完成");
        Check("downloads-split-atomic-completion",done.HasAudio && File.ReadAllBytes(Path.Combine(downloads.Folder(done),"video.mp4")).SequenceEqual(handler.Bytes) && !Directory.GetFiles(downloads.Folder(done),"*.part").Any());
        Check("downloads-required-http-headers",handler.HeadersValid);
        Check("downloads-no-signed-url-or-cookie-in-store",!File.ReadAllText(downloadStore).Contains("SIGNED"));
        var offline = downloads.Offline(done); Check("downloads-offline-local-tracks",offline.videoUrl.StartsWith("file:") && offline.audioUrl?.StartsWith("file:") == true && offline.bridgeToken is null);
        var reloaded = new DownloadManager(_ => throw new InvalidOperationException(),http,downloadStore); Check("downloads-restored-completion",reloaded.Snapshot().Single().State == "已完成");
        downloads.RemoveRecord(id); Check("downloads-remove-record-keeps-media",downloads.Snapshot().Count == 0 && File.Exists(Path.Combine(downloads.Folder(done),"video.mp4")));
        handler.Fail = true; var failedId = downloads.Add("BV1TgN8zdEim",18,"失败重试",64); await Wait(failedId,d => d.State.StartsWith("失败")); await Task.Delay(50); handler.Fail = false; downloads.Retry(failedId); await Wait(failedId,d => d.State == "已完成"); Check("downloads-expired-url-retry",true);
    }
    if (args.Contains("--native")) {
        var cookieInfo = new ProcessStartInfo(Path.GetFullPath("native/build/BiliDeskPlayer")) { UseShellExecute = false,RedirectStandardOutput = true,RedirectStandardError = true }; cookieInfo.ArgumentList.Add("--self-test-web-login"); using (var cookies = Process.Start(cookieInfo)!) { string result = await cookies.StandardOutput.ReadToEndAsync(); await cookies.WaitForExitAsync(); Check("native-web-login-cookie-domain-boundary",cookies.ExitCode == 0 && result.Contains("true")); }
        var media = Path.GetFullPath("native/build/self-test.mp4");
        var cacheDescriptor = Path.Combine(data,"cache-descriptor.json"); var cachedPlayback = new PlaybackDescriptor("缓存测试",media,null,"","",bvid:"BV1TgN8zdEim",cid:170,durationSeconds:2,qualityQn:80,cacheDirectory:Path.Combine(data,"cache")); File.WriteAllText(cacheDescriptor,JsonSerializer.Serialize(cachedPlayback));
        for (int pass = 0; pass < 2; pass++) {
            var cacheInfo = new ProcessStartInfo(Path.GetFullPath("native/build/BiliDeskPlayer")) { UseShellExecute = false,RedirectStandardOutput = true,RedirectStandardError = true }; cacheInfo.ArgumentList.Add("--self-test"); cacheInfo.ArgumentList.Add(cacheDescriptor);
            using var cachePlayer = Process.Start(cacheInfo)!; var cacheOutput = cachePlayer.StandardOutput.ReadToEndAsync(); var cacheError = cachePlayer.StandardError.ReadToEndAsync(); using var cacheTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(75)); try { await cachePlayer.WaitForExitAsync(cacheTimeout.Token); } catch { cachePlayer.Kill(true); throw; }
            string cacheJson = await cacheOutput; Console.WriteLine(await cacheError); using var cacheResult = JsonDocument.Parse(cacheJson); Check(pass == 0 ? "native-cache-cold-export" : "native-cache-warm-reuse",cachePlayer.ExitCode == 0 && cacheResult.RootElement.GetProperty("cacheHit").GetBoolean() == (pass == 1));
        }
        Check("native-cache-private-file",Directory.EnumerateFiles(Path.Combine(data,"cache"),"*.mp4").Count() == 1 && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(Directory.EnumerateFiles(Path.Combine(data,"cache"),"*.mp4").Single()) & UnixFileMode.OtherRead) == 0));
        var native = new PlaybackSession(b => Task.FromResult(new VideoDetail { Bvid = b,Cid = 17,Title = "弹幕测试" }),(_,_) => Task.FromResult(new PlaybackDescriptor("弹幕测试",media,null,"","",volume: 27,danmakuAvailable: true)),_ => Task.FromResult<SeasonInfo?>(null));
        var start = await native.StartAsync("BV1TgN8zdEim");
        using var bridge = new PlaybackBridge(native,danmaku: () => Task.FromResult(new DanmakuPayload(17,new() { new(0.05,"顶部弹幕 · TOP",5,0xFFDD00),new(0.05,"底部弹幕 · BOTTOM",4,0xFFFFFF),new(0.05,"滚动弹幕 · SCROLL",1,0xFFFFFF),new(0.05,"逆向弹幕 · REVERSE",6,0xFB7299) },new(50,90,100,2,true))));
        string descriptor = Path.Combine(data,"danmaku.json"); var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write }; if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; using (var outputFile = new FileStream(descriptor,fileOptions)) outputFile.Write(JsonSerializer.SerializeToUtf8Bytes(bridge.Attach(start)));
        var info = new ProcessStartInfo(Path.GetFullPath("native/build/BiliDeskPlayer")) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true }; info.ArgumentList.Add("--self-test-danmaku"); info.ArgumentList.Add(descriptor); info.Environment["BILIDESK_DANMAKU_SCREENSHOT"] = Path.GetFullPath("artifacts/danmaku-overlay.png");
        using var process = Process.Start(info)!; var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync(); using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(true); throw; }
        var output = await stdout; Console.WriteLine(await stderr); File.WriteAllText("artifacts/danmaku-native-result.json",output); Check("native-danmaku-rendered",process.ExitCode == 0);
        using var rendered = JsonDocument.Parse(output);
        Check("native-danmaku-independent-high-frequency-clock",rendered.RootElement.GetProperty("danmakuRenderFrames").GetInt32() >= 45);
        Check("native-danmaku-shared-tracks-no-overlap",rendered.RootElement.GetProperty("danmakuCollisions").GetInt32() == 0);
    }
    if (args.Contains("--live")) {
        using var api = new ApiClient();
        var rank = await api.GetRankingAsync(); Check("live-ranking",rank.ok && rank.items?.Count > 0); if (!rank.ok) Console.WriteLine("Ranking error: " + rank.err);
        await Task.Delay(1500);
        var hot = await api.GetHotSearchAsync(); Check("live-hot-search",hot.ok && hot.items?.Count > 0);
        await Task.Delay(1500);
        var region = await api.GetRegionFeedAsync(1020,1); Check("live-region-v2",region.ok && region.items?.Count > 0);
        await Task.Delay(1500);
        var bangumi = await api.GetBangumiRecommendAsync(); Check("live-bangumi-recommend",bangumi.ok && bangumi.items?.Count > 0);
        await Task.Delay(1500);
        var rooms = await api.GetLiveListAsync(); Check("live-room-list",rooms.ok && rooms.items?.Count > 0);
        if (rooms.items?.FirstOrDefault() is { } room) {
            var stream = await api.GetLivePlayUrlAsync(room.RoomId); Check("live-hls-url",stream.ok && stream.url?.Contains(".m3u8",StringComparison.OrdinalIgnoreCase) == true);
        }
        var sample = rank.items?.FirstOrDefault();
        if (sample is null) { var popular = await api.GetPopularAsync(1); sample = popular.items?.FirstOrDefault(); }
        if (sample is { } v) {
            var detail = await api.GetVideoAsync(v.Bvid); Check("live-detail-for-comments",detail.ok && detail.data is not null);
            if (detail.data is not null) {
                var comments = await api.GetCommentsAsync(detail.data.Aid); Check("live-comments-list",comments.ok);
                Console.WriteLine("Comment response rows: " + comments.items.Count + " · " + comments.err);
                if (comments.ok && comments.items.Count > 0) { var more = await api.GetCommentsAsync(detail.data.Aid,20,3,2); Check("live-comment-second-page",more.ok && more.items.Any(c => !comments.items.Any(old => old.Rpid == c.Rpid))); }
            }
        }
    }
} catch (Exception ex) { Check("unexpected-exception",false); Console.WriteLine(ex); }
finally { Directory.Delete(data,true); }
Console.WriteLine("Failures: " + failures);
return failures == 0 ? 0 : 1;

sealed class DownloadFixtureHandler : HttpMessageHandler
{
    public byte[] Bytes { get; } = Enumerable.Range(0,200000).Select(n => (byte)(n % 251)).ToArray();
    public bool Fail;
    public bool HeadersValid = true;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
    {
        HeadersValid &= request.Headers.Referrer?.Host == "www.bilibili.com" && request.Headers.UserAgent.ToString() == "Fixture-Agent";
        return Task.FromResult(new HttpResponseMessage(Fail ? System.Net.HttpStatusCode.Forbidden : System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(Bytes) });
    }
}

sealed class ResumeHandler(int code) : HttpMessageHandler
{
    public bool Valid;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
    {
        Valid = request.Headers.IfRange?.ToString() == "\"v1\"" && request.Headers.Range?.Ranges.Single().From == (code == 416 ? 6 : 3);
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)(code > 900 ? 206 : code))
            { Content = new StringContent(code == 200 ? "abcdef" : "def") };
        if (code != 200) response.Content.Headers.ContentRange = code == 416 ? new(6) : new(code == 999 ? 2 : 3,5,code == 998 ? 7 : 6);
        return Task.FromResult(response);
    }
}
