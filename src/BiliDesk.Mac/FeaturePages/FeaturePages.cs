using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>Real API-backed secondary pages rebuilt with CardWall, CoverLoader, LoadingRing, and inline views.</summary>
public sealed partial class FeaturePages
{
    public static readonly string[] Sections = { "订阅合集", "排行榜", "直播", "分区", "动态", "关注", "消息", "我的", "番剧" };
    private readonly ApiClient api;
    private readonly Func<VideoItem, Task> play;
    private readonly Action<string> report;
    private readonly Action<string>? details;
    private readonly Action<string, Control>? openEmbedded;
    private readonly Func<string, long?, string?, Task>? navigateSection;
    private readonly Action<string>? downloadVideo;
    private readonly Func<string, string, Task>? saveCover;
    private readonly Func<Task>? openAccount;
    private readonly Dictionary<long, string> latestDynamicByUp = new();

    public FeaturePages(
        ApiClient api,
        Func<VideoItem, Task> play,
        Action<string> report,
        Action<string>? details = null,
        Action<string, Control>? openEmbedded = null,
        Func<string, long?, string?, Task>? navigateSection = null,
        Action<string>? downloadVideo = null,
        Func<string, string, Task>? saveCover = null,
        Func<Task>? openAccount = null)
    {
        this.api = api;
        this.play = play;
        this.report = report;
        this.details = details;
        this.openEmbedded = openEmbedded;
        this.navigateSection = navigateSection;
        this.downloadVideo = downloadVideo;
        this.saveCover = saveCover;
        this.openAccount = openAccount;
    }

    private static Window? MainOwner =>
        (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    private VideoCardActions MakeCardActions((string Label, Func<VideoItem, Task> Handler)? extra = null) => new(
        Play: play,
        OpenDetails: details,
        OpenUpSpace: OpenUpFromItemAsync,
        AddWatchLater: AddToWatchLaterAsync,
        DownloadVideo: downloadVideo,
        SaveCover: saveCover,
        ExtraMenu: extra);

    private async Task OpenUpFromItemAsync(VideoItem item)
    {
        long mid = item.OwnerMid;
        if (mid <= 0 && !string.IsNullOrWhiteSpace(item.Bvid))
        {
            var r = await api.GetVideoAsync(item.Bvid);
            if (r.ok && r.data is not null) mid = r.data.OwnerMid;
        }
        if (mid > 0) await ShowSpaceDialog(mid);
    }

    private async Task AddToWatchLaterAsync(VideoItem item)
    {
        if (!SessionManager.Instance.HasLogin) { report("请先扫码登录"); return; }
        long aid = item.Aid;
        if (aid <= 0 && !string.IsNullOrWhiteSpace(item.Bvid))
        {
            var d = await api.GetVideoAsync(item.Bvid);
            if (!d.ok || d.data is null) { report(d.err ?? "读取稿件失败"); return; }
            aid = d.data.Aid;
        }
        var r = await api.AddWatchLaterAsync(aid);
        report(r.ok ? "已加入稍后再看" : (r.err ?? "加入稍后再看失败"));
    }

    private static string FormatCount(long count) => count switch
    {
        >= 100_000_000 => (count / 100_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "亿",
        >= 10_000 => (count / 10_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "万",
        _ => count.ToString(CultureInfo.InvariantCulture)
    };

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
        var dialog = new Window { Title = "操作提示", Width = 440, Height = 190, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new StackPanel { Margin = new Thickness(20), Spacing = 16 }; body.Children.Add(Text(message));
        var close = new Button { Content = "关闭" }; close.Click += (_, _) => dialog.Close(); body.Children.Add(close);
        dialog.Content = MacTheme.WrapDialog(dialog, new ScrollViewer { Content = body });
        await dialog.ShowDialog(window);
    }

    private sealed class PageScope
    {
        public readonly StackPanel Body = new() { Spacing = 12, Margin = new Thickness(0, 0, 10, 20) };
        public readonly List<Avalonia.Media.Imaging.Bitmap> Bitmaps = new();
        public CancellationTokenSource Cancel = new();
        public bool Active = true;

        public PageScope()
        {
            Body.DetachedFromVisualTree += (_, _) =>
            {
                Active = false;
                Cancel.Cancel();
            };
        }

        public void ResetCovers()
        {
            Cancel.Cancel();
            Cancel.Dispose();
            Cancel = new CancellationTokenSource();
        }
    }

    private static Task LoadCoverAsync(string? url, Image target, PageScope? scope, int decodeWidth = 420)
        => CoverLoader.LoadAsync(url, target, decodeWidth, scope?.Cancel.Token ?? CancellationToken.None);

    private Control LoginRequired()
    {
        var loginBtn = new Button { Content = "立即登录", Padding = new Thickness(24, 8), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        loginBtn.Classes.Add("accent-btn");
        loginBtn.Click += async (_, _) => { if (openAccount is not null) await openAccount(); };
        return CardBorder(new StackPanel
        {
            Spacing = 10,
            Children =
            {
                Text("需要登录账号", 18, true),
                Text("请先扫码登录或使用官方网页登录哔哩哔哩账号。", 13.5),
                loginBtn
            }
        }, new Thickness(22));
    }

    public Control Create(string section) => section switch
    {
        "排行榜" => VideoWallPage(async pn => { var r = await api.GetRankingAsync(); return (r.ok, r.err, r.items, false); }, enableFilter: true),
        "直播" => VideoWallPage(async pn =>
        {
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
        }, enableFilter: true),
        "分区" => Regions(),
        "动态" => SessionManager.Instance.HasLogin ? Dynamics() : LoginRequired(),
        "关注" => SessionManager.Instance.HasLogin ? Followings() : LoginRequired(),
        "消息" => SessionManager.Instance.HasLogin ? Messages() : LoginRequired(),
        "订阅合集" => MyMid > 0 ? Subscriptions() : LoginRequired(),
        "我的" => Mine(),
        "番剧" => Bangumi(),
        _ => Text("页面不存在")
    };

    private static long MyMid => long.TryParse(SessionManager.Instance.Current.DedeUserID, out var mid) ? mid : 0;

    /// <summary>Unified responsive CardWall page with infinite scroll, LoadingRing, and FilterService.</summary>
    private Control VideoWallPage(Func<int, Task<(bool ok, string? err, List<VideoItem>? items, bool more)>> load, bool enableFilter = false)
    {
        var scope = new PageScope();
        var wall = new CardWallPanel { MinCardWidth = 228, ColumnGap = 16, RowGap = 18 };
        var spinner = new SkeletonHost();
        var statusLine = Text("", 12.5);
        statusLine.HorizontalAlignment = HorizontalAlignment.Center;
        var loadMoreBtn = new Button { Content = "加载更多", HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };
        var loadedItems = new List<VideoItem>();
        var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int page = 0;
        bool busy = false;
        bool hasMore = true;
        var cardActions = MakeCardActions();

        void ApplyFilterToWall()
        {
            if (!enableFilter) return;
            foreach (var child in wall.Children.OfType<VideoCardControl>())
                child.IsVisible = FilterService.Instance.Allows(child.Item);
            wall.InvalidateMeasure();
        }

        if (enableFilter)
        {
            FilterService.Instance.Changed += ApplyFilterToWall;
            scope.Body.DetachedFromVisualTree += (_, _) => FilterService.Instance.Changed -= ApplyFilterToWall;
        }

        async Task LoadNextAsync(bool reset)
        {
            if (busy || !scope.Active) return;
            if (!reset && !hasMore) return;
            busy = true;
            loadMoreBtn.IsVisible = false;
            if (reset)
            {
                scope.ResetCovers();
                page = 0;
                hasMore = true;
                loadedItems.Clear();
                dedup.Clear();
                wall.Children.Clear();
                spinner.IsActive = true;
                statusLine.Text = "";
            }
            else
            {
                statusLine.Text = "正在加载更多…";
            }

            try
            {
                int nextPage = page + 1;
                var r = await load(nextPage);
                if (!scope.Active) return;
                if (!r.ok) throw new InvalidOperationException(r.err ?? "加载失败");
                page = nextPage;
                int added = 0;
                foreach (var item in r.items ?? new())
                {
                    var key = !string.IsNullOrEmpty(item.Bvid) ? item.Bvid : $"live:{item.RoomId}:{item.Title}";
                    if (!dedup.Add(key)) continue;
                    loadedItems.Add(item);
                    var card = new VideoCardControl(item, cardActions, scope.Cancel.Token);
                    if (enableFilter) card.IsVisible = FilterService.Instance.Allows(item);
                    wall.Children.Add(card);
                    added++;
                }
                hasMore = r.more && added > 0;
                loadMoreBtn.IsVisible = hasMore;
                statusLine.Text = loadedItems.Count == 0
                    ? "暂无内容"
                    : (hasMore ? $"已加载 {loadedItems.Count} 条 · 向下滚动自动加载" : $"共 {loadedItems.Count} 条 · 已经到底啦");
            }
            catch (Exception ex)
            {
                if (scope.Active) statusLine.Text = "加载失败：" + ex.Message;
            }
            finally
            {
                spinner.IsActive = false;
                busy = false;
            }
        }

        loadMoreBtn.Click += async (_, _) => await LoadNextAsync(false);

        var scroller = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var inner = new StackPanel { Spacing = 14, Margin = new Thickness(0, 0, 8, 60) };
        inner.Children.Add(wall);
        inner.Children.Add(spinner);
        inner.Children.Add(loadMoreBtn);
        inner.Children.Add(statusLine);
        scroller.Content = inner;
        scroller.ScrollChanged += (_, _) =>
        {
            if (busy || !hasMore || scroller.Extent.Height <= 0) return;
            if (scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y < 420)
                _ = LoadNextAsync(false);
        };
        scroller.DetachedFromVisualTree += (_, _) => { scope.Active = false; scope.Cancel.Cancel(); };

        _ = LoadNextAsync(true);
        return scroller;
    }

    /// <summary>Dedicated single-partition feed matching upstream RegionPage (opened from BrandLogo partition flyout).</summary>
    public Control BuildSingleRegionView(PartitionItem item) => VideoWallPage(async pn =>
    {
        var r = await api.GetRegionFeedAsync(item.Tid, pn);
        return (r.ok, r.err, r.items, (r.items?.Count ?? 0) > 0);
    }, enableFilter: true);

    // ---- REGION PAGE (30 official colored SVG icons from PartitionCatalog + CardWall) ----
    private Control Regions()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12 };
        var menuWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        var display = new ContentControl();
        var buttons = new List<(int Tid, Button Btn)>();

        void SelectPartition(PartitionItem item)
        {
            foreach (var (tid, btn) in buttons)
            {
                bool active = tid == item.Tid;
                btn.Classes.Set("accent-btn", active);
                if (!active) btn.Classes.Add("glass-chip");
                else btn.Classes.Remove("glass-chip");
            }
            display.Content = VideoWallPage(async pn =>
            {
                var r = await api.GetRegionFeedAsync(item.Tid, pn);
                return (r.ok, r.err, r.items, (r.items?.Count ?? 0) > 0);
            }, enableFilter: true);
        }

        PartitionItem? first = null;
        foreach (var item in PartitionCatalog.All)
        {
            first ??= item;
            var p = item;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new Image { Source = p.Icon, Width = 18, Height = 18, Stretch = Stretch.Uniform });
            row.Children.Add(new TextBlock { Text = p.Name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            var btn = new Button { Content = row, Padding = new Thickness(10, 6) };
            btn.Classes.Add("glass-chip");
            btn.Click += (_, _) => SelectPartition(p);
            buttons.Add((p.Tid, btn));
            menuWrap.Children.Add(btn);
        }

        var headerCard = CardBorder(menuWrap, new Thickness(12));
        root.Children.Add(headerCard);
        Grid.SetRow(display, 1);
        root.Children.Add(display);

        if (first is not null) SelectPartition(first);
        return root;
    }

    private Control Dynamics() => BuildRichDynamicsPage();

    // ---- FOLLOWINGS PAGE (2-col avatar cards + unfollow + inline space) ----
    private Control Followings()
    {
        var scope = new PageScope();
        var wall = new CardWallPanel { MinCardWidth = 300, ColumnGap = 14, RowGap = 12 };
        var spinner = new SkeletonHost();
        var info = Text("", 12.5);
        info.HorizontalAlignment = HorizontalAlignment.Center;
        int page = 0;
        bool busy = false;
        bool hasMore = true;

        async Task LoadMore(bool reset)
        {
            if (busy || !scope.Active || (!reset && !hasMore)) return;
            busy = true;
            if (reset) { page = 0; hasMore = true; wall.Children.Clear(); spinner.IsActive = true; }
            try
            {
                int nextPage = page + 1;
                var r = await api.GetFollowingsAsync(MyMid, nextPage);
                if (!scope.Active) return;
                if (!r.ok) throw new InvalidOperationException(r.err);
                page = nextPage;
                var list = r.list ?? new();
                foreach (var user in list)
                {
                    var u = user;
                    var avImg = new Image { Width = 48, Height = 48, Stretch = Stretch.UniformToFill };
                    var avBorder = new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(24), ClipToBounds = true, Child = avImg };
                    avBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                    _ = LoadCoverAsync(u.Face, avImg, scope, 96);

                    var textCol = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
                    textCol.Children.Add(Text(u.Name, 14.5, true));
                    var sign = Text(string.IsNullOrWhiteSpace(u.Sign) ? "这个人很懒，什么都没写" : u.Sign, 12);
                    sign.MaxLines = 1; sign.TextTrimming = TextTrimming.CharacterEllipsis;
                    textCol.Children.Add(sign);

                    var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                    var openBtn = new Button { Content = "空间", Padding = new Thickness(10, 5) };
                    openBtn.Classes.Add("accent-btn");
                    openBtn.Click += async (_, _) => await ShowSpaceDialog(u.Mid);
                    var unfollowBtn = new Button { Content = "取关", Padding = new Thickness(10, 5) };
                    Border? cardRef = null;
                    unfollowBtn.Click += async (_, _) =>
                    {
                        unfollowBtn.IsEnabled = false;
                        var res = await api.FollowUpAsync(u.Mid, false);
                        if (res.ok)
                        {
                            if (cardRef is not null) wall.Children.Remove(cardRef);
                            report($"已取消关注 {u.Name}");
                        }
                        else { unfollowBtn.IsEnabled = true; report(res.err ?? "取消关注失败"); }
                    };
                    btns.Children.Add(openBtn);
                    btns.Children.Add(unfollowBtn);

                    var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
                    grid.Children.Add(avBorder);
                    Grid.SetColumn(textCol, 1); grid.Children.Add(textCol);
                    Grid.SetColumn(btns, 2); grid.Children.Add(btns);
                    cardRef = CardBorder(grid, new Thickness(12));
                    wall.Children.Add(cardRef);
                }
                hasMore = list.Count >= 30;
                info.Text = hasMore ? $"已加载 {wall.Children.Count} 位关注 UP · 向下滑动加载更多" : $"共 {wall.Children.Count} 位关注 UP";
            }
            catch (Exception ex) { if (scope.Active) info.Text = ex.Message; }
            finally { spinner.IsActive = false; busy = false; }
        }

        var scroller = new ScrollViewer { HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var inner = new StackPanel { Spacing = 14, Margin = new Thickness(0, 0, 8, 50) };
        inner.Children.Add(wall);
        inner.Children.Add(spinner);
        inner.Children.Add(info);
        scroller.Content = inner;
        scroller.ScrollChanged += (_, _) =>
        {
            if (busy || !hasMore || scroller.Extent.Height <= 0) return;
            if (scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y < 360)
                _ = LoadMore(false);
        };
        scroller.DetachedFromVisualTree += (_, _) => { scope.Active = false; scope.Cancel.Cancel(); };
        _ = LoadMore(true);
        return scroller;
    }

    // ---- INLINE UP SPACE VIEW ----
    public Task ShowSpaceDialog(long mid)
    {
        if (latestDynamicByUp.TryGetValue(mid, out var newest)) DynamicSeenStore.MarkSeen(MyMid, mid, newest);
        var view = BuildUserSpaceView(mid);
        if (openEmbedded is not null)
        {
            openEmbedded("UP 主空间", view);
            return Task.CompletedTask;
        }
        // Fallback modal only when called without MainWindow embedded host
        var window = MainOwner;
        if (window is null) return Task.CompletedTask;
        var dialog = new Window { Title = "UP 主空间", Width = 920, Height = 700, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        dialog.Content = MacTheme.WrapDialog(dialog, view, "UP 主空间");
        return dialog.ShowDialog(window);
    }

    public Control BuildUserSpaceView(long mid)
    {
        var scope = new PageScope();
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 14 };
        root.DetachedFromVisualTree += (_, _) => { scope.Active = false; scope.Cancel.Cancel(); };

        var avImg = new Image { Width = 72, Height = 72, Stretch = Stretch.UniformToFill };
        var avBorder = new Border
        {
            Width = 72, Height = 72, CornerRadius = new CornerRadius(36), ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = avImg
        };
        avBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");

        string? avatarUrl = null;
        string upDisplayName = $"UP {mid}";
        var nameBlock = Text("正在加载资料…", 20, true);
        var lvBadge = new Border
        {
            Background = Brush.Parse("#FF6699"), CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1.5), VerticalAlignment = VerticalAlignment.Center, IsVisible = false,
            Child = new TextBlock { Text = "LV0", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeight.Bold }
        };
        var signBlock = Text("", 12.5);
        var statsBlock = Text("", 13);

        var followBtn = new Button { Content = "+ 关注", Padding = new Thickness(16, 7), IsVisible = SessionManager.Instance.HasLogin && mid != MyMid };
        followBtn.Classes.Add("accent-btn");
        bool isFollowed = false;
        void UpdateFollowBtn()
        {
            followBtn.Content = isFollowed ? "已关注" : "+ 关注";
            followBtn.Classes.Set("accent-btn", !isFollowed);
        }
        followBtn.Click += async (_, _) =>
        {
            followBtn.IsEnabled = false;
            try
            {
                bool next = !isFollowed;
                var r = await api.FollowUpAsync(mid, next);
                if (!r.ok) { report(r.err ?? "操作失败"); return; }
                isFollowed = next;
                UpdateFollowBtn();
                report(isFollowed ? $"已关注 {upDisplayName}" : $"已取消关注 {upDisplayName}");
            }
            finally { followBtn.IsEnabled = true; }
        };

        var webBtn = new Button { Content = "网页主页", Padding = new Thickness(12, 7) };
        webBtn.Click += (_, _) => OpenUrl($"https://space.bilibili.com/{mid}");

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        nameRow.Children.Add(nameBlock);
        nameRow.Children.Add(lvBadge);

        var infoStack = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(nameRow);
        infoStack.Children.Add(signBlock);
        infoStack.Children.Add(statsBlock);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var dm = new Button { Content = "私信", IsVisible = followBtn.IsVisible };
        dm.Click += async (_, _) =>
        {
            if (navigateSection == null || MyMid <= 0 || MyMid == mid) return;
            pendingChat = new MsgSession { TalkerId = mid, Name = upDisplayName, Face = avatarUrl ?? "" };
            await navigateSection("消息", null, null);
        };
        rightBtns.Children.Add(dm);
        rightBtns.Children.Add(followBtn);
        rightBtns.Children.Add(webBtn);

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 16 };
        headerGrid.Children.Add(avBorder);
        Grid.SetColumn(infoStack, 1); headerGrid.Children.Add(infoStack);
        Grid.SetColumn(rightBtns, 2); headerGrid.Children.Add(rightBtns);

        root.Children.Add(CardBorder(headerGrid, new Thickness(18, 14)));

        var videosWall = VideoWallPage(async pn =>
        {
            var r = await api.GetSpaceVideosAsync(mid, pn);
            return (r.ok, r.err, r.items, (r.items?.Count ?? 0) >= 20);
        });

        // Space tabs: 视频投稿 / 专栏
        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var vidTabBtn = new Button { Content = "投稿视频", Padding = new Thickness(14, 6), FontSize = 13 };
        var artTabBtn = new Button { Content = "专栏", Padding = new Thickness(14, 6), FontSize = 13 };
        vidTabBtn.Classes.Add("accent-btn");
        artTabBtn.Classes.Add("glass-chip");
        tabRow.Children.Add(vidTabBtn);
        tabRow.Children.Add(artTabBtn);

        var articlesList = new StackPanel { Spacing = 10, Margin = new Thickness(0, 4, 0, 20) };
        var articlesStatus = Text("", 13);
        var loadMoreArtBtn = new Button { Content = "加载更多专栏", HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false };
        var articlesWrap = new StackPanel { Spacing = 10, Children = { articlesStatus, articlesList, loadMoreArtBtn } };
        var articlesScroll = new ScrollViewer { Content = articlesWrap, IsVisible = false };

        int artPage = 0;
        bool artLoading = false;
        async Task LoadSpaceArticlesPageAsync(bool reset)
        {
            if (artLoading) return;
            artLoading = true;
            if (reset) { artPage = 0; articlesList.Children.Clear(); loadMoreArtBtn.IsVisible = false; }
            articlesStatus.Text = "正在加载专栏…";
            articlesStatus.IsVisible = true;
            try
            {
                int nextPn = artPage + 1;
                var r = await api.GetSpaceArticlesAsync(mid, nextPn, 20);
                if (!scope.Active) return;
                if (!r.ok || r.items is null)
                {
                    articlesStatus.Text = r.err ?? "加载专栏失败";
                    return;
                }
                artPage = nextPn;
                if (reset && r.items.Count == 0)
                {
                    articlesStatus.Text = "该 UP 主暂未发布专栏";
                    return;
                }
                articlesStatus.IsVisible = false;
                foreach (var art in r.items)
                {
                    var artId = art.ArticleId;
                    var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 14 };
                    var textCol = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                    var t = Text(art.Title, 14.5, true);
                    t.TextWrapping = TextWrapping.Wrap;
                    textCol.Children.Add(t);
                    if (!string.IsNullOrWhiteSpace(art.Summary))
                    {
                        var sum = Text(art.Summary, 12.5);
                        sum.MaxLines = 2; sum.TextTrimming = TextTrimming.CharacterEllipsis;
                        textCol.Children.Add(sum);
                    }
                    var meta = string.Join(" · ", new[] { art.ViewsText, art.PubText }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    if (!string.IsNullOrWhiteSpace(meta)) textCol.Children.Add(Text(meta, 11.5));
                    rowGrid.Children.Add(textCol);

                    if (!string.IsNullOrWhiteSpace(art.Cover))
                    {
                        var covImg = new Image { Width = 144, Height = 90, Stretch = Stretch.UniformToFill };
                        var covBox = new Border { Width = 144, Height = 90, CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = covImg };
                        covBox[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                        _ = LoadCoverAsync(art.Cover, covImg, scope, 320);
                        Grid.SetColumn(covBox, 1);
                        rowGrid.Children.Add(covBox);
                    }
                    var cardBtn = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(14, 12),
                        Content = rowGrid
                    };
                    cardBtn.Click += (_, _) => ArticleWindow.Show(
                        MainOwner, api, artId,
                        onOpenSpace: m => _ = ShowSpaceDialog(m),
                        onOpenVideo: bvid => play(new VideoItem { Bvid = bvid }),
                        onOpenUrl: OpenUrl,
                        onToast: report);
                    articlesList.Children.Add(cardBtn);
                }
                loadMoreArtBtn.IsVisible = r.items.Count >= 20 && articlesList.Children.Count < r.total;
            }
            finally { artLoading = false; }
        }
        loadMoreArtBtn.Click += async (_, _) => await LoadSpaceArticlesPageAsync(reset: false);

        vidTabBtn.Click += (_, _) =>
        {
            vidTabBtn.Classes.Set("accent-btn", true); vidTabBtn.Classes.Set("glass-chip", false);
            artTabBtn.Classes.Set("accent-btn", false); artTabBtn.Classes.Set("glass-chip", true);
            videosWall.IsVisible = true;
            articlesScroll.IsVisible = false;
        };
        artTabBtn.Click += async (_, _) =>
        {
            artTabBtn.Classes.Set("accent-btn", true); artTabBtn.Classes.Set("glass-chip", false);
            vidTabBtn.Classes.Set("accent-btn", false); vidTabBtn.Classes.Set("glass-chip", true);
            videosWall.IsVisible = false;
            articlesScroll.IsVisible = true;
            if (artPage == 0) await LoadSpaceArticlesPageAsync(reset: true);
        };

        var bodyGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 10 };
        bodyGrid.Children.Add(tabRow);
        var contentHost = new Grid();
        contentHost.Children.Add(videosWall);
        contentHost.Children.Add(articlesScroll);
        Grid.SetRow(contentHost, 1);
        bodyGrid.Children.Add(contentHost);

        Grid.SetRow(bodyGrid, 1);
        root.Children.Add(bodyGrid);

        _ = Task.Run(async () =>
        {
            var infoTask = api.GetSpaceInfoAsync(mid);
            var relTask = SessionManager.Instance.HasLogin && mid != MyMid
                ? api.GetRelationAsync(mid)
                : Task.FromResult((ok: false, err: (string?)null, value: false));
            await Task.WhenAll(infoTask, relTask);
            var r = infoTask.Result;
            var rel = relTask.Result;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!scope.Active) return;
                if (rel.ok) { isFollowed = rel.value; UpdateFollowBtn(); }
                if (r.ok && r.data is { } u)
                {
                    upDisplayName = u.Name;
                    avatarUrl = u.Face;
                    nameBlock.Text = u.Name;
                    if (u.Level > 0) { ((TextBlock)lvBadge.Child!).Text = "LV" + u.Level; lvBadge.IsVisible = true; }
                    signBlock.Text = string.IsNullOrWhiteSpace(u.Sign) ? "暂无个人签名" : u.Sign;
                    statsBlock.Text = $"{FormatCount(u.Follower)} 粉丝  ·  {FormatCount(u.Following)} 关注  ·  {FormatCount(u.VideoCount)} 投稿";
                    _ = LoadCoverAsync(u.Face, avImg, scope, 160);
                    if (!string.IsNullOrWhiteSpace(avatarUrl))
                    {
                        var viewItem = new MenuItem { Header = "查看头像大图" };
                        viewItem.Click += (_, _) => ImagePreviewWindow.Show(MainOwner, avatarUrl, u.Name + " 的头像");
                        var saveItem = new MenuItem { Header = "保存头像到本地" };
                        saveItem.Click += async (_, _) => { if (saveCover is not null) await saveCover(avatarUrl, u.Name + "_avatar"); };
                        avBorder.ContextMenu = new ContextMenu { ItemsSource = new[] { viewItem, saveItem } };
                        avBorder.PointerPressed += (_, e) => { if (e.GetCurrentPoint(avBorder).Properties.IsLeftButtonPressed) ImagePreviewWindow.Show(MainOwner, avatarUrl, u.Name + " 的头像"); };
                    }
                }
                else
                {
                    nameBlock.Text = r.err ?? "读取空间资料失败";
                }
            });
        });

        return root;
    }

    // ---- REBUILT MINE PAGE (Avatar, LV badge, XP progress bar, 3-col stats, quick tiles, fav folder cover wall) ----
    private Control Mine()
    {
        if (!SessionManager.Instance.HasLogin)
        {
            var iconPath = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M12 11A4 4 0 1 0 12 3A4 4 0 0 0 12 11ZM4 20C4 16.2 7.6 14 12 14C16.4 14 20 16.2 20 20"),
                StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
                Width = 34, Height = 34, Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            iconPath[!Avalonia.Controls.Shapes.Shape.StrokeProperty] = new DynamicResourceExtension("AccentBrush");
            var avatarCircle = new Border
            {
                Width = 72, Height = 72, CornerRadius = new CornerRadius(36),
                HorizontalAlignment = HorizontalAlignment.Center, Child = iconPath
            };
            avatarCircle[!Border.BackgroundProperty] = new DynamicResourceExtension("SelectedBackground");
            var hint = Text("登录后查看你的收藏、历史与硬币经验", 14);
            hint.HorizontalAlignment = HorizontalAlignment.Center;
            var loginBtn = new Button { Content = "切换账号 / 添加账号", Padding = new Thickness(28, 9), HorizontalAlignment = HorizontalAlignment.Center };
            loginBtn.Classes.Add("accent-btn");
            loginBtn.Click += async (_, _) => { if (openAccount is not null) await openAccount(); };
            var empty = new StackPanel
            {
                Spacing = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 60, 0, 0)
            };
            empty.Children.Add(avatarCircle);
            empty.Children.Add(hint);
            empty.Children.Add(loginBtn);
            return empty;
        }

        var scope = new PageScope();
        var root = new StackPanel { Spacing = 18, Margin = new Thickness(0, 0, 8, 50) };

        var avImg = new Image { Width = 68, Height = 68, Stretch = Stretch.UniformToFill };
        var avBorder = new Border { Width = 68, Height = 68, CornerRadius = new CornerRadius(34), ClipToBounds = true, Child = avImg };
        avBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");

        var nameLbl = Text("正在加载账户资料…", 20, true);
        var lvBadge = new Border
        {
            Background = Brush.Parse("#FF6699"), CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1.5), VerticalAlignment = VerticalAlignment.Center, IsVisible = false,
            Child = new TextBlock { Text = "LV0", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeight.Bold }
        };
        var subInfo = Text("", 12.5);
        var xpBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 6, Width = 180, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(3) };
        var xpText = Text("", 11.5);

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        nameRow.Children.Add(nameLbl); nameRow.Children.Add(lvBadge);

        var xpRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        xpRow.Children.Add(xpBar); xpRow.Children.Add(xpText);

        var leftInfo = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        leftInfo.Children.Add(nameRow);
        leftInfo.Children.Add(subInfo);
        leftInfo.Children.Add(xpRow);

        var statDyn = Text("-", 18, true);
        var statFol = Text("-", 18, true);
        var statFan = Text("-", 18, true);
        static StackPanel StatBox(TextBlock num, string caption)
        {
            num.HorizontalAlignment = HorizontalAlignment.Center;
            var cap = Text(caption, 12); cap.HorizontalAlignment = HorizontalAlignment.Center;
            var s = new StackPanel { Spacing = 2, MinWidth = 72, VerticalAlignment = VerticalAlignment.Center };
            s.Children.Add(num); s.Children.Add(cap);
            return s;
        }
        var statsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18, VerticalAlignment = VerticalAlignment.Center };
        var dynBox = StatBox(statDyn, "动态");
        dynBox.Cursor = new Cursor(StandardCursorType.Hand);
        dynBox.PointerPressed += async (_, _) => { if (navigateSection is not null) await navigateSection("动态", null, null); };
        var folBox = StatBox(statFol, "关注");
        folBox.Cursor = new Cursor(StandardCursorType.Hand);
        folBox.PointerPressed += async (_, _) => { if (navigateSection is not null) await navigateSection("关注", null, null); };
        statsPanel.Children.Add(dynBox);
        statsPanel.Children.Add(folBox);
        statsPanel.Children.Add(StatBox(statFan, "粉丝"));

        var actionCol = new WrapPanel { Orientation = Orientation.Horizontal, MaxWidth = 260, VerticalAlignment = VerticalAlignment.Center };
        var myVideosBtn = new Button { Content = "我的投稿" };
        myVideosBtn.Classes.Add("accent-btn");
        myVideosBtn.Click += async (_, _) => await ShowSpaceDialog(MyMid);
        var accountBtn = new Button { Content = "切换账号 / 添加账号" };
        accountBtn.Click += async (_, _) => { if (MainOwner is MainWindow main) await main.ShowAccountsAsync(); else if (openAccount != null) await openAccount(); };
        var webBtn = new Button { Content = "网页空间" };
        webBtn.Click += (_, _) => OpenUrl($"https://space.bilibili.com/{MyMid}");
        actionCol.Children.Add(myVideosBtn);
        actionCol.Children.Add(accountBtn);
        var manage = new Button { Content = "账号管理" };
        manage.Click += async (_, _) => { if (openAccount != null) await openAccount(); };
        actionCol.Children.Add(manage);
        actionCol.Children.Add(webBtn);
        foreach (var child in actionCol.Children) child.Margin = new Thickness(3);

        var profileGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 18 };
        profileGrid.Children.Add(avBorder);
        Grid.SetColumn(leftInfo, 1); profileGrid.Children.Add(leftInfo);
        Grid.SetColumn(statsPanel, 2); profileGrid.Children.Add(statsPanel);
        Grid.SetColumn(actionCol, 3); profileGrid.Children.Add(actionCol);
        root.Children.Add(CardBorder(profileGrid, new Thickness(20, 18)));

        // 4 Quick-entry tiles
        var tilesGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 12 };
        void AddTile(int col, string title, string sub, string targetSection)
        {
            var inner = new StackPanel { Spacing = 4 };
            inner.Children.Add(Text(title, 15, true));
            inner.Children.Add(Text(sub, 12));
            var b = new Button
            {
                Content = inner,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(16, 14),
                CornerRadius = new CornerRadius(12)
            };
            b.Click += async (_, _) => { if (navigateSection is not null) await navigateSection(targetSection, null, null); };
            Grid.SetColumn(b, col);
            tilesGrid.Children.Add(b);
        }
        AddTile(0, "观看历史", "视频与直播观看记录", "历史");
        AddTile(1, "我的收藏", "全部收藏夹与一键连播", "收藏");
        AddTile(2, "稍后再看", "待看列表与批量管理", "稍后再看");
        AddTile(3, "下载与离线", "离线任务与 MP4 导出", "下载");
        root.Children.Add(tilesGrid);

        var subs = new Button { Content = "我的订阅合集" };
        subs.Click += async (_, _) => { if (navigateSection != null) await navigateSection("订阅合集", null, null); };
        root.Children.Add(subs);
        // Favorite folder cover wall
        var favHeader = Text("我的收藏夹", 17, true);
        var favWall = new CardWallPanel { MinCardWidth = 195, ColumnGap = 14, RowGap = 14 };
        var spinner = new LoadingRing(26) { HorizontalAlignment = HorizontalAlignment.Center };
        root.Children.Add(favHeader);
        root.Children.Add(spinner);
        root.Children.Add(favWall);

        async Task LoadAll()
        {
            spinner.IsActive = true;
            try
            {
                var uTask = api.GetUserStateAsync();
                var stTask = api.GetUserNavStatAsync();
                var favTask = api.GetFavFoldersAsync();
                await Task.WhenAll(uTask, stTask, favTask);
                if (!scope.Active) return;

                if (uTask.Result.ok && uTask.Result.data is { } u)
                {
                    nameLbl.Text = u.Name;
                    ((TextBlock)lvBadge.Child!).Text = "LV" + u.Level;
                    lvBadge.IsVisible = true;
                    subInfo.Text = $"UID {u.Mid}  ·  硬币 {u.Coins.ToString("0.##", CultureInfo.InvariantCulture)}";
                    double ratio = u.ExperienceNext > 0 ? Math.Clamp(u.ExperienceCurrent * 100.0 / u.ExperienceNext, 0, 100) : 100;
                    xpBar.Value = ratio;
                    xpText.Text = u.ExperienceNext > 0 ? $"{u.ExperienceCurrent} / {u.ExperienceNext}" : "满级";
                    _ = LoadCoverAsync(u.Face, avImg, scope, 140);
                }
                var st = stTask.Result;
                statDyn.Text = FormatCount(st.dynamicCount);
                statFol.Text = FormatCount(st.following);
                statFan.Text = FormatCount(st.follower);

                favWall.Children.Clear();
                if (favTask.Result.ok && favTask.Result.folders is { Count: > 0 } folders)
                {
                    foreach (var folder in folders)
                    {
                        var f = folder;
                        var cov = new Image { Height = 108, Stretch = Stretch.UniformToFill };
                        var covGrid = new Grid { Height = 108, ClipToBounds = true };
                        covGrid[!Grid.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                        covGrid.Children.Add(cov);
                        if (!string.IsNullOrWhiteSpace(f.Cover)) _ = LoadCoverAsync(f.Cover, cov, scope, 320);

                        var countBadge = new Border
                        {
                            Background = Brush.Parse("#B812151E"), CornerRadius = new CornerRadius(5),
                            Padding = new Thickness(6, 2), Margin = new Thickness(7),
                            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                            Child = new TextBlock { Text = $"{f.MediaCount} 个视频", Foreground = Brushes.White, FontSize = 11 }
                        };
                        covGrid.Children.Add(countBadge);

                        var cardBody = new StackPanel();
                        cardBody.Children.Add(new Border { CornerRadius = new CornerRadius(9), ClipToBounds = true, Child = covGrid });
                        var fTitle = Text(f.Title, 13.5, true);
                        fTitle.MaxLines = 1; fTitle.TextTrimming = TextTrimming.CharacterEllipsis;
                        fTitle.Margin = new Thickness(2, 7, 2, 0);
                        cardBody.Children.Add(fTitle);
                        cardBody.Children.Add(Text(f.PrivacyText + "收藏夹", 11.5));

                        var cardBtn = new Button
                        {
                            Content = cardBody,
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            HorizontalContentAlignment = HorizontalAlignment.Stretch,
                            Padding = new Thickness(0)
                        };
                        cardBtn.Classes.Add("video-card");
                        cardBtn.Click += async (_, _) =>
                        {
                            if (navigateSection is not null) await navigateSection("收藏", f.Id, f.Title);
                        };
                        favWall.Children.Add(cardBtn);
                    }
                }
            }
            catch (Exception ex) { if (scope.Active) nameLbl.Text = ex.Message; }
            finally { spinner.IsActive = false; }
        }

        _ = LoadAll();
        var scroller = new ScrollViewer { Content = root, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        scroller.DetachedFromVisualTree += (_, _) => { scope.Active = false; scope.Cancel.Cancel(); };
        return scroller;
    }

    // ---- REBUILT MESSAGES PAGE (2-column split: left avatar session list + right chat bubbles with inline images) ----
    internal static Button SubscriptionButton(ApiClient api, SeasonInfo season, string bvid, Action<string> report)
    {
        var button = new Button { Content = "订阅合集", IsVisible = false };
        bool active = false;
        int epoch = 0;
        long owner = 0;
        async Task Refresh(bool change)
        {
            int request = ++epoch;
            button.IsEnabled = false;
            if (!change) button.IsVisible = false;
            var mid = MyMid;
            if (mid <= 0 || season.SeasonId <= 0) return;
            try
            {
                bool? next;
                if (change && mid == owner)
                {
                    var r = await api.SetCollectionSubscribedAsync(season.SeasonId, !active);
                    if (!r.ok) { report(r.err ?? "订阅操作失败"); return; }
                    next = !active;
                }
                else next = await api.GetCollectionSubscribedAsync(bvid);
                if (request != epoch || mid != MyMid || !next.HasValue) return;
                owner = mid;
                active = next.Value;
                button.Content = active ? "已订阅" : "订阅合集";
                button.IsVisible = true;
            }
            catch (Exception ex) { report(ex.Message); }
            finally { if (request == epoch) button.IsEnabled = true; }
        }
        void Changed() => Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = Refresh(false));
        button.Click += async (_, _) => await Refresh(true);
        button.AttachedToVisualTree += (_, _) => { SessionManager.Instance.Changed += Changed; _ = Refresh(false); };
        button.DetachedFromVisualTree += (_, _) => { epoch++; SessionManager.Instance.Changed -= Changed; };
        return button;
    }

    private Control Subscriptions()
    {
        var list = new StackPanel { Spacing = 10 };
        var skeleton = new SkeletonHost(SkeletonKind.List);
        var more = new Button { Content = "加载更多" };
        int page = 1;
        var owner = MyMid;
        async Task Load()
        {
            skeleton.IsActive = list.Children.Count == 0;
            more.IsVisible = !skeleton.IsActive;
            more.IsEnabled = false;
            try
            {
                var items = await api.GetSubscriptionsAsync(owner, page);
                if (MyMid != owner) return;
                page++;
                foreach (var item in items)
                {
                    var open = new Button { Content = item.Title, HorizontalAlignment = HorizontalAlignment.Stretch };
                    open.Click += async (_, _) =>
                    {
                        try
                        {
                            var video = await api.FirstCollectionVideoAsync(item);
                            var result = await api.GetSeasonAsync(video);
                            if (result.data == null) { report(result.err ?? "合集加载失败"); return; }
                            ShowCollection(result.data, video);
                        }
                        catch (Exception ex) { report(ex.Message); }
                    };
                    list.Children.Add(open);
                }
                if (items.Count == 0) list.Children.Add(Text("本页暂无订阅合集", 14));
            }
            catch (Exception ex) { report(ex.Message); }
            finally { skeleton.IsActive = false; more.IsVisible = more.IsEnabled = true; }
        }
        more.Click += async (_, _) => await Load();
        _ = Load();
        return new ScrollViewer { Content = new StackPanel { Spacing = 12, Children = { skeleton, list, more } } };
    }

    internal void ShowCollection(SeasonInfo season, string bvid)
    {
        var column = new StackPanel { Spacing = 10 };
        column.Children.Add(SubscriptionButton(api, season, bvid, report));
        foreach (var ep in season.Episodes)
        {
            var button = new Button { Content = ep.Title, HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Click += async (_, _) => await play(new VideoItem { Bvid = ep.Bvid, Title = ep.Title });
            column.Children.Add(button);
        }
        openEmbedded?.Invoke(season.Title, new ScrollViewer { Content = column });
    }

    private MsgSession? pendingChat;
    private Control Messages()
    {
        var requested = pendingChat;
        pendingChat = null;
        var scope = new PageScope();
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("268,*"), ColumnSpacing = 14 };
        root.DetachedFromVisualTree += (_, _) => { scope.Active = false; scope.Cancel.Cancel(); };

        var sessionSkeleton = new SkeletonHost(SkeletonKind.List);
        var sessionStack = new StackPanel { Spacing = 6 };
        var sessionScroll = new ScrollViewer { Content = new StackPanel { Children = { sessionSkeleton, sessionStack } }, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var sessionCount = Text("私信会话", 14, true);
        var refreshBtn = new Button { Content = "刷新", Padding = new Thickness(10, 4), FontSize = 12 };
        var leftHeader = new DockPanel { Margin = new Thickness(4, 2, 4, 8) };
        DockPanel.SetDock(refreshBtn, Dock.Right);
        leftHeader.Children.Add(refreshBtn);
        leftHeader.Children.Add(sessionCount);

        var leftGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        leftGrid.Children.Add(leftHeader);
        Grid.SetRow(sessionScroll, 1); leftGrid.Children.Add(sessionScroll);
        root.Children.Add(CardBorder(leftGrid, new Thickness(10)));

        var chatHost = new ContentControl
        {
            Content = CardBorder(new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 8,
                Children = { Text("选择一个会话开始聊天", 16, true), Text("左侧点击联系人即可查看消息历史与发送私信", 12.5) }
            })
        };
        Grid.SetColumn(chatHost, 1);
        root.Children.Add(chatHost);

        long selectedTalker = 0;
        var sessionButtons = new Dictionary<long, Button>();

        async Task LoadSessions()
        {
            refreshBtn.IsEnabled = false;
            sessionSkeleton.IsActive = sessionStack.Children.Count == 0;
            try
            {
                var r = await api.GetMsgSessionsAsync();
                if (!scope.Active) return;
                if (!r.ok && requested == null) { report(r.err ?? "读取会话失败"); return; }
                sessionStack.Children.Clear();
                sessionButtons.Clear();
                var sessions = r.sessions ?? new();
                if (requested != null && sessions.All(s => s.TalkerId != requested.TalkerId)) sessions.Insert(0, requested);
                sessionCount.Text = $"私信会话 ({sessions.Count})";

                foreach (var item in sessions)
                {
                    var s = item;
                    var avImg = new Image { Width = 38, Height = 38, Stretch = Stretch.UniformToFill };
                    var avBox = new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(19), ClipToBounds = true, Child = avImg };
                    avBox[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                    _ = LoadCoverAsync(s.Face, avImg, scope, 80);

                    var nameLbl = Text(s.DisplayName, 13.5, true);
                    nameLbl.MaxLines = 1; nameLbl.TextTrimming = TextTrimming.CharacterEllipsis;
                    var prevLbl = Text(string.IsNullOrWhiteSpace(s.Preview) ? "暂无消息" : s.Preview, 11.5);
                    prevLbl.MaxLines = 1; prevLbl.TextTrimming = TextTrimming.CharacterEllipsis;

                    var topRow = new DockPanel();
                    if (s.UnreadCount > 0)
                    {
                        var badge = new Border
                        {
                            Background = MacTheme.BrushOf("AccentBrush"), CornerRadius = new CornerRadius(9),
                            Padding = new Thickness(6, 1), VerticalAlignment = VerticalAlignment.Center,
                            Child = new TextBlock { Text = s.UnreadCount > 99 ? "99+" : s.UnreadCount.ToString(), Foreground = Brushes.White, FontSize = 10.5, FontWeight = FontWeight.Bold }
                        };
                        DockPanel.SetDock(badge, Dock.Right);
                        topRow.Children.Add(badge);
                    }
                    topRow.Children.Add(nameLbl);

                    var textCol = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
                    textCol.Children.Add(topRow);
                    textCol.Children.Add(prevLbl);

                    var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
                    rowGrid.Children.Add(avBox);
                    Grid.SetColumn(textCol, 1); rowGrid.Children.Add(textCol);

                    var btn = new Button
                    {
                        Content = rowGrid,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(9, 8),
                        CornerRadius = new CornerRadius(10),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0)
                    };
                    btn.Click += (_, _) =>
                    {
                        selectedTalker = s.TalkerId;
                        foreach (var (tid, b) in sessionButtons)
                            b.Background = tid == selectedTalker ? MacTheme.BrushOf("GlassActiveBackground") : Brushes.Transparent;
                        chatHost.Content = BuildChatPane(s, scope);
                    };
                    sessionButtons[s.TalkerId] = btn;
                    sessionStack.Children.Add(btn);
                    if (requested?.TalkerId == s.TalkerId)
                    {
                        selectedTalker = s.TalkerId;
                        chatHost.Content = BuildChatPane(s, scope);
                        requested = null;
                    }
                    if (selectedTalker == s.TalkerId) btn.Background = MacTheme.BrushOf("GlassActiveBackground");
                }
            }
            finally { sessionSkeleton.IsActive = false; refreshBtn.IsEnabled = true; }
        }

        refreshBtn.Click += async (_, _) => await LoadSessions();
        _ = LoadSessions();
        return root;
    }

    private Control BuildChatPane(MsgSession session, PageScope parentScope)
    {
        var msgList = new StackPanel { Spacing = 10, Margin = new Thickness(12, 10) };
        var msgScroll = new ScrollViewer { Content = msgList, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var title = Text(session.DisplayName, 16, true);
        var status = Text("正在加载消息…", 11.5);
        long oldest = 0;
        bool busy = false;
        bool hasMore = false;

        Control BuildBubble(MsgItem m)
        {
            var stack = new StackPanel { Spacing = 4, MaxWidth = 460 };
            var time = Text(m.TimeText, 10.5);
            time.HorizontalAlignment = m.IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            stack.Children.Add(time);

            Control body;
            if (m.IsImage && !string.IsNullOrWhiteSpace(m.ImageUrl))
            {
                var img = new Image { MaxWidth = 260, MaxHeight = 220, Stretch = Stretch.Uniform };
                var imgBox = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Cursor = new Cursor(StandardCursorType.Hand), Child = img };
                imgBox[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                imgBox.PointerPressed += (_, _) => ImagePreviewWindow.Show(MainOwner, m.ImageUrl, "私信图片");
                _ = LoadCoverAsync(m.ImageUrl, img, parentScope, 420);
                body = imgBox;
            }
            else
            {
                var txt = new SelectableTextBlock
                {
                    Text = m.Text,
                    FontSize = 13.5,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = m.IsMine ? MacTheme.BrushOf("TextOnAccentBrush") : MacTheme.BrushOf("HeadingBrush")
                };
                var bubble = new Border
                {
                    Padding = new Thickness(12, 8),
                    CornerRadius = m.IsMine ? new CornerRadius(14, 14, 4, 14) : new CornerRadius(14, 14, 14, 4),
                    Background = m.IsMine ? MacTheme.BrushOf("AccentBrush") : MacTheme.BrushOf("ControlBackground"),
                    BorderThickness = new Thickness(m.IsMine ? 0 : 1),
                    Child = txt
                };
                if (!m.IsMine) bubble[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
                body = bubble;
            }
            stack.Children.Add(body);
            stack.HorizontalAlignment = m.IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            return stack;
        }

        async Task LoadMore(bool initial)
        {
            if (busy || !parentScope.Active) return;
            busy = true;
            try
            {
                var r = await api.GetMsgHistoryAsync(session.TalkerId, 30, oldest);
                if (!parentScope.Active) return;
                if (!r.ok) { status.Text = r.err ?? "读取消息失败"; return; }
                var batch = (r.items ?? new()).OrderByDescending(x => x.Seqno).ToList();
                foreach (var m in batch) msgList.Children.Insert(0, BuildBubble(m));
                if (batch.Count > 0) oldest = batch.Min(x => x.Seqno);
                hasMore = r.hasMore;
                status.Text = hasMore ? "顶部点击可加载更早消息" : "已显示全部历史消息";
                if (initial)
                {
                    if (session.UnreadCount > 0 && session.MaxSeqno > 0)
                        _ = api.MarkMsgReadAsync(session.TalkerId, session.MaxSeqno);
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => msgScroll.ScrollToEnd());
                }
            }
            finally { busy = false; }
        }

        var olderBtn = new Button { Content = "加载更早", Padding = new Thickness(10, 4), FontSize = 12 };
        olderBtn.Click += async (_, _) => await LoadMore(false);
        var spaceBtn = new Button { Content = "对方空间", Padding = new Thickness(10, 4), FontSize = 12 };
        spaceBtn.Click += async (_, _) => await ShowSpaceDialog(session.TalkerId);

        var headerRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        headerRight.Children.Add(olderBtn);
        headerRight.Children.Add(spaceBtn);
        var headerLeft = new StackPanel { Spacing = 2 };
        headerLeft.Children.Add(title); headerLeft.Children.Add(status);
        var header = new DockPanel { Margin = new Thickness(14, 10) };
        DockPanel.SetDock(headerRight, Dock.Right);
        header.Children.Add(headerRight);
        header.Children.Add(headerLeft);
        var headerBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
        headerBorder[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        var input = new TextBox { Watermark = "输入私信，Enter 发送（Shift+Enter 换行）", AcceptsReturn = true, MaxHeight = 90, MaxLength = 2000, TextWrapping = TextWrapping.Wrap };
        var sendBtn = new Button { Content = "发送", Padding = new Thickness(16, 8), VerticalAlignment = VerticalAlignment.Bottom };
        sendBtn.Classes.Add("accent-btn");

        async Task SendNow()
        {
            var text = input.Text?.Trim();
            if (string.IsNullOrEmpty(text)) return;
            sendBtn.IsEnabled = false;
            try
            {
                var r = await api.SendMsgAsync(session.TalkerId, text);
                if (!r.ok) { report(r.err ?? "发送失败"); return; }
                input.Text = "";
                msgList.Children.Add(BuildBubble(new MsgItem { IsMine = true, Text = text, TimeText = DateTime.Now.ToString("HH:mm") }));
                Avalonia.Threading.Dispatcher.UIThread.Post(() => msgScroll.ScrollToEnd());
            }
            finally { sendBtn.IsEnabled = true; }
        }

        sendBtn.Click += async (_, _) => await SendNow();
        input.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                e.Handled = true;
                await SendNow();
            }
        };

        var composer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10, Margin = new Thickness(12, 10) };
        composer.Children.Add(input);
        Grid.SetColumn(sendBtn, 1); composer.Children.Add(sendBtn);
        var composerBorder = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = composer };
        composerBorder[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        var pane = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        pane.Children.Add(headerBorder);
        Grid.SetRow(msgScroll, 1); pane.Children.Add(msgScroll);
        Grid.SetRow(composerBorder, 2); pane.Children.Add(composerBorder);

        _ = LoadMore(true);
        return CardBorder(pane, new Thickness(0));
    }

    // ---- REBUILT BANGUMI PAGE (3:4 Poster Wall + Infinite Scroll + Inline Detail Page with Poster & Episode Grid) ----
    private Control Bangumi()
    {
        var scope = new PageScope();
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12 };
        root.DetachedFromVisualTree += (_, _) => { scope.Active = false; scope.Cancel.Cancel(); };

        var wall = new CardWallPanel { MinCardWidth = 172, ColumnGap = 16, RowGap = 18 };
        var spinner = new SkeletonHost();
        var info = Text("", 12.5);
        info.HorizontalAlignment = HorizontalAlignment.Center;

        bool mine = false;
        int page = 0;
        bool busy = false;
        bool hasMore = true;

        var recBtn = new Button { Content = "番剧推荐", Padding = new Thickness(14, 6) };
        var mineBtn = new Button { Content = "我的追番", Padding = new Thickness(14, 6) };
        void SyncModeButtons()
        {
            recBtn.Classes.Set("accent-btn", !mine);
            mineBtn.Classes.Set("accent-btn", mine);
        }

        async Task OpenBangumiAsync(BangumiItem item)
        {
            report("正在加载番剧详情…");
            var d = await api.GetBangumiDetailAsync(item.SeasonId);
            if (!d.ok || d.data is null) { report(d.err ?? "读取番剧详情失败"); return; }
            var detailView = BuildBangumiDetailView(d.data);
            if (openEmbedded is not null) openEmbedded(d.data.Title, detailView);
            else if (MainOwner is { } w)
            {
                var win = new Window { Title = d.data.Title, Width = 860, Height = 660, WindowStartupLocation = WindowStartupLocation.CenterOwner };
                win.Content = MacTheme.WrapDialog(win, detailView, d.data.Title);
                await win.ShowDialog(w);
            }
        }

        async Task LoadMore(bool reset)
        {
            if (busy || !scope.Active || (!reset && !hasMore)) return;
            if (mine && !SessionManager.Instance.HasLogin) { info.Text = "请先登录后查看我的追番"; wall.Children.Clear(); return; }
            busy = true;
            if (reset) { scope.ResetCovers(); page = 0; hasMore = true; wall.Children.Clear(); spinner.IsActive = true; info.Text = ""; }
            try
            {
                int nextPage = page + 1;
                List<BangumiItem>? items; string? error; bool ok;
                if (mine) { var r = await api.GetMyBangumiAsync(MyMid, nextPage); (ok, error, items) = (r.ok, r.err, r.items); }
                else { var r = await api.GetBangumiRecommendAsync(nextPage); (ok, error, items) = (r.ok, r.err, r.items); }
                if (!scope.Active) return;
                if (!ok) throw new InvalidOperationException(error ?? "读取番剧失败");
                page = nextPage;
                var list = items ?? new();
                foreach (var item in list)
                    wall.Children.Add(new BangumiCardControl(item, OpenBangumiAsync, saveCover, scope.Cancel.Token));
                hasMore = list.Count >= 12;
                info.Text = wall.Children.Count == 0 ? "暂无番剧" : (hasMore ? $"已加载 {wall.Children.Count} 部 · 向下滑动加载更多" : $"共 {wall.Children.Count} 部");
            }
            catch (Exception ex) { if (scope.Active) info.Text = ex.Message; }
            finally { spinner.IsActive = false; busy = false; }
        }

        recBtn.Click += async (_, _) => { mine = false; SyncModeButtons(); await LoadMore(true); };
        mineBtn.Click += async (_, _) => { mine = true; SyncModeButtons(); await LoadMore(true); };
        SyncModeButtons();

        var topBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        topBar.Children.Add(recBtn);
        topBar.Children.Add(mineBtn);
        root.Children.Add(topBar);

        var inner = new StackPanel { Spacing = 14, Margin = new Thickness(0, 0, 8, 50) };
        inner.Children.Add(wall); inner.Children.Add(spinner); inner.Children.Add(info);
        var scroller = new ScrollViewer { Content = inner, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        scroller.ScrollChanged += (_, _) =>
        {
            if (busy || !hasMore || scroller.Extent.Height <= 0) return;
            if (scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y < 380)
                _ = LoadMore(false);
        };
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);

        _ = LoadMore(true);
        return root;
    }

    public Control CreateBangumiResults(List<BangumiItem> items)
    {
        var wall = new CardWallPanel { MinCardWidth = 172, ColumnGap = 16, RowGap = 18 };
        foreach (var item in items)
        {
            wall.Children.Add(new BangumiCardControl(item, async b =>
            {
                report("正在加载番剧详情…");
                var d = await api.GetBangumiDetailAsync(b.SeasonId);
                if (!d.ok || d.data is null) { report(d.err ?? "读取番剧详情失败"); return; }
                var view = BuildBangumiDetailView(d.data);
                if (openEmbedded is not null) openEmbedded(d.data.Title, view);
            }, saveCover));
        }
        if (items.Count == 0) return Text("没有匹配的番剧", 15);
        return wall;
    }

    public Control BuildBangumiDetailView(BangumiDetail detail)
    {
        var root = new StackPanel { Spacing = 18, Margin = new Thickness(0, 0, 10, 40) };

        var posterImg = new Image { Width = 172, Height = 230, Stretch = Stretch.UniformToFill };
        var posterBox = new Border { Width = 172, Height = 230, CornerRadius = new CornerRadius(12), ClipToBounds = true, Child = posterImg };
        posterBox[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
        _ = CoverLoader.LoadAsync(detail.Cover, posterImg, 360);

        var infoStack = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(Text(detail.Title, 22, true));
        infoStack.Children.Add(Text(string.Join("  ·  ", new[] { detail.ScoreText, detail.Area, detail.Renewal }.Where(x => !string.IsNullOrWhiteSpace(x))), 13));
        var eval = Text(detail.Evaluate, 13);
        eval.MaxLines = 5; eval.TextTrimming = TextTrimming.CharacterEllipsis;
        infoStack.Children.Add(eval);

        var latest = detail.Episodes.LastOrDefault(e => e.IsAired && !string.IsNullOrWhiteSpace(e.Bvid));
        if (latest is not null)
        {
            var playLatest = new Button { Content = $"▶ 播放最新：{latest.DisplayTitle}", Padding = new Thickness(16, 8), HorizontalAlignment = HorizontalAlignment.Left };
            playLatest.Classes.Add("accent-btn");
            playLatest.Click += async (_, _) => await play(new VideoItem { Bvid = latest.Bvid, Title = $"{detail.Title} · {latest.DisplayTitle}", Cover = latest.Cover });
            infoStack.Children.Add(playLatest);
        }

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 20 };
        headerGrid.Children.Add(posterBox);
        Grid.SetColumn(infoStack, 1); headerGrid.Children.Add(infoStack);
        root.Children.Add(CardBorder(headerGrid, new Thickness(18)));

        root.Children.Add(Text($"选集（共 {detail.Episodes.Count} 集）", 16, true));
        var epWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 10, LineSpacing = 10 };
        foreach (var ep in detail.Episodes)
        {
            var e = ep;
            var btn = new Button
            {
                Content = e.DisplayTitle + (e.IsAired ? "" : " · 未播"),
                MinWidth = 110,
                Padding = new Thickness(12, 8),
                IsEnabled = e.IsAired && !string.IsNullOrWhiteSpace(e.Bvid)
            };
            ToolTip.SetTip(btn, $"{e.DisplayTitle} ({e.Duration})");
            btn.Click += async (_, _) => await play(new VideoItem { Bvid = e.Bvid, Title = $"{detail.Title} · {e.DisplayTitle}", Cover = e.Cover });
            epWrap.Children.Add(btn);
        }
        root.Children.Add(epWrap);

        return new ScrollViewer { Content = root, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    private static void OpenUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException("链接格式错误");
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
