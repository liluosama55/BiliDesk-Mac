using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>Real API-backed secondary pages; account mutations are explicit user actions.</summary>
public sealed class FeaturePages
{
    public static readonly string[] Sections = { "排行榜", "直播", "分区", "动态", "关注", "消息", "我的", "番剧" };
    private readonly ApiClient api;
    private readonly Func<VideoItem, Task> play;
    private readonly Action<string> report;
    private readonly Action<string>? details;
    private readonly Dictionary<long, string> latestDynamicByUp = new();
    private static readonly HttpClient CoverHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly SemaphoreSlim CoverSlots = new(6);

    public FeaturePages(ApiClient api, Func<VideoItem, Task> play, Action<string> report, Action<string>? details = null)
    {
        this.api = api; this.play = play; this.report = report; this.details = details;
    }

    private static TextBlock Text(string value, double size = 14, bool bold = false)
    {
        var tb = new TextBlock
        {
            Text = value,
            FontSize = size,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(bold ? "HeadingBrush" : "MutedBrush");
        return tb;
    }

    private static Border CardBorder(Control child, Thickness? padding = null)
    {
        var border = new Border
        {
            Child = child,
            Padding = padding ?? new Thickness(14),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12)
        };
        border[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        border[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        return border;
    }

    private static Button Button(string title, Func<Task> action, bool accent = false)
    {
        var button = new Button { Content = title, Margin = new Thickness(0, 0, 8, 6) };
        if (accent) button.Classes.Add("accent-btn");
        bool running = false;
        button.Click += async (_, _) =>
        {
            if (running) return;
            running = true;
            try { await action(); }
            catch (Exception ex) { await ErrorDialog(button, ex.Message); }
            finally { running = false; }
        };
        return button;
    }

    private static async Task ErrorDialog(Control owner, string message)
    {
        if (TopLevel.GetTopLevel(owner) is not Window window) return;
        var dialog = new Window { Title = "操作结果", Width = 450, Height = 200, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new StackPanel { Margin = new Thickness(20), Spacing = 16 }; body.Children.Add(Text(message));
        var close = new Button { Content = "关闭" }; close.Click += (_, _) => dialog.Close(); body.Children.Add(close);
        dialog.Content = MacTheme.WrapDialog(dialog, new ScrollViewer { Content = body });
        await dialog.ShowDialog(window);
    }

    private sealed class PageScope
    {
        public readonly StackPanel Body = new() { Spacing = 12, Margin = new Thickness(0, 0, 10, 20) };
        public readonly List<Bitmap> Bitmaps = new();
        public CancellationTokenSource Cancel = new();
        public bool Active = true;

        public PageScope()
        {
            Body.DetachedFromVisualTree += (_, _) =>
            {
                Active = false;
                Cancel.Cancel();
                DisposeBitmaps();
            };
        }

        public void ResetCovers()
        {
            Cancel.Cancel();
            Cancel.Dispose();
            Cancel = new CancellationTokenSource();
            DisposeBitmaps();
        }

        private void DisposeBitmaps()
        {
            foreach (var bmp in Bitmaps) bmp.Dispose();
            Bitmaps.Clear();
        }
    }

    private static async Task LoadCoverAsync(string? url, Image target, PageScope? scope, int decodeWidth = 420)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        var token = scope?.Cancel.Token ?? CancellationToken.None;
        bool entered = false;
        try
        {
            if (url.StartsWith("//")) url = "https:" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return;
            await CoverSlots.WaitAsync(token);
            entered = true;
            var bitmap = await Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.Referrer = new Uri("https://www.bilibili.com/");
                using var resp = await CoverHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                if (resp.Content.Headers.ContentLength > 8_000_000) return null;
                using var input = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var data = new MemoryStream();
                var buffer = new byte[16384];
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    if (data.Length + count > 8_000_000) return null;
                    await data.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                data.Position = 0;
                return Bitmap.DecodeToWidth(data, decodeWidth);
            }, token);
            if (bitmap is null) return;
            if (token.IsCancellationRequested || (scope is not null && !scope.Active))
            {
                bitmap.Dispose();
                return;
            }
            scope?.Bitmaps.Add(bitmap);
            target.Source = bitmap;
        }
        catch { /* Failed cover never blocks browsing. */ }
        finally { if (entered) CoverSlots.Release(); }
    }

    private Control LoginRequired() => Text("请先点击左下角扫码登录，再刷新这个页面。", 17);

    public Control Create(string section) => section switch
    {
        "排行榜" => VideoPages(async pn => { var r = await api.GetRankingAsync(); return (r.ok, r.err, r.items, false); }),
        "直播" => VideoPages(async pn => {
            var r = await api.GetLiveListAsync(pn);
            var list = r.items ?? new List<VideoItem>();
            if (pn == 1 && SessionManager.Instance.HasLogin)
            {
                var follow = await api.GetFollowingLiveAsync();
                if (follow.ok && follow.items is { Count: > 0 })
                {
                    var seen = new HashSet<long>();
                    var merged = new List<VideoItem>(follow.items.Count + list.Count);
                    foreach (var item in follow.items) { if (seen.Add(item.RoomId)) { item.Duration = "关注 · 直播中"; merged.Add(item); } }
                    foreach (var item in list) { if (seen.Add(item.RoomId)) merged.Add(item); }
                    return (true, null, merged, list.Count > 0);
                }
            }
            return (r.ok, r.err, list, list.Count > 0);
        }),
        "分区" => Regions(),
        "动态" => SessionManager.Instance.HasLogin ? Dynamics() : LoginRequired(),
        "关注" => SessionManager.Instance.HasLogin ? Followings() : LoginRequired(),
        "消息" => SessionManager.Instance.HasLogin ? Messages() : LoginRequired(),
        "我的" => SessionManager.Instance.HasLogin ? Mine() : LoginRequired(),
        "番剧" => Bangumi(),
        _ => Text("页面不存在")
    };

    private static long MyMid => long.TryParse(SessionManager.Instance.Current.DedeUserID, out var mid) ? mid : 0;

    private Control VideoRow(VideoItem item, PageScope? scope)
    {
        var image = new Image { Stretch = Stretch.UniformToFill, Width = 208, Height = 117 };
        RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
        var coverGrid = new Grid { Width = 208, Height = 117, ClipToBounds = true };
        coverGrid[!Grid.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
        coverGrid.Children.Add(image);

        string badgeText = item.IsLive ? "直播中" : item.Duration;
        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            var badge = new Border
            {
                Background = item.IsLive ? Brush.Parse("#E6FB7299") : Brush.Parse("#C412151E"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(7),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = new TextBlock { Text = badgeText, Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeight.Medium }
            };
            coverGrid.Children.Add(badge);
        }

        var coverBorder = new Border { Child = coverGrid, CornerRadius = new CornerRadius(9), ClipToBounds = true };
        var coverButton = new Button { Content = coverBorder, VerticalAlignment = VerticalAlignment.Center };
        coverButton.Classes.Add("video-card");
        coverButton.Click += async (_, _) => await play(item);
        _ = LoadCoverAsync(item.Cover, image, scope, 416);

        var text = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        var titleBlock = Text(item.Title, 15.5, true);
        titleBlock.MaxLines = 2;
        titleBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        text.Children.Add(titleBlock);

        var subParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(item.Author)) subParts.Add(item.Author);
        if (!string.IsNullOrWhiteSpace(item.Duration)) subParts.Add(item.Duration);
        if (!string.IsNullOrWhiteSpace(item.ViewCountText)) subParts.Add(item.IsLive ? $"{item.ViewCountText} 人气" : $"{item.ViewCountText} 播放");
        text.Children.Add(Text(string.Join("  ·  ", subParts), 12));

        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        actions.Children.Add(Button(item.IsLive ? "进入直播间" : "播放", () => play(item), accent: true));
        if (!item.IsLive && details is not null) actions.Children.Add(Button("详情 / 评论", () => { details(item.Bvid); return Task.CompletedTask; }));
        if (!item.IsLive) actions.Children.Add(Button("稍后再看", async () =>
        {
            long aid = item.Aid;
            if (aid <= 0) { var d = await api.GetVideoAsync(item.Bvid); if (!d.ok || d.data is null) throw new InvalidOperationException(d.err); aid = d.data.Aid; }
            var r = await api.AddWatchLaterAsync(aid); if (!r.ok) throw new InvalidOperationException(r.err); report("已添加稍后再看");
        }));
        if (item.OwnerMid > 0) actions.Children.Add(Button("UP 主空间", async () => { await ShowSpaceDialog(item.OwnerMid); }));
        text.Children.Add(actions);

        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        rowGrid.Children.Add(coverButton);
        Grid.SetColumn(text, 1);
        rowGrid.Children.Add(text);
        return CardBorder(rowGrid, new Thickness(12));
    }

    private Control VideoPages(Func<int, Task<(bool ok, string? err, List<VideoItem>? items, bool more)>> load)
    {
        var scope = new PageScope(); int page = 1; bool busy = false;
        var list = new StackPanel { Spacing = 12 }; var label = Text("正在加载…", 12.5);
        Button? prev = null, next = null;
        async Task Refresh()
        {
            if (busy || !scope.Active) return; busy = true; prev!.IsEnabled = next!.IsEnabled = false; label.Text = "正在加载…";
            try
            {
                var r = await load(page); if (!scope.Active) return;
                scope.ResetCovers();
                list.Children.Clear();
                if (!r.ok) throw new InvalidOperationException(r.err ?? "读取失败");
                foreach (var item in r.items ?? new()) list.Children.Add(VideoRow(item, scope));
                label.Text = $"第 {page} 页 · {r.items?.Count ?? 0} 条";
                prev.IsEnabled = page > 1; next.IsEnabled = r.more;
            }
            catch (Exception ex) { if (scope.Active) { label.Text = ex.Message; prev!.IsEnabled = page > 1; } }
            finally { busy = false; }
        }
        prev = Button("上一页", async () => { if (!busy && page > 1) { page--; await Refresh(); } });
        next = Button("下一页", async () => { if (!busy) { page++; await Refresh(); } });
        var nav = new WrapPanel(); nav.Children.Add(prev); nav.Children.Add(next); nav.Children.Add(Button("刷新", Refresh));
        scope.Body.Children.Add(nav); scope.Body.Children.Add(label); scope.Body.Children.Add(list); _ = Refresh(); return scope.Body;
    }

    private Control Regions()
    {
        var root = new StackPanel { Spacing = 14 }; var menu = new WrapPanel(); var display = new ContentControl();
        var regions = new (string name, int tid)[] { ("动画", 1005), ("游戏", 1008), ("鬼畜", 1007), ("音乐", 1003), ("舞蹈", 1004), ("影视", 1001), ("娱乐", 1002), ("知识", 1010), ("科技数码", 1012), ("资讯", 1009), ("美食", 1020), ("小剧场", 1021), ("汽车", 1013), ("时尚美妆", 1014), ("体育运动", 1018), ("动物", 1024), ("vlog", 1029), ("绘画", 1006), ("人工智能", 1011), ("家装房产", 1015), ("户外潮流", 1016), ("健身", 1017), ("手工", 1019), ("旅游出行", 1022), ("三农", 1023), ("亲子", 1025), ("健康", 1026), ("情感", 1027), ("生活兴趣", 1030), ("生活经验", 1031) };
        foreach (var (name, tid) in regions) menu.Children.Add(Button(name, () => { display.Content = VideoPages(async pn => { var r = await api.GetRegionFeedAsync(tid, pn); return (r.ok, r.err, r.items, r.items?.Count > 0); }); return Task.CompletedTask; }));
        root.Children.Add(Text("分区使用上游当前 v2 tid 配置", 12)); root.Children.Add(menu); root.Children.Add(display); return root;
    }

    private Control Dynamics()
    {
        var scope = new PageScope(); var list = new StackPanel { Spacing = 12 }; var info = Text("正在加载动态…", 12.5);
        string? offset = null; var offsets = new Stack<string?>(); bool busy = false;
        Button? older = null, back = null;
        async Task Refresh()
        {
            if (busy) return; busy = true;
            try
            {
                var r = await api.GetDynamicFeedAsync(offset); if (!scope.Active) return; if (!r.ok) throw new InvalidOperationException(r.err);
                scope.ResetCovers();
                list.Children.Clear();
                var unread = new HashSet<long>();
                if (offset is null) { foreach (var group in (r.items ?? new()).Where(v => v.OwnerMid > 0).GroupBy(v => v.OwnerMid)) { var newest = group.First(); latestDynamicByUp[group.Key] = newest.Bvid; if (DynamicSeenStore.Observe(MyMid, group.Key, newest.Bvid)) unread.Add(group.Key); } DynamicSeenStore.Flush(); }
                int unreadCount = unread.Count;
                foreach (var v in r.items ?? new()) { if (unread.Remove(v.OwnerMid)) { var mark = Button("● " + v.Author + " 有新投稿 · 查看空间并标记已阅", () => ShowSpaceDialog(v.OwnerMid)); mark.Click += (_, _) => mark.Content = "已查看 · " + v.Author; list.Children.Add(mark); } list.Children.Add(VideoRow(v, scope)); }
                info.Text = $"{r.items?.Count ?? 0} 条动态" + (unreadCount > 0 ? $" · {unreadCount} 位 UP 有新投稿（本地标记）" : "");
                older!.Tag = r.nextOffset; older.IsEnabled = r.hasMore && !string.IsNullOrEmpty(r.nextOffset); back!.IsEnabled = offsets.Count > 0;
            }
            catch (Exception ex) { if (scope.Active) info.Text = ex.Message; }
            finally { busy = false; }
        }
        older = Button("更早动态", async () => { if (busy) return; offsets.Push(offset); offset = older!.Tag as string; await Refresh(); });
        back = Button("返回较新", async () => { if (busy || offsets.Count == 0) return; offset = offsets.Pop(); await Refresh(); });
        var bar = new WrapPanel(); bar.Children.Add(Button("刷新最新", async () => { if (busy) return; offset = null; offsets.Clear(); await Refresh(); })); bar.Children.Add(back); bar.Children.Add(older);
        scope.Body.Children.Add(bar); scope.Body.Children.Add(info); scope.Body.Children.Add(list); _ = Refresh(); return scope.Body;
    }

    private Control Followings()
    {
        var scope = new PageScope(); var list = new StackPanel { Spacing = 12 }; var info = Text("正在加载关注…", 12.5); int page = 1; bool busy = false;
        async Task Refresh()
        {
            if (busy) return; busy = true;
            try
            {
                var r = await api.GetFollowingsAsync(MyMid, page); if (!scope.Active) return; if (!r.ok) throw new InvalidOperationException(r.err);
                list.Children.Clear();
                foreach (var user in r.list ?? new())
                {
                    var body = new StackPanel { Spacing = 6 }; body.Children.Add(Text(user.Name, 16, true)); body.Children.Add(Text(user.Sign, 12));
                    body.Children.Add(Button("打开空间与投稿", () => ShowSpaceDialog(user.Mid)));
                    list.Children.Add(CardBorder(body));
                }
                info.Text = $"第 {page} 页 · {r.list?.Count ?? 0} 位 UP 主";
            }
            catch (Exception ex) { if (scope.Active) info.Text = ex.Message; }
            finally { busy = false; }
        }
        var bar = new WrapPanel(); bar.Children.Add(Button("上一页", async () => { if (busy || page <= 1) return; page--; await Refresh(); })); bar.Children.Add(Button("下一页", async () => { if (busy) return; page++; await Refresh(); })); bar.Children.Add(Button("刷新", Refresh));
        scope.Body.Children.Add(bar); scope.Body.Children.Add(info); scope.Body.Children.Add(list); _ = Refresh(); return scope.Body;
    }

    public async Task ShowSpaceDialog(long mid)
    {
        var window = (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (window is null) return;
        if (latestDynamicByUp.TryGetValue(mid, out var newest)) DynamicSeenStore.MarkSeen(MyMid, mid, newest);
        var dialog = new Window { Title = "UP 主空间", Width = 800, Height = 680, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var root = new StackPanel { Spacing = 14, Margin = new Thickness(20) }; var details = Text("正在加载资料…", 14, true); root.Children.Add(details);
        var actions = new WrapPanel();
        actions.Children.Add(Button("关注 UP 主", async () => { var r = await api.FollowUpAsync(mid, true); if (!r.ok) throw new InvalidOperationException(r.err); report("关注成功"); }, accent: true));
        actions.Children.Add(Button("查看个人页面", () => { OpenUrl($"https://space.bilibili.com/{mid}"); return Task.CompletedTask; })); root.Children.Add(actions);
        root.Children.Add(VideoPages(async pn => { var r = await api.GetSpaceVideosAsync(mid, pn); return (r.ok, r.err, r.items, r.items?.Count >= 30); }));
        dialog.Content = MacTheme.WrapDialog(dialog, new ScrollViewer { Content = root }); var shown = dialog.ShowDialog(window);
        try { var r = await api.GetSpaceInfoAsync(mid); if (r.ok && r.data is { } u) details.Text = $"{u.Name} · Lv{u.Level}\n{u.Sign}\n粉丝 {u.Follower} · 关注 {u.Following} · 投稿 {u.VideoCount}"; else details.Text = r.err; } catch (Exception ex) { details.Text = ex.Message; }
        await shown;
    }

    private Control Mine()
    {
        var scope = new PageScope(); var details = Text("正在加载账户资料…", 15, true); scope.Body.Children.Add(CardBorder(details));
        var actions = new WrapPanel();
        actions.Children.Add(Button("我的投稿", () => ShowSpaceDialog(MyMid), accent: true));
        actions.Children.Add(Button("在浏览器打开账户主页", () => { OpenUrl($"https://space.bilibili.com/{MyMid}"); return Task.CompletedTask; }));
        scope.Body.Children.Add(actions);
        async Task Load()
        {
            try
            {
                var r = await api.GetUserStateAsync(); var stats = await api.GetUserNavStatAsync(); if (!scope.Active) return;
                if (!r.ok || r.data is null) throw new InvalidOperationException(r.err);
                var u = r.data; details.Text = $"{u.Name} · UID {u.Mid} · Lv{u.Level}\n经验 {u.ExperienceCurrent}/{u.ExperienceNext}\n硬币 {u.Coins.ToString("0.##", CultureInfo.InvariantCulture)}\n关注 {stats.following} · 粉丝 {stats.follower} · 动态 {stats.dynamicCount}";
            }
            catch (Exception ex) { if (scope.Active) details.Text = ex.Message; }
        }
        _ = Load(); return scope.Body;
    }

    private Control Messages()
    {
        var scope = new PageScope(); var list = new StackPanel { Spacing = 8 }; var content = new ContentControl(); var info = Text("正在加载会话…", 12.5);
        async Task Load()
        {
            try
            {
                var r = await api.GetMsgSessionsAsync(); if (!scope.Active) return; if (!r.ok) throw new InvalidOperationException(r.err); list.Children.Clear();
                foreach (var s in r.sessions ?? new()) list.Children.Add(Button($"{s.DisplayName} · 未读 {s.UnreadCount}\n{s.Preview}", () => { content.Content = Conversation(s); return Task.CompletedTask; })); info.Text = $"{r.sessions?.Count ?? 0} 个会话";
            }
            catch (Exception ex) { if (scope.Active) info.Text = ex.Message; }
        }
        scope.Body.Children.Add(Button("刷新会话", Load)); scope.Body.Children.Add(info); scope.Body.Children.Add(list); scope.Body.Children.Add(content); _ = Load(); return scope.Body;
    }

    private Control Conversation(MsgSession session)
    {
        var scope = new PageScope(); var list = new StackPanel { Spacing = 8 }; var info = Text(session.DisplayName, 18, true); long oldest = 0; bool busy = false;
        var entry = new TextBox { Watermark = "输入私信，点击发送后才提交", AcceptsReturn = true, MinHeight = 70, MaxLength = 2000 };
        async Task Load()
        {
            if (busy) return; busy = true;
            try
            {
                var r = await api.GetMsgHistoryAsync(session.TalkerId, 30, oldest); if (!scope.Active) return; if (!r.ok) throw new InvalidOperationException(r.err);
                var batch = r.items ?? new();
                foreach (var m in batch.OrderByDescending(m => m.Seqno))
                {
                    var row = new StackPanel { Spacing = 4 }; row.Children.Add(Text($"{(m.IsMine ? "我" : session.DisplayName)} · {m.TimeText}", 11));
                    row.Children.Add(Text(m.IsImage ? "[图片消息]" : m.Text, 13.5, true));
                    if (m.IsImage) row.Children.Add(Button("打开图片", () => { OpenUrl(m.ImageUrl); return Task.CompletedTask; }));
                    list.Children.Insert(0, CardBorder(row, new Thickness(12)));
                }
                if (batch.Count > 0) oldest = batch.Min(m => m.Seqno); info.Text = session.DisplayName + (r.hasMore ? " · 可加载更早消息" : " · 已到最早");
            }
            catch (Exception ex) { if (scope.Active) info.Text = ex.Message; }
            finally { busy = false; }
        }
        var actions = new WrapPanel(); actions.Children.Add(Button("更早消息", Load)); actions.Children.Add(Button("标记已读", async () => { await api.MarkMsgReadAsync(session.TalkerId, session.MaxSeqno); report("已提交标记已读"); }));
        actions.Children.Add(Button("发送私信", async () => { var text = entry.Text?.Trim(); if (string.IsNullOrEmpty(text)) return; var r = await api.SendMsgAsync(session.TalkerId, text); if (!r.ok) throw new InvalidOperationException(r.err); entry.Text = ""; oldest = 0; list.Children.Clear(); await Load(); }, accent: true));
        scope.Body.Children.Add(info); scope.Body.Children.Add(actions); scope.Body.Children.Add(entry); scope.Body.Children.Add(list); _ = Load(); return scope.Body;
    }

    private Control BangumiRow(BangumiItem item, StackPanel list, PageScope? scope)
    {
        var image = new Image { Stretch = Stretch.UniformToFill, Width = 96, Height = 128 };
        var coverGrid = new Grid { Width = 96, Height = 128, ClipToBounds = true };
        coverGrid[!Grid.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
        coverGrid.Children.Add(image);
        _ = LoadCoverAsync(item.Cover, image, scope, 240);

        var row = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        row.Children.Add(Text(item.Title, 16, true));
        row.Children.Add(Text($"{item.SeasonTypeText} · {item.CardSubText} · {item.Badge}", 12));
        row.Children.Add(Button("详情与选集", async () => { var d = await api.GetBangumiDetailAsync(item.SeasonId); if (!d.ok || d.data is null) throw new InvalidOperationException(d.err); ShowBangumiDetails(list, d.data); }, accent: true));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(new Border { Child = coverGrid, CornerRadius = new CornerRadius(8), ClipToBounds = true });
        Grid.SetColumn(row, 1);
        grid.Children.Add(row);
        return CardBorder(grid, new Thickness(12));
    }

    private Control Bangumi()
    {
        var scope = new PageScope(); var list = new StackPanel { Spacing = 12 }; var info = Text("正在加载番剧…", 12.5); int page = 1; bool mine = false; bool busy = false;
        async Task Load()
        {
            if (busy) return; busy = true;
            try
            {
                List<BangumiItem>? items; string? error; bool ok;
                if (mine) { var r = await api.GetMyBangumiAsync(MyMid, page); (ok, error, items) = (r.ok, r.err, r.items); }
                else { var r = await api.GetBangumiRecommendAsync(page); (ok, error, items) = (r.ok, r.err, r.items); }
                if (!scope.Active) return; if (!ok) throw new InvalidOperationException(error);
                scope.ResetCovers();
                list.Children.Clear();
                foreach (var item in items ?? new()) list.Children.Add(BangumiRow(item, list, scope));
                info.Text = (mine ? "我的追番" : "番剧推荐") + $" · 第 {page} 页";
            }
            catch (Exception ex) { if (scope.Active) info.Text = ex.Message; }
            finally { busy = false; }
        }
        var bar = new WrapPanel(); bar.Children.Add(Button("番剧推荐", async () => { if (busy) return; mine = false; page = 1; await Load(); })); bar.Children.Add(Button("我的追番", async () => { if (busy) return; mine = true; page = 1; await Load(); }));
        bar.Children.Add(Button("上一页", async () => { if (busy || page <= 1) return; page--; await Load(); })); bar.Children.Add(Button("下一页", async () => { if (busy) return; page++; await Load(); }));
        scope.Body.Children.Add(bar); scope.Body.Children.Add(info); scope.Body.Children.Add(list); _ = Load(); return scope.Body;
    }

    public Control CreateBangumiResults(List<BangumiItem> items)
    {
        var scope = new PageScope();
        var list = new StackPanel { Spacing = 12 };
        foreach (var item in items) list.Children.Add(BangumiRow(item, list, scope));
        if (items.Count == 0) list.Children.Add(Text("没有匹配的番剧"));
        scope.Body.Children.Add(list);
        return scope.Body;
    }

    private void ShowBangumiDetails(StackPanel list, BangumiDetail detail)
    {
        list.Children.Clear(); list.Children.Add(Text(detail.Title, 21, true)); list.Children.Add(Text($"{detail.ScoreText} · {detail.Area} · {detail.Renewal}\n{detail.Evaluate}"));
        foreach (var episode in detail.Episodes)
        {
            var e = episode;
            list.Children.Add(Button(e.DisplayTitle + " · " + e.Duration + (e.IsAired ? "" : " · 未播出"), async () => { if (!e.IsAired || string.IsNullOrWhiteSpace(e.Bvid)) throw new InvalidOperationException("该集尚未播出或没有可用稿件"); await play(new VideoItem { Bvid = e.Bvid, Title = e.DisplayTitle, Cover = e.Cover }); }));
        }
    }

    private static void OpenUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException("链接格式错误");
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
