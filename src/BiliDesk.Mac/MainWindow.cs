using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.Markup.Xaml.MarkupExtensions;
using BiliDesk.Models;
using BiliDesk.Services;
using QRCoder;

namespace BiliDesk.Mac;

public sealed class MainWindow : Window
{
    private readonly ApiClient api = new();
    private readonly TextBox search = new() { Watermark = "搜索视频，或粘贴 BV 号 / 视频链接", MinWidth = 250, MaxWidth = 600, HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock heading = Text("发现好内容", 30, true);
    private readonly TextBlock subtitle = Text("热门视频 · 为你的好奇心留一点时间", 13);
    private readonly TextBlock status = Text("正在连接哔哩哔哩…", 12);
    private readonly WrapPanel cards = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer scroll;
    private readonly Button login = new() { Content = "扫码登录", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button previous = new() { Content = "上一页" };
    private readonly Button next = new() { Content = "下一页" };
    private readonly Button manage = new() { Content = "管理本页 / 清空", IsVisible = false };
    private readonly StackPanel searchSortBar = new() { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    private readonly Button sortComprehensive = new() { Content = "综合排序", Padding = new Thickness(12, 5) };
    private readonly Button sortLatest = new() { Content = "最新发布", Padding = new Thickness(12, 5) };
    private SearchVideoOrder searchOrder = SearchVideoOrder.Comprehensive;
    private List<VideoItem> visibleItems = new();
    private readonly ComboBox searchType = new() { ItemsSource = new[] { "视频", "直播", "番剧", "历史" }, SelectedIndex = 0, MinWidth = 85 };
    private readonly List<Bitmap> bitmaps = new();
    private readonly Dictionary<string, Button> navButtons = new();
    private readonly Dictionary<string, (TextBlock header, List<string> keys)> navGroups = new();
    private Button? downloadNavButton;
    public static readonly (string Key, string Label, string Group)[] SidebarItems =
    {
        ("热门", "热门视频", "探索"),
        ("推荐", "个性推荐", "探索"),
        ("排行榜", "全站排行", "探索"),
        ("直播", "正在直播", "探索"),
        ("分区", "内容分区", "探索"),
        ("番剧", "番剧 / 追番", "探索"),
        ("动态", "关注动态", "我的"),
        ("关注", "关注 UP", "我的"),
        ("消息", "私信消息", "我的"),
        ("我的", "个人空间", "我的"),
        ("历史", "观看历史", "我的"),
        ("收藏", "我的收藏", "我的"),
        ("稍后再看", "稍后再看", "我的"),
        ("下载", "下载与离线", "工具")
    };
    private readonly HttpClient images = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim imageSlots = new(6);
    private CancellationTokenSource pageCancellation = new();
    private string section = "热门";
    private string keyword = "";
    private int page = 1;
    private int generation;
    private bool openingPlayer;
    private bool closed;
    private long? selectedFolderId;
    private string selectedFolderTitle = "";
    private readonly List<IDisposable> playbackBridges = new();
    private FeaturePages? featurePages;
    private readonly Dictionary<string, VideoDetailsWindow> detailWindows = new();
    private DownloadManager? downloads;
    private DownloadsWindow? downloadsWindow;
    private void ShowDownloads(string? bvid = null)
    {
        downloads ??= DownloadManager.ForApi(api);
        if (bvid is null && downloadsWindow is not null) { downloadsWindow.Activate(); return; }
        var window = new DownloadsWindow(api,downloads,bvid); if (bvid is null) { downloadsWindow = window; window.Closed += (_,_) => downloadsWindow = null; } window.Show(this);
    }

    public MainWindow()
    {
        Title = "BiliDesk · Mac";
        Width = 1260; Height = 830; MinWidth = 880; MinHeight = 600;
        MacTheme.StyleWindow(this, extendTitleBar: true);
        MacTheme.Changed += RefreshNavPalette;
        searchType.SelectedIndex = Math.Clamp(SettingsStore.Instance.LastSearchKind, 0, 3);
        UpdateSearchPrompt();
        searchType.SelectionChanged += (_, _) => { SettingsStore.Instance.LastSearchKind = Math.Clamp(searchType.SelectedIndex, 0, 3); SettingsStore.Instance.Save(); UpdateSearchPrompt(); };
        FontFamily = new FontFamily("PingFang SC, -apple-system, Helvetica Neue, Arial");
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*") };
        var sidebar = new DockPanel { Margin = new Thickness(14, 42, 12, 16), LastChildFill = true };

        var brandRow = new StackPanel { Spacing = 4, Margin = new Thickness(8, 0, 4, 14) };
        brandRow.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        var brandTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var logoText = new TextBlock { Text = "bili desk", FontSize = 23, FontWeight = FontWeight.Bold };
        logoText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentBrush");
        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "MAC", FontSize = 9.5, FontWeight = FontWeight.SemiBold }
        };
        badge[!Border.BackgroundProperty] = new DynamicResourceExtension("SelectedBackground");
        ((TextBlock)badge.Child)[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentBrush");
        brandTitle.Children.Add(logoText);
        brandTitle.Children.Add(badge);
        brandRow.Children.Add(brandTitle);
        brandRow.Children.Add(Text("原生磨砂体验 · 字幕 & 弹幕", 10.5));
        DockPanel.SetDock(brandRow, Dock.Top); sidebar.Children.Add(brandRow);

        var account = new StackPanel { Spacing = 8, Margin = new Thickness(2, 10, 2, 0) };
        login.Classes.Add("accent-btn");
        login.HorizontalContentAlignment = HorizontalAlignment.Center;
        login.Padding = new Thickness(12, 8);
        login.Click += async (_, _) => await ShowLoginAsync();
        account.Children.Add(login);
        var credit = Text("基于 BiliDesk 开源项目 · GPL-3.0", 10);
        credit.HorizontalAlignment = HorizontalAlignment.Center;
        account.Children.Add(credit);
        DockPanel.SetDock(account, Dock.Bottom); sidebar.Children.Add(account);

        var nav = new StackPanel { Spacing = 2 };
        void AddNavSection(string label, IEnumerable<string> keys)
        {
            var t = Text(label, 10.5);
            t.FontWeight = FontWeight.SemiBold;
            t.Margin = new Thickness(10, 8, 0, 3);
            nav.Children.Add(t);
            navGroups[label] = (t, keys.ToList());
        }
        void AddNavItem(string key, string display)
        {
            var b = new Button { Content = display, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            b.Classes.Add("nav-item");
            b.Click += async (_, _) =>
            {
                section = key; selectedFolderId = null; page = 1;
                if (key == "直播") searchType.SelectedIndex = 1;
                else if (key == "历史") searchType.SelectedIndex = 3;
                else if (key == "番剧") searchType.SelectedIndex = 2;
                else if (key is "热门" or "推荐" or "排行榜" or "分区") searchType.SelectedIndex = 0;
                await LoadPageAsync();
            };
            navButtons[key] = b; nav.Children.Add(b);
        }

        var exploreItems = new[] { ("热门", "▦  热门视频"), ("推荐", "✧  个性推荐"), ("排行榜", "↑  全站排行"), ("直播", "◉  正在直播"), ("分区", "▤  内容分区"), ("番剧", "▧  番剧 / 追番") };
        AddNavSection("探索", exploreItems.Select(x => x.Item1));
        foreach (var item in exploreItems) AddNavItem(item.Item1, item.Item2);

        var mineItems = new[] { ("动态", "◌  关注动态"), ("关注", "♧  关注 UP"), ("消息", "✉  私信消息"), ("我的", "◎  个人空间"), ("历史", "◷  观看历史"), ("收藏", "♡  我的收藏"), ("稍后再看", "▷  稍后再看") };
        AddNavSection("我的", mineItems.Select(x => x.Item1));
        foreach (var item in mineItems) AddNavItem(item.Item1, item.Item2);

        AddNavSection("工具", new[] { "下载", "设置" });
        downloadNavButton = new Button { Content = "↓  下载与离线", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        downloadNavButton.Classes.Add("nav-item");
        downloadNavButton.Click += (_,_) => ShowDownloads();
        nav.Children.Add(downloadNavButton);
        var settings = new Button { Content = "⚙  设置与外观", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        settings.Classes.Add("nav-item");
        settings.Click += (_, _) => ShowSettings();
        nav.Children.Add(settings);
        ApplySidebarVisibility();
        sidebar.Children.Add(new ScrollViewer { Content = nav, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });

        var sideBorder = new Border { BorderThickness = new Thickness(0, 0, 1, 0), Child = sidebar };
        sideBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("SidebarBackground");
        sideBorder[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        sideBorder.PointerPressed += (_, e) => { if (e.Source == sideBorder && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        root.Children.Add(sideBorder);

        var main = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(28, 16, 24, 16) };
        Grid.SetColumn(main, 1); root.Children.Add(main);

        var topHost = new Border { Background = Brushes.Transparent, Padding = new Thickness(0, 6, 0, 14) };
        topHost.PointerPressed += (_, e) => { if (e.Source == topHost && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto") };
        search.MinWidth = 200; search.MaxWidth = 520; search.HorizontalAlignment = HorizontalAlignment.Stretch;
        search.Margin = new Thickness(0, 0, 8, 0);
        top.Children.Add(search);
        search.KeyDown += async (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; await SearchAsync(); } };
        searchType.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(searchType, 1); top.Children.Add(searchType);
        var searchButton = new Button { Content = "搜索", Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(14, 7) };
        searchButton.Classes.Add("accent-btn");
        searchButton.Click += async (_, _) => await SearchAsync();
        Grid.SetColumn(searchButton, 2); top.Children.Add(searchButton);
        var hotButton = new Button { Content = "推荐搜索", Margin = new Thickness(0, 0, 8, 0) }; hotButton.Click += async (_, _) => await ShowHotSearchAsync(); Grid.SetColumn(hotButton, 3); top.Children.Add(hotButton);
        var historyButton = new Button { Content = "历史搜索", Margin = new Thickness(0, 0, 8, 0) }; historyButton.Click += async (_, _) => await ShowSearchHistoryAsync(); Grid.SetColumn(historyButton, 4); top.Children.Add(historyButton);
        var refresh = new Button { Content = "↻ 刷新" }; refresh.Click += async (_, _) => await LoadPageAsync(); Grid.SetColumn(refresh, 5); top.Children.Add(refresh);
        topHost.Child = top;
        main.Children.Add(topHost);

        var intro = new StackPanel { Spacing = 5, Margin = new Thickness(0, 0, 0, 18) };
        sortComprehensive.Click += async (_, _) => { if (searchOrder != SearchVideoOrder.Comprehensive) { searchOrder = SearchVideoOrder.Comprehensive; page = 1; await LoadPageAsync(); } };
        sortLatest.Click += async (_, _) => { if (searchOrder != SearchVideoOrder.Latest) { searchOrder = SearchVideoOrder.Latest; page = 1; await LoadPageAsync(); } };
        searchSortBar.Children.Add(sortComprehensive);
        searchSortBar.Children.Add(sortLatest);
        intro.Children.Add(heading); intro.Children.Add(subtitle); intro.Children.Add(searchSortBar); intro.Children.Add(manage); manage.Click += (_,_) => { if (section is "历史" or "收藏" or "稍后再看") new ListManagementWindow(api,section,visibleItems.ToList(),selectedFolderId,LoadPageAsync).Show(this); }; Grid.SetRow(intro, 1); main.Children.Add(intro);
        scroll = new ScrollViewer { Content = cards, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 2); main.Children.Add(scroll);

        var footBorder = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 12, 0, 0), Margin = new Thickness(0, 10, 0, 0) };
        footBorder[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        status.TextWrapping = TextWrapping.Wrap; status.VerticalAlignment = VerticalAlignment.Center; foot.Children.Add(status);
        previous.Margin = new Thickness(10, 0); previous.Click += async (_, _) => { if (page > 1) { page--; await LoadPageAsync(); } };
        next.Click += async (_, _) => { page++; await LoadPageAsync(); };
        Grid.SetColumn(previous, 1); Grid.SetColumn(next, 2); foot.Children.Add(previous); foot.Children.Add(next);
        footBorder.Child = foot;
        Grid.SetRow(footBorder, 3); main.Children.Add(footBorder); Content = MacTheme.Wrap(root);
        Opened += async (_, _) => { var initial = Environment.GetEnvironmentVariable("BILIDESK_START_SECTION"); if (FeaturePages.Sections.Contains(initial)) section = initial!; await LoadPageAsync(); await RefreshAccountAsync(); _ = CheckUpdatesAsync(); await CaptureIfRequestedAsync(); };
        Closed += (_, _) => { downloads?.CancelAll(); closed = true; MacTheme.Changed -= RefreshNavPalette; pageCancellation.Cancel(); images.Dispose(); foreach (var bitmap in bitmaps) bitmap.Dispose(); PlayerProcessManager.TerminateAll(); foreach (var bridge in playbackBridges.ToArray()) bridge.Dispose(); };
    }

    private static TextBlock Text(string text, double size = 14, bool bold = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap };
        block[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(bold ? "HeadingBrush" : "MutedBrush"); return block;
    }
    private void ApplySidebarVisibility()
    {
        var hidden = new HashSet<string>(SettingsStore.Instance.HiddenSidebarSections ?? new(), StringComparer.Ordinal);
        foreach (var (name, button) in navButtons) button.IsVisible = !hidden.Contains(name);
        if (downloadNavButton is not null) downloadNavButton.IsVisible = !hidden.Contains("下载");
        foreach (var (groupName, info) in navGroups)
        {
            if (groupName == "工具") { info.header.IsVisible = true; continue; }
            info.header.IsVisible = info.keys.Any(k => !hidden.Contains(k));
        }
    }

    private void RefreshNavPalette()
    {
        ApplySidebarVisibility();
        foreach (var (name, button) in navButtons)
        {
            bool active = name == section;
            button.Background = active ? MacTheme.BrushOf("SelectedBackground") : Brushes.Transparent;
            button.Foreground = MacTheme.BrushOf(active ? "AccentBrush" : "MutedBrush");
            button.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        }
    }

    private string CurrentSearchScope() => searchType.SelectedIndex switch
    {
        1 => "live",
        2 => "bangumi",
        3 => "history",
        _ => "video"
    };

    private string CurrentSearchLabel() => searchType.SelectedIndex switch
    {
        1 => "直播搜索",
        2 => "番剧搜索",
        3 => "历史搜索",
        _ => "视频搜索"
    };

    private void UpdateSearchPrompt()
    {
        search.Watermark = searchType.SelectedIndex switch
        {
            1 => "搜索直播间 / 主播，或粘贴直播间号",
            2 => "搜索番剧 / 影视",
            3 => "搜索观看历史（按标题 / UP 主 / BV 号）",
            _ => "搜索视频，或粘贴 BV 号 / 视频链接"
        };
    }

    private async Task SearchAsync()
    {
        var value = search.Text?.Trim(); if (string.IsNullOrEmpty(value)) return;
        try {
            if (searchType.SelectedIndex != 3)
            {
                var target = await BiliInputRouter.ResolveAsync(value);
                if (target.Kind == "video") { await OpenVideoAsync(target.Value); return; }
                if (target.Kind == "live") { await StartLiveAsync(long.Parse(target.Value), "直播间 " + target.Value); return; }
                if (target.Kind == "space") { featurePages ??= new FeaturePages(api, PlayVideoItemAsync, v => status.Text = v, OpenDetails); await featurePages.ShowSpaceDialog(long.Parse(target.Value)); return; }
                keyword = target.Value;
            }
            else
            {
                keyword = value;
            }
            SearchHistoryService.Instance.Add(keyword, CurrentSearchScope());
            section = "搜索"; page = 1; await LoadPageAsync();
        } catch (Exception ex) { status.Text = "解析搜索输入失败：" + ex.Message; }
    }

    private async Task ShowHotSearchAsync()
    {
        var dialog = new Window { Title = "推荐搜索 · B 站热搜", Width = 460, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var root = new StackPanel { Margin = new Thickness(22), Spacing = 12 };
        var hot = new StackPanel { Spacing = 6 };
        bool active = true;
        Button Keyword(string value)
        {
            var b = new Button { Content = value, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            b.Click += async (_, _) => { if (searchType.SelectedIndex == 3) searchType.SelectedIndex = 0; search.Text = value; dialog.Close(); await SearchAsync(); };
            return b;
        }
        root.Children.Add(Text("推荐搜索（热搜榜）", 19, true));
        root.Children.Add(Text("点击热搜词将立即按当前分类发起搜索", 12));
        hot.Children.Add(Text("正在获取热搜…", 12));
        root.Children.Add(hot);
        dialog.Content = MacTheme.WrapDialog(dialog, new ScrollViewer { Content = root });
        dialog.Closed += (_, _) => active = false;
        dialog.Opened += async (_, _) =>
        {
            try
            {
                var r = await api.GetHotSearchAsync();
                if (!active) return;
                hot.Children.Clear();
                if (!r.ok) throw new InvalidOperationException(r.err);
                foreach (var item in r.items ?? new()) hot.Children.Add(Keyword(item.Keyword));
                if (hot.Children.Count == 0) hot.Children.Add(Text("暂无热搜数据", 12));
            }
            catch (Exception ex)
            {
                if (active) { hot.Children.Clear(); hot.Children.Add(Text(ex.Message)); }
            }
        };
        await dialog.ShowDialog(this);
    }

    private async Task ShowSearchHistoryAsync()
    {
        var dialog = new Window { Title = "历史搜索记录", Width = 500, Height = 580, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var tabs = new TabControl { Margin = new Thickness(16) };
        var scopes = new[] { ("video", "视频搜索", 0), ("live", "直播搜索", 1), ("bangumi", "番剧搜索", 2), ("history", "观看历史搜索", 3) };
        foreach (var (scopeKey, label, typeIndex) in scopes)
        {
            var panel = new StackPanel { Margin = new Thickness(10, 14, 10, 10), Spacing = 10 };
            var list = new StackPanel { Spacing = 6 };
            void Render()
            {
                list.Children.Clear();
                foreach (var word in SearchHistoryService.Instance.GetItems(scopeKey))
                {
                    var row = new DockPanel();
                    var remove = new Button { Content = "×", Margin = new Thickness(8, 0, 0, 0) };
                    remove.Click += (_, _) => { SearchHistoryService.Instance.Remove(word, scopeKey); Render(); };
                    DockPanel.SetDock(remove, Dock.Right);
                    var pick = new Button { Content = word, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                    pick.Click += async (_, _) => { searchType.SelectedIndex = typeIndex; search.Text = word; dialog.Close(); await SearchAsync(); };
                    row.Children.Add(remove);
                    row.Children.Add(pick);
                    list.Children.Add(row);
                }
                if (list.Children.Count == 0) list.Children.Add(Text($"暂无{label}记录", 12));
            }
            var clear = new Button { Content = $"清空{label}记录" };
            clear.Click += (_, _) => { SearchHistoryService.Instance.Clear(scopeKey); Render(); };
            panel.Children.Add(clear);
            panel.Children.Add(list);
            Render();
            tabs.Items.Add(new TabItem { Header = label, Content = new ScrollViewer { Content = panel } });
        }
        tabs.SelectedIndex = Math.Clamp(searchType.SelectedIndex, 0, 3);
        dialog.Content = MacTheme.WrapDialog(dialog, tabs);
        await dialog.ShowDialog(this);
    }

    private async Task LoadPageAsync()
    {
        int request = ++generation;
        pageCancellation.Cancel(); pageCancellation.Dispose(); pageCancellation = new();
        var token = pageCancellation.Token;
        scroll.Content = cards;
        foreach (var bitmap in bitmaps) bitmap.Dispose(); bitmaps.Clear(); cards.Children.Clear(); scroll.Offset = default;
        previous.IsEnabled = false; next.IsEnabled = false; manage.IsVisible = false; visibleItems.Clear();
        heading.Text = section == "搜索" ? $"{CurrentSearchLabel()}：{keyword}" : section == "热门" ? "发现好内容" : section;
        subtitle.Text = section == "热门" ? "热门视频 · 为你的好奇心留一点时间" : $"第 {page} 页 · BiliDesk for Mac";
        status.Text = "正在加载…";
        RefreshNavPalette();
        try
        {
            if (FeaturePages.Sections.Contains(section)) {
                featurePages ??= new FeaturePages(api, PlayVideoItemAsync, value => status.Text = value, OpenDetails);
                scroll.Content = featurePages.Create(section); status.Text = section + " · 数据与操作由对应页面加载"; return;
            }
            if ((section is "历史" or "收藏" or "稍后再看" || (section == "搜索" && searchType.SelectedIndex == 3)) && !SessionManager.Instance.HasLogin)
            { status.Text = "请先点击左下角扫码登录，然后刷新此页面。"; return; }
            searchSortBar.IsVisible = section == "搜索" && searchType.SelectedIndex == 0 && !string.IsNullOrWhiteSpace(keyword);
            if (searchSortBar.IsVisible)
            {
                sortComprehensive.Classes.Set("accent-btn", searchOrder == SearchVideoOrder.Comprehensive);
                sortLatest.Classes.Set("accent-btn", searchOrder == SearchVideoOrder.Latest);
            }
            List<VideoItem>? items = null; bool ok = false; string? error = null; bool more = false;
            switch (section)
            {
                case "搜索":
                    if (searchType.SelectedIndex == 3)
                    {
                        (ok, error, items) = await api.SearchCloudHistoryAsync(keyword, maxPages: 6);
                        if (request != generation || closed) return;
                        more = false;
                        break;
                    }
                    var kind = searchType.SelectedIndex == 1 ? ContentKind.Live : searchType.SelectedIndex == 2 ? ContentKind.Bangumi : ContentKind.Video;
                    var result = await api.SearchAsync(keyword, page, kind, searchOrder); ok = result.Ok; error = result.Error; items = result.Items; more = result.HasMore;
                    if (request != generation || closed) return;
                    if (result.Blocked) { ShowSearchRecovery(result.Error); status.Text = result.Error; return; }
                    if (ok && kind == ContentKind.Bangumi) {
                        featurePages ??= new FeaturePages(api,PlayVideoItemAsync,v => status.Text = v,OpenDetails); scroll.Content = featurePages.CreateBangumiResults(result.BangumiItems);
                        status.Text = $"番剧搜索 · 第 {page} 页 · {result.BangumiItems.Count} 条"; previous.IsEnabled = page > 1; next.IsEnabled = more; return;
                    }
                    break;
                case "推荐":
                    (ok, error, items) = await api.GetRecommendAsync(page == 1); more = true; break;
                case "历史":
                    (ok, error, items) = await api.GetCloudHistoryAsync(page); more = items?.Count >= 30; break;
                case "稍后再看":
                    var later = await api.GetWatchLaterAsync(); (ok, error, items) = (later.ok, later.err, later.items); break;
                case "收藏" when selectedFolderId.HasValue:
                    var favorites = await api.GetFavResourcesAsync(selectedFolderId.Value, page);
                    (ok, error, items, more) = (favorites.ok, favorites.err, favorites.items, favorites.hasMore);
                    if (request != generation || closed) return;
                    heading.Text = selectedFolderTitle;
                    if (ok) cards.Children.Add(FolderPlayButton(selectedFolderId.Value, selectedFolderTitle));
                    break;
                case "收藏":
                    var folders = await api.GetFavFoldersAsync();
                    if (request != generation) return;
                    if (!folders.ok) { status.Text = folders.err; return; }
                    ShowFolders(folders.folders); status.Text = "选择收藏夹查看视频"; return;
                default:
                    (ok, error, items) = await api.GetPopularAsync(page); more = items?.Count >= 20; break;
            }
            if (request != generation || closed) return;
            if (!ok) { status.Text = error ?? "请求失败，请稍后刷新重试。"; return; }
            visibleItems = items ?? new(); manage.IsVisible = section is "历史" or "稍后再看" || section == "收藏" && selectedFolderId.HasValue;
            ShowCards(visibleItems, token);
            status.Text = items?.Count > 0 ? $"第 {page} 页 · {items.Count} 个视频 · 点击封面播放" : "这里暂时没有视频";
            previous.IsEnabled = page > 1; next.IsEnabled = more;
        }
        catch (Exception ex) { if (request == generation) status.Text = "加载失败：" + ex.Message; }
    }

    private void ShowSearchRecovery(string? error)
    {
        var word = keyword;
        var panel = new StackPanel { Spacing = 16, MaxWidth = 640, Margin = new Thickness(0, 20) };
        panel.Children.Add(Text("搜索需要验证", 22, true));
        panel.Children.Add(Text(error ?? "请在官方搜索页完成验证后重试。"));
        var actions = new WrapPanel();
        var official = new Button { Content = "打开官方搜索页", Margin = new Thickness(0, 0, 10, 10) };
        official.Click += (_, _) => {
            try { Process.Start(new ProcessStartInfo("https://search.bilibili.com/all?keyword=" + Uri.EscapeDataString(word)) { UseShellExecute = true }); }
            catch (Exception ex) { status.Text = "打开官方搜索页失败：" + ex.Message; }
        };
        var signIn = new Button { Content = "重新登录 / 补全会话", Margin = new Thickness(0, 0, 10, 10) };
        signIn.Click += async (_, _) => { await ShowLoginAsync(); if (!closed && section == "搜索" && keyword == word) await LoadPageAsync(); };
        var retry = new Button { Content = "验证完成，重试", Margin = new Thickness(0, 0, 0, 10) };
        retry.Click += async (_, _) => { if (!closed && section == "搜索" && keyword == word) await LoadPageAsync(); };
        actions.Children.Add(official); actions.Children.Add(signIn); actions.Children.Add(retry);
        panel.Children.Add(actions);
        cards.Children.Add(panel);
    }

    private void ShowCards(List<VideoItem> items, CancellationToken token)
    {
        foreach (var item in items)
        {
            var image = new Image { Stretch = Stretch.UniformToFill, Width = 272, Height = 153 };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.MediumQuality);
            var cover = new Grid { Width = 272, Height = 153, ClipToBounds = true };
            cover[!Grid.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
            cover.Children.Add(image);
            var badgeText = item.HasWatchProgress ? item.WatchProgressText : item.Duration;
            if (!string.IsNullOrWhiteSpace(badgeText))
            {
                var duration = new Border
                {
                    Background = Brush.Parse("#C412151E"),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6, 2.5),
                    Margin = new Thickness(8, 8, 8, item.HasWatchProgress ? 10 : 8),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Child = new TextBlock { Text = badgeText, Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeight.Medium }
                };
                cover.Children.Add(duration);
            }
            if (item.HasWatchProgress)
            {
                var track = new Border
                {
                    Height = 3.5,
                    Background = Brush.Parse("#66000000"),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Child = new Border
                    {
                        Height = 3.5,
                        Width = Math.Max(4, Math.Round(272 * item.WatchProgressRatio)),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Background = Brush.Parse("#FB7299")
                    }
                };
                cover.Children.Add(track);
            }
            var info = new StackPanel { Spacing = 5, Margin = new Thickness(12, 10, 12, 12) };
            var title = Text(WebUtility.HtmlDecode(Regex.Replace(item.Title, "<[^>]*>", "")), 13.5, true);
            title.Height = 40;
            title.LineHeight = 19;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            info.Children.Add(title);
            var metaRight = !string.IsNullOrWhiteSpace(item.ViewTimeText)
                ? item.ViewTimeText
                : (!string.IsNullOrWhiteSpace(item.ViewCountText) ? $"{item.ViewCountText} 播放" : "");
            var meta = Text(string.IsNullOrWhiteSpace(metaRight) ? item.Author : $"{item.Author}  ·  {metaRight}", 11.5);
            meta.TextTrimming = TextTrimming.CharacterEllipsis;
            meta.MaxLines = 1;
            info.Children.Add(meta);

            var body = new StackPanel { Width = 272 };
            body.Children.Add(cover);
            body.Children.Add(info);

            var cardFrame = new Border
            {
                Child = body,
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                ClipToBounds = true
            };
            cardFrame[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
            cardFrame[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

            var button = new Button { Content = cardFrame, Margin = new Thickness(0, 0, 18, 20) };
            button.Classes.Add("video-card");
            ToolTip.SetTip(button, item.Title + " · 右键查看详情与评论");
            if (!item.IsLive) {
                var details = new MenuItem { Header = "详情 / 评论 / 点赞投币收藏" }; details.Click += (_,_) => OpenDetails(item.Bvid);
                button.ContextMenu = new ContextMenu { ItemsSource = new[] { details } };
            }
            button.Click += async (_, _) => await PlayVideoItemAsync(item);
            cards.Children.Add(button); _ = LoadCoverAsync(item.Cover, image, token);
        }
    }

    private async Task LoadCoverAsync(string url, Image image, CancellationToken token)
    {
        bool entered = false;
        try
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            if (url.StartsWith("//")) url = "https:" + url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return;
            await imageSlots.WaitAsync(token); entered = true;
            var bitmap = await Task.Run(async () =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                request.Headers.Referrer = new Uri("https://www.bilibili.com/");
                using var response = await images.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > 8_000_000) return null;
                using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var data = new MemoryStream(); var buffer = new byte[16384]; int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0) { if (data.Length + count > 8_000_000) return null; await data.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false); }
                token.ThrowIfCancellationRequested(); data.Position = 0;
                return Bitmap.DecodeToWidth(data, 528);
            }, token);
            if (bitmap is null) return;
            if (token.IsCancellationRequested || closed) { bitmap.Dispose(); return; }
            bitmaps.Add(bitmap); image.Source = bitmap;
        }
        catch (Exception) { /* A failed cover never blocks browsing. */ }
        finally { if (entered) imageSlots.Release(); }
    }

    private void ShowFolders(List<FavFolder>? folders)
    {
        if (folders is null || folders.Count == 0) { cards.Children.Add(Text("还没有收藏夹", 18)); return; }
        foreach (var folder in folders)
        {
            var row = new StackPanel { Spacing = 10, Width = 270, Margin = new Thickness(0, 0, 16, 18) };
            var b = new Button { Content = folder.Title, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(18) };
            b.Click += async (_, _) => { selectedFolderId = folder.Id; selectedFolderTitle = folder.Title; page = 1; await LoadPageAsync(); };
            row.Children.Add(b); row.Children.Add(FolderPlayButton(folder.Id, folder.Title)); cards.Children.Add(row);
        }
    }

    private Button FolderPlayButton(long id, string title)
    {
        var button = new Button { Content = "▶ 一键顺序播放", Margin = new Thickness(0, 0, 18, 12), Padding = new Thickness(14, 9) };
        button.Click += async (_, _) => await StartPlaybackAsync(null, id, title);
        return button;
    }

    private void OpenDetails(string bvid)
    {
        if (closed) return;
        if (detailWindows.TryGetValue(bvid, out var existing)) { existing.Activate(); return; }
        var window = new VideoDetailsWindow(api, bvid, OpenVideoAsync, () => ShowDownloads(bvid)); detailWindows[bvid] = window;
        window.Closed += (_,_) => detailWindows.Remove(bvid);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate(); window.Show(this); window.Activate();
    }
    private Task OpenVideoAsync(string bvid) => StartPlaybackAsync(bvid);
    private Task PlayVideoItemAsync(VideoItem item) => item.RoomId > 0 ? StartLiveAsync(item.RoomId, item.Title) : OpenVideoAsync(item.Bvid);

    private async Task StartLiveAsync(long roomId, string title)
    {
        if (openingPlayer) return; openingPlayer = true;
        LiveDanmakuBridge? liveBridge = null;
        string? path = null;
        try {
            status.Text = "正在获取直播地址…";
            var r = await api.GetLivePlayUrlAsync(roomId); if (!r.ok || string.IsNullOrEmpty(r.url)) throw new InvalidOperationException(r.err ?? "直播未开播");
            string helper = Path.Combine(AppContext.BaseDirectory, "BiliDeskPlayer"); if (!File.Exists(helper)) helper = Path.GetFullPath("native/build/BiliDeskPlayer");
            var dir = Path.Combine(AppPaths.DataDir, "Playback"); Directory.CreateDirectory(dir); path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json");
            var descriptor = new PlaybackDescriptor(title, r.url, null, "https://live.bilibili.com/", BiliDesk.Helpers.HttpDefaults.UserAgent,volume: Math.Clamp(SettingsStore.Instance.PlayerVolume,0,100),chromeHideSeconds: Math.Clamp(SettingsStore.Instance.PlayerChromeHideSeconds,0.5,8.0));
            liveBridge = new LiveDanmakuBridge(api, roomId);
            descriptor = liveBridge.Attach(descriptor);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write }; if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(path, options)) await JsonSerializer.SerializeAsync(stream, descriptor);
            var start = new ProcessStartInfo(helper) { UseShellExecute = false }; start.ArgumentList.Add(path);
            var process = Process.Start(start) ?? throw new InvalidOperationException("播放器启动失败");
            PlayerProcessManager.Track(process);
            playbackBridges.Add(liveBridge);
            _ = CleanupPlaybackAsync(process, path, liveBridge);
            liveBridge = null; path = null;
            status.Text = "已打开直播：" + title + " · 已接入实时弹幕，请保持主窗口开启";
        } catch (Exception ex) { liveBridge?.Dispose(); if (path is not null) File.Delete(path); status.Text = "直播打开失败：" + ex.Message; }
        finally { openingPlayer = false; }
    }

    private async Task StartPlaybackAsync(string? bvid, long? folderId = null, string? folderTitle = null)
    {
        if (openingPlayer) return;
        openingPlayer = true; status.Text = folderId.HasValue ? "正在创建收藏夹连播队列…" : "正在获取视频与播放地址…";
        PlaybackBridge? bridge = null; string? path = null;
        try
        {
            var session = PlaybackSession.ForApi(api, QualityPreference.RequestQn(SettingsStore.Instance.PreferredQualityQn), folderId, folderTitle);
            var descriptor = await session.StartAsync(bvid);
            bridge = new PlaybackBridge(
                session,
                video => { Dispatcher.UIThread.Post(() => OpenDetails(video)); return Task.CompletedTask; },
                () => DanmakuService.LoadAsync(api, session),
                (videoBvid, videoCid, ct) => SubtitleService.GetTracksAsync(api, videoBvid, videoCid, ct),
                (url, ct) => SubtitleService.GetCuesByUrlAsync(api, url, ct),
                api,
                mid => {
                    Dispatcher.UIThread.Post(async () => {
                        if (closed) return;
                        if (!IsVisible) Show();
                        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                        Activate();
                        featurePages ??= new FeaturePages(api, PlayVideoItemAsync, v => status.Text = v, OpenDetails);
                        await featurePages.ShowSpaceDialog(mid);
                    });
                    return Task.CompletedTask;
                });
            descriptor = bridge.Attach(descriptor);
            string helper = Path.Combine(AppContext.BaseDirectory, "BiliDeskPlayer");
            if (!File.Exists(helper)) helper = Path.GetFullPath("native/build/BiliDeskPlayer");
            if (!File.Exists(helper)) throw new FileNotFoundException("播放器组件尚未构建，请运行构建脚本。");
            string dir = Path.Combine(AppPaths.DataDir, "Playback"); Directory.CreateDirectory(dir);
            path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json");
            // Create private from the first byte (descriptor contains the IPC capability token).
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(path, options))
                await JsonSerializer.SerializeAsync(stream, descriptor);
            var info = new ProcessStartInfo(helper) { UseShellExecute = false }; info.ArgumentList.Add(path);
            var process = Process.Start(info) ?? throw new InvalidOperationException("播放器启动失败");
            PlayerProcessManager.Track(process);
            playbackBridges.Add(bridge);
            _ = CleanupPlaybackAsync(process, path, bridge);
            status.Text = "已打开：" + descriptor.title + (folderId.HasValue ? " · 收藏夹顺序连播，请保持主窗口开启" : " · 可在播放器中选择分 P / 合集");
            bridge = null; path = null;
        }
        catch (Exception ex) { bridge?.Dispose(); if (path is not null) File.Delete(path); status.Text = "播放失败：" + ex.Message; }
        finally { openingPlayer = false; }
    }

    private async Task CleanupPlaybackAsync(Process process, string path, IDisposable? bridge)
    {
        int pid = 0; try { pid = process.Id; } catch { }
        try { await process.WaitForExitAsync(); File.Delete(path); }
        catch { }
        finally { if (pid > 0) PlayerProcessManager.Untrack(pid); bridge?.Dispose(); if (bridge is not null) playbackBridges.Remove(bridge); process.Dispose(); }
    }

    private async Task RefreshAccountAsync()
    {
        if (!SessionManager.Instance.HasLogin) { login.Content = "扫码登录"; return; }
        var user = await api.GetUserStateAsync();
        login.Content = user.ok && user.data?.IsLogin == true ? user.data.Name : "已保存登录 · 点击管理";
    }

    private async Task ShowLoginAsync()
    {
        var dialog = new Window { Title = "哔哩哔哩登录", Width = 440, Height = 640, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var stack = new StackPanel { Margin = new Thickness(28), Spacing = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
        stack.Children.Add(Text("使用哔哩哔哩 App 扫码", 20, true));
        var qr = new Image { Width = 240, Height = 240 }; stack.Children.Add(qr);
        var message = Text("正在获取二维码…", 13); stack.Children.Add(message);
        var refresh = new Button { Content = "刷新二维码", HorizontalAlignment = HorizontalAlignment.Center }; stack.Children.Add(refresh);
        if (SessionManager.Instance.HasLogin)
        {
            var logout = new Button { Content = "退出当前账号", HorizontalAlignment = HorizontalAlignment.Center };
            logout.Click += (_, _) => { SessionManager.Instance.Clear(); login.Content = "扫码登录"; dialog.Close(); }; stack.Children.Add(logout);
        }
        using var cancel = new CancellationTokenSource(); Bitmap? qrBitmap = null; int qrGeneration = 0;
        var webLogin = new Button { Content = "官方网页登录 / 补全会话", HorizontalAlignment = HorizontalAlignment.Center }; stack.Children.Add(webLogin);
        webLogin.Click += async (_, _) => { webLogin.IsEnabled = false; ++qrGeneration; message.Text = "已打开官方网页登录窗口…"; try { if (await MacWebLogin.OpenAsync()) { await RefreshAccountAsync(); dialog.Close(); } else message.Text = "已关闭网页登录，可刷新二维码继续"; } catch (Exception ex) { message.Text = "网页登录失败：" + ex.Message; } finally { webLogin.IsEnabled = true; refresh.IsEnabled = true; } };
        dialog.Content = MacTheme.WrapDialog(dialog, new ScrollViewer { Content = stack });
        dialog.Closed += (_, _) => { cancel.Cancel(); qrBitmap?.Dispose(); };
        async Task Generate()
        {
            var version = ++qrGeneration; refresh.IsEnabled = false; message.Text = "正在获取二维码…";
            try
            {
                var result = await PassportService.Instance.CreateQrAsync();
                if (cancel.IsCancellationRequested || version != qrGeneration) return;
                if (!result.ok || result.url is null || result.key is null) { message.Text = result.err; return; }
                using var generator = new QRCodeGenerator(); using var data = generator.CreateQrCode(result.url, QRCodeGenerator.ECCLevel.M); using var code = new PngByteQRCode(data);
                using var stream = new MemoryStream(code.GetGraphic(8)); qrBitmap?.Dispose(); qrBitmap = new Bitmap(stream); qr.Source = qrBitmap;
                message.Text = "等待扫码，请在手机端确认登录";
                refresh.IsEnabled = true;
                while (!cancel.IsCancellationRequested && version == qrGeneration)
                {
                    await Task.Delay(2000, cancel.Token);
                    var state = await PassportService.Instance.PollQrAsync(result.key);
                    if (cancel.IsCancellationRequested || version != qrGeneration) return;
                    if (state.state == QrLoginState.Success)
                    {
                        if (state.cookies is null || !state.cookies.ContainsKey("SESSDATA")) { message.Text = "登录响应缺少会话信息，请重新扫码"; return; }
                        SessionManager.Instance.UpdateFromCookies(state.cookies); await RefreshAccountAsync(); dialog.Close(); return;
                    }
                    if (state.state == QrLoginState.Expired) { message.Text = "二维码已过期，请刷新"; return; }
                    message.Text = state.state == QrLoginState.Scanned ? "扫描成功，请在手机端确认" : state.message ?? "等待扫码，请在手机端确认登录";
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!cancel.IsCancellationRequested) message.Text = "登录失败：" + ex.Message; }
            finally { if (!cancel.IsCancellationRequested && version == qrGeneration) refresh.IsEnabled = true; }
        }
        refresh.Click += async (_, _) => await Generate(); dialog.Opened += async (_, _) => await Generate();
        await dialog.ShowDialog(this);
    }

    private async Task CheckUpdatesAsync()
    {
        var settings = SettingsStore.Instance; if (!settings.AutoCheckUpdate || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BILIDESK_SCREENSHOT"))) return;
        try {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) }; var found = await new MacUpdateService(http).CheckAsync(settings.MacUpdateRepository,settings.MacUpdateChannel);
            if (closed || !found.Available || found.Version == settings.SkippedVersion || found.ReleaseUrl is null) return;
            var prompt = new Window { Title = "Mac 更新",Width = 490,Height = 235,WindowStartupLocation = WindowStartupLocation.CenterOwner }; var body = new StackPanel { Margin = new Thickness(22),Spacing = 14 }; body.Children.Add(Text(found.Message));
            var open = new Button { Content = "打开 GitHub 发布页" }; open.Click += (_,_) => { Process.Start(new ProcessStartInfo(found.ReleaseUrl) { UseShellExecute = true }); prompt.Close(); }; body.Children.Add(open);
            var skip = new Button { Content = "跳过此版本" }; skip.Click += (_,_) => { settings.SkippedVersion = found.Version; settings.Save(); prompt.Close(); }; body.Children.Add(skip); prompt.Content = MacTheme.Wrap(new ScrollViewer { Content = body }); await prompt.ShowDialog(this);
        } catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
    }

    private void ShowSettings()
    {
        var dialog = new SettingsWindow(api); _ = dialog.ShowDialog(this);
    }

    private async Task CaptureIfRequestedAsync()
    {
        var path = Environment.GetEnvironmentVariable("BILIDESK_SCREENSHOT"); if (string.IsNullOrWhiteSpace(path)) return;
        Window target = this;
        var capture = Environment.GetEnvironmentVariable("BILIDESK_CAPTURE_WINDOW");
        if (capture == "settings") target = new SettingsWindow(api);
        else if (capture == "downloads") { downloads ??= DownloadManager.ForApi(api); target = new DownloadsWindow(api,downloads); }
        else if (capture == "details") target = new VideoDetailsWindow(api,"BV1TgN8zdEim",OpenVideoAsync,() => ShowDownloads());
        if (target != this) target.Show(this);
        await Task.Delay(3500);
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)target.Width, (int)target.Height), new Vector(96, 96));
        bitmap.Render(target); bitmap.Save(path); if (target != this) target.Close(); Close();
    }
}
