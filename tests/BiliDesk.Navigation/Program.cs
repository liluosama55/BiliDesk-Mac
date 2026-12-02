using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BiliDesk.Models;
using BiliDesk.Services;

int failures = 0;
void Check(string name, bool ok) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}"); if (!ok) failures++; }
var requests = new List<int>();
var resolved = new List<string>();
bool failB = false;
var cover = new Uri(Path.GetFullPath("assets/app.png")).AbsoluteUri;
string? liveDataDir = Path.Combine(Path.GetTempPath(),"bilidesk-navigation-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("BILIDESK_DATA_DIR",liveDataDir); AppPaths.Init(); SessionManager.Instance.Load();
if (args.Contains("--live-cover")) {
    using var coverApi = new ApiClient(); var popular = await coverApi.GetPopularAsync(1);
    var url = popular.items?.FirstOrDefault()?.Cover;
    if (!popular.ok || string.IsNullOrEmpty(url)) throw new InvalidOperationException("Public cover lookup failed");
    cover = url.StartsWith("//") ? "https:" + url : url;
    Console.WriteLine("Public HTTP cover source: " + new Uri(cover).Host);
}
VideoDetail Detail(string bv, bool multi = true) => new() { Bvid = bv, Title = bv, Pic = cover, Owner = "测试UP", Cid = bv == "A" ? 101 : 201,
    Pages = bv == "A" && multi ? new() { new() { Page = 1, Cid = 101, Part = "第一段" }, new() { Page = 2, Cid = 102, Part = "第二段" } } : new() { new() { Page = 1, Cid = bv == "A" ? 101 : 201, Part = bv } },
    Season = new() { Title = "UP合集", EpCount = 2, Episodes = new() { new() { Bvid = "A", Cid = 101, Title = "合集一", Cover = cover, DurationSec = 4 }, new() { Bvid = "B", Cid = 201, Title = "合集二", Cover = cover, DurationSec = 4 } } } };
var media = Path.GetFullPath("native/build/self-test.mp4");
Task<PlaybackDescriptor> Resolve(string bvid, long cid) { if (failB && bvid == "B") throw new InvalidOperationException("fixture transient failure"); resolved.Add($"{bvid}/{cid}"); return Task.FromResult(new PlaybackDescriptor(bvid, new Uri(media).AbsoluteUri, null, "https://www.bilibili.com/", "BiliDesk-Test/1")); }
Task<FavoritePage> Page(int pn) { requests.Add(pn); return Task.FromResult(new FavoritePage(new() { new() { Bvid = pn == 1 ? "A" : "B", Title = pn == 1 ? "第一个收藏" : "第二个收藏", Cover = cover, Author = "收藏UP", Duration = "00:04" } }, pn == 1)); }
var session = new PlaybackSession(bv => Task.FromResult(Detail(bv)), Resolve, _ => Task.FromResult<SeasonInfo?>(Detail("A").Season), Page, "测试收藏");
var first = await session.StartAsync();
Check("favorites-first-page-starts-immediately", first.autoAdvance && requests.SequenceEqual(new[] { 1 }));
var groups = (await session.StateAsync()).groups;
Check("parts-season-queue-groups", groups.Count == 3);
Check("parts-cover-and-author", groups.Single(g => g.kind == "parts").items.All(i => i.cover == cover && i.author == "测试UP"));
Check("season-cover-and-duration", groups.Single(g => g.kind == "season").items.All(i => i.cover == cover && i.duration == "0:04"));
Check("queue-cover-author-duration", groups.Single(g => g.kind == "queue").items.All(i => i.cover == cover && i.author == "收藏UP" && i.duration == "00:04"));
await session.SelectAsync("parts", 1);
Check("select-part", (await session.StateAsync()).currentCid == 102);
failB = true;
try { await session.NextAsync(); Check("transient-error-propagates", false); } catch { Check("transient-error-keeps-current", (await session.StateAsync()).currentBvid == "A"); }
failB = false;
await session.NextAsync();
Check("next-page-fetched-lazily-and-retained-on-retry", requests.SequenceEqual(new[] { 1, 2 }) && (await session.StateAsync()).currentBvid == "B");
Check("queue-ends-without-repeat", await session.NextAsync() is null);
await session.SelectAsync("queue", 0);
await session.NextAsync();
Check("multipart-before-next-favorite", (await session.StateAsync()).currentCid == 102);
await session.SelectAsync("season", 1);
Check("season-selection-exits-favorite-auto-queue", (await session.StateAsync()).currentBvid == "B" && !(await session.StateAsync()).autoAdvance);
var standalone = new PlaybackSession(bv => Task.FromResult(Detail(bv)), Resolve, _ => Task.FromResult<SeasonInfo?>(Detail("A").Season));
var start = await standalone.StartAsync("A");
using (var bridge = new PlaybackBridge(standalone))
using (var http = new HttpClient())
{
    Check("bridge-unauthenticated-denied", (await http.GetAsync(bridge.Url + "state")).StatusCode == HttpStatusCode.Forbidden);
    var descriptor = bridge.Attach(start);
    http.DefaultRequestHeaders.Add("X-BiliDesk-Token", descriptor.bridgeToken);
    var state = await http.GetFromJsonAsync<NavigationState>(bridge.Url + "state");
    Check("bridge-state-contains-selection", state?.groups.First().items.Count == 2);
    var selected = await http.PostAsJsonAsync(bridge.Url + "select", new { kind = "parts", index = 1 });
    Check("bridge-select-returns-new-descriptor", selected.IsSuccessStatusCode && (await standalone.StateAsync()).currentCid == 102);
    var bad = await http.PostAsJsonAsync(bridge.Url + "select", new { kind = "parts", index = -1 });
    Check("bridge-invalid-selection-denied", bad.StatusCode == HttpStatusCode.BadRequest);
    http.DefaultRequestHeaders.Add("Origin", "http://example.invalid");
    Check("bridge-browser-origin-denied", (await http.GetAsync(bridge.Url + "state")).StatusCode == HttpStatusCode.Forbidden);
}

// Full-list regression: >20 favorites, >900 parts/season entries, and retry without losing rows.
var allRequests = new List<int>(); bool transientPage = true;
Task<FavoritePage> ManyPages(int pn) {
    allRequests.Add(pn);
    if (pn == 3 && transientPage) { transientPage = false; throw new InvalidOperationException("fixture page retry"); }
    var list = Enumerable.Range((pn - 1) * 20, Math.Max(0, Math.Min(20, 1005 - (pn - 1) * 20))).Select(i => new VideoItem { Bvid = $"Q{i + 1}", Title = $"收藏{i + 1}" }).ToList();
    return Task.FromResult(new FavoritePage(list, pn * 20 < 1005));
}
var hugeDetail = Detail("Q1", false);
hugeDetail.Pages = Enumerable.Range(1, 1205).Select(i => new VideoPage { Cid = i, Page = i, Part = $"分P{i}" }).ToList();
hugeDetail.Season = new() { Title = "大合集", EpCount = 1205, Episodes = new() { new() { Bvid = "Q1", Cid = 1 } } };
int seasonCalls = 0;
Task<SeasonInfo?> FullSeason(string _) { seasonCalls++; return Task.FromResult<SeasonInfo?>(new() { Title = "大合集", EpCount = 1205, Episodes = Enumerable.Range(1, 1205).Select(i => new SeasonEpisode { Bvid = $"Q{i}", Cid = i, Title = $"合集{i}" }).ToList() }); }
var fullSession = new PlaybackSession(bv => Task.FromResult(bv == "Q1" ? hugeDetail : Detail(bv, false)), Resolve, FullSeason, ManyPages, "完整收藏");
await fullSession.StartAsync();
var initialFull = await fullSession.StateAsync();
Check("all-1205-parts-visible", initialFull.groups.Single(g => g.kind == "parts").items.Count == 1205);
Check("season-completed-beyond-900", initialFull.groups.Single(g => g.kind == "season").items.Count == 1205 && seasonCalls == 1);
NavigationState fullState = initialFull; bool retried = false;
while (fullState.groups.Single(g => g.kind == "queue").hasMore) {
    try { fullState = await fullSession.StateAsync(expandQueue: true); }
    catch (InvalidOperationException) {
        retried = true;
        Check("page-failure-keeps-loaded-40", (await fullSession.StateAsync()).groups.Single(g => g.kind == "queue").items.Count == 40);
    }
}
var fullQueue = fullState.groups.Single(g => g.kind == "queue");
Check("all-1005-favorites-visible", fullQueue.items.Count == 1005 && !fullQueue.hasMore);
Check("page-error-retried-same-index", retried && allRequests.Count(p => p == 3) == 2);
await fullSession.SelectAsync("queue", 1004);
Check("last-favorite-selectable", (await fullSession.StateAsync()).currentBvid == "Q1005");
using (var bridge = new PlaybackBridge(fullSession)) using (var client = new HttpClient()) {
    client.DefaultRequestHeaders.Add("X-BiliDesk-Token", bridge.Attach(first).bridgeToken);
    var expanded = await client.GetFromJsonAsync<NavigationState>(bridge.Url + "state/expand");
    Check("expand-http-route-all-1005", expanded?.groups.Single(g => g.kind == "queue").items.Count == 1005);
}

if (args.Contains("--native"))
{
    foreach (var mode in new[] { "queue", "select", "full-list" })
    {
        Task<FavoritePage> NativeFullPage(int pn) => Task.FromResult(new FavoritePage(Enumerable.Range((pn - 1) * 20 + 1, Math.Max(0, Math.Min(20, 105 - (pn - 1) * 20))).Select(i => new VideoItem { Bvid = $"F{i}", Title = $"收藏{i}", Cover = cover, Author = "测试UP", Duration = "00:04" }).ToList(), pn * 20 < 105));
        VideoDetail NativeDetail(string bv) {
            var d = Detail(bv, mode == "select");
            if (mode == "full-list" && bv == "F1") {
                d.Cid = 1;
                d.Pages = Enumerable.Range(1, 1205).Select(i => new VideoPage { Page = i, Cid = i, Part = $"分P{i}" }).ToList();
                d.Season = new() { Title = "1205条合集", EpCount = 1205, Episodes = Enumerable.Range(1, 1205).Select(i => new SeasonEpisode { Bvid = $"F{i}", Cid = i, Title = $"合集{i}", Cover = cover, DurationSec = 4 }).ToList() };
            }
            return d;
        }
        var nativeSession = new PlaybackSession(bv => Task.FromResult(NativeDetail(bv)), Resolve,
            _ => Task.FromResult<SeasonInfo?>(Detail("A").Season), mode == "queue" ? Page : mode == "full-list" ? NativeFullPage : null, "Native queue");
        using var bridge = new PlaybackBridge(nativeSession);
        var descriptor = bridge.Attach(await nativeSession.StartAsync(mode == "select" ? "A" : null));
        if (mode == "full-list") descriptor = descriptor with { autoAdvance = false };
        var file = Path.GetFullPath($"artifacts/navigation-{mode}-descriptor.json");
        File.WriteAllText(file, JsonSerializer.Serialize(descriptor));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var binary = Environment.GetEnvironmentVariable("BILIDESK_PLAYER") ?? Path.GetFullPath("native/build/BiliDeskPlayer");
        var info = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.Environment["BILIDESK_TEST_SNAPSHOT"] = Path.GetFullPath("artifacts");
        info.ArgumentList.Add("--self-test-" + mode); info.ArgumentList.Add(file);
        using var child = Process.Start(info)!;
        var outputTask = child.StandardOutput.ReadToEndAsync();
        async Task<string> CaptureErrors() { var text = new System.Text.StringBuilder(); string? line; while ((line = await child.StandardError.ReadLineAsync()) is not null) { text.AppendLine(line); Console.WriteLine("native: " + line); } return text.ToString(); }
        var errorsTask = CaptureErrors();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        try { await child.WaitForExitAsync(timeout.Token); }
        catch { child.Kill(true); throw; }
        var output = await outputTask; var errors = await errorsTask;
        File.WriteAllText($"artifacts/native-{mode}-result.json", output);
        Check("native-" + mode + "-exit", child.ExitCode == 0);
        if (child.ExitCode == 0 && mode != "queue") {
            using var decoded = JsonDocument.Parse(output);
            Check("native-" + mode + "-sidebar-remains-open", decoded.RootElement.GetProperty("sidebarVisible").GetBoolean());
            Check("native-" + mode + "-cover-decoded", decoded.RootElement.GetProperty("coverDecodedCount").GetInt32() > 0);
            if (mode == "full-list") Check("native-edge-toggle-layout-and-playback", decoded.RootElement.GetProperty("sidebarTogglePassed").GetBoolean());
        }
        Console.WriteLine(output); if (!string.IsNullOrEmpty(errors)) Console.WriteLine(errors);
        Check("native-" + mode + "-selected-last", (await nativeSession.StateAsync()).currentBvid == (mode == "full-list" ? "F105" : "B"));
        File.Delete(file);
    }
}
if (liveDataDir is not null && Directory.Exists(liveDataDir)) Directory.Delete(liveDataDir, true);
Console.WriteLine($"Failures: {failures}");
return failures == 0 ? 0 : 1;
