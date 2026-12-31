using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

public sealed record PlaybackQuality(int qn,string label);
public sealed record PlaybackDescriptor(string title, string videoUrl, string? audioUrl, string referer, string userAgent,
    string? bridgeUrl = null, string? bridgeToken = null, bool autoAdvance = false, string navigationLabel = "", int volume = 80, bool danmakuAvailable = false, bool danmakuEnabled = true, string bvid = "", long cid = 0, long resumeSeconds = 0, int durationSeconds = 0, int qualityQn = 0, List<PlaybackQuality>? qualityOptions = null, List<string>? backupUrls = null, string? cacheDirectory = null, string? progressiveUrl = null, double chromeHideSeconds = 1.8, string? videoCodec = null, string? audioCodec = null, string? liveDanmakuUrl = null, string? liveDanmakuToken = null, string cover = "", bool audioOnly = false, List<string>? audioBackupUrls = null, bool autoOpenComments = false, string chromeTheme = "dark",
    List<string>? playerBarCenterItems = null, List<string>? playerBarRightItems = null,
    bool playerBarShowCenterLabels = true, string playerUiStyle = "web",
    List<string>? classicBarItems = null, bool classicBarShowLabels = true, string author = "",
    List<SubtitleCuePayload>? localSubtitles = null, DanmakuPayload? localDanmaku = null,
    float fastForwardRate = Helpers.FastForwardSpeedPolicy.Default)
{
    public PlaybackDescriptor WithPlayerBar()
    {
        var settings = SettingsStore.Instance;
        var (center, right) = PlayerBarDefaults.Sanitize(settings.PlayerBarCenterItems, settings.PlayerBarRightItems);
        return this with
        {
            fastForwardRate = settings.FastForwardRate,
            playerUiStyle = settings.PlayerUiStyle,
            classicBarItems = ClassicBarDefaults.Sanitize(settings.ClassicBarItems),
            classicBarShowLabels = settings.ClassicBarShowLabels,
            playerBarCenterItems = center,
            playerBarRightItems = right,
            playerBarShowCenterLabels = settings.PlayerBarShowCenterLabels
        };
    }
}
public sealed record NavigationItem(int index, string title, bool current, string cover = "", string author = "", string duration = "");
public sealed record NavigationGroup(string kind, string title, List<NavigationItem> items, bool hasMore = false);
public sealed record NavigationState(string title, string currentBvid, long currentCid, bool autoAdvance, List<NavigationGroup> groups, string navigationLabel, long seasonId = 0);
public sealed record FavoritePage(List<VideoItem> Items, bool HasMore);

/// <summary>Fresh URLs are resolved only at selection time. Queue state is committed after successful resolution.</summary>
public sealed class PlaybackSession
{
    private readonly Func<string, Task<VideoDetail>> detail;
    private readonly Func<string, long, Task<PlaybackDescriptor>> resolve;
    private readonly Func<string, Task<SeasonInfo?>> season;
    private readonly Func<int, Task<FavoritePage>>? favorites;
    private readonly List<VideoItem> queue = new();
    private readonly HashSet<string> queueKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> queuePageSignatures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1);
    private VideoDetail? current;
    private long cid;
    private int queueIndex;
    private int loadedPages;
    private bool queueMore;
    private bool inQueue;
    private readonly string queueTitle;
    private readonly Func<long,long,long,Task>? report;
    private string? completedSeasonBvid;
    private readonly Func<string,long,int,Task<PlaybackDescriptor>>? qualityResolver;
    private ApiClient? AudioApi { get; init; }
    private string? lastCloudReportKey;
    private long lastCloudReportPos = -10;

    public PlaybackSession(Func<string, Task<VideoDetail>> detail, Func<string, long, Task<PlaybackDescriptor>> resolve,
        Func<string, Task<SeasonInfo?>> season, Func<int, Task<FavoritePage>>? favorites = null, string queueTitle = "收藏夹", Func<long,long,long,Task>? report = null, Func<string,long,int,Task<PlaybackDescriptor>>? qualityResolver = null, IReadOnlyList<VideoItem>? initialQueue = null)
    {
        this.detail = detail; this.resolve = resolve; this.season = season; this.favorites = favorites; this.queueTitle = queueTitle; this.report = report; this.qualityResolver = qualityResolver;
        if (initialQueue is not null)
        {
            foreach (var item in initialQueue)
                if (!string.IsNullOrWhiteSpace(item.Bvid) && queueKeys.Add(item.Bvid))
                    queue.Add(item);
        }
    }

    public static string ResolveChromeTheme()
    {
        var s = SettingsStore.Instance;
        return s.PlayerChromeTheme switch
        {
            PlayerChromeThemeMode.Light => "light",
            PlayerChromeThemeMode.Dark => "dark",
            _ => s.ThemeMode switch
            {
                AppTheme.Light => "light",
                AppTheme.Dark => "dark",
                _ => "system"
            }
        };
    }

    public static PlaybackSession ForApi(ApiClient api, int quality, long? folderId = null, string? folderTitle = null, IReadOnlyList<VideoItem>? initialQueue = null)
    {
        int selected = quality;
        async Task<PlaybackDescriptor> Resolve(string bvid,long cid,int qn) {
            var r = await api.GetPlayUrlAsync(bvid,cid,qn);
            if (!r.ok || string.IsNullOrEmpty(r.url)) throw new InvalidOperationException(r.err ?? "读取播放地址失败");
            return new PlaybackDescriptor("",r.url,r.audioUrl,"https://www.bilibili.com/",Helpers.HttpDefaults.UserAgent,volume:Math.Clamp(SettingsStore.Instance.PlayerVolume,0,100),danmakuAvailable:true,danmakuEnabled:SettingsStore.Instance.DanmakuEnabled,qualityQn:r.actualQn,qualityOptions:r.qualities.Select(q => new PlaybackQuality(q.qn,q.label)).ToList(),backupUrls:r.backups,chromeHideSeconds:Math.Clamp(SettingsStore.Instance.PlayerChromeHideSeconds,0.5,8.0),videoCodec:r.remux?.VideoCodecs,audioCodec:r.remux?.AudioCodecs,audioBackupUrls:r.remux?.AudioBackupUrls,autoOpenComments:SettingsStore.Instance.AutoOpenCommentsOnPlay,chromeTheme:ResolveChromeTheme()).WithPlayerBar();
        }
        async Task<PlaybackDescriptor> ChangeQuality(string bvid, long cid, int qn) {
            var descriptor = await Resolve(bvid, cid, qn);
            selected = qn;
            return descriptor;
        }
        return new PlaybackSession(
            async bvid => { var r = await api.GetVideoAsync(bvid); return r.ok && r.data is not null ? r.data : throw new InvalidOperationException(r.err ?? "读取视频失败"); },
            (bvid,cid) => Resolve(bvid,cid,selected),
            async bvid => { var r = await api.GetSeasonAsync(bvid); if (!r.ok) throw new InvalidOperationException(r.err ?? "读取合集失败"); return r.data; },
            folderId.HasValue ? async pn => { var r = await api.GetFavResourcesAsync(folderId.Value,pn); if (!r.ok) throw new InvalidOperationException(r.err ?? "读取收藏夹失败"); return new FavoritePage(r.items ?? new(),r.hasMore); } : null,
            folderTitle ?? "播放列表",async (aid,cid,position) => { if (SettingsStore.Instance.MacReportCloudHistory) await api.ReportHistoryAsync(aid,cid,position); },ChangeQuality, initialQueue) { AudioApi = api };
    }

    public async Task<PlaybackDescriptor> SwitchAudioModeAsync(string bvid, long reportedCid, bool audioOnly, long position)
    {
        if (position < 0 || position > 86400) throw new ArgumentException("位置参数无效");
        await gate.WaitAsync();
        try
        {
            if (current is null || current.Bvid != bvid || cid != reportedCid) throw new InvalidOperationException("播放已切换，请重试");
            var value = await resolve(bvid, cid);
            int duration = current.Pages.FirstOrDefault(p => p.Cid == cid)?.DurationSec ?? current.DurationSec;
            // ≤720P 通常是 durl 合流；只有主动切换听视频才额外请求 DASH。
            if (audioOnly && string.IsNullOrWhiteSpace(value.audioUrl) && AudioApi is not null)
            {
                var track = await AudioApi.GetAudioOnlyUrlAsync(bvid, cid);
                value = value with { audioUrl = track.audioUrl, audioBackupUrls = track.audioBackupUrls };
            }
            if (audioOnly && !string.IsNullOrWhiteSpace(value.audioUrl))
            {
                return value with
                {
                    title = current.Title,
                    videoUrl = value.audioUrl!,
                    audioUrl = null,
                    backupUrls = value.audioBackupUrls,
                    audioBackupUrls = null, // 已转为主流的备选，重试时不能再挂一次音轨。
                    progressiveUrl = null,
                    autoAdvance = inQueue || current.Pages.Count > 1,
                    navigationLabel = Label,
                    bvid = bvid,
                    cid = cid,
                    resumeSeconds = position,
                    durationSeconds = duration,
                    cover = current.Pic, author = current.Owner,
                    audioOnly = true,
                    cacheDirectory = null
                };
            }
            return value with
            {
                title = current.Title,
                autoAdvance = inQueue || current.Pages.Count > 1,
                navigationLabel = Label,
                bvid = bvid,
                cid = cid,
                resumeSeconds = position,
                durationSeconds = duration,
                cover = current.Pic, author = current.Owner,
                audioOnly = false,
                cacheDirectory = SettingsStore.Instance.MacShortVideoCache && duration is > 0 and <= 180 ? AppPaths.VideoCacheDir : null
            };
        }
        finally { gate.Release(); }
    }

    public async Task<PlaybackDescriptor> ChangeQualityAsync(string bvid,long reportedCid,int qn,long position)
    {
        if (qn is not (0 or 16 or 32 or 64 or 74 or 80 or 112 or 116 or 120 or 125 or 126 or 127) || position < 0 || position > 86400) throw new ArgumentException("画质参数无效");
        await gate.WaitAsync();
        try {
            if (current is null || current.Bvid != bvid || cid != reportedCid || qualityResolver is null) throw new InvalidOperationException("播放已切换，请重试");
            var value = await qualityResolver(bvid,cid,QualityPreference.RequestQn(qn));
            int duration = current.Pages.FirstOrDefault(p => p.Cid == cid)?.DurationSec ?? current.DurationSec;
            return value with { title = current.Title,autoAdvance = inQueue,navigationLabel = Label,bvid = bvid,cid = cid,resumeSeconds = position,durationSeconds = duration,cover = current.Pic, author = current.Owner,audioOnly = false,cacheDirectory = SettingsStore.Instance.MacShortVideoCache && duration is > 0 and <= 180 ? AppPaths.VideoCacheDir : null };
        } finally { gate.Release(); }
    }

    internal bool Matches(string video, int part) => current is { } item && item.Bvid == video && part >= 1 && part <= Math.Max(1, item.Pages.Count);

    public async Task<PlaybackDescriptor> StartAsync(string? bvid = null, int part = 1)
    {
        await gate.WaitAsync();
        try
        {
            if (favorites is not null || queue.Count > 0)
            {
                if (favorites is not null && queue.Count == 0)
                {
                    await FetchPageAsync();
                    await EnsureQueueIndexAsync(0);
                }
                if (queue.Count == 0) throw new InvalidOperationException("列表中没有可播放的视频");
                Exception? lastError = null;
                int maxTries = Math.Min(queue.Count, 5);
                for (int i = 0; i < maxTries; i++)
                {
                    try { return await SwitchAsync(queue[i].Bvid, null, true, i); }
                    catch (Exception ex) { lastError = ex; }
                }
                throw lastError ?? new InvalidOperationException("列表中没有可解析播放的视频");
            }
            if (string.IsNullOrWhiteSpace(bvid)) throw new InvalidOperationException("缺少视频编号");
            return await SwitchAsync(bvid, null, false, 0, part);
        }
        finally { gate.Release(); }
    }

    private List<VideoPage> Parts => current?.Pages.Count > 0 ? current.Pages : current is null ? new() : new() { new VideoPage { Cid = current.Cid, Page = 1, Part = current.Title } };
    private string Label => inQueue ? $"{queueTitle} · {queueIndex + 1}/{queue.Count}{(queueMore ? "+" : "")} · 顺序连播" : current?.Season?.Title ?? "当前视频";

    public async Task<(long cid,int duration)> DanmakuContextAsync()
    {
        await gate.WaitAsync();
        try { if (current is null) throw new InvalidOperationException("尚未开始播放"); return (cid,current.Pages.FirstOrDefault(p => p.Cid == cid)?.DurationSec ?? current.DurationSec); }
        finally { gate.Release(); }
    }

    public async Task ReportProgressAsync(string bvid,long reportedCid,long position)
    {
        if (position < 0 || position > 86400) throw new ArgumentOutOfRangeException(nameof(position));
        long aid; bool shouldReportCloud = false; await gate.WaitAsync();
        try {
            if (IncognitoService.Instance.IsActive || current is null || current.Bvid != bvid || cid != reportedCid) return;
            int duration = current.Pages.FirstOrDefault(p => p.Cid == cid)?.DurationSec ?? current.DurationSec;
            aid = current.Aid; PlaybackProgressStore.Save(bvid,cid,duration > 0 && position >= duration - 3 ? 0 : position);
            string key = $"{bvid}|{reportedCid}";
            if (position >= 3 && (lastCloudReportKey != key || Math.Abs(position - lastCloudReportPos) >= 2))
            {
                lastCloudReportKey = key;
                lastCloudReportPos = position;
                shouldReportCloud = true;
            }
        } finally { gate.Release(); }
        if (report is not null && shouldReportCloud && !IncognitoService.Instance.IsActive) try { await report(aid,reportedCid,position); } catch { /* History synchronization never interrupts playback. */ }
    }

    public async Task<NavigationState> StateAsync(bool expandQueue = false)
    {
        await gate.WaitAsync();
        try
        {
            if (current is null) throw new InvalidOperationException("尚未开始播放");
            // The picker calls this repeatedly in the background until hasMore=false.
            // One page per request keeps selection and auto-next from waiting on the whole folder.
            if (expandQueue && inQueue && queueMore) await FetchPageAsync();
            // Complete an API-truncated season before exposing its selection list.
            if (current.Season is { } s && s.EpCount > s.Episodes.Count && completedSeasonBvid != current.Bvid)
            { current.Season = await season(current.Bvid) ?? current.Season; completedSeasonBvid = current.Bvid; }
            var groups = new List<NavigationGroup>();
            if (inQueue)
            {
                groups.Add(new("queue", "播放队列 · " + queueTitle, queue.Select((v, i) => new NavigationItem(i, $"{i + 1}. {v.Title}", i == queueIndex, string.IsNullOrEmpty(v.Cover) && v.Bvid == current.Bvid ? current.Pic : v.Cover, v.Author, v.Duration)).ToList(), queueMore));
                if (Parts.Count > 1)
                    groups.Add(new("parts", "当前视频 · 分 P", Parts.Select((p, i) => new NavigationItem(i, $"P{p.Page} · {p.DisplayTitle}", p.Cid == cid, current.Pic, current.Owner, p.Duration)).ToList()));
            }
            else
            {
                groups.Add(new("parts", "当前视频 · 分 P", Parts.Select((p, i) => new NavigationItem(i, $"P{p.Page} · {p.DisplayTitle}", p.Cid == cid, current.Pic, current.Owner, p.Duration)).ToList()));
                if (current.Season is { } seasonInfo && seasonInfo.Episodes.Count > 0)
                    groups.Add(new("season", "UP 主合集 · " + seasonInfo.Title, seasonInfo.Episodes.Select((e, i) => new NavigationItem(i, $"{i + 1}. {e.Title}", e.Bvid == current.Bvid, string.IsNullOrEmpty(e.Cover) && e.Bvid == current.Bvid ? current.Pic : e.Cover, current.Owner, e.DurationText)).ToList()));
            }
            return new(current.Title, current.Bvid, cid, inQueue, groups, Label, current.Season?.SeasonId ?? 0);
        }
        finally { gate.Release(); }
    }

    public async Task<PlaybackDescriptor> SelectAsync(string kind, int index)
    {
        await gate.WaitAsync();
        try
        {
            if (current is null || index < 0) throw new ArgumentException("选集无效");
            if (kind == "parts" && index < Parts.Count) return await SwitchAsync(current.Bvid, Parts[index].Cid, inQueue, queueIndex);
            if (kind == "season" && current.Season is { } s && index < s.Episodes.Count)
            { var e = s.Episodes[index]; return await SwitchAsync(e.Bvid, e.Cid > 0 ? e.Cid : null, false, 0); }
            if (kind == "queue" && inQueue) { await EnsureQueueIndexAsync(index); if (index < queue.Count) return await SwitchAsync(queue[index].Bvid, null, true, index); }
            throw new ArgumentException("该选集不存在，请刷新列表");
        }
        finally { gate.Release(); }
    }

    public async Task<PlaybackDescriptor> PlayBvidAsync(string bvid)
    {
        if (string.IsNullOrWhiteSpace(bvid)) throw new ArgumentException("缺少视频编号");
        await gate.WaitAsync();
        try { return await SwitchAsync(bvid.Trim(), null, false, 0); }
        finally { gate.Release(); }
    }

    public async Task<PlaybackDescriptor?> NextAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (current is null) return null;
            var parts = Parts; var part = parts.FindIndex(p => p.Cid == cid);
            if (part >= 0 && part + 1 < parts.Count) return await SwitchAsync(current.Bvid, parts[part + 1].Cid, inQueue, queueIndex);
            if (inQueue)
            {
                await EnsureQueueIndexAsync(queueIndex + 1);
                return queueIndex + 1 < queue.Count ? await SwitchAsync(queue[queueIndex + 1].Bvid, null, true, queueIndex + 1) : null;
            }
            if (current.Season is { } s)
            {
                var i = s.Episodes.FindIndex(e => e.Bvid == current.Bvid);
                if (i >= 0 && i + 1 < s.Episodes.Count) { var e = s.Episodes[i + 1]; return await SwitchAsync(e.Bvid, e.Cid > 0 ? e.Cid : null, false, 0); }
            }
            return null;
        }
        finally { gate.Release(); }
    }

    private async Task<PlaybackDescriptor> SwitchAsync(string bvid, long? requestedCid, bool useQueue, int index, int part = 1)
    {
        // 当已知目标 cid(如合集切集 / 分P切换)时，详情请求与播放地址解析并行发起，去串行缩短等待时间。
        Task<PlaybackDescriptor>? speculativeResolve =
            requestedCid is > 0 && part <= 1 ? resolve(bvid, requestedCid.Value) : null;
        VideoDetail d;
        try
        {
            d = current?.Bvid == bvid ? current : await detail(bvid);
        }
        catch
        {
            if (speculativeResolve != null) _ = speculativeResolve.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
        if (part > 1) requestedCid = d.Pages.FirstOrDefault(x => x.Page == part)?.Cid ?? throw new ArgumentException("分 P 不存在");
        var target = requestedCid ?? (d.Pages.FirstOrDefault()?.Cid ?? d.Cid);
        if (d.Pages.Count > 0 && !d.Pages.Any(p => p.Cid == target)) target = d.Pages[0].Cid;
        PlaybackDescriptor descriptor;
        if (speculativeResolve != null && requestedCid == target)
        {
            descriptor = await speculativeResolve;
        }
        else
        {
            if (speculativeResolve != null) _ = speculativeResolve.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            descriptor = await resolve(bvid, target);
        }
        current = d; cid = target; inQueue = useQueue; queueIndex = index;
        var p = d.Pages.FindIndex(p => p.Cid == cid);
        var title = d.Title + (d.Pages.Count > 1 && p >= 0 ? $" · P{d.Pages[p].Page} {d.Pages[p].DisplayTitle}" : "");
        int duration = d.Pages.FirstOrDefault(page => page.Cid == cid)?.DurationSec ?? d.DurationSec;
        long resume = PlaybackProgressStore.Get(bvid,cid); if (resume < 3 || duration <= 0 || resume >= duration - 3) resume = 0;
        return descriptor with { title = title, autoAdvance = inQueue || d.Pages.Count > 1, navigationLabel = Label, bvid = bvid, cid = cid, resumeSeconds = resume, durationSeconds = duration, cover = d.Pic, author = d.Owner, cacheDirectory = SettingsStore.Instance.MacShortVideoCache && duration is > 0 and <= 180 ? AppPaths.VideoCacheDir : null };
    }

    private async Task FetchPageAsync()
    {
        if (favorites is null) return;
        var page = await favorites(loadedPages + 1); // Retry same page after a failed request.
        var signature = string.Join("|", page.Items.Where(v => !string.IsNullOrWhiteSpace(v.Bvid)).Select(v => v.Bvid));
        if (signature.Length > 0 && !queuePageSignatures.Add(signature)) throw new InvalidOperationException("收藏夹接口返回重复分页，已保留已加载条目，请稍后重试");
        foreach (var item in page.Items) if (!string.IsNullOrWhiteSpace(item.Bvid) && queueKeys.Add(item.Bvid)) queue.Add(item);
        loadedPages++; queueMore = page.HasMore;
    }
    private async Task EnsureQueueIndexAsync(int index)
    {
        for (int attempts = 0; index >= queue.Count && queueMore; attempts++)
        {
            if (attempts >= 20) throw new InvalidOperationException("连续收藏分页没有可播放条目，请在收藏夹检查失效视频后重试");
            await FetchPageAsync();
            if (index >= queue.Count && queueMore) await Task.Delay(150);
        }
    }
}

/// <summary>Loopback-only authenticated IPC, with one serialized navigation operation per playback session.</summary>
public sealed class PlaybackBridge : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly PlaybackSession session;
    private readonly Func<string, Task>? openDetails;
    private readonly Func<long, Task>? openSpace;
    private readonly Func<string, Task>? openDownload;
    private readonly Func<Task<DanmakuPayload>>? danmaku;
    private readonly Func<string, long, CancellationToken, Task<List<SubtitleTrackInfo>>>? subtitleTracks;
    private readonly Func<string, CancellationToken, Task<List<SubtitleCue>>>? subtitleCues;
    private readonly ApiClient? api;
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly CancellationTokenSource stop = new();
    public CancellationToken StoppingToken => stop.Token;
    public string Url { get; }
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    public PlaybackBridge(
        PlaybackSession session,
        Func<string, Task>? openDetails = null,
        Func<Task<DanmakuPayload>>? danmaku = null,
        Func<string, long, CancellationToken, Task<List<SubtitleTrackInfo>>>? subtitleTracks = null,
        Func<string, CancellationToken, Task<List<SubtitleCue>>>? subtitleCues = null,
        ApiClient? api = null,
        Func<long, Task>? openSpace = null,
        Func<string, Task>? openDownload = null)
    {
        this.session = session; this.openDetails = openDetails; this.openSpace = openSpace; this.openDownload = openDownload; this.danmaku = danmaku;
        this.subtitleTracks = subtitleTracks; this.subtitleCues = subtitleCues; this.api = api;
        for (int attempt = 0; ; attempt++)
        {
            var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start(); int port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
            Url = $"http://127.0.0.1:{port}/"; listener.Prefixes.Clear(); listener.Prefixes.Add(Url);
            try { listener.Start(); break; } catch (HttpListenerException) when (attempt < 5) { }
        }
        _ = ListenAsync();
    }
    private ProgressiveStreamServer? streams;
    public PlaybackDescriptor Attach(PlaybackDescriptor d) {
        if (d.audioUrl is not null) {
            streams ??= new ProgressiveStreamServer(subtitleTracks, subtitleCues);
            if (streams.AddWithDirect(d) is { } urls) {
                // Keep other Main 10 profiles and Dolby Vision on their existing path.
                if (d.qualityQn != 125 && (d.qualityQn == 126 ||
                    d.videoCodec?.StartsWith("hev1.2.", StringComparison.OrdinalIgnoreCase) == true ||
                    d.videoCodec?.StartsWith("hvc1.2.", StringComparison.OrdinalIgnoreCase) == true)) {
                    return d with { bridgeUrl = Url, bridgeToken = token, progressiveUrl = null, videoUrl = urls.VideoUrl, audioUrl = urls.AudioUrl };
                }
                return d with { bridgeUrl = Url, bridgeToken = token, progressiveUrl = urls.MasterUrl };
            }
        }
        return d with { bridgeUrl = Url, bridgeToken = token, progressiveUrl = null };
    }
    public Action<string>? OpenLink { get; set; }
    private readonly System.Threading.Channels.Channel<(string Video, int Part)> parts =
        System.Threading.Channels.Channel.CreateBounded<(string, int)>(new System.Threading.Channels.BoundedChannelOptions(1)
        { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });

    public bool RequestPart(string video, int part) =>
        !stop.IsCancellationRequested && session.Matches(video, part) && parts.Writer.TryWrite((video, part));

    private async Task ListenAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try { var context = await listener.GetContextAsync(); _ = HandleAsync(context); }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
        }
    }
    private async Task HandleAsync(HttpListenerContext context)
    {
        var r = context.Request; var response = context.Response;
        try
        {
            response.Headers.Add("Cache-Control", "no-store");
            if (!IPAddress.IsLoopback(r.RemoteEndPoint!.Address) || r.Headers["X-BiliDesk-Token"] != token || r.Headers["Origin"] is not null)
            { response.StatusCode = 403; return; }
            object? result;
            if (r.HttpMethod == "GET" && r.Url?.AbsolutePath is "/state" or "/state/expand") result = await session.StateAsync(r.Url.AbsolutePath == "/state/expand");
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/pending")
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                wait.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    var selection = await parts.Reader.ReadAsync(wait.Token);
                    result = new { bvid = selection.Video, part = selection.Part };
                }
                catch (OperationCanceledException) { result = null; }
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath is "/link" or "/collection")
            {
                if (r.ContentLength64 is <= 0 or > 16384) throw new ArgumentException("请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = new byte[(int)r.ContentLength64];
                await r.InputStream.ReadExactlyAsync(bytes, timeout.Token);
                using var jsonBody = JsonDocument.Parse(bytes);
                var body = jsonBody.RootElement;
                if (r.Url.AbsolutePath == "/link")
                {
                    OpenLink?.Invoke(body.GetProperty("url").GetString() ?? "");
                    result = new { ok = true };
                }
                else
                {
                    var state = await session.StateAsync();
                    var manager = SessionManager.Instance;
                    if (api == null || state.seasonId <= 0 || manager.CurrentMid <= 0 ||
                        body.GetProperty("bvid").GetString() != state.currentBvid) { response.StatusCode = 204; return; }
                    var mid = manager.CurrentMid;
                    bool? value;
                    if (body.TryGetProperty("subscribe", out var set))
                    {
                        if (body.GetProperty("mid").GetInt64() != mid) throw new InvalidOperationException("账号已切换");
                        value = set.GetBoolean();
                        var change = await api.SetCollectionSubscribedAsync(state.seasonId, value.Value);
                        if (!change.ok) throw new InvalidOperationException(change.err);
                    }
                    else value = await api.GetCollectionSubscribedAsync(state.currentBvid);
                    result = mid == manager.CurrentMid && value.HasValue ? new { subscribed = value.Value, mid } : null;
                }
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/danmaku") {
                if (danmaku is null) throw new InvalidOperationException("该播放会话未接入弹幕"); result = await danmaku();
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath is "/danmaku-like" or "/danmaku-report") {
                if (api is null || r.ContentLength64 is < 1 or > 4096) throw new ArgumentException("无效的弹幕请求");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = new byte[(int)r.ContentLength64];
                await r.InputStream.ReadExactlyAsync(bytes, timeout.Token);
                using var body = JsonDocument.Parse(bytes);
                var root = body.RootElement;
                static long Number(JsonElement obj, string key) =>
                    obj.TryGetProperty(key, out var value) && long.TryParse(value.ToString(), out var n) ? n : 0;
                long cid = Number(root, "cid"), dmid = Number(root, "dmid");
                if (cid != (await session.StateAsync()).currentCid) {
                    result = new { ok = false, message = "视频已切换" };
                } else {
                    var (ok, err) = r.Url.AbsolutePath == "/danmaku-like"
                        ? await api.ThumbUpDanmakuAsync(cid, dmid, checked((int)Number(root, "op")))
                        : await api.ReportDanmakuAsync(cid, dmid, checked((int)Number(root, "reason")),
                            root.TryGetProperty("content", out var content) ? content.GetString() ?? "" : "");
                    result = new { ok, message = err ?? "" };
                }
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/danmaku/send") {
                if (api is null) throw new InvalidOperationException("未接入弹幕发送接口");
                if (r.ContentLength64 < 0 || r.ContentLength64 > 4096) throw new ArgumentException("弹幕请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = new byte[(int)r.ContentLength64]; await r.InputStream.ReadExactlyAsync(bytes, timeout.Token);
                using var body = JsonDocument.Parse(bytes); var root = body.RootElement;
                var text = root.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                long progressMs = root.TryGetProperty("progressMs", out var pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetInt64() : 0;
                int mode = root.TryGetProperty("mode", out var mEl) && mEl.ValueKind == JsonValueKind.Number ? mEl.GetInt32() : 1;
                uint color = root.TryGetProperty("color", out var cEl) && cEl.ValueKind == JsonValueKind.Number ? cEl.GetUInt32() : 0xFFFFFFu;
                var state = await session.StateAsync();
                var (ok, err) = await api.SendVideoDanmakuAsync(state.currentBvid, state.currentCid, text, progressMs, mode, color);
                if (!ok) throw new InvalidOperationException(err ?? "发送弹幕失败");
                result = new { ok = true };
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/subtitles") {
                var state = await session.StateAsync();
                var tracks = subtitleTracks is not null
                    ? await subtitleTracks(state.currentBvid, state.currentCid, stop.Token)
                    : new List<SubtitleTrackInfo>();
                result = new SubtitleListPayload(state.currentBvid, state.currentCid, SessionManager.Instance.HasLogin,
                    tracks.Select(t => new SubtitleTrackSummary(t.lan, t.label, t.isAi)).ToList());
            }
            else if (r.HttpMethod == "GET" && (r.Url?.AbsolutePath is "/subtitle" or "/subtitle-cues")) {
                var lan = r.QueryString["lan"] ?? "";
                if (string.IsNullOrWhiteSpace(lan)) throw new ArgumentException("缺少字幕语言参数");
                var state = await session.StateAsync();
                var tracks = subtitleTracks is not null
                    ? await subtitleTracks(state.currentBvid, state.currentCid, stop.Token)
                    : new List<SubtitleTrackInfo>();
                var track = tracks.FirstOrDefault(t => string.Equals(t.lan, lan, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("未找到该字幕轨道");
                var cues = subtitleCues is not null
                    ? await subtitleCues(track.url, stop.Token)
                    : new List<SubtitleCue>();
                result = new SubtitleCuePayload(track.lan, track.label, cues);
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/online-viewers") {
                var state = await session.StateAsync();
                if (api is not null && !string.IsNullOrWhiteSpace(state.currentBvid) && state.currentCid > 0) {
                    var (ok, total) = await api.GetOnlineViewersAsync(state.currentBvid, state.currentCid, stop.Token);
                    result = new { ok, bvid = state.currentBvid, cid = state.currentCid, total = ok ? (total ?? "") : "" };
                } else {
                    result = new { ok = false, bvid = state.currentBvid, cid = state.currentCid, total = "" };
                }
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/sponsor-segments") {
                var state = await session.StateAsync();
                var s = SettingsStore.Instance;
                if (s.SponsorBlockEnabled && !string.IsNullOrWhiteSpace(state.currentBvid) && state.currentCid > 0) {
                    var raw = await SponsorBlockService.Instance.GetRawAsync(state.currentBvid, state.currentCid, stop.Token);
                    var selected = SponsorBlockService.Select(raw, state.currentCid, s.SponsorBlockCategories);
                    result = new {
                        enabled = true,
                        bvid = state.currentBvid,
                        cid = state.currentCid,
                        segments = selected.Select(seg => new {
                            uuid = seg.Uuid,
                            category = seg.Category,
                            label = seg.Label,
                            colorHex = seg.ColorHex,
                            start = seg.StartSec,
                            end = seg.EndSec
                        }).ToArray()
                    };
                } else {
                    result = new { enabled = false, bvid = state.currentBvid, cid = state.currentCid, segments = Array.Empty<object>() };
                }
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/fast-forward-rate")
            {
                result = SettingsStore.Instance.FastForwardRate;
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/volume") {
                if (r.ContentLength64 < 0 || r.ContentLength64 > 512) throw new ArgumentException("音量请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var bytes = new byte[(int)r.ContentLength64]; await r.InputStream.ReadExactlyAsync(bytes, timeout.Token);
                using var body = JsonDocument.Parse(bytes);
                int vol = Math.Clamp(body.RootElement.GetProperty("volume").GetInt32(), 0, 100);
                SettingsStore.Instance.PlayerVolume = vol;
                SettingsStore.Instance.SaveDebounced();
                result = new { ok = true, volume = vol };
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/player-theme") {
                if (r.ContentLength64 < 0 || r.ContentLength64 > 512) throw new ArgumentException("主题请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var bytes = new byte[(int)r.ContentLength64]; await r.InputStream.ReadExactlyAsync(bytes, timeout.Token);
                using var body = JsonDocument.Parse(bytes);
                var mode = body.RootElement.GetProperty("mode").GetString()?.Trim().ToLowerInvariant();
                if (mode is not ("light" or "dark")) throw new ArgumentException("播放器主题仅支持 light 或 dark");
                SettingsStore.Instance.PlayerChromeTheme = mode == "light" ? PlayerChromeThemeMode.Light : PlayerChromeThemeMode.Dark;
                SettingsStore.Instance.Save();
                SettingsStore.Instance.NotifyPlayerChromeChanged();
                result = new { ok = true, mode };
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/danmaku-settings") {
                var s = SettingsStore.Instance;
                result = new {
                    enabled = s.DanmakuEnabled,
                    areaPercent = Math.Clamp(s.DanmakuAreaPercent, 25, 100),
                    opacityPercent = Math.Clamp(s.DanmakuOpacityPercent, 20, 100),
                    fontScalePercent = Math.Clamp(s.DanmakuFontScalePercent, 50, 300),
                    speedLevel = Math.Clamp(s.DanmakuSpeedLevel, 0, 4),
                    colorful = s.DanmakuColorful,
                    textEffect = s.DanmakuTextEffect, pillBackground = s.DanmakuPillBackground,
                    smartFilter = s.DanmakuSmartFilter,
                    filterScroll = s.DanmakuFilterScroll,
                    filterFixed = s.DanmakuFilterFixed,
                    filterColorful = s.DanmakuFilterColorful
                };
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/danmaku-settings") {
                if (r.ContentLength64 < 0 || r.ContentLength64 > 2048) throw new ArgumentException("弹幕设置请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var bytes = new byte[(int)r.ContentLength64]; await r.InputStream.ReadExactlyAsync(bytes, timeout.Token);
                using var body = JsonDocument.Parse(bytes); var root = body.RootElement;
                var s = SettingsStore.Instance;
                if (root.TryGetProperty("enabled", out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False) s.DanmakuEnabled = el.GetBoolean();
                if (root.TryGetProperty("areaPercent", out var ap) && ap.TryGetInt32(out var apv)) s.DanmakuAreaPercent = Math.Clamp(apv, 25, 100);
                if (root.TryGetProperty("opacityPercent", out var op) && op.TryGetInt32(out var opv)) s.DanmakuOpacityPercent = Math.Clamp(opv, 20, 100);
                if (root.TryGetProperty("fontScalePercent", out var fs) && fs.TryGetInt32(out var fsv)) s.DanmakuFontScalePercent = Math.Clamp(fsv, 50, 300);
                if (root.TryGetProperty("speedLevel", out var sp) && sp.TryGetInt32(out var spv)) s.DanmakuSpeedLevel = Math.Clamp(spv, 0, 4);
                if (root.TryGetProperty("textEffect", out var effect) && effect.ValueKind == JsonValueKind.String &&
                    effect.GetString() is string keyEffect && keyEffect is "heavy_ink" or "outline" or "shadow" or "none")
                    s.DanmakuTextEffect = keyEffect;
                if (root.TryGetProperty("pillBackground", out var pill) && pill.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    s.DanmakuPillBackground = pill.GetBoolean();
                if (root.TryGetProperty("colorful", out var cl) && cl.ValueKind is JsonValueKind.True or JsonValueKind.False) s.DanmakuColorful = cl.GetBoolean();
                if (root.TryGetProperty("smartFilter", out var sf) && sf.ValueKind is JsonValueKind.True or JsonValueKind.False) s.DanmakuSmartFilter = sf.GetBoolean();
                if (root.TryGetProperty("filterScroll", out var sc) && sc.ValueKind is JsonValueKind.True or JsonValueKind.False) s.DanmakuFilterScroll = sc.GetBoolean();
                if (root.TryGetProperty("filterFixed", out var fx) && fx.ValueKind is JsonValueKind.True or JsonValueKind.False) s.DanmakuFilterFixed = fx.GetBoolean();
                if (root.TryGetProperty("filterColorful", out var fc) && fc.ValueKind is JsonValueKind.True or JsonValueKind.False) s.DanmakuFilterColorful = fc.GetBoolean();
                s.SaveDebounced();
                s.NotifyDanmakuChanged();
                result = new {
                    ok = true,
                    options = new DanmakuOptions(s.DanmakuAreaPercent, s.DanmakuOpacityPercent, s.DanmakuFontScalePercent, s.DanmakuSpeedLevel, s.DanmakuColorful, s.DanmakuTextEffect, s.DanmakuPillBackground)
                };
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/audio-mode") {
                if (r.ContentLength64 < 0 || r.ContentLength64 > 2048) throw new ArgumentException("音频模式请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = new byte[(int)r.ContentLength64]; await r.InputStream.ReadExactlyAsync(bytes, timeout.Token);
                using var body = JsonDocument.Parse(bytes); var root = body.RootElement;
                var switched = await session.SwitchAudioModeAsync(
                    root.GetProperty("bvid").GetString() ?? "",
                    root.GetProperty("cid").GetInt64(),
                    root.GetProperty("audioOnly").GetBoolean(),
                    root.GetProperty("position").GetInt64());
                result = switched.audioOnly ? switched with { bridgeUrl = Url, bridgeToken = token } : Attach(switched);
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/chapters") {
                if (api is null) result = Array.Empty<object>();
                else {
                    var state = await session.StateAsync();
                    var chapters = await api.GetChaptersAsync(state.currentBvid, state.currentCid, stop.Token);
                    result = chapters.Select(ch => new { content = ch.Content, fromMs = ch.FromMs, toMs = ch.ToMs, timeText = ch.TimeText, imageUrl = ch.ImageUrl }).ToArray();
                }
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/videoshot") {
                if (api is null) result = null;
                else {
                    var state = await session.StateAsync();
                    var v = await api.GetVideoAsync(state.currentBvid);
                    if (!v.ok || v.data is null) result = null;
                    else {
                        var shot = await api.GetVideoShotAsync(v.data.Aid, state.currentCid);
                        result = shot.ok && shot.info is { } info ? new {
                            imageUrls = info.ImageUrls, indexSeconds = info.IndexSeconds,
                            xLen = info.XLen, yLen = info.YLen, xSize = info.XSize, ySize = info.YSize
                        } : null;
                    }
                }
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/progress") {
                if (r.ContentLength64 < 0 || r.ContentLength64 > 2048) throw new ArgumentException("进度请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var bytes = new byte[(int)r.ContentLength64]; await r.InputStream.ReadExactlyAsync(bytes,timeout.Token); using var body = JsonDocument.Parse(bytes);
                await session.ReportProgressAsync(body.RootElement.GetProperty("bvid").GetString() ?? "",body.RootElement.GetProperty("cid").GetInt64(),body.RootElement.GetProperty("position").GetInt64()); result = new { ok = true };
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/quality") {
                if (r.ContentLength64 < 0 || r.ContentLength64 > 2048) throw new ArgumentException("画质请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(3));
                var bytes = new byte[(int)r.ContentLength64]; await r.InputStream.ReadExactlyAsync(bytes,timeout.Token); using var body = JsonDocument.Parse(bytes); var root = body.RootElement;
                result = Attach(await session.ChangeQualityAsync(root.GetProperty("bvid").GetString() ?? "",root.GetProperty("cid").GetInt64(),root.GetProperty("qn").GetInt32(),root.GetProperty("position").GetInt64()));
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/open-info") {
                if (openDetails is null) throw new InvalidOperationException("该播放会话没有详情窗口回调");
                var state = await session.StateAsync(); await openDetails(state.currentBvid); result = new { opened = true };
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/open-space") {
                if (openSpace is null) throw new InvalidOperationException("该播放会话没有 UP 主主页回调");
                long mid = 0;
                if (r.ContentLength64 > 0 && r.ContentLength64 <= 2048) {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    var bytes = new byte[(int)r.ContentLength64]; await r.InputStream.ReadExactlyAsync(bytes, timeout.Token);
                    using var body = JsonDocument.Parse(bytes);
                    if (body.RootElement.TryGetProperty("mid", out var mEl) && mEl.TryGetInt64(out var parsed)) mid = parsed;
                }
                if (mid <= 0 && api is not null) {
                    var state = await session.StateAsync();
                    var v = await api.GetVideoAsync(state.currentBvid);
                    if (v.ok && v.data is not null) mid = v.data.OwnerMid;
                }
                if (mid <= 0) throw new InvalidOperationException("缺少 UP 主编号");
                await openSpace(mid);
                result = new { opened = true, mid };
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/detail") {
                if (api is null) throw new InvalidOperationException("未接入详情接口");
                var state = await session.StateAsync();
                var v = await api.GetVideoAsync(state.currentBvid);
                if (!v.ok || v.data is null) throw new InvalidOperationException(v.err ?? "读取视频详情失败");
                var d = v.data;
                bool hasLogin = SessionManager.Instance.HasLogin;
                bool liked = false, inLater = false, followed = false, favorited = false;
                int userCoins = 0;
                var relatedTask = api.GetRelatedAsync(d.Bvid);
                var upCardTask = d.OwnerMid > 0
                    ? api.GetUpCardStatsAsync(d.OwnerMid)
                    : Task.FromResult((ok: false, err: (string?)null, follower: 0L, likes: 0L));
                if (hasLogin) {
                    var lt = api.HasLikedAsync(d.Aid);
                    var ct = api.GetCoinCountAsync(d.Aid);
                    var wt = api.IsInWatchLaterAsync(d.Aid);
                    var ft = api.GetRelationAsync(d.OwnerMid);
                    var favt = api.GetVideoFavFoldersAsync(d.Aid);
                    await Task.WhenAll(lt, ct, wt, ft, favt);
                    if (lt.Result.ok) liked = lt.Result.value;
                    if (ct.Result.ok) userCoins = ct.Result.coins;
                    if (wt.Result.ok) inLater = wt.Result.value;
                    if (ft.Result.ok) followed = ft.Result.value;
                    if (favt.Result.ok && favt.Result.folders is not null) favorited = favt.Result.folders.Any(f => f.HasVideo);
                }
                var rel = await relatedTask;
                var upCard = await upCardTask;
                var relatedList = (rel.ok ? rel.items : null) ?? new List<VideoItem>();
                result = new {
                    bvid = d.Bvid, aid = d.Aid, title = d.Title, desc = d.Desc, cover = d.Pic,
                    descSegments = d.DescSegments.Select(s => new { text = s.Text, type = s.Type, bizId = s.BizId }),
                    owner = d.Owner, ownerMid = d.OwnerMid, ownerFace = d.OwnerFace,
                    ownerFollower = upCard.ok ? upCard.follower : 0,
                    ownerLikes = upCard.ok ? upCard.likes : 0,
                    viewCount = d.ViewCount, likeCount = d.LikeCount, coinCount = d.CoinCount,
                    favoriteCount = d.FavoriteCount, danmakuCount = d.DanmakuCount, pubdate = d.Pubdate,
                    hasLogin, liked, isCoined = userCoins > 0, userCoins, inWatchLater = inLater, followed, favorited,
                    related = relatedList.Take(40).Select(x => new {
                        bvid = x.Bvid, title = x.Title, author = x.Author, cover = x.Cover,
                        duration = x.Duration, viewCountText = x.ViewCountText
                    }).ToArray()
                };
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/fav-folders") {
                if (api is null) throw new InvalidOperationException("未接入收藏夹接口");
                if (!SessionManager.Instance.HasLogin) throw new InvalidOperationException("请先登录账号");
                var state = await session.StateAsync();
                var v = await api.GetVideoAsync(state.currentBvid);
                if (!v.ok || v.data is null) throw new InvalidOperationException(v.err ?? "读取视频失败");
                var f = await api.GetVideoFavFoldersAsync(v.data.Aid);
                if (!f.ok) throw new InvalidOperationException(f.err ?? "读取收藏夹失败");
                result = (f.folders ?? new()).Select(x => new { id = x.Id, title = x.Title, count = x.MediaCount, hasVideo = x.HasVideo }).ToArray();
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/comments") {
                if (api is null) throw new InvalidOperationException("未接入评论接口");
                int mode = int.TryParse(r.QueryString["mode"], out var mv) && (mv == 2 || mv == 3) ? mv : 3;
                int pn = int.TryParse(r.QueryString["page"], out var pv) && pv >= 1 ? pv : 1;
                var state = await session.StateAsync();
                var v = await api.GetVideoAsync(state.currentBvid);
                if (!v.ok || v.data is null) throw new InvalidOperationException(v.err ?? "读取视频失败");
                bool? hasMore = null;
                var c = await api.GetCommentsAsync(v.data.Aid, 20, mode, pn, onHasMore: more => hasMore = more);
                if (!c.ok) throw new InvalidOperationException(c.err ?? "读取评论失败");
                static object MapComment(CommentItem x) => new {
                    rpid = x.Rpid, mid = x.Mid, parentRpid = x.ParentRpid, userName = x.UserName, userFace = x.UserFace, levelText = x.LevelText,
                    isUp = x.IsUp, isPinned = x.IsPinned, canDelete = x.CanDelete, rcTime = x.RcTime, location = x.Location,
                    content = x.Content, likeCount = x.LikeCount, isLiked = x.IsLiked, isDisliked = x.IsDisliked, replyCount = x.ReplyCount,
                    emotes = x.Emotes.ToDictionary(kv => kv.Key, kv => new { url = kv.Value.Url, size = kv.Value.Size }),
                    pictures = x.Pictures.ToArray(),
                    atNameToMid = x.AtNameToMid,
                    replies = x.Replies.Select(sub => new {
                        rpid = sub.Rpid, mid = sub.Mid, parentRpid = sub.ParentRpid, userName = sub.UserName, userFace = sub.UserFace, levelText = sub.LevelText,
                        isUp = sub.IsUp, isPinned = false, canDelete = sub.CanDelete, rcTime = sub.RcTime, location = sub.Location,
                        content = sub.Content, likeCount = sub.LikeCount, isLiked = sub.IsLiked, isDisliked = sub.IsDisliked, replyCount = 0,
                        emotes = sub.Emotes.ToDictionary(kv => kv.Key, kv => new { url = kv.Value.Url, size = kv.Value.Size }),
                        pictures = sub.Pictures.ToArray(),
                        atNameToMid = sub.AtNameToMid
                    }).ToArray()
                };
                result = new { aid = v.data.Aid, total = c.total, hasMore, hasLogin = SessionManager.Instance.HasLogin, items = c.items.Select(MapComment).ToArray() };
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/replies") {
                if (api is null) throw new InvalidOperationException("未接入楼中楼接口");
                if (!long.TryParse(r.QueryString["root"], out var rootId) || rootId <= 0) throw new ArgumentException("缺少评论 ID");
                int pn = int.TryParse(r.QueryString["page"], out var pv) && pv >= 1 ? pv : 1;
                var state = await session.StateAsync();
                var v = await api.GetVideoAsync(state.currentBvid);
                if (!v.ok || v.data is null) throw new InvalidOperationException(v.err ?? "读取视频失败");
                var rr = await api.GetReplyRepliesAsync(v.data.Aid, rootId, pn);
                if (!rr.ok) throw new InvalidOperationException(rr.err ?? "读取回复失败");
                result = new {
                    items = rr.items.Select(sub => new {
                        rpid = sub.Rpid, mid = sub.Mid, parentRpid = sub.ParentRpid, userName = sub.UserName, userFace = sub.UserFace, levelText = sub.LevelText,
                        isUp = sub.IsUp, isPinned = false, canDelete = sub.CanDelete, rcTime = sub.RcTime, location = sub.Location,
                        content = sub.Content, likeCount = sub.LikeCount, isLiked = sub.IsLiked, isDisliked = sub.IsDisliked, replyCount = 0,
                        emotes = sub.Emotes.ToDictionary(kv => kv.Key, kv => new { url = kv.Value.Url, size = kv.Value.Size }),
                        pictures = sub.Pictures.ToArray(),
                        atNameToMid = sub.AtNameToMid
                    }).ToArray()
                };
            }
            else if (r.HttpMethod == "GET" && r.Url?.AbsolutePath == "/emotes") {
                if (api is null) throw new InvalidOperationException("未接入表情接口");
                var em = await api.GetReplyEmotesAsync();
                result = new { ok = em.ok, error = em.err, packages = em.packages };
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/interact") {
                if (api is null) throw new InvalidOperationException("未接入互动接口");
                if (!SessionManager.Instance.HasLogin) throw new InvalidOperationException("请先在主程序扫码登录");
                if (r.ContentLength64 < 0 || r.ContentLength64 > 16384) throw new ArgumentException("请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var data = new MemoryStream(); var buffer = new byte[2048]; int count;
                while ((count = await r.InputStream.ReadAsync(buffer, timeout.Token)) > 0) { if (data.Length + count > 16384) throw new ArgumentException("请求长度错误"); await data.WriteAsync(buffer.AsMemory(0, count), timeout.Token); }
                using var body = JsonDocument.Parse(data.ToArray()); var root = body.RootElement;
                var action = root.GetProperty("action").GetString() ?? "";
                var state = await session.StateAsync();
                var v = await api.GetVideoAsync(state.currentBvid);
                if (!v.ok || v.data is null) throw new InvalidOperationException(v.err ?? "读取视频失败");
                var d = v.data;
                if (action == "like") {
                    bool val = root.GetProperty("value").GetBoolean();
                    var res = await api.LikeVideoAsync(d.Bvid, val);
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "点赞失败");
                    result = new { ok = true, liked = val };
                } else if (action == "triple") {
                    var likeTask = api.LikeVideoAsync(d.Bvid, true);
                    var coinTask = api.CoinVideoAsync(d.Aid, 2, d.Bvid);
                    var favFoldersTask = api.GetVideoFavFoldersAsync(d.Aid);
                    await Task.WhenAll(likeTask, coinTask, favFoldersTask);
                    bool favOk = false;
                    if (favFoldersTask.Result.ok && favFoldersTask.Result.folders is { Count: > 0 } folders)
                    {
                        var defaultFolder = folders.FirstOrDefault(f => f.HasVideo)
                            ?? folders.FirstOrDefault(f => f.Title.Contains("默认", StringComparison.Ordinal))
                            ?? folders[0];
                        if (defaultFolder.HasVideo) favOk = true;
                        else
                        {
                            var favRes = await api.DealFavoriteAsync(d.Aid, new[] { defaultFolder.Id }, Array.Empty<long>());
                            favOk = favRes.ok;
                        }
                    }
                    bool likeOk = likeTask.Result.ok;
                    bool coinOk = coinTask.Result.ok;
                    result = new { ok = true, liked = likeOk, coined = coinOk, favorited = favOk };
                } else if (action == "coin") {
                    int num = root.GetProperty("count").GetInt32();
                    bool alsoLike = root.TryGetProperty("alsoLike", out var al) && al.ValueKind == JsonValueKind.True;
                    var res = await api.CoinVideoAsync(d.Aid, Math.Clamp(num, 1, 2), d.Bvid, alsoLike);
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "投币失败");
                    result = new { ok = true, count = num, alsoLike };
                } else if (action == "watchlater") {
                    bool val = root.GetProperty("value").GetBoolean();
                    var res = val ? await api.AddWatchLaterAsync(d.Aid) : await api.RemoveWatchLaterAsync(d.Aid);
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "稍后再看操作失败");
                    result = new { ok = true, inWatchLater = val };
                } else if (action == "follow") {
                    bool val = root.GetProperty("value").GetBoolean();
                    var res = await api.FollowUpAsync(d.OwnerMid, val);
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "关注操作失败");
                    result = new { ok = true, followed = val };
                } else if (action == "favorite") {
                    long folderId = root.TryGetProperty("folderId", out var fid) ? fid.GetInt64() : 0;
                    bool val = root.GetProperty("value").GetBoolean();
                    if (folderId <= 0) {
                        var folders = await api.GetVideoFavFoldersAsync(d.Aid);
                        if (!folders.ok || folders.folders is null || folders.folders.Count == 0) throw new InvalidOperationException(folders.err ?? "未找到收藏夹");
                        folderId = folders.folders[0].Id;
                    }
                    var res = await api.DealFavoriteAsync(d.Aid, val ? new[] { folderId } : Array.Empty<long>(), val ? Array.Empty<long>() : new[] { folderId });
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "收藏操作失败");
                    var after = await api.GetVideoFavFoldersAsync(d.Aid);
                    bool anyFav = after.ok && after.folders is not null ? after.folders.Any(f => f.HasVideo) : val;
                    result = new { ok = true, favorited = anyFav };
                } else if (action == "favorite_batch") {
                    long[] ReadIds(string prop) => root.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array
                        ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetInt64()).ToArray()
                        : Array.Empty<long>();
                    var addIds = ReadIds("addIds");
                    var delIds = ReadIds("delIds");
                    if (addIds.Length > 0 || delIds.Length > 0) {
                        var res = await api.DealFavoriteAsync(d.Aid, addIds, delIds);
                        if (!res.ok) throw new InvalidOperationException(res.err ?? "收藏操作失败");
                    }
                    var after = await api.GetVideoFavFoldersAsync(d.Aid);
                    bool anyFav = after.ok && after.folders is not null && after.folders.Any(f => f.HasVideo);
                    result = new { ok = true, favorited = anyFav };
                } else if (action == "comment_like") {
                    long rpid = root.GetProperty("rpid").GetInt64();
                    bool val = root.GetProperty("value").GetBoolean();
                    var res = await api.CommentLikeAsync(d.Aid, rpid, val);
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "评论点赞失败");
                    result = new { ok = true, isLiked = val };
                } else if (action == "comment_dislike") {
                    long rpid = root.GetProperty("rpid").GetInt64();
                    bool val = root.GetProperty("value").GetBoolean();
                    var res = await api.CommentDislikeAsync(d.Aid, rpid, val);
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "评论点踩失败");
                    result = new { ok = true, isDisliked = val };
                } else if (action == "download") {
                    if (openDownload is null) throw new InvalidOperationException("未接入下载窗口回调");
                    await openDownload(d.Bvid);
                    result = new { ok = true, bvid = d.Bvid };
                } else if (action == "post_comment") {
                    string text = root.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.String
                        ? (cEl.GetString() ?? "").Trim() : "";
                    long rootRpid = root.TryGetProperty("root", out var rr) ? rr.GetInt64() : 0;
                    long parentRpid = root.TryGetProperty("parent", out var pr) ? pr.GetInt64() : 0;
                    List<ApiClient.UploadedCommentImage>? pics = null;
                    if (root.TryGetProperty("pictures", out var picArr) && picArr.ValueKind == JsonValueKind.Array)
                    {
                        pics = new List<ApiClient.UploadedCommentImage>();
                        foreach (var item in picArr.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            var src = item.TryGetProperty("img_src", out var sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() ?? "" : "";
                            if (string.IsNullOrWhiteSpace(src)) continue;
                            int w = item.TryGetProperty("img_width", out var wEl) && wEl.ValueKind == JsonValueKind.Number ? wEl.GetInt32() : 0;
                            int h = item.TryGetProperty("img_height", out var hEl) && hEl.ValueKind == JsonValueKind.Number ? hEl.GetInt32() : 0;
                            double sz = item.TryGetProperty("img_size", out var szEl) && szEl.ValueKind == JsonValueKind.Number ? szEl.GetDouble() : 0;
                            pics.Add(new ApiClient.UploadedCommentImage(src, w, h, sz));
                        }
                    }
                    if (string.IsNullOrEmpty(text) && (pics is null || pics.Count == 0))
                        throw new ArgumentException("评论内容不能为空");
                    var replyTo = root.TryGetProperty("replyToUser", out var user) && user.ValueKind == JsonValueKind.String
                        ? user.GetString() ?? "" : "";
                    var res = await api.PostCommentAsync(d.Aid, text, rootRpid, parentRpid, pics,
                        bvid: d.Bvid, sourceTitle: d.Title, replyToUser: replyTo);
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "发送评论失败");
                    result = new { ok = true };
                } else if (action == "comment_delete") {
                    long rpid = root.GetProperty("rpid").GetInt64();
                    var res = await api.DeleteCommentAsync(d.Aid, rpid);
                    if (!res.ok) throw new InvalidOperationException(res.err ?? "删除评论失败");
                    result = new { ok = true, rpid };
                } else throw new ArgumentException("未知互动操作");
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/upload-comment-image") {
                if (api is null) throw new InvalidOperationException("未接入上传接口");
                if (!SessionManager.Instance.HasLogin) throw new InvalidOperationException("请先在主程序扫码登录");
                const long maxBytes = 20 * 1024 * 1024;
                if (r.ContentLength64 > maxBytes) throw new ArgumentException("单张图片不能超过 20 MB");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var ms = new MemoryStream();
                var buffer = new byte[65536];
                int count;
                while ((count = await r.InputStream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    if (ms.Length + count > maxBytes) throw new ArgumentException("单张图片不能超过 20 MB");
                    await ms.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
                var rawName = r.Headers["X-File-Name"];
                var fileName = string.IsNullOrWhiteSpace(rawName) ? "image.jpg" : Uri.UnescapeDataString(rawName);
                var mime = string.IsNullOrWhiteSpace(r.ContentType) ? "image/jpeg" : r.ContentType;
                var up = await api.UploadCommentImageAsync(ms.ToArray(), fileName, mime);
                if (!up.ok || up.image is null) throw new InvalidOperationException(up.err ?? "上传图片失败");
                result = new
                {
                    ok = true,
                    img_src = up.image.Url,
                    img_width = up.image.Width,
                    img_height = up.image.Height,
                    img_size = up.image.SizeKb
                };
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/play-bvid") {
                if (r.ContentLength64 > 2048) throw new ArgumentException("请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var data = new MemoryStream(); var buffer = new byte[1024]; int count;
                while ((count = await r.InputStream.ReadAsync(buffer, timeout.Token)) > 0) { if (data.Length + count > 2048) throw new ArgumentException("请求长度错误"); await data.WriteAsync(buffer.AsMemory(0, count), timeout.Token); }
                using var body = JsonDocument.Parse(data.ToArray());
                result = Attach(await session.PlayBvidAsync(body.RootElement.GetProperty("bvid").GetString() ?? ""));
            }
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/next") result = (await session.NextAsync()) is { } next ? Attach(next) : null;
            else if (r.HttpMethod == "POST" && r.Url?.AbsolutePath == "/select")
            {
                if (r.ContentLength64 > 4096) throw new ArgumentException("请求长度错误");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var data = new MemoryStream(); var buffer = new byte[1024]; int count;
                while ((count = await r.InputStream.ReadAsync(buffer, timeout.Token)) > 0)
                { if (data.Length + count > 4096) throw new ArgumentException("请求长度错误"); await data.WriteAsync(buffer.AsMemory(0, count), timeout.Token); }
                using var body = JsonDocument.Parse(data.ToArray());
                result = Attach(await session.SelectAsync(body.RootElement.GetProperty("kind").GetString() ?? "", body.RootElement.GetProperty("index").GetInt32()));
            }
            else { response.StatusCode = 404; return; }
            if (result is null) { response.StatusCode = 204; return; }
            await WriteAsync(response, result);
        }
        catch (Exception ex)
        {
            try { response.StatusCode = 400; await WriteAsync(response, new { error = ex.Message }); } catch { }
        }
        finally { response.Close(); }
    }
    private static async Task WriteAsync(HttpListenerResponse response, object value)
    {
        response.ContentType = "application/json; charset=utf-8";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, json); response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }
    public void Dispose() { stop.Cancel(); listener.Close(); streams?.Dispose(); }
}
