using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BiliDesk.Models;
using BiliDesk.Services;
using QRCoder;

namespace BiliDesk.Mac;

public sealed class MainWindow : Window
{
    private readonly ApiClient api = new();
    private readonly TextBlock heading = Text("首页", 28, true);
    private readonly TextBlock status = Text("正在连接哔哩哔哩…", 12);
    private readonly CardWallPanel cards = new() { MinCardWidth = 228, ColumnGap = 16, RowGap = 18 };
    private readonly SkeletonHost mainSpinner = new();
    private readonly TextBlock wallEndStatus = Text("", 12.5);
    private readonly StackPanel scrollInner = new() { Spacing = 14, Margin = new Thickness(0, 0, 8, 90) };
    private readonly ScrollViewer scroll;
    private readonly ToastHost toastHost = new();

    private readonly StackPanel searchSortBar = new() { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    private readonly Button sortComprehensive = new() { Content = "综合排序", Padding = new Thickness(12, 5) };
    private readonly Button sortLatest = new() { Content = "最新发布", Padding = new Thickness(12, 5) };
    private SearchVideoOrder searchOrder = SearchVideoOrder.Comprehensive;

    // History Video / Live sub-tabs
    private readonly StackPanel historyKindBar = new() { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    private readonly Button historyVideoTab = new() { Content = "视频历史", Padding = new Thickness(12, 5) };
    private readonly Button historyLiveTab = new() { Content = "直播历史", Padding = new Thickness(12, 5) };
    private bool historyLiveMode;

    // Favorites horizontal folder pill bar
    private readonly WrapPanel favFolderBar = new() { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8, IsVisible = false };
    private List<FavFolder> cachedFavFolders = new();

    // Inline edit-mode bar (History / Favorites / WatchLater)
    private readonly StackPanel editBar = new() { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    private readonly Button editToggleBtn = new() { Content = "批量编辑", Padding = new Thickness(12, 5) };
    private readonly Button editSelectAllBtn = new() { Content = "全选可见", Padding = new Thickness(10, 5), IsVisible = false };
    private readonly Button editDeleteBtn = new() { Content = "删除选中 (0)", Padding = new Thickness(12, 5), IsVisible = false };
    private readonly Button editClearAllBtn = new() { Content = "清空全部", Padding = new Thickness(10, 5), IsVisible = false };
    private bool editMode;

    // Filter popover
    private Border? filterPopover;
    private Border? filterToggleWrap;

    // Inline embedded host (UP Space / Bangumi Detail)
    private readonly Grid embeddedHost = new() { IsVisible = false, RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12 };
    private readonly TextBlock embeddedTitle = Text("", 20, true);
    private readonly ContentControl embeddedBody = new();

    private List<VideoItem> visibleItems = new();
    private int searchKindIndex;
    private readonly Dictionary<string, Control> featurePageCache = new(StringComparer.Ordinal);
    private Border? authorNavRail;
    private readonly Dictionary<string, (Button Btn, TextBlock Label, Border Indicator)> authorNavButtons = new();
    private bool authorRailCompact;
    private string lastHomeTab = "热门";
    private Border? partitionScrim;
    private Border? partitionPanel;
    private PartitionItem? selectedPartition;
    private Border? authorSearchScrim;
    private Border? authorSearchCard;
    private TextBox? authorSearchInput;
    private Border? authorSearchRing;
    private Border? authorSearchDropdown;
    private WrapPanel? authorSearchHistoryWrap;
    private StackPanel? authorSearchHistorySection;
    private StackPanel? authorSuggestSection;
    private StackPanel? authorSuggestList;
    private TextBlock? authorSuggestStatus;
    private StackPanel? authorHotSection;
    private StackPanel? authorHotLeft;
    private StackPanel? authorHotRight;
    private TextBlock? authorHotStatus;
    private bool authorHotLoaded;
    private CancellationTokenSource? suggestCts;
    private int suggestGen;
    private readonly List<Button> authorScopeButtons = new();
    private Button? authorSubBackBtn;
    private Button? authorFollowingsChip;
    private StackPanel? floatingQuickBar;
    private readonly Border quickAction = new();
    private readonly Border scrollTopAction;
    private Button? authorThemeButton;
    private DayNightIcon? authorThemeIcon;
    private readonly ContentControl dynamicHost = new() { IsVisible = false };
    private readonly ThemeRevealOverlay themeRevealOverlay = new();
    private Control? wrappedRoot;
    private Grid? windowStage;
    private UserState? cachedUser;
    private Bitmap? cachedUserAvatar;
    private readonly StackPanel subTabBar = new() { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 2) };
    private readonly TextBlock greetingText = Text("", 13);

    private static readonly (string Key, string Label)[] AuthorHomeTabs = { ("推荐", "推荐"), ("热门", "热门"), ("排行榜", "排行榜"), ("直播", "直播"), ("番剧", "追番") };

    private CancellationTokenSource pageCancellation = new();
    private string section = "热门";
    private string keyword = "";
    private int page = 1;
    private int generation;
    private int listRevision;
    private bool loadingMore;
    private bool hasMorePages;
    private readonly HashSet<string> renderedKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool openingPlayer;
    private bool closed;
    private long? selectedFolderId;
    private string selectedFolderTitle = "";
    private long? lastSelectedFavFolderId;
    private string lastSelectedFavFolderTitle = "";
    private (long ViewAt, long Max) liveHistoryCursor;
    private sealed record SavedUserListSnapshot(List<VideoItem> Items, bool HasMore, int Page, double ScrollY, (long ViewAt, long Max) LiveCursor = default);
    private readonly Dictionary<string, SavedUserListSnapshot> userListSnapshots = new(StringComparer.Ordinal);
    private int activeSilentRefreshGen = -1;
    private readonly List<IDisposable> playbackBridges = new();
    private FeaturePages? featurePages;
    private readonly Dictionary<string, VideoDetailsWindow> detailWindows = new();
    private DownloadManager? downloads;
    private DownloadsWindow? downloadsWindow;

    private FeaturePages EnsureFeaturePages() => featurePages ??= new FeaturePages(
        api,
        PlayVideoItemAsync,
        NotifyToast,
        OpenDetails,
        ShowEmbedded,
        NavigateFromChildAsync,
        bvid => ShowDownloads(bvid),
        SaveImageAsync,
        ShowAccountDialogAsync);

    private void NotifyToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        bool isErr = message.Contains("失败") || message.Contains("错误") || message.Contains("拦截");
        if (isErr) AppLogger.Warn("UI", message);
        else AppLogger.Info("UI", message);
        toastHost.Show(message, isErr);
    }

    private async Task SaveImageAsync(string url, string name)
    {
        try
        {
            var dest = await CoverLoader.SaveImageWithPickerAsync(this, url, name);
            if (!string.IsNullOrEmpty(dest)) NotifyToast("图片已保存");
        }
        catch (Exception ex) { NotifyToast("保存图片失败：" + ex.Message); }
    }

    private async Task NavigateFromChildAsync(string targetSection, long? folderId, string? folderTitle)
    {
        SaveCurrentUserListSnapshot();
        CloseEmbedded();
        if (targetSection == "下载") { ShowDownloads(); return; }
        if (targetSection == "消息") featurePageCache.Remove("消息");
        section = targetSection;
        if (targetSection == "收藏")
        {
            selectedFolderId = folderId ?? lastSelectedFavFolderId;
            selectedFolderTitle = folderId.HasValue ? (folderTitle ?? "") : lastSelectedFavFolderTitle;
        }
        else
        {
            selectedFolderId = folderId;
            selectedFolderTitle = folderTitle ?? "";
        }
        page = 1;
        await LoadPageAsync(forceRefresh: false);
    }

    private void ShowDownloads(string? bvid = null)
    {
        downloads ??= DownloadManager.ForApi(api);
        if (bvid is null && downloadsWindow is not null) { downloadsWindow.Activate(); return; }
        var window = new DownloadsWindow(api, downloads, bvid);
        if (bvid is null) { downloadsWindow = window; window.Closed += (_, _) => downloadsWindow = null; }
        window.Show(this);
    }

    private void ShowEmbedded(string title, Control view)
    {
        embeddedTitle.Text = title;
        embeddedBody.Content = view;
        embeddedHost.IsVisible = true;
    }

    private bool IsInteractiveControl(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
        {
            if (v is Button or TextBox or ToggleSwitch or Slider or ScrollBar or ComboBox or MenuBase or MenuItem or SelectingItemsControl or RichEmoteInputBox)
                return true;
            if (v == authorSearchInput || v == authorSearchDropdown || v == partitionPanel || v == filterPopover)
                return true;
        }
        return false;
    }

    private void CloseEmbedded()
    {
        bool wasVisible = embeddedHost.IsVisible;
        embeddedHost.IsVisible = false;
        embeddedBody.Content = null;
        RefreshSubscriptionsIfNeeded();
        if (wasVisible) TriggerSilentReturnRefresh();
    }

    private void TriggerSilentReturnRefresh()
    {
        if (closed || embeddedHost.IsVisible || editMode) return;
        if (section is "历史" or "收藏" or "稍后再看")
        {
            _ = RefreshActiveUserListSilentlyAsync(generation, pageCancellation.Token);
        }
        else if (section == "我的" && dynamicHost.Content is Control view && view.Tag is Func<Task> refreshMine)
        {
            _ = refreshMine();
        }
    }

    private void RefreshSubscriptionsIfNeeded()
    {
        if (!closed && section == "订阅合集" && !embeddedHost.IsVisible && subscriptionVersion != api.CollectionVersion)
            _ = LoadPageAsync(forceRefresh: true);
    }

    internal IActivatableLifetime? ActivationLifetime { get; init; }
    internal MacStatusItem? StatusItem { get; set; }
    internal bool CanHideToTray => StatusItem?.IsVisible == true;

    internal void HideToTray()
    {
        if (CanHideToTray && !closed && IsVisible) Hide();
    }

    internal void ShowMainWindow()
    {
        if (closed) return;
        ActivationLifetime?.TryLeaveBackground();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void InstallWindowMenus()
    {
        var root = new NativeMenu();
        NativeMenu Submenu(string title)
        {
            var menu = new NativeMenu();
            root.Items.Add(new NativeMenuItem(title) { Menu = menu });
            return menu;
        }

        static NativeMenuItem Add(NativeMenu menu, string title, Action run, Key? key = null,
            KeyModifiers extra = KeyModifiers.None)
        {
            var item = new NativeMenuItem(title);
            if (key.HasValue) item.Gesture = new KeyGesture(key.Value, KeyModifiers.Meta | extra);
            item.Click += (_, _) => run();
            menu.Items.Add(item);
            return item;
        }

        var file = Submenu("文件");
        Add(file, "打开链接 / BV 号…", () => FocusSearch(openLink: true), Key.O);
        Add(file, "刷新当前页", () => _ = LoadPageAsync(forceRefresh: true), Key.R);
        file.Items.Add(new NativeMenuItemSeparator());
        Add(file, "关闭窗口", Close, Key.W);

        var edit = Submenu("编辑");
        // Resolve focus again on invocation: a shortcut need not open the menu first.
        void Edit(string title, Key key, Func<TextBox, bool> canRun, Action<TextBox> run,
            KeyModifiers extra = KeyModifiers.None)
        {
            var item = Add(edit, title, () =>
            {
                if (FocusManager?.GetFocusedElement() is TextBox box && canRun(box)) run(box);
            }, key, extra);
            edit.NeedsUpdate += (_, _) =>
                item.IsEnabled = FocusManager?.GetFocusedElement() is TextBox box && canRun(box);
        }
        Edit("撤销", Key.Z, b => !b.IsReadOnly && b.CanUndo, b => b.Undo());
        Edit("重做", Key.Z, b => !b.IsReadOnly && b.CanRedo, b => b.Redo(), KeyModifiers.Shift);
        edit.Items.Add(new NativeMenuItemSeparator());
        Edit("剪切", Key.X, b => b.CanCut, b => b.Cut());
        Edit("拷贝", Key.C, b => b.CanCopy, b => b.Copy());
        Edit("粘贴", Key.V, b => b.CanPaste, b => b.Paste());
        Edit("全选", Key.A, b => !string.IsNullOrEmpty(b.Text), b => b.SelectAll());

        var view = Submenu("显示");
        Add(view, "首页", () => _ = SwitchSectionAsync(lastHomeTab), Key.D1);
        Add(view, "动态", () => _ = SwitchSectionAsync("动态"), Key.D2);
        Add(view, "我的", () => _ = SwitchSectionAsync("我的"), Key.D3);
        Add(view, "搜索", () => FocusSearch(openLink: false), Key.F);
        view.Items.Add(new NativeMenuItemSeparator());
        var fullscreen = Add(view, "进入全屏", () =>
            WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen,
            Key.F, KeyModifiers.Control);
        view.NeedsUpdate += (_, _) =>
            fullscreen.Header = WindowState == WindowState.FullScreen ? "退出全屏" : "进入全屏";

        var window = Submenu("窗口");
        Add(window, "最小化", () => WindowState = WindowState.Minimized, Key.M);
        Add(window, "缩放", ToggleZoom);
        window.Items.Add(new NativeMenuItemSeparator());
        var hide = Add(window, "收进菜单栏", HideToTray);
        window.NeedsUpdate += (_, _) => hide.IsEnabled = CanHideToTray;
        Add(window, "显示主窗口", ShowMainWindow);

        var help = Submenu("帮助");
        Add(help, "问题反馈…", MacStatusItem.OpenFeedback);
        Add(help, "访问 GitHub 项目主页", () => MacStatusItem.OpenExternalUrl(MacStatusItem.RepoUrl));
        NativeMenu.SetMenu(this, root);
    }

    private void ToggleZoom() =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void FocusSearch(bool openLink)
    {
        CloseEmbedded();
        if (authorSearchCard?.IsVisible != true) _ = SwitchSectionAsync(lastHomeTab);
        // History searches bypass BiliInputRouter; always resolve links in video mode.
        if (openLink) SetSearchKind(0);
        if (authorSearchInput is not { } input) return;
        if (input.IsFocused) ExpandAuthorSearch();
        else input.Focus();
        input.SelectAll();
    }

    private sealed record Visit(string Section, string Query, int Kind, long? Folder, string Title,
        PartitionItem? Partition, SearchVideoOrder Order, bool Live);
    private readonly Stack<Visit> backVisits = new(), forwardVisits = new();
    private Visit? currentVisit;
    private Button? compactScope;

    private async void NavigateSide(bool back)
    {
        if (back)
        {
            if (partitionPanel?.IsVisible == true) { HidePartitionFlyout(); return; }
            if (authorSearchDropdown?.IsVisible == true) { CollapseAuthorSearch(); return; }
            if (filterPopover?.IsVisible == true) { filterPopover.IsVisible = false; return; }
            if (editMode) { SetEditMode(false); return; }
        }
        if (embeddedHost.IsVisible) { if (back) CloseEmbedded(); return; }
        if (!SettingsStore.Instance.EnableMouseSideKeyPageNav) return;
        var from = back ? backVisits : forwardVisits;
        if (currentVisit == null || !from.TryPop(out var visit)) return;
        (back ? forwardVisits : backVisits).Push(currentVisit);
        CollapseAuthorSearch();
        HidePartitionFlyout();
        currentVisit = visit;
        (section, keyword, int kind, selectedFolderId, selectedFolderTitle, selectedPartition, searchOrder, historyLiveMode) = visit;
        SetSearchKind(kind);
        if (authorSearchInput != null) authorSearchInput.Text = keyword;
        page = 1;
        await LoadPageAsync();
    }

    public MainWindow()
    {
        MouseNavigation.Bind(this, NavigateSide);
        Title = "BiliDesk · Mac";
        MinWidth = 880; MinHeight = 600;
        var winSettings = SettingsStore.Instance;
        PixelPoint? savedPos = winSettings.MainWindowX is int wx && winSettings.MainWindowY is int wy ? new(wx, wy) : null;
        var targetScreen = savedPos is { } wp ? Screens.ScreenFromPoint(wp) ?? Screens.Primary : Screens.Primary;
        double startWidth = Math.Clamp(winSettings.MainWindowWidth, MinWidth, 16384);
        double startHeight = Math.Clamp(winSettings.MainWindowHeight, MinHeight, 16384);
        bool restoreMaximized = winSettings.MainWindowMaximized;
        if (targetScreen is not null)
        {
            var area = targetScreen.WorkingArea;
            var scale = Math.Max(1.0, targetScreen.Scaling);
            double maxW = area.Width / scale;
            double maxH = area.Height / scale;
            // Heal previously polluted saved Normal bounds that filled the entire working area when maximized.
            if (restoreMaximized && startWidth >= maxW - 4 && startHeight >= maxH - 4)
            {
                startWidth = 1280;
                startHeight = 840;
            }
            startWidth = Math.Max(MinWidth, Math.Min(startWidth, maxW));
            startHeight = Math.Max(MinHeight, Math.Min(startHeight, maxH));
            Width = startWidth;
            Height = startHeight;
            if (savedPos is { } pos)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = new PixelPoint(
                    Math.Clamp(pos.X, area.X, Math.Max(area.X, area.Right - (int)Math.Ceiling(startWidth * scale))),
                    Math.Clamp(pos.Y, area.Y, Math.Max(area.Y, area.Bottom - (int)Math.Ceiling(startHeight * scale))));
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
        }
        else
        {
            Width = startWidth;
            Height = startHeight;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        bool placementReady = false;
        void RememberMainWindowPlacement()
        {
            if (!placementReady || WindowState is WindowState.Minimized or WindowState.FullScreen) return;
            winSettings.MainWindowMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal && Bounds.Width >= MinWidth && Bounds.Height >= MinHeight)
            {
                winSettings.MainWindowWidth = Math.Round(Bounds.Width);
                winSettings.MainWindowHeight = Math.Round(Bounds.Height);
                winSettings.MainWindowX = Position.X;
                winSettings.MainWindowY = Position.Y;
            }
            winSettings.SaveDebounced(350);
        }
        Opened += (_, _) =>
        {
            if (restoreMaximized && WindowState == WindowState.Normal)
                WindowState = WindowState.Maximized;
            placementReady = true;
        };
        SizeChanged += (_, _) => RememberMainWindowPlacement();
        PositionChanged += (_, _) => RememberMainWindowPlacement();
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) RememberMainWindowPlacement(); };
        Closing += (_, _) => { RememberMainWindowPlacement(); winSettings.Flush(); };
        MacTheme.StyleWindow(this, extendTitleBar: true);
        MacTheme.Changed += RefreshNavPalette;
        FilterService.Instance.Changed += ApplyFilterToCurrentWall;
        VideoCardControl.PreviewShotFetcher = async (bvid, ct) => (await api.GetVideoShotByBvidAsync(bvid, ct)).info;

        searchKindIndex = Math.Clamp(SettingsStore.Instance.LastSearchKind, 0, 3);
        FontFamily = new FontFamily("PingFang SC, -apple-system, Helvetica Neue, Arial");

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };

        // Left NavRail (upstream/BiliDesk MainWindow.xaml faithful layout)
        authorNavRail = BuildAuthorNavRail();
        root.Children.Add(authorNavRail);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty) UpdateAuthorRailResponsive();
        };

        // ---- MAIN STAGE ----
        var main = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Margin = new Thickness(28, 30, 24, 8) };
        Grid.SetColumn(main, 1); root.Children.Add(main);

        // Header / sub-tabs / filter bars
        var intro = new StackPanel { Spacing = 6, Margin = new Thickness(0, 0, 0, 12) };
        sortComprehensive.Classes.Add("glass-chip");
        sortLatest.Classes.Add("glass-chip");
        sortComprehensive.Click += async (_, _) => { if (searchOrder != SearchVideoOrder.Comprehensive) { searchOrder = SearchVideoOrder.Comprehensive; page = 1; await LoadPageAsync(forceRefresh: true); } };
        sortLatest.Click += async (_, _) => { if (searchOrder != SearchVideoOrder.Latest) { searchOrder = SearchVideoOrder.Latest; page = 1; await LoadPageAsync(forceRefresh: true); } };
        searchSortBar.Children.Add(sortComprehensive);
        searchSortBar.Children.Add(sortLatest);

        historyVideoTab.Classes.Add("glass-chip");
        historyLiveTab.Classes.Add("glass-chip");
        historyVideoTab.Click += async (_, _) => { if (historyLiveMode) { historyLiveMode = false; page = 1; await LoadPageAsync(forceRefresh: true); } };
        historyLiveTab.Click += async (_, _) => { if (!historyLiveMode) { historyLiveMode = true; page = 1; await LoadPageAsync(forceRefresh: true); } };
        historyKindBar.Children.Add(historyVideoTab);
        historyKindBar.Children.Add(historyLiveTab);

        editToggleBtn.Classes.Add("glass-chip");
        editSelectAllBtn.Classes.Add("glass-chip");
        editDeleteBtn.Classes.Add("danger-btn");
        editClearAllBtn.Classes.Add("danger-btn");
        editToggleBtn.Click += (_, _) => SetEditMode(!editMode);
        editSelectAllBtn.Click += (_, _) => ToggleSelectAllCards();
        editDeleteBtn.Click += async (_, _) => await DeleteSelectedCardsAsync();
        editClearAllBtn.Click += async (_, _) => await ClearCurrentListAsync();
        editBar.Children.Add(editToggleBtn);
        editBar.Children.Add(editSelectAllBtn);
        editBar.Children.Add(editDeleteBtn);
        editBar.Children.Add(editClearAllBtn);

        authorSubBackBtn = new Button { Content = "← 返回", Padding = new Thickness(10, 5), Margin = new Thickness(0, 0, 4, 2), VerticalAlignment = VerticalAlignment.Bottom, IsVisible = false };
        authorSubBackBtn.Classes.Add("glass-chip");
        authorSubBackBtn.Click += async (_, _) =>
        {
            string backTarget = section is "历史" or "收藏" or "稍后再看" or "关注" ? "我的" : lastHomeTab;
            await SwitchSectionAsync(backTarget);
        };
        authorFollowingsChip = new Button { Content = "关注 UP 列表 →", Padding = new Thickness(11, 5), Margin = new Thickness(6, 0, 0, 2), VerticalAlignment = VerticalAlignment.Bottom, IsVisible = false };
        authorFollowingsChip.Classes.Add("glass-chip");
        authorFollowingsChip.Click += async (_, _) => await SwitchSectionAsync("关注");

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Bottom };
        titleRow.PointerPressed += (_, e) => { if (e.Source == titleRow && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        greetingText.VerticalAlignment = VerticalAlignment.Top;
        greetingText.Margin = new Thickness(0, 2, 0, 0);
        greetingText.LineHeight = 18;
        greetingText.MaxLines = 2;
        titleRow.Children.Add(authorSubBackBtn);
        titleRow.Children.Add(heading);
        titleRow.Children.Add(greetingText);
        titleRow.Children.Add(authorFollowingsChip);
        intro.Children.Add(titleRow);
        intro.Children.Add(subTabBar);
        intro.Children.Add(searchSortBar);
        intro.Children.Add(historyKindBar);
        intro.Children.Add(favFolderBar);
        intro.Children.Add(editBar);
        Grid.SetRow(intro, 0); main.Children.Add(intro);

        wallEndStatus.HorizontalAlignment = HorizontalAlignment.Center;
        scrollInner.Children.Add(cards);
        scrollInner.Children.Add(mainSpinner);
        scrollInner.Children.Add(wallEndStatus);
        scroll = new ScrollViewer { Content = scrollInner, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        scroll.ScrollChanged += (_, _) =>
        {
            SaveCurrentUserListScrollOnly();
            _ = MaybeLoadMoreAsync();
        };
        Grid.SetRow(scroll, 1); main.Children.Add(scroll);
        Grid.SetRow(dynamicHost, 1); main.Children.Add(dynamicHost);

        // Filter Popover + Bottom-right 5-button Floating Action Bar
        filterPopover = BuildFilterPopover();
        Grid.SetRow(filterPopover, 1);
        main.Children.Add(filterPopover);

        floatingQuickBar = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 10, 12)
        };
        scrollTopAction = FeaturePages.MakeFloatingSquareBtn("回到顶部", "M12 19V5M6 11L12 5L18 11", () => { scroll.Offset = default; return Task.CompletedTask; });
        quickAction.Child = scrollTopAction;
        floatingQuickBar.Children.Add(quickAction);
        floatingQuickBar.Children.Add(FeaturePages.MakeFloatingSquareBtn("刷新当前页面", "M20 12A8 8 0 1 1 17.6 6.3M20 4V9H15", () => LoadPageAsync(forceRefresh: true)));

        // Floating Theme toggle (#3)
        authorThemeIcon = new DayNightIcon();
        authorThemeIcon.Bind(DayNightIcon.StrokeBrushProperty, new Avalonia.Data.Binding("Foreground")
        {
            RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) }
        });
        authorThemeButton = new Button
        {
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = authorThemeIcon
        };
        authorThemeButton.Classes.Add("floating-square-btn");
        authorThemeButton[!ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
        authorThemeButton.PointerEntered += (_, _) => authorThemeIcon?.SetHovered(true);
        authorThemeButton.PointerExited += (_, _) => authorThemeIcon?.SetHovered(false);
        authorThemeButton.Click += (_, _) => ToggleDayNightAnimated(authorThemeButton);
        var themeBtnWrap = new Border
        {
            Width = 38, Height = 38, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1),
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 14, OffsetY = 4, Color = Color.Parse("#2B000000") }),
            Child = authorThemeButton
        };
        themeBtnWrap[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        themeBtnWrap[!Border.BorderBrushProperty] = new DynamicResourceExtension("GlassSidebarBorder");
        floatingQuickBar.Children.Add(themeBtnWrap);

        // Floating B站消息 button (exact upstream MessageIconGeometry, #4)
        floatingQuickBar.Children.Add(FeaturePages.MakeFloatingSquareBtn(
            "B 站消息（私信）",
            "M4.6,2.9 H15.4 A2.6,2.6 0 0 1 18.1,5.5 V14.5 A2.6,2.6 0 0 1 15.4,17.1 H4.6 A2.6,2.6 0 0 1 2,14.5 V5.5 A2.6,2.6 0 0 1 4.6,2.9 Z M3.1,6.4 L9.5,10.9 C9.8,11.1 10.2,11.1 10.5,10.9 L16.9,6.4",
            () => SwitchSectionAsync("消息")));

        filterToggleWrap = FeaturePages.MakeFloatingSquareBtn("屏蔽内容（按标题 / UP 主）", "M3 5H21L14 13V19L10 21V13Z", () =>
        {
            if (filterPopover is not null) filterPopover.IsVisible = !filterPopover.IsVisible;
            return Task.CompletedTask;
        });
        floatingQuickBar.Children.Add(filterToggleWrap);
        Grid.SetRow(floatingQuickBar, 1);
        main.Children.Add(floatingQuickBar);

        // Top-Center Expanding Search Card (matches upstream HomePage SearchCard)
        (authorSearchScrim, authorSearchCard) = BuildAuthorSearchCard();
        Grid.SetRowSpan(authorSearchScrim, 2);
        Grid.SetRowSpan(authorSearchCard, 2);
        main.Children.Add(authorSearchScrim);
        main.Children.Add(authorSearchCard);
        greetingText.TextTrimming = TextTrimming.CharacterEllipsis;
        greetingText.TextWrapping = TextWrapping.Wrap;
        main.LayoutUpdated += (_, _) =>
        {
            if (!greetingText.IsVisible || greetingText.TranslatePoint(default, main) is not { } origin) return;
            double edge = authorSearchCard.IsVisible ? authorSearchCard.Bounds.Left : main.Bounds.Width;
            double limit = Math.Max(0, Math.Floor(edge - origin.X - 16));
            if (greetingText.MaxWidth != limit) greetingText.MaxWidth = limit;
        };

        // Inline Embedded Page Host (covers intro + content inside main column with Back bar)
        var backBtn = new Button { Content = "← 返回", Padding = new Thickness(12, 6) };
        backBtn.Click += (_, _) => CloseEmbedded();
        var embHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        embHeader.Children.Add(backBtn);
        embHeader.Children.Add(embeddedTitle);
        embeddedHost.Children.Add(embHeader);
        Grid.SetRow(embeddedBody, 1);
        embeddedHost.Children.Add(embeddedBody);
        var embeddedOverlay = new Border
        {
            Padding = new Thickness(4, 2, 0, 0),
            Child = embeddedHost,
            IsVisible = false
        };
        embeddedOverlay[!Border.BackgroundProperty] = new DynamicResourceExtension("PageBackground");
        embeddedHost.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) embeddedOverlay.IsVisible = embeddedHost.IsVisible;
        };
        Grid.SetRow(embeddedOverlay, 0);
        Grid.SetRowSpan(embeddedOverlay, 2);
        main.Children.Add(embeddedOverlay);

        // Upstream 3-Column Partition Flyout (opened from Author BrandLogo)
        (partitionScrim, partitionPanel) = BuildPartitionFlyout();
        Grid.SetColumnSpan(partitionScrim, 2);
        Grid.SetColumnSpan(partitionPanel, 2);
        root.Children.Add(partitionScrim);
        root.Children.Add(partitionPanel);

        // Keyboard / Mouse side-button back support
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (partitionPanel?.IsVisible == true) { HidePartitionFlyout(); e.Handled = true; }
                else if (authorSearchDropdown?.IsVisible == true) { CollapseAuthorSearch(); e.Handled = true; }
                else if (filterPopover?.IsVisible == true) { filterPopover.IsVisible = false; e.Handled = true; }
                else if (embeddedHost.IsVisible) { CloseEmbedded(); e.Handled = true; }
                else if (editMode) { SetEditMode(false); e.Handled = true; }
            }
        };
        PointerPressed += (_, e) =>
        {
            var pt = e.GetCurrentPoint(this);
            var props = pt.Properties;
            if (props.IsXButton1Pressed || props.IsXButton2Pressed) return; // handled by MouseNavigation
            if (!e.Handled && props.IsLeftButtonPressed && pt.Position.Y <= 78 && !IsInteractiveControl(e.Source))
            {
                if (e.ClickCount == 2)
                {
                    ToggleZoom();
                    e.Handled = true;
                }
                else
                {
                    BeginMoveDrag(e);
                }
            }
        };

        // Wire status updates → AppLogger + ToastHost
        status.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBlock.TextProperty) return;
            var msg = status.Text;
            if (string.IsNullOrWhiteSpace(msg) || msg == "正在加载…" || msg == "正在连接哔哩哔哩…") return;
            if (msg.Contains("失败") || msg.Contains("错误") || msg.Contains("拦截"))
            {
                AppLogger.Warn("UI", msg);
                toastHost.Show(msg, isError: true);
            }
            else
            {
                AppLogger.Info("UI", msg);
                if (!msg.StartsWith("已加载 ") && !msg.EndsWith("由对应页面加载"))
                    toastHost.Show(msg, isError: false);
            }
        };

        wrappedRoot = MacTheme.Wrap(root);
        windowStage = new Grid();
        windowStage.Children.Add(wrappedRoot);
        windowStage.Children.Add(toastHost);
        windowStage.Children.Add(themeRevealOverlay);
        Content = windowStage;

        Opened += async (_, _) =>
        {
            if (!SettingsStore.Instance.OnboardingSeen && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BILIDESK_SCREENSHOT")))
                await new OnboardingWindow().ShowDialog(this);
            // Wire real screen resolution for anti-bot ExClimbWuzhi fingerprint
            ApiClient.ScreenResolutionProvider = () =>
            {
                try
                {
                    if (Screens.Primary is { Bounds: var b } && b.Width > 0 && b.Height > 0)
                        return $"{b.Width}x{b.Height}";
                }
                catch { }
                return "1920x1080";
            };

            var initial = Environment.GetEnvironmentVariable("BILIDESK_START_SECTION");
            if (initial == "设置" || FeaturePages.Sections.Contains(initial)) section = initial!;
            await LoadPageAsync(forceRefresh: true);
            await RefreshAccountAsync();
            _ = WarmupRiskCookiesAsync();
            _ = Task.Run(async () => { await Task.Delay(6000); await Dispatcher.UIThread.InvokeAsync(CheckUpdatesAsync); });
            await CaptureIfRequestedAsync();
        };

        Activated += (_, _) => RefreshSubscriptionsIfNeeded();
        Closed += (_, _) =>
        {
            downloads?.CancelAll();
            closed = true;
            MacTheme.Changed -= RefreshNavPalette;
            FilterService.Instance.Changed -= ApplyFilterToCurrentWall;
            themeRevealOverlay.DisposeSnapshot();
            pageCancellation.Cancel();
            SettingsStore.Instance.Flush();
            PlayerProcessManager.TerminateAll();
            foreach (var bridge in playbackBridges.ToArray()) bridge.Dispose();
        };
    }

    private async Task WarmupRiskCookiesAsync()
    {
        try
        {
            if (SessionManager.Instance.HasLogin)
            {
                if (string.IsNullOrEmpty(SessionManager.Instance.Current.Buvid3) ||
                    string.IsNullOrEmpty(SessionManager.Instance.Current.Buvid4))
                {
                    await api.EnsureBuvidAsync();
                }
                if (!SessionManager.Instance.HasRiskCookies)
                {
                    SessionManager.Instance.BackfillRiskCookies(new Dictionary<string, string>());
                }
            }
            await Task.Delay(1500);
            if (!closed) await api.WarmUpWriteAsync();
        }
        catch { /* Silent best-effort risk warmup */ }
    }

    private Border BuildFilterPopover()
    {
        var titleBox = new TextBox { Watermark = "屏蔽标题关键词（空格或逗号分隔）", Text = FilterService.Instance.TitleKeyword };
        var upBox = new TextBox { Watermark = "屏蔽 UP 主关键词（空格或逗号分隔）", Text = FilterService.Instance.UpKeyword };
        var desc = Text(FilterService.Instance.Description, 12);

        void Apply()
        {
            FilterService.Instance.Set(titleBox.Text, upBox.Text);
            desc.Text = FilterService.Instance.Description;
            UpdateFilterIndicator();
        }
        titleBox.TextChanged += (_, _) => Apply();
        upBox.TextChanged += (_, _) => Apply();

        var clearBtn = new Button { Content = "清空屏蔽" };
        clearBtn.Click += (_, _) =>
        {
            titleBox.Text = "";
            upBox.Text = "";
            FilterService.Instance.Clear();
            desc.Text = FilterService.Instance.Description;
            UpdateFilterIndicator();
            NotifyToast("已清空屏蔽规则");
        };
        var closeBtn = new Button { Content = "关闭" };
        closeBtn.Click += (_, _) => { if (filterPopover is not null) filterPopover.IsVisible = false; };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(clearBtn);
        row.Children.Add(closeBtn);

        var body = new StackPanel { Spacing = 10, Width = 310 };
        body.Children.Add(Text("内容屏蔽（首页 / 排行榜 / 直播 / 分区 / 历史 / 收藏）", 13.5, true));
        body.Children.Add(titleBox);
        body.Children.Add(upBox);
        body.Children.Add(desc);
        body.Children.Add(row);

        var card = new Border
        {
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 58, 10),
            IsVisible = false,
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 24, OffsetY = 8, Color = Color.Parse("#44000000") }),
            Child = body
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("GlassSidebarBorder");
        return card;
    }

    private void UpdateFilterIndicator()
    {
        if (filterToggleWrap?.Child is Button btn)
        {
            btn.Foreground = MacTheme.BrushOf(FilterService.Instance.HasFilter ? "AccentBrush" : "HeadingBrush");
        }
    }

    private void ApplyFilterToCurrentWall()
    {
        Dispatcher.UIThread.Post(() =>
        {
            bool allowFilter = section is "热门" or "推荐" or "历史" or "收藏";
            foreach (var card in cards.Children.OfType<VideoCardControl>())
                card.IsVisible = !allowFilter || FilterService.Instance.Allows(card.Item);
            cards.InvalidateMeasure();
            UpdateFilterIndicator();
        });
    }

    // ---- INLINE EDIT MODE (History / Favorites / WatchLater) ----
    private void SetEditMode(bool enabled)
    {
        editMode = enabled;
        editToggleBtn.Content = enabled ? "完成编辑" : "批量编辑";
        editToggleBtn.Classes.Set("accent-btn", enabled);
        editSelectAllBtn.IsVisible = enabled;
        editDeleteBtn.IsVisible = enabled;
        editClearAllBtn.IsVisible = enabled && (section is "历史" or "稍后再看");
        foreach (var card in cards.Children.OfType<VideoCardControl>())
            card.IsSelectable = enabled;
        UpdateEditSelectionCount();
    }

    private void UpdateEditSelectionCount()
    {
        int count = cards.Children.OfType<VideoCardControl>().Count(c => c.IsVisible && c.IsSelected);
        editDeleteBtn.Content = $"删除选中 ({count})";
        editDeleteBtn.IsEnabled = count > 0;
    }

    private void ToggleSelectAllCards()
    {
        var visibleCards = cards.Children.OfType<VideoCardControl>().Where(c => c.IsVisible).ToList();
        bool selectAll = visibleCards.Any(c => !c.IsSelected);
        foreach (var c in visibleCards) c.IsSelected = selectAll;
        UpdateEditSelectionCount();
    }

    private async Task DeleteSelectedCardsAsync()
    {
        var selected = cards.Children.OfType<VideoCardControl>().Where(c => c.IsVisible && c.IsSelected).ToList();
        if (selected.Count == 0) return;

        string originSection = section;
        long? originFolderId = selectedFolderId;
        long originMid = SessionManager.Instance.CurrentMid;
        int originGen = generation;
        string? originKey = CurrentUserListSnapshotKey();

        editDeleteBtn.IsEnabled = false;
        int okCount = 0;
        bool abortedByAccountSwitch = false;
        try
        {
            if (originSection == "收藏" && originFolderId.HasValue)
            {
                var targets = new List<(VideoCardControl Card, long Aid)>();
                foreach (var card in selected)
                {
                    if (SessionManager.Instance.CurrentMid != originMid) { abortedByAccountSwitch = true; break; }
                    long aid = card.Item.Aid;
                    if (aid <= 0 && !string.IsNullOrWhiteSpace(card.Item.Bvid))
                    {
                        var d = await api.GetVideoAsync(card.Item.Bvid);
                        if (d.ok && d.data is not null) aid = d.data.Aid;
                    }
                    if (aid > 0) targets.Add((card, aid));
                }
                if (!abortedByAccountSwitch && targets.Count > 0 && SessionManager.Instance.CurrentMid == originMid)
                {
                    var res = await api.BatchDelFavResourcesAsync(originFolderId.Value, targets.Select(t => t.Aid).ToArray());
                    if (res.ok)
                    {
                        okCount = targets.Count;
                        bool stillOnOrigin = !closed && generation == originGen && section == originSection && selectedFolderId == originFolderId && SessionManager.Instance.CurrentMid == originMid;
                        if (stillOnOrigin)
                        {
                            foreach (var (card, _) in targets)
                            {
                                cards.Children.Remove(card);
                                visibleItems.Remove(card.Item);
                                renderedKeys.Remove(ItemDedupKey(card.Item));
                            }
                        }
                        else if (originKey is not null)
                        {
                            userListSnapshots.Remove(originKey);
                        }
                    }
                }
            }
            else
            {
                foreach (var card in selected)
                {
                    if (SessionManager.Instance.CurrentMid != originMid) { abortedByAccountSwitch = true; break; }
                    var item = card.Item;
                    bool ok = false;
                    if (originSection == "历史")
                    {
                        long id = item.IsLive ? item.RoomId : item.Aid;
                        if (id <= 0 && !item.IsLive && !string.IsNullOrWhiteSpace(item.Bvid))
                        {
                            var d = await api.GetVideoAsync(item.Bvid);
                            if (d.ok && d.data is not null) id = d.data.Aid;
                        }
                        if (SessionManager.Instance.CurrentMid != originMid) { abortedByAccountSwitch = true; break; }
                        ok = id > 0 && (await api.DeleteHistoryAsync(id, item.IsLive ? ContentKind.Live : ContentKind.Video)).ok;
                    }
                    else if (originSection == "稍后再看")
                    {
                        long aid = item.Aid;
                        if (aid <= 0 && !string.IsNullOrWhiteSpace(item.Bvid))
                        {
                            var d = await api.GetVideoAsync(item.Bvid);
                            if (d.ok && d.data is not null) aid = d.data.Aid;
                        }
                        if (SessionManager.Instance.CurrentMid != originMid) { abortedByAccountSwitch = true; break; }
                        ok = aid > 0 && (await api.RemoveWatchLaterAsync(aid)).ok;
                    }
                    if (ok)
                    {
                        okCount++;
                        bool stillOnOrigin = !closed && generation == originGen && section == originSection && selectedFolderId == originFolderId && SessionManager.Instance.CurrentMid == originMid;
                        if (stillOnOrigin)
                        {
                            cards.Children.Remove(card);
                            visibleItems.Remove(item);
                            renderedKeys.Remove(ItemDedupKey(item));
                        }
                        else if (originKey is not null)
                        {
                            userListSnapshots.Remove(originKey);
                        }
                    }
                }
            }

            if (abortedByAccountSwitch)
                NotifyToast("账号已切换，已中止剩余批量删除");
            else
                NotifyToast($"已移除 {okCount} / {selected.Count} 条记录");

            if (!closed && generation == originGen && section == originSection && selectedFolderId == originFolderId && SessionManager.Instance.CurrentMid == originMid)
            {
                UpdateEditSelectionCount();
                SaveCurrentUserListSnapshot();
            }
        }
        finally { editDeleteBtn.IsEnabled = true; }
    }

    private async Task ClearCurrentListAsync()
    {
        if (section is not ("历史" or "稍后再看")) return;
        string originSection = section;
        var confirm = new Window { Title = "确认清空", Width = 420, Height = 190, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        body.Children.Add(Text($"确定要清空所有「{originSection}」记录吗？此操作无法撤销。", 14, true));
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消" }; cancel.Click += (_, _) => confirm.Close(false);
        var yes = new Button { Content = "确认清空" }; yes.Classes.Add("danger-btn"); yes.Click += (_, _) => confirm.Close(true);
        btns.Children.Add(cancel); btns.Children.Add(yes);
        body.Children.Add(btns);
        confirm.Content = MacTheme.WrapDialog(confirm, body, "确认清空");
        if (!await confirm.ShowDialog<bool>(this)) return;

        var res = originSection == "历史" ? await api.ClearHistoryAsync() : await api.ClearWatchLaterAsync();
        if (res.ok)
        {
            if (originSection == "历史")
            {
                userListSnapshots.Remove("历史:video");
                userListSnapshots.Remove("历史:live");
                liveHistoryCursor = default;
            }
            else
            {
                userListSnapshots.Remove("稍后再看");
            }
            NotifyToast($"已清空{originSection}");
            SetEditMode(false);
            if (section == originSection) await LoadPageAsync(forceRefresh: true);
        }
        else NotifyToast(res.err ?? "清空失败");
    }

    private static TextBlock Text(string text, double size = 14, bool bold = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap };
        block[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(bold ? "HeadingBrush" : "MutedBrush"); return block;
    }

    private static string NavIconGeometry(string key) => key switch
    {
        "首页" => "M3 10.5L12 3L21 10.5V19.5A1.5 1.5 0 0 1 19.5 21H14.5V14.5H9.5V21H4.5A1.5 1.5 0 0 1 3 19.5Z",
        "我的" => "M12 11A4 4 0 1 0 12 3A4 4 0 0 0 12 11ZM4 20C4 16.2 7.6 14 12 14C16.4 14 20 16.2 20 20",
        _ => "M12 15A3 3 0 1 0 12 9A3 3 0 0 0 12 15ZM19.4 15A1.65 1.65 0 0 0 19.73 16.82L19.79 16.88A2 2 0 1 1 16.96 19.71L16.9 19.65A1.65 1.65 0 0 0 15.08 19.32A1.65 1.65 0 0 0 14.08 20.83V21A2 2 0 1 1 10.08 21V20.91A1.65 1.65 0 0 0 9 19.4A1.65 1.65 0 0 0 7.18 19.73L7.12 19.79A2 2 0 1 1 4.29 16.96L4.35 16.9A1.65 1.65 0 0 0 4.68 15.08A1.65 1.65 0 0 0 3.17 14.08H3A2 2 0 1 1 3 10.08H3.09A1.65 1.65 0 0 0 4.6 9A1.65 1.65 0 0 0 4.27 7.18L4.21 7.12A2 2 0 1 1 7.04 4.29L7.1 4.35A1.65 1.65 0 0 0 8.92 4.68H9A1.65 1.65 0 0 0 10 3.17V3A2 2 0 1 1 14 3V3.09A1.65 1.65 0 0 0 15 4.6A1.65 1.65 0 0 0 16.82 4.27L16.88 4.21A2 2 0 1 1 19.71 7.04L19.65 7.1A1.65 1.65 0 0 0 19.32 8.92V9A1.65 1.65 0 0 0 20.83 10H21A2 2 0 1 1 21 14H20.91A1.65 1.65 0 0 0 19.4 15Z"
    };

    private static bool IsAuthorHomeSection(string key) => key is "推荐" or "热门" or "排行榜" or "直播" or "番剧";

    private string CurrentAuthorNavKey() => section switch
    {
        "动态" => "动态",
        "我的" => "我的",
        "设置" => "设置",
        _ when IsAuthorHomeSection(section) => "首页",
        _ => ""
    };

    private Border BuildAuthorNavRail()
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        grid.PointerPressed += (_, e) => { if (e.Source == grid && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };

        // Row 0: Top Brand Logo (exact upstream 42x42 app.png rounded 12, click -> 3-column Partition Flyout)
        Control logoChild;
        try
        {
            using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("BiliDeskMac.Tray.png");
            if (stream is not null)
                logoChild = new Image { Source = new Bitmap(stream), Width = 42, Height = 42, Stretch = Stretch.UniformToFill };
            else
                logoChild = new TextBlock { Text = "B", FontSize = 20, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }
        catch
        {
            logoChild = new TextBlock { Text = "B", FontSize = 20, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }

        var brandLogo = new Border
        {
            Width = 42, Height = 42, CornerRadius = new CornerRadius(12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 34, 0, 16),
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = logoChild
        };
        ToolTip.SetTip(brandLogo, "分区（点击展开 30 个官方视频分区）");
        brandLogo.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(brandLogo).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                TogglePartitionFlyout();
            }
        };
        Grid.SetRow(brandLogo, 0);
        grid.Children.Add(brandLogo);

        // Row 1: Centered 4-item vertical nav (首页 / 动态 / 我的 / 设置), exact upstream proportions
        var navStack = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        void AddAuthorNav(string key, string label, string geom, Func<Task> onClick)
        {
            var iconPath = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(geom),
                StrokeThickness = 1.65,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            iconPath.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, new Avalonia.Data.Binding("Foreground")
            {
                RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) }
            });
            var textBlock = new TextBlock
            {
                Text = label,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var inner = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            inner.Children.Add(iconPath);
            inner.Children.Add(textBlock);

            var btn = new Button
            {
                Content = inner,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            btn.Classes.Add("author-nav");
            ToolTip.SetTip(btn, label);
            btn.Click += async (_, _) =>
            {
                HidePartitionFlyout();
                CollapseAuthorSearch();
                await onClick();
            };
            var indicator = new Border
            {
                Width = 3, Height = 26, CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false, Opacity = 0
            };
            indicator[!Border.BackgroundProperty] = new DynamicResourceExtension("AccentBrush");
            authorNavButtons[key] = (btn, textBlock, indicator);
            navStack.Children.Add(new Grid { Children = { btn, indicator } });
        }

        const string upstreamWindmillGeom =
            "M10 10.743C7.69883 10.743 5.83333 8.87747 5.83333 6.5763C5.83333 4.27512 7.69883 2.40964 10 2.40964V10.743Z " +
            "M10 10.743C10 13.0441 8.1345 14.9096 5.83333 14.9096C3.53217 14.9096 1.66667 13.0441 1.66667 10.743H10Z " +
            "M10 10.743C10 8.44182 11.8655 6.57632 14.1667 6.57632C16.4679 6.57632 18.3333 8.44182 18.3333 10.743H10Z " +
            "M9.99999 10.743C12.3012 10.743 14.1667 12.6085 14.1667 14.9096C14.1667 17.2108 12.3012 19.0763 9.99999 19.0763V10.743Z";

        AddAuthorNav("首页", "首页", NavIconGeometry("首页"), () => SwitchSectionAsync(lastHomeTab));
        AddAuthorNav("动态", "动态", upstreamWindmillGeom, () => SwitchSectionAsync("动态"));
        AddAuthorNav("我的", "我的", NavIconGeometry("我的"), () => SwitchSectionAsync("我的"));
        AddAuthorNav("设置", "设置", NavIconGeometry("设置"), () => SwitchSectionAsync("设置"));

        Grid.SetRow(navStack, 1);
        grid.Children.Add(navStack);

        var rail = new Border
        {
            Width = 96,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = grid
        };
        rail[!Border.BackgroundProperty] = new DynamicResourceExtension("SidebarBackground");
        rail[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        rail.PointerPressed += (_, e) => { if (e.Source == rail && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        return rail;
    }

    private void UpdateAuthorRailResponsive()
    {
        if (authorNavRail is null) return;
        double w = Bounds.Width;
        if (w <= 0) return;
        bool next = authorRailCompact ? w < 1020 : w < 980;
        if (next != authorRailCompact)
        {
            authorRailCompact = next;
            authorNavRail.Width = authorRailCompact ? 68 : 96;
            foreach (var (_, (_, lbl, _)) in authorNavButtons)
                lbl.IsVisible = !authorRailCompact;
        }
        if (authorSearchCard is not null)
        {
            double targetW = w < 1020 ? 350 : 440;
            if (Math.Abs(authorSearchCard.Width - targetW) > 1) authorSearchCard.Width = targetW;
        }
    }

    private (Border scrim, Border panel) BuildPartitionFlyout()
    {
        var scrim = new Border
        {
            Background = Brush.Parse("#4D000000"),
            IsVisible = false,
            ZIndex = 40
        };
        scrim.PointerPressed += (_, e) => { HidePartitionFlyout(); e.Handled = true; };

        var colsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var columns = PartitionCatalog.Columns;
        for (int c = 0; c < columns.Count && c < 3; c++)
        {
            var colStack = new StackPanel { Spacing = 4 };
            foreach (var item in columns[c])
            {
                var p = item;
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new Image { Source = p.Icon, Width = 22, Height = 22, Stretch = Stretch.Uniform });
                var nameTb = new TextBlock { Text = p.Name, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                nameTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
                row.Children.Add(nameTb);

                var btn = new Button
                {
                    Content = row,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left
                };
                btn.Classes.Add("partition-item");
                btn.Click += async (_, _) =>
                {
                    HidePartitionFlyout();
                    selectedPartition = p;
                    await SwitchSectionAsync("分区");
                };
                colStack.Children.Add(btn);
            }
            Grid.SetColumn(colStack, c);
            colsGrid.Children.Add(colStack);
        }

        var content = new StackPanel();
        content.Children.Add(Text("分区", 15, true));
        content.Children.Add(colsGrid);

        var panel = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14, 86, 14, 0),
            Width = 470,
            Padding = new Thickness(24, 18, 24, 22),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 24, OffsetY = 6, Color = Color.Parse("#48000000") }),
            IsVisible = false,
            ZIndex = 41,
            Child = content
        };
        panel[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        panel[!Border.BorderBrushProperty] = new DynamicResourceExtension("GlassSidebarBorder");
        return (scrim, panel);
    }

    private void TogglePartitionFlyout()
    {
        if (partitionPanel is null || partitionScrim is null) return;
        bool open = !partitionPanel.IsVisible;
        partitionScrim.IsVisible = open;
        partitionPanel.IsVisible = open;
        if (open) CollapseAuthorSearch();
    }

    private void HidePartitionFlyout()
    {
        if (partitionScrim is not null) partitionScrim.IsVisible = false;
        if (partitionPanel is not null) partitionPanel.IsVisible = false;
    }

    private (Border scrim, Border card) BuildAuthorSearchCard()
    {
        var scrim = new Border
        {
            Background = Brushes.Transparent,
            IsVisible = false,
            ZIndex = 30
        };
        scrim.PointerPressed += (_, e) => { CollapseAuthorSearch(); e.Handled = true; };

        var inputGrid = new Grid { Height = 44 };
        var boxBg = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1) };
        boxBg[!Border.BackgroundProperty] = new DynamicResourceExtension("ControlBackground");
        boxBg[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        authorSearchRing = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(2),
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            IsVisible = false
        };
        authorSearchRing[!Border.BorderBrushProperty] = new DynamicResourceExtension("AccentBrush");

        authorSearchInput = new TextBox
        {
            Watermark = "搜索你感兴趣的视频",
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            FontSize = 14,
            Padding = new Thickness(14, 0, 44, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        authorSearchInput.GotFocus += (_, _) => ExpandAuthorSearch();
        authorSearchInput.PointerPressed += (_, _) => ExpandAuthorSearch();
        authorSearchInput.TextChanged += (_, _) => ScheduleSearchSuggestions(authorSearchInput.Text);
        authorSearchInput.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await RunAuthorSearchAsync();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CollapseAuthorSearch();
            }
        };

        var magIcon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M11 19A8 8 0 1 0 11 3A8 8 0 0 0 11 19ZM21 21L16.65 16.65"),
            StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
            Width = 16, Height = 16, Stretch = Stretch.Uniform
        };
        magIcon.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, new Avalonia.Data.Binding("Foreground")
        {
            RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) }
        });
        var goBtn = new Button
        {
            Content = magIcon,
            Width = 32, Height = 32, Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        goBtn[!ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        ToolTip.SetTip(goBtn, "搜索");
        goBtn.Click += async (_, _) => await RunAuthorSearchAsync();

        inputGrid.Children.Add(boxBg);
        inputGrid.Children.Add(authorSearchRing);
        inputGrid.Children.Add(authorSearchInput);
        inputGrid.Children.Add(goBtn);

        // Dropdown box (10px below input, matching upstream SearchContentBox)
        var dropInner = new StackPanel { Spacing = 12, Margin = new Thickness(18, 14, 18, 16) };

        // Scope pills (视频 / 直播 / 番剧 / 历史)
        var scopeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var scopeLabels = new[] { "视频", "直播", "番剧", "历史" };
        authorScopeButtons.Clear();
        for (int i = 0; i < scopeLabels.Length; i++)
        {
            int idx = i;
            var sb = new Button { Content = scopeLabels[i], Padding = new Thickness(10, 4), FontSize = 12 };
            sb.Click += (_, _) =>
            {
                SetSearchKind(idx);
                RefreshAuthorSearchHistory();
            };
            authorScopeButtons.Add(sb);
            scopeRow.Children.Add(sb);
        }
        dropInner.Children.Add(scopeRow);
        compactScope = new Button { CornerRadius = new(18), Padding = new(12, 5), IsVisible = false };
        var menu = new MenuFlyout();
        for (int i = 0; i < scopeLabels.Length; i++)
        {
            int index = i;
            var item = new MenuItem { Header = scopeLabels[i] };
            item.Click += (_, _) => { SetSearchKind(index); RefreshAuthorSearchHistory(); };
            menu.Items.Add(item);
        }
        compactScope.Flyout = menu;
        dropInner.Children.Add(compactScope);
        dropInner.SizeChanged += (_, e) =>
        {
            double required = scopeRow.Spacing * (authorScopeButtons.Count - 1);
            foreach (var button in authorScopeButtons)
            {
                button.Measure(Size.Infinity);
                required += button.DesiredSize.Width;
            }
            bool narrow = e.NewSize.Width < Math.Max(320, required);
            compactScope.IsVisible = narrow;
            scopeRow.IsVisible = !narrow;
        };

        // Real-time Search Suggestions section (visible when user types non-empty query)
        authorSuggestSection = new StackPanel { Spacing = 6, IsVisible = false };
        authorSuggestStatus = Text("", 12);
        authorSuggestList = new StackPanel { Spacing = 2 };
        authorSuggestSection.Children.Add(authorSuggestStatus);
        authorSuggestSection.Children.Add(authorSuggestList);
        dropInner.Children.Add(authorSuggestSection);

        // Hot Search section (2 columns: 1-5 left, 6-10 right)
        authorHotSection = new StackPanel { Spacing = 8 };
        authorHotSection.Children.Add(Text("热搜", 13, true));
        authorHotStatus = Text("正在获取热搜…", 12);
        authorHotSection.Children.Add(authorHotStatus);
        authorHotLeft = new StackPanel { Spacing = 2 };
        authorHotRight = new StackPanel { Spacing = 2 };
        var hotCols = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        hotCols.Children.Add(authorHotLeft);
        Grid.SetColumn(authorHotRight, 1); hotCols.Children.Add(authorHotRight);
        authorHotSection.Children.Add(hotCols);
        dropInner.Children.Add(authorHotSection);

        // Search History section
        authorSearchHistorySection = new StackPanel { Spacing = 8, IsVisible = false };
        var histDivider = new Border { Height = 1 };
        histDivider[!Border.BackgroundProperty] = new DynamicResourceExtension("BorderBrush");
        authorSearchHistorySection.Children.Add(histDivider);

        var histHeader = new DockPanel();
        var clearHistBtn = new Button { Content = "清空搜索历史", Padding = new Thickness(8, 3), FontSize = 11.5 };
        clearHistBtn.Classes.Add("glass-chip");
        clearHistBtn.Click += (_, _) => { SearchHistoryService.Instance.Clear(CurrentSearchScope()); RefreshAuthorSearchHistory(); };
        DockPanel.SetDock(clearHistBtn, Dock.Right);
        histHeader.Children.Add(clearHistBtn);
        histHeader.Children.Add(Text("搜索历史", 13, true));
        authorSearchHistorySection.Children.Add(histHeader);

        authorSearchHistoryWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        authorSearchHistorySection.Children.Add(authorSearchHistoryWrap);
        dropInner.Children.Add(authorSearchHistorySection);

        authorSearchDropdown = new Border
        {
            Margin = new Thickness(0, 10, 0, 0),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 22, OffsetY = 8, Color = Color.Parse("#3D000000") }),
            IsVisible = false,
            MaxHeight = 420,
            Child = new ScrollViewer { Content = dropInner, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }
        };
        authorSearchDropdown[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        authorSearchDropdown[!Border.BorderBrushProperty] = new DynamicResourceExtension("GlassSidebarBorder");

        var container = new StackPanel();
        container.Children.Add(inputGrid);
        container.Children.Add(authorSearchDropdown);

        var card = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
            Width = 440,
            IsVisible = false,
            ZIndex = 31,
            Child = container
        };
        return (scrim, card);
    }

    private void SetSearchKind(int idx)
    {
        searchKindIndex = Math.Clamp(idx, 0, 3);
        SettingsStore.Instance.LastSearchKind = searchKindIndex;
        SettingsStore.Instance.Save();
        SyncAuthorScopePills();
    }

    private void SyncAuthorScopePills()
    {
        int cur = Math.Clamp(searchKindIndex, 0, 3);
        if (compactScope != null) compactScope.Content = $"{authorScopeButtons[cur].Content} ▾";
        for (int i = 0; i < authorScopeButtons.Count; i++)
        {
            bool active = i == cur;
            authorScopeButtons[i].Classes.Set("accent-btn", active);
            if (!active) authorScopeButtons[i].Classes.Add("glass-chip");
            else authorScopeButtons[i].Classes.Remove("glass-chip");
        }
        if (authorSearchInput is not null)
        {
            authorSearchInput.Watermark = cur switch
            {
                1 => "搜索直播间 / 主播，或粘贴直播间号",
                2 => "搜索番剧 / 影视",
                3 => "搜索观看历史（按标题 / UP 主 / BV 号）",
                _ => "搜索视频，或输入链接 / BV 号"
            };
        }
    }

    private void ExpandAuthorSearch()
    {
        if (authorSearchDropdown is null || authorSearchScrim is null) return;
        HidePartitionFlyout();
        SyncAuthorScopePills();
        RefreshAuthorSearchHistory();
        authorSearchScrim.IsVisible = true;
        authorSearchDropdown.IsVisible = true;
        if (authorSearchRing is not null) authorSearchRing.IsVisible = true;
        if (!authorHotLoaded) _ = LoadAuthorHotSearchAsync();
    }

    private void CollapseAuthorSearch()
    {
        suggestCts?.Cancel();
        if (authorSearchScrim is not null) authorSearchScrim.IsVisible = false;
        if (authorSearchDropdown is not null) authorSearchDropdown.IsVisible = false;
        if (authorSearchRing is not null) authorSearchRing.IsVisible = false;
    }

    private void ScheduleSearchSuggestions(string? raw)
    {
        if (authorSuggestSection is null || authorSuggestList is null || authorSuggestStatus is null) return;
        var term = (raw ?? "").Trim();
        suggestGen++;
        suggestCts?.Cancel();
        suggestCts?.Dispose();
        suggestCts = null;

        if (string.IsNullOrEmpty(term) || searchKindIndex == 3)
        {
            authorSuggestSection.IsVisible = false;
            authorSuggestList.Children.Clear();
            if (authorHotSection is not null) authorHotSection.IsVisible = true;
            return;
        }

        int gen = suggestGen;
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        suggestCts = cts;
        if (authorHotSection is not null) authorHotSection.IsVisible = false;
        authorSuggestSection.IsVisible = true;
        authorSuggestStatus.Text = "正在联想…";
        authorSuggestStatus.IsVisible = true;

        _ = Task.Run(async () =>
        {
            try { await Task.Delay(300, token); }
            catch (OperationCanceledException) { return; }
            var res = await api.GetSearchSuggestionsAsync(term, token);
            if (token.IsCancellationRequested) return;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (token.IsCancellationRequested || gen != suggestGen || authorSuggestList is null || authorSuggestStatus is null) return;
                authorSuggestList.Children.Clear();
                if (!res.ok)
                {
                    authorSuggestStatus.Text = "搜索联想暂时无法加载";
                    authorSuggestStatus.IsVisible = true;
                    var retry = new Button { Content = "重试", Padding = new Thickness(10, 3), FontSize = 11.5 };
                    retry.Classes.Add("glass-chip");
                    retry.Click += (_, _) => ScheduleSearchSuggestions(term);
                    authorSuggestList.Children.Add(retry);
                    return;
                }
                var list = res.items ?? new List<string>();
                if (list.Count == 0)
                {
                    authorSuggestStatus.Text = "暂无联想词，可直接回车搜索";
                    authorSuggestStatus.IsVisible = true;
                    return;
                }
                authorSuggestStatus.IsVisible = false;
                foreach (var word in list)
                {
                    var w = word;
                    var row = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(10, 6),
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        CornerRadius = new CornerRadius(7),
                        Content = Text(w, 13)
                    };
                    row.Click += async (_, _) =>
                    {
                        if (authorSearchInput is not null) authorSearchInput.Text = w;
                        await RunAuthorSearchAsync();
                    };
                    authorSuggestList.Children.Add(row);
                }
            });
        }, cts.Token);
    }

    private async Task RunAuthorSearchAsync()
    {
        if (authorSearchInput is null) return;
        var val = authorSearchInput.Text?.Trim() ?? "";
        if (string.IsNullOrEmpty(val)) return;
        CollapseAuthorSearch();
        await SearchAsync(val);
    }

    private void RefreshAuthorSearchHistory()
    {
        if (authorSearchHistoryWrap is null || authorSearchHistorySection is null) return;
        authorSearchHistoryWrap.Children.Clear();
        var items = SearchHistoryService.Instance.GetItems(CurrentSearchScope());
        authorSearchHistorySection.IsVisible = items.Count > 0;
        foreach (var word in items.Take(12))
        {
            var w = word;
            var chip = new Button { Content = w, Padding = new Thickness(10, 4), FontSize = 12, MaxWidth = 180 };
            chip.Classes.Add("glass-chip");
            ToolTip.SetTip(chip, w);
            chip.Click += async (_, _) =>
            {
                if (authorSearchInput is not null) authorSearchInput.Text = w;
                await RunAuthorSearchAsync();
            };
            authorSearchHistoryWrap.Children.Add(chip);
        }
    }

    private async Task LoadAuthorHotSearchAsync()
    {
        if (authorHotLeft is null || authorHotRight is null || authorHotStatus is null) return;
        authorHotStatus.Text = "正在获取热搜…";
        authorHotStatus.IsVisible = true;
        try
        {
            var r = await api.GetHotSearchAsync();
            if (closed) return;
            if (!r.ok || r.items is null || r.items.Count == 0)
            {
                authorHotStatus.Text = r.err ?? "暂时无法获取热搜";
                return;
            }
            authorHotLoaded = true;
            authorHotStatus.IsVisible = false;
            authorHotLeft.Children.Clear();
            authorHotRight.Children.Clear();
            var top10 = r.items.Take(10).ToList();
            for (int i = 0; i < top10.Count; i++)
            {
                int rank = i + 1;
                var item = top10[i];
                var kw = item.Keyword;
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("20,*"), ColumnSpacing = 4 };
                var rk = new TextBlock
                {
                    Text = rank.ToString(),
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = MacTheme.BrushOf(rank <= 3 ? "AccentBrush" : "MutedBrush")
                };
                var name = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(item.ShowName) ? kw : item.ShowName,
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                name[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
                row.Children.Add(rk);
                Grid.SetColumn(name, 1); row.Children.Add(name);

                var btn = new Button
                {
                    Content = row,
                    Height = 28,
                    Padding = new Thickness(6, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                btn.Classes.Add("partition-item");
                ToolTip.SetTip(btn, item.ShowName);
                btn.Click += async (_, _) =>
                {
                    if (searchKindIndex == 3) SetSearchKind(0);
                    if (authorSearchInput is not null) authorSearchInput.Text = kw;
                    await RunAuthorSearchAsync();
                };
                if (i < 5) authorHotLeft.Children.Add(btn);
                else authorHotRight.Children.Add(btn);
            }
        }
        catch (Exception ex)
        {
            if (!closed) authorHotStatus.Text = "获取热搜失败：" + ex.Message;
        }
    }

    private void RefreshGreeting()
    {
        greetingText.Text = IsAuthorHomeSection(section)
            ? BiliDesk.Helpers.GreetingPolicy.GetGreeting(SessionManager.Instance.HasLogin ? cachedUser?.Name : null)
            : "";
        greetingText.IsVisible = !string.IsNullOrEmpty(greetingText.Text);
    }

    private async Task SwitchSectionAsync(string key)
    {
        SaveCurrentUserListSnapshot();
        if (section == "收藏" && selectedFolderId.HasValue)
        {
            lastSelectedFavFolderId = selectedFolderId;
            lastSelectedFavFolderTitle = selectedFolderTitle;
        }
        CloseEmbedded();
        HidePartitionFlyout();
        CollapseAuthorSearch();
        SetEditMode(false);
        section = key;
        if (IsAuthorHomeSection(key)) lastHomeTab = key;
        if (key == "收藏")
        {
            selectedFolderId ??= lastSelectedFavFolderId;
            if (string.IsNullOrEmpty(selectedFolderTitle)) selectedFolderTitle = lastSelectedFavFolderTitle;
        }
        else
        {
            selectedFolderId = null;
        }
        if (key != "分区") selectedPartition = null;
        page = 1;
        if (key == "直播") SetSearchKind(1);
        else if (key == "历史") SetSearchKind(3);
        else if (key == "番剧") SetSearchKind(2);
        else if (key is "热门" or "推荐" or "排行榜" or "分区") SetSearchKind(0);
        await LoadPageAsync(forceRefresh: false);
    }

    private void RebuildSubTabs()
    {
        subTabBar.Children.Clear();
        if (!IsAuthorHomeSection(section)) { subTabBar.IsVisible = false; return; }
        foreach (var (key, label) in AuthorHomeTabs)
        {
            bool active = key == section;
            var stack = new StackPanel { Spacing = 5, HorizontalAlignment = HorizontalAlignment.Center };
            var txt = new TextBlock
            {
                Text = label, FontSize = 15,
                FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = MacTheme.BrushOf(active ? "AccentBrush" : "MutedBrush")
            };
            var indicator = new Border
            {
                Height = 3, Width = 20, CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = active ? MacTheme.BrushOf("AccentBrush") : Brushes.Transparent
            };
            stack.Children.Add(txt);
            stack.Children.Add(indicator);
            var btn = new Button { Content = stack, Padding = new Thickness(12, 6, 12, 4) };
            btn.Classes.Add("sub-tab");
            btn.Click += async (_, _) => await SwitchSectionAsync(key);
            subTabBar.Children.Add(btn);
        }
        subTabBar.IsVisible = true;
    }

    private void ToggleDayNightAnimated(Control? originControl = null)
    {
        if (themeRevealOverlay.IsRevealActive) return;
        var s = SettingsStore.Instance;
        bool isDarkNow = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        var anchor = originControl ?? authorThemeButton;
        if (!s.MacReduceMotion && wrappedRoot is not null && windowStage is not null && anchor is not null
            && windowStage.Bounds.Width > 1 && windowStage.Bounds.Height > 1)
        {
            try
            {
                int dipW = Math.Max(1, (int)Math.Ceiling(windowStage.Bounds.Width));
                int dipH = Math.Max(1, (int)Math.Ceiling(windowStage.Bounds.Height));
                var snapshot = new RenderTargetBitmap(new PixelSize(dipW, dipH), new Vector(96.0, 96.0));
                snapshot.Render(wrappedRoot);
                var origin = anchor.TranslatePoint(
                    new Point(anchor.Bounds.Width * 0.5, anchor.Bounds.Height * 0.5),
                    windowStage) ?? new Point(windowStage.Bounds.Width - 40, windowStage.Bounds.Height - 120);
                themeRevealOverlay.Start(snapshot, origin, windowStage.Bounds.Size, isDarkNow);
            }
            catch { themeRevealOverlay.DisposeSnapshot(); }
        }
        s.ThemeMode = isDarkNow ? AppTheme.Light : AppTheme.Dark;
        s.Save();
        MacTheme.Apply();
    }

    private void UpdateThemeToggleIcon()
    {
        if (authorThemeIcon is null || authorThemeButton is null) return;
        bool isDark = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
        authorThemeIcon.SetDarkMode(isDark);
        ToolTip.SetTip(authorThemeButton, isDark ? "切换到白天模式" : "切换到夜晚模式");
    }

    private void RefreshHeaderForLayout()
    {
        heading.Text = section switch
        {
            "搜索" => $"{CurrentSearchLabel()}：{keyword}",
            "分区" when selectedPartition is not null => $"分区 · {selectedPartition.Name}",
            "设置" => "设置",
            "动态" => "动态",
            "我的" => "我的",
            "历史" => "观看历史",
            "收藏" => "我的收藏",
            "稍后再看" => "稍后再看",
            "消息" => "消息",
            "关注" => "我的关注",
            _ when IsAuthorHomeSection(section) => "首页",
            _ => section
        };
        RefreshGreeting();
        if (authorSubBackBtn is not null)
            authorSubBackBtn.IsVisible = section is "历史" or "收藏" or "稍后再看" or "消息" or "关注" or "分区" or "搜索";
        if (authorFollowingsChip is not null)
            authorFollowingsChip.IsVisible = section == "动态";
    }

    private void RefreshNavPalette()
    {
        UpdateThemeToggleIcon();
        UpdateFilterIndicator();

        if (authorSearchCard is not null)
        {
            bool showSearch = IsAuthorHomeSection(section) || section == "搜索";
            authorSearchCard.IsVisible = showSearch;
            if (!showSearch) CollapseAuthorSearch();
            else SyncAuthorScopePills();
        }

        if (floatingQuickBar is not null)
            floatingQuickBar.IsVisible = section is not ("动态" or "消息" or "我的" or "设置" or "关注");

        string activeAuthorKey = CurrentAuthorNavKey();
        foreach (var (key, (btn, lbl, indicator)) in authorNavButtons)
        {
            bool active = key == activeAuthorKey;
            if (SettingsStore.Instance.MacReduceMotion)
            {
                btn.Transitions = null;
                indicator.Transitions = null;
            }
            else if (indicator.Transitions is null)
            {
                var duration = TimeSpan.FromMilliseconds(150);
                btn.Transitions = new Avalonia.Animation.Transitions
                {
                    new Avalonia.Animation.BrushTransition { Property = TemplatedControl.BackgroundProperty, Duration = duration },
                    new Avalonia.Animation.BrushTransition { Property = TemplatedControl.ForegroundProperty, Duration = duration }
                };
                indicator.Transitions = new Avalonia.Animation.Transitions
                {
                    new Avalonia.Animation.DoubleTransition { Property = Visual.OpacityProperty, Duration = duration }
                };
            }
            indicator.Opacity = active ? 1 : 0;
            btn.Background = active ? MacTheme.BrushOf("GlassActiveBackground") : Brushes.Transparent;
            btn.Foreground = MacTheme.BrushOf(active ? "AccentBrush" : "MutedBrush");
            lbl.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
        }
        RefreshHeaderForLayout();
        RebuildSubTabs();
    }

    private string CurrentSearchScope() => searchKindIndex switch { 1 => "live", 2 => "bangumi", 3 => "history", _ => "video" };
    private string CurrentSearchLabel() => searchKindIndex switch { 1 => "直播搜索", 2 => "番剧搜索", 3 => "历史搜索", _ => "视频搜索" };

    internal static async void OpenInlineLink(string raw)
    {
        if ((Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow is not MainWindow host) return;
        try
        {
            if (await host.RouteAsync(await BiliInputRouter.ResolveAsync(raw))) return;
        }
        catch (Exception ex) { AppLogger.Warn("Link", ex.Message); }
        var url = raw.StartsWith("//") ? "https:" + raw : raw.Contains("://") ? raw : "https://" + raw;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            MacStatusItem.OpenExternalUrl(uri.AbsoluteUri);
    }

    private async Task<bool> RouteAsync(BiliInputTarget target)
    {
        var id = target.Value;
        switch (target.Kind)
        {
            case "space": ShowMainWindow(); await EnsureFeaturePages().ShowSpaceDialog(long.Parse(id)); return true;
            case "article": ShowMainWindow(); OpenArticle(id); return true;
            case "live": return await StartLiveAsync(long.Parse(id), "直播间 " + id);
            case "ep":
            case "ss":
                var result = await api.GetBangumiDetailAsync(long.Parse(id), target.Kind == "ep");
                if (!result.ok || result.data == null) return false;
                if (target.Kind == "ss")
                {
                    ShowMainWindow();
                    ShowEmbedded(result.data.Title, EnsureFeaturePages().BuildBangumiDetailView(result.data));
                    return true;
                }
                id = result.data.Episodes.FirstOrDefault(e => e.EpId == long.Parse(id))?.Bvid;
                break;
            case "av": id = await api.ResolveAvAsync(id); break;
            case "video": break;
            default: return false;
        }
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (playbackBridges.OfType<PlaybackBridge>().Reverse().Any(x => x.RequestPart(id, target.Part))) return true;
        return await StartPlaybackAsync(id, part: target.Part);
    }

    private async Task SearchAsync(string value)
    {
        value = value.Trim();
        if (string.IsNullOrEmpty(value)) return;
        try
        {
            CloseEmbedded();
            if (searchKindIndex != 3)
            {
                var target = await BiliInputRouter.ResolveAsync(value);
                if (await RouteAsync(target)) return;
                keyword = target.Value;
            }
            else keyword = value;
            if (!IncognitoService.Instance.IsActive) SearchHistoryService.Instance.Add(keyword, CurrentSearchScope());
            section = "搜索"; page = 1; await LoadPageAsync(forceRefresh: true);
        }
        catch (Exception ex) { NotifyToast("解析搜索输入失败：" + ex.Message); }
    }

    private void OpenArticle(string articleId)
    {
        ArticleWindow.Show(
            this,
            api,
            articleId,
            onOpenSpace: mid => _ = EnsureFeaturePages().ShowSpaceDialog(mid),
            onOpenVideo: bvid => _ = OpenVideoAsync(bvid),
            onOpenUrl: url =>
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                {
                    NotifyToast("不支持打开非 HTTP/HTTPS 链接");
                    return;
                }
                try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
                catch (Exception ex) { NotifyToast("打开链接失败：" + ex.Message); }
            },
            onToast: NotifyToast);
    }

    private string playAllOrder = "asc"; // asc / desc / shuffle

    private string PlayAllOrderLabel() => playAllOrder switch
    {
        "desc" => "倒序播放",
        "shuffle" => "随机播放",
        _ => "顺序播放"
    };

    private List<VideoItem> ApplyPlayAllOrder(IEnumerable<VideoItem> source)
    {
        var list = source.Where(v => !string.IsNullOrWhiteSpace(v.Bvid)).ToList();
        if (playAllOrder == "desc") list.Reverse();
        else if (playAllOrder == "shuffle")
        {
            var rng = Random.Shared;
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }
        return list;
    }

    private void AddPlayAllControls(Panel bar, Func<Task> onPlayAll, Action rebuildBar)
    {
        if (section == "收藏")
        {
            quickAction.Child = FeaturePages.MakeFloatingSquareBtn("播放全部", "M6 4L20 12L6 20Z", onPlayAll);
            var top = new Button { Content = "↑ 回到顶部", Padding = new Thickness(12, 5) };
            top.Click += (_, _) => scroll.Offset = default;
            bar.Children.Add(top);
        }
        else
        {
            var playAll = new Button { Content = "▶ 播放全部", Padding = new Thickness(12, 5) };
            playAll.Classes.Add("accent-btn");
            playAll.Click += async (_, _) => await onPlayAll();
            bar.Children.Add(playAll);
        }

        var orderBtn = new Button { Content = $"顺序：{PlayAllOrderLabel()} ▾", Padding = new Thickness(11, 5) };
        orderBtn.Classes.Add("glass-chip");
        var flyout = new MenuFlyout();
        foreach (var (key, label) in new[] { ("asc", "顺序播放"), ("desc", "倒序播放"), ("shuffle", "随机播放") })
        {
            var k = key;
            var mi = new MenuItem { Header = (playAllOrder == k ? "✓ " : "   ") + label };
            mi.Click += (_, _) =>
            {
                playAllOrder = k;
                rebuildBar();
                NotifyToast($"播放全部顺序已切换为：{PlayAllOrderLabel()}");
            };
            flyout.Items.Add(mi);
        }
        orderBtn.Flyout = flyout;
        bar.Children.Add(orderBtn);
    }

    private void RebuildWatchLaterBar()
    {
        favFolderBar.Children.Clear();
        if (section != "稍后再看" || visibleItems.Count == 0) { favFolderBar.IsVisible = false; return; }
        AddPlayAllControls(favFolderBar, async () =>
        {
            var ordered = ApplyPlayAllOrder(visibleItems);
            if (ordered.Count == 0) { NotifyToast("稍后再看列表为空"); return; }
            await StartPlaybackAsync(null, folderTitle: $"稍后再看（{PlayAllOrderLabel()}）", initialQueue: ordered);
        }, RebuildWatchLaterBar);
        favFolderBar.IsVisible = true;
    }

    private void RebuildFavFolderBar()
    {
        favFolderBar.Children.Clear();
        if (section != "收藏" || cachedFavFolders.Count == 0) { favFolderBar.IsVisible = false; return; }
        foreach (var folder in cachedFavFolders)
        {
            var f = folder;
            bool active = selectedFolderId == f.Id;
            var btn = new Button { Content = $"{f.Title} ({f.MediaCount})", Padding = new Thickness(12, 5) };
            btn.Classes.Set("accent-btn", active);
            if (!active) btn.Classes.Add("glass-chip");
            btn.Click += async (_, _) =>
            {
                if (selectedFolderId == f.Id) return;
                SaveCurrentUserListSnapshot();
                selectedFolderId = f.Id;
                selectedFolderTitle = f.Title;
                lastSelectedFavFolderId = f.Id;
                lastSelectedFavFolderTitle = f.Title;
                page = 1;
                await LoadPageAsync();
            };
            favFolderBar.Children.Add(btn);
        }
        if (selectedFolderId.HasValue)
        {
            long fid = selectedFolderId.Value;
            string ftitle = selectedFolderTitle;
            AddPlayAllControls(favFolderBar, async () =>
            {
                if (playAllOrder == "asc")
                {
                    await StartPlaybackAsync(null, fid, ftitle);
                    return;
                }
                NotifyToast($"正在加载收藏夹「{ftitle}」全部视频…");
                var all = new List<VideoItem>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int pn = 1; pn <= 25; pn++)
                {
                    var res = await api.GetFavResourcesAsync(fid, pn);
                    if (!res.ok) { NotifyToast(res.err ?? "读取收藏夹失败"); return; }
                    if (res.items is not null)
                    {
                        foreach (var item in res.items)
                            if (!string.IsNullOrWhiteSpace(item.Bvid) && seen.Add(item.Bvid))
                                all.Add(item);
                    }
                    if (!res.hasMore || (res.items?.Count ?? 0) == 0) break;
                }
                var ordered = ApplyPlayAllOrder(all);
                if (ordered.Count == 0) { NotifyToast("收藏夹没有可播放的视频"); return; }
                await StartPlaybackAsync(null, folderTitle: $"{ftitle}（{PlayAllOrderLabel()}）", initialQueue: ordered);
            }, RebuildFavFolderBar);
        }
        favFolderBar.IsVisible = true;
    }

    private async Task LoadPageAsync(bool forceRefresh = false)
    {
        var visit = new Visit(section, keyword, searchKindIndex, selectedFolderId, selectedFolderTitle,
            selectedPartition, searchOrder, historyLiveMode);
        if (currentVisit != visit)
        {
            if (currentVisit != null) backVisits.Push(currentVisit);
            forwardVisits.Clear();
            currentVisit = visit;
        }
        int request = ++generation;
        pageCancellation.Cancel(); pageCancellation.Dispose(); pageCancellation = new();
        var token = pageCancellation.Token;

        SetEditMode(false);
        searchSortBar.IsVisible = false;
        historyKindBar.IsVisible = false;
        quickAction.Child = scrollTopAction;
        favFolderBar.IsVisible = false;
        editBar.IsVisible = false;

        RefreshNavPalette();

        // Inline Settings primary section (Author mode left-rail "设置" or direct switch)
        if (section == "设置")
        {
            scroll.IsVisible = false;
            dynamicHost.IsVisible = true;
            dynamicHost.Content = new SettingsView(
                api,
                NotifyToast,
                mid => _ = EnsureFeaturePages().ShowSpaceDialog(mid),
                CanHideToTray ? HideToTray : null, ShowAccountsAsync);
            return;
        }

        // Dedicated single-partition view opened from Author BrandLogo 3-column flyout
        if (section == "分区" && selectedPartition is not null)
        {
            scroll.IsVisible = false;
            dynamicHost.IsVisible = true;
            dynamicHost.Content = EnsureFeaturePages().BuildSingleRegionView(selectedPartition);
            return;
        }

        // FeaturePages sections (with page instance caching unless forceRefresh!)
        if (FeaturePages.Sections.Contains(section))
        {
            scroll.IsVisible = false;
            dynamicHost.IsVisible = true;
            if (section == "订阅合集" && subscriptionVersion != api.CollectionVersion)
            {
                subscriptionVersion = api.CollectionVersion;
                featurePageCache.Remove(section);
            }
            if (forceRefresh) featurePageCache.Remove(section);
            if (!featurePageCache.TryGetValue(section, out var cachedPage))
            {
                cachedPage = EnsureFeaturePages().Create(section);
                featurePageCache[section] = cachedPage;
            }
            else if (section == "我的" && cachedPage.Tag is Func<Task> refreshMine)
            {
                _ = refreshMine();
            }
            dynamicHost.Content = cachedPage;
            return;
        }

        dynamicHost.IsVisible = false;
        scroll.IsVisible = true;
        scroll.Content = scrollInner;

        if ((section is "历史" or "收藏" or "稍后再看" || (section == "搜索" && searchKindIndex == 3)) && !SessionManager.Instance.HasLogin)
        {
            page = 1;
            hasMorePages = false;
            loadingMore = false;
            liveHistoryCursor = default;
            listRevision++;
            cards.Children.Clear();
            renderedKeys.Clear();
            visibleItems.Clear();
            mainSpinner.IsActive = false;
            cards.IsVisible = true;
            wallEndStatus.Text = "请先前往「我的」页面扫码登录，然后刷新此页面。";
            return;
        }

        // 再次切回「历史 / 收藏 / 稍后再看」时：先立即恢复已有快照（不闪白屏、不闪转圈、不丢滚动位置），再后台静默拉最新数据对比刷新
        if (!forceRefresh && section is "历史" or "收藏" or "稍后再看")
        {
            if (section == "收藏" && !selectedFolderId.HasValue && cachedFavFolders.Count > 0)
            {
                var pick = (lastSelectedFavFolderId.HasValue
                    ? cachedFavFolders.FirstOrDefault(f => f.Id == lastSelectedFavFolderId.Value)
                    : null) ?? cachedFavFolders[0];
                selectedFolderId = pick.Id;
                selectedFolderTitle = pick.Title;
            }
            if (CurrentUserListSnapshotKey() is { } snapKey &&
                userListSnapshots.TryGetValue(snapKey, out var snap) &&
                snap.Items.Count > 0)
            {
                historyKindBar.IsVisible = section == "历史";
                if (historyKindBar.IsVisible)
                {
                    historyVideoTab.Classes.Set("accent-btn", !historyLiveMode);
                    historyLiveTab.Classes.Set("accent-btn", historyLiveMode);
                }
                if (section == "收藏") RebuildFavFolderBar();
                cards.MinCardWidth = 228;
                cards.Children.Clear();
                renderedKeys.Clear();
                visibleItems.Clear();
                foreach (var it in snap.Items)
                    if (renderedKeys.Add(ItemDedupKey(it))) visibleItems.Add(it);
                hasMorePages = snap.HasMore;
                page = snap.Page;
                liveHistoryCursor = snap.LiveCursor;
                listRevision++;
                loadingMore = false;
                if (section == "稍后再看") RebuildWatchLaterBar();
                editBar.IsVisible = (section == "历史" && !historyLiveMode) || section == "稍后再看" || (section == "收藏" && selectedFolderId.HasValue);
                ShowCards(visibleItems, token);
                mainSpinner.IsActive = false;
                cards.IsVisible = true;
                wallEndStatus.Text = $"已加载 {visibleItems.Count} 个视频 · {(hasMorePages ? "向下滑动自动加载更多" : "已经到底啦")}";
                double targetY = snap.ScrollY;
                int expectedRev = listRevision;
                Dispatcher.UIThread.Post(() =>
                {
                    if (request == generation && expectedRev == listRevision && !closed) scroll.Offset = new Vector(0, targetY);
                }, DispatcherPriority.Loaded);
                _ = RefreshActiveUserListSilentlyAsync(request, token);
                return;
            }
        }

        if (forceRefresh)
        {
            page = 1;
            liveHistoryCursor = default;
        }
        listRevision++;
        cards.IsVisible = section != "收藏";
        cards.Children.Clear();
        scroll.Offset = default;
        renderedKeys.Clear();
        visibleItems.Clear();
        loadingMore = false;
        hasMorePages = false;
        wallEndStatus.Text = "";

        mainSpinner.IsActive = true;
        try
        {
            searchSortBar.IsVisible = section == "搜索" && searchKindIndex == 0 && !string.IsNullOrWhiteSpace(keyword);
            if (searchSortBar.IsVisible)
            {
                sortComprehensive.Classes.Set("accent-btn", searchOrder == SearchVideoOrder.Comprehensive);
                sortLatest.Classes.Set("accent-btn", searchOrder == SearchVideoOrder.Latest);
            }
            historyKindBar.IsVisible = section == "历史";
            if (historyKindBar.IsVisible)
            {
                historyVideoTab.Classes.Set("accent-btn", !historyLiveMode);
                historyLiveTab.Classes.Set("accent-btn", historyLiveMode);
            }

            List<VideoItem>? items = null; bool ok = false; string? error = null; bool more = false;
            switch (section)
            {
                case "搜索":
                    if (searchKindIndex == 3)
                    {
                        (ok, error, items) = await api.SearchCloudHistoryAsync(keyword, maxPages: 6);
                        if (request != generation || closed) return;
                        more = false;
                        break;
                    }
                    var kind = searchKindIndex == 1 ? ContentKind.Live : searchKindIndex == 2 ? ContentKind.Bangumi : ContentKind.Video;
                    var result = await api.SearchAsync(keyword, page, kind, searchOrder);
                    if (request != generation || closed) return;
                    if (result.Blocked) { ShowSearchRecovery(result.Error); NotifyToast(result.Error ?? "搜索需要验证"); return; }
                    if (result.Ok && kind == ContentKind.Bangumi)
                    {
                        cards.MinCardWidth = 172;
                        foreach (var b in result.BangumiItems)
                        {
                            cards.Children.Add(new BangumiCardControl(b, async item =>
                            {
                                NotifyToast("正在加载番剧详情…");
                                var d = await api.GetBangumiDetailAsync(item.SeasonId);
                                if (!d.ok || d.data is null) { NotifyToast(d.err ?? "读取番剧详情失败"); return; }
                                ShowEmbedded(d.data.Title, EnsureFeaturePages().BuildBangumiDetailView(d.data));
                            }, SaveImageAsync, token));
                        }
                        hasMorePages = result.HasMore && result.BangumiItems.Count > 0;
                        wallEndStatus.Text = result.BangumiItems.Count == 0
                            ? "没有匹配的番剧"
                            : (hasMorePages ? $"已加载 {cards.Children.Count} 部番剧 · 向下滑动加载更多" : $"共 {cards.Children.Count} 部番剧");
                        return;
                    }
                    ok = result.Ok; error = result.Error; items = result.Items; more = result.HasMore;
                    break;
                case "推荐":
                {
                    var merged = new List<VideoItem>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int batch = 0; batch < 3; batch++)
                    {
                        var r = await api.GetRecommendAsync(page == 1 && batch == 0);
                        if (request != generation || closed) return;
                        if (!r.ok) { if (batch == 0) { ok = false; error = r.err; } break; }
                        ok = true;
                        foreach (var v in r.items ?? new()) if (!string.IsNullOrEmpty(v.Bvid) && seen.Add(v.Bvid)) merged.Add(v);
                    }
                    items = merged; more = true; break;
                }
                case "历史":
                    if (historyLiveMode)
                    {
                        var lh = await api.GetLiveHistoryPageAsync(null, token);
                        if (request != generation || closed) return;
                        (ok, error, items) = (lh.ok, lh.err, lh.items);
                        liveHistoryCursor = lh.nextCursor;
                        more = (items?.Count ?? 0) >= 20 && liveHistoryCursor.ViewAt > 0;
                    }
                    else
                    {
                        (ok, error, items) = await api.GetCloudHistoryAsync(page);
                        more = (items?.Count ?? 0) >= 20;
                    }
                    break;
                case "稍后再看":
                    var later = await api.GetWatchLaterAsync();
                    (ok, error, items) = (later.ok, later.err, later.items);
                    break;
                case "收藏":
                {
                    var fl = await api.GetFavFoldersAsync();
                    if (request != generation || closed) return;
                    if (!fl.ok)
                    {
                        if (cachedFavFolders.Count == 0)
                        {
                            NotifyToast(fl.err ?? "读取收藏夹失败");
                            wallEndStatus.Text = fl.err ?? "读取收藏夹失败";
                            return;
                        }
                    }
                    else
                    {
                        cachedFavFolders = fl.folders ?? new();
                    }
                    if (cachedFavFolders.Count == 0) { wallEndStatus.Text = "还没有收藏夹"; return; }
                    var activeFolder = selectedFolderId.HasValue
                        ? cachedFavFolders.FirstOrDefault(f => f.Id == selectedFolderId.Value)
                        : null;
                    activeFolder ??= (lastSelectedFavFolderId.HasValue
                        ? cachedFavFolders.FirstOrDefault(f => f.Id == lastSelectedFavFolderId.Value)
                        : null) ?? cachedFavFolders[0];
                    selectedFolderId = activeFolder.Id;
                    selectedFolderTitle = activeFolder.Title;
                    lastSelectedFavFolderId = activeFolder.Id;
                    lastSelectedFavFolderTitle = activeFolder.Title;
                    RebuildFavFolderBar();
                    var favorites = await api.GetFavResourcesAsync(selectedFolderId.Value, page);
                    (ok, error, items, more) = (favorites.ok, favorites.err, favorites.items, favorites.hasMore);
                    break;
                }
                default:
                {
                    var p1 = await api.GetPopularAsync(page);
                    if (request != generation || closed) return;
                    if (!p1.ok) { ok = false; error = p1.err; break; }
                    ok = true;
                    var merged = new List<VideoItem>(p1.items ?? new());
                    var seen = new HashSet<string>(merged.Select(x => x.Bvid), StringComparer.OrdinalIgnoreCase);
                    if ((p1.items?.Count ?? 0) >= 20)
                    {
                        page++;
                        var p2 = await api.GetPopularAsync(page);
                        if (request != generation || closed) return;
                        if (p2.ok && p2.items is not null)
                        {
                            foreach (var v in p2.items) if (seen.Add(v.Bvid)) merged.Add(v);
                            more = p2.items.Count >= 20;
                        }
                    }
                    items = merged; break;
                }
            }

            if (request != generation || closed) return;
            if (!ok) { wallEndStatus.Text = error ?? "请求失败，请稍后刷新重试。"; NotifyToast(error ?? "请求失败"); return; }

            cards.MinCardWidth = 228;
            foreach (var item in items ?? new())
            {
                if (renderedKeys.Add(ItemDedupKey(item))) visibleItems.Add(item);
            }
            hasMorePages = more;
            if (section == "稍后再看") RebuildWatchLaterBar();
            editBar.IsVisible = (section == "历史" && !historyLiveMode) || section == "稍后再看" || (section == "收藏" && selectedFolderId.HasValue);
            ShowCards(visibleItems, token);
            wallEndStatus.Text = visibleItems.Count > 0
                ? $"已加载 {visibleItems.Count} 个视频 · {(hasMorePages ? "向下滑动自动加载更多" : "已经到底啦")}"
                : "这里暂时没有内容";
            SaveCurrentUserListSnapshot();
        }
        catch (Exception ex)
        {
            if (request == generation) { wallEndStatus.Text = "加载失败：" + ex.Message; NotifyToast("加载失败：" + ex.Message); }
        }
        finally
        {
            if (request == generation) { mainSpinner.IsActive = false; cards.IsVisible = true; }
        }
    }

    private static string ItemDedupKey(VideoItem item) =>
        !string.IsNullOrEmpty(item.Bvid) ? item.Bvid : $"live:{item.RoomId}:{item.Title}";

    private async Task MaybeLoadMoreAsync()
    {
        if (closed || loadingMore || !hasMorePages || !scroll.IsVisible) return;
        if (scroll.Extent.Height <= 0 || scroll.Viewport.Height <= 0) return;
        double remaining = scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y;
        if (remaining > 400) return;
        await LoadMoreAsync();
    }

    private async Task LoadMoreAsync()
    {
        if (closed || loadingMore || !hasMorePages || activeSilentRefreshGen == generation) return;
        loadingMore = true;
        int request = generation;
        int rev = listRevision;
        var token = pageCancellation.Token;
        int nextPage = page + 1;
        wallEndStatus.Text = "正在加载更多…";
        try
        {
            // Bangumi search pagination
            if (section == "搜索" && searchKindIndex == 2)
            {
                var br = await api.SearchAsync(keyword, nextPage, ContentKind.Bangumi, searchOrder);
                if (request != generation || rev != listRevision || closed) return;
                if (!br.Ok || br.Blocked || br.BangumiItems.Count == 0) { hasMorePages = false; wallEndStatus.Text = $"共 {cards.Children.Count} 部番剧 · 已经到底啦"; return; }
                page = nextPage;
                foreach (var b in br.BangumiItems)
                {
                    cards.Children.Add(new BangumiCardControl(b, async item =>
                    {
                        var d = await api.GetBangumiDetailAsync(item.SeasonId);
                        if (!d.ok || d.data is null) { NotifyToast(d.err ?? "读取番剧详情失败"); return; }
                        ShowEmbedded(d.data.Title, EnsureFeaturePages().BuildBangumiDetailView(d.data));
                    }, SaveImageAsync, token));
                }
                hasMorePages = br.HasMore;
                wallEndStatus.Text = hasMorePages ? $"已加载 {cards.Children.Count} 部番剧 · 向下滑动加载更多" : $"共 {cards.Children.Count} 部番剧 · 已经到底啦";
                return;
            }

            List<VideoItem>? fetched = null; bool ok = false; bool more = false;
            switch (section)
            {
                case "推荐":
                {
                    var merged = new List<VideoItem>();
                    for (int batch = 0; batch < 2; batch++)
                    {
                        var r = await api.GetRecommendAsync(false);
                        if (request != generation || rev != listRevision || closed) return;
                        if (!r.ok) break;
                        ok = true;
                        if (r.items is not null) merged.AddRange(r.items);
                    }
                    fetched = merged; more = merged.Count > 0; break;
                }
                case "历史":
                    if (historyLiveMode)
                    {
                        if (liveHistoryCursor.ViewAt <= 0) { ok = true; fetched = new(); more = false; break; }
                        var lh = await api.GetLiveHistoryPageAsync(liveHistoryCursor, token);
                        if (request != generation || rev != listRevision || closed) return;
                        (ok, fetched) = (lh.ok, lh.items);
                        if (lh.ok) liveHistoryCursor = lh.nextCursor;
                        more = (lh.items?.Count ?? 0) >= 20 && liveHistoryCursor.ViewAt > 0;
                    }
                    else { var h = await api.GetCloudHistoryAsync(nextPage); (ok, fetched) = (h.ok, h.items); more = (h.items?.Count ?? 0) >= 20; }
                    break;
                case "收藏" when selectedFolderId.HasValue:
                    var f = await api.GetFavResourcesAsync(selectedFolderId.Value, nextPage);
                    (ok, fetched, more) = (f.ok, f.items, f.hasMore); break;
                case "搜索" when searchKindIndex != 3:
                    var kind = searchKindIndex == 1 ? ContentKind.Live : ContentKind.Video;
                    var sr = await api.SearchAsync(keyword, nextPage, kind, searchOrder);
                    (ok, fetched, more) = (sr.Ok && !sr.Blocked, sr.Items, sr.HasMore); break;
                case "热门":
                    var p = await api.GetPopularAsync(nextPage);
                    (ok, fetched) = (p.ok, p.items); more = (p.items?.Count ?? 0) >= 20; break;
                default:
                    hasMorePages = false; return;
            }
            if (request != generation || rev != listRevision || closed) return;
            if (!ok || fetched is null || fetched.Count == 0)
            {
                hasMorePages = false;
                wallEndStatus.Text = $"共 {visibleItems.Count} 个视频 · 已经到底啦";
                return;
            }
            page = nextPage;
            var added = new List<VideoItem>();
            foreach (var item in fetched) if (renderedKeys.Add(ItemDedupKey(item))) added.Add(item);
            if (added.Count > 0) { visibleItems.AddRange(added); ShowCards(added, token); }
            hasMorePages = more && (added.Count > 0 || section == "推荐");
            wallEndStatus.Text = $"已加载 {visibleItems.Count} 个视频 · {(hasMorePages ? "向下滑动自动加载更多" : "已经到底啦")}";
            SaveCurrentUserListSnapshot();
        }
        catch { if (request == generation && !closed) wallEndStatus.Text = $"已加载 {visibleItems.Count} 个视频 · 向下滑动重试"; }
        finally { if (request == generation) loadingMore = false; }
    }

    private void ShowSearchRecovery(string? error)
    {
        var word = keyword;
        var panel = new StackPanel { Spacing = 16, MaxWidth = 640, Margin = new Thickness(0, 20) };
        panel.Children.Add(Text("搜索需要验证", 22, true));
        panel.Children.Add(Text(error ?? "请在官方搜索页完成验证后重试。"));
        var actions = new WrapPanel();
        var official = new Button { Content = "打开官方搜索页", Margin = new Thickness(0, 0, 10, 10) };
        official.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("https://search.bilibili.com/all?keyword=" + Uri.EscapeDataString(word)) { UseShellExecute = true }); }
            catch (Exception ex) { NotifyToast("打开官方搜索页失败：" + ex.Message); }
        };
        var signIn = new Button { Content = "重新登录 / 补全会话", Margin = new Thickness(0, 0, 10, 10) };
        signIn.Click += async (_, _) => { await ShowLoginAsync(); if (!closed && section == "搜索" && keyword == word) await LoadPageAsync(forceRefresh: true); };
        var retry = new Button { Content = "验证完成，重试", Margin = new Thickness(0, 0, 0, 10) };
        retry.Classes.Add("accent-btn");
        retry.Click += async (_, _) => { if (!closed && section == "搜索" && keyword == word) await LoadPageAsync(forceRefresh: true); };
        actions.Children.Add(official); actions.Children.Add(signIn); actions.Children.Add(retry);
        panel.Children.Add(actions);
        cards.Children.Add(panel);
    }

    private VideoCardActions MakeMainCardActions()
    {
        (string Label, Func<VideoItem, Task> Handler)? extra = null;
        int originGen = generation;
        string? originKey = CurrentUserListSnapshotKey();
        if (section == "收藏" && selectedFolderId.HasValue)
        {
            long fid = selectedFolderId.Value;
            extra = ("移出当前收藏夹", async item =>
            {
                long aid = item.Aid;
                if (aid <= 0 && !string.IsNullOrWhiteSpace(item.Bvid)) { var d = await api.GetVideoAsync(item.Bvid); if (d.ok && d.data is not null) aid = d.data.Aid; }
                var r = await api.BatchDelFavResourcesAsync(fid, new[] { aid });
                if (r.ok) { RemoveCardForItem(item, originGen, originKey); NotifyToast("已移出收藏夹"); }
                else NotifyToast(r.err ?? "移出失败");
            });
        }
        else if (section == "稍后再看")
        {
            extra = ("移出稍后再看", async item =>
            {
                var r = await api.RemoveWatchLaterAsync(item.Aid);
                if (r.ok) { RemoveCardForItem(item, originGen, originKey); NotifyToast("已移出稍后再看"); }
                else NotifyToast(r.err ?? "移出失败");
            });
        }
        else if (section == "历史")
        {
            extra = ("删除该条历史", async item =>
            {
                long id = item.IsLive ? item.RoomId : item.Aid;
                if (id <= 0 && !item.IsLive && !string.IsNullOrWhiteSpace(item.Bvid)) { var d = await api.GetVideoAsync(item.Bvid); if (d.ok && d.data is not null) id = d.data.Aid; }
                var r = await api.DeleteHistoryAsync(id, item.IsLive ? ContentKind.Live : ContentKind.Video);
                if (r.ok) { RemoveCardForItem(item, originGen, originKey); NotifyToast("已删除观看记录"); }
                else NotifyToast(r.err ?? "删除失败");
            });
        }

        return new VideoCardActions(
            Play: PlayVideoItemAsync,
            OpenDetails: OpenDetails,
            OpenUpSpace: async item =>
            {
                long mid = item.OwnerMid;
                if (mid <= 0 && !string.IsNullOrWhiteSpace(item.Bvid))
                {
                    var d = await api.GetVideoAsync(item.Bvid);
                    if (d.ok && d.data is not null) mid = d.data.OwnerMid;
                }
                if (mid > 0) await EnsureFeaturePages().ShowSpaceDialog(mid);
                else NotifyToast("无法获取该 UP 主信息");
            },
            AddWatchLater: async item =>
            {
                if (!SessionManager.Instance.HasLogin) { NotifyToast("请先扫码登录"); return; }
                long aid = item.Aid;
                if (aid <= 0 && !string.IsNullOrWhiteSpace(item.Bvid))
                {
                    var d = await api.GetVideoAsync(item.Bvid);
                    if (!d.ok || d.data is null) { NotifyToast(d.err ?? "读取失败"); return; }
                    aid = d.data.Aid;
                }
                var r = await api.AddWatchLaterAsync(aid);
                NotifyToast(r.ok ? "已加入稍后再看" : (r.err ?? "加入失败"));
            },
            DownloadVideo: bvid => ShowDownloads(bvid),
            SaveCover: SaveImageAsync,
            ExtraMenu: extra);
    }

    private void RemoveCardForItem(VideoItem item, int expectedGen, string? originKey)
    {
        if (closed || generation != expectedGen)
        {
            if (originKey is not null) userListSnapshots.Remove(originKey);
            return;
        }
        var card = cards.Children.OfType<VideoCardControl>().FirstOrDefault(c => ReferenceEquals(c.Item, item));
        if (card is not null) cards.Children.Remove(card);
        visibleItems.Remove(item);
        renderedKeys.Remove(ItemDedupKey(item));
        UpdateEditSelectionCount();
        SaveCurrentUserListSnapshot();
    }

    private string? CurrentUserListSnapshotKey() => section switch
    {
        "历史" => historyLiveMode ? "历史:live" : "历史:video",
        "稍后再看" => "稍后再看",
        "收藏" when selectedFolderId.HasValue => $"收藏:{selectedFolderId.Value}",
        _ => null
    };

    private void SaveCurrentUserListSnapshot()
    {
        if (CurrentUserListSnapshotKey() is not { } key) return;
        if (visibleItems.Count == 0) { userListSnapshots.Remove(key); return; }
        userListSnapshots[key] = new SavedUserListSnapshot(
            new List<VideoItem>(visibleItems),
            hasMorePages,
            page,
            scroll.Offset.Y,
            key == "历史:live" ? liveHistoryCursor : default);
    }

    private void SaveCurrentUserListScrollOnly()
    {
        if (CurrentUserListSnapshotKey() is not { } key) return;
        if (userListSnapshots.TryGetValue(key, out var existing) && existing.Items.Count > 0)
            userListSnapshots[key] = existing with { ScrollY = scroll.Offset.Y };
    }

    private static List<VideoItem> DeduplicateItems(IEnumerable<VideoItem>? raw)
    {
        var list = new List<VideoItem>();
        if (raw == null) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in raw)
            if (seen.Add(ItemDedupKey(it))) list.Add(it);
        return list;
    }

    private static bool SameItemMeta(VideoItem a, VideoItem b) =>
        string.Equals(ItemDedupKey(a), ItemDedupKey(b), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Title, b.Title, StringComparison.Ordinal) &&
        string.Equals(a.Duration, b.Duration, StringComparison.Ordinal) &&
        string.Equals(a.ViewTimeText, b.ViewTimeText, StringComparison.Ordinal) &&
        string.Equals(a.Cover, b.Cover, StringComparison.Ordinal) &&
        a.ProgressSec == b.ProgressSec;

    private static bool SameItemSequence(IReadOnlyList<VideoItem> oldList, IReadOnlyList<VideoItem> freshList)
    {
        if (oldList.Count != freshList.Count) return false;
        for (int i = 0; i < oldList.Count; i++)
            if (!SameItemMeta(oldList[i], freshList[i]))
                return false;
        return true;
    }

    private static bool SameItemPrefix(IReadOnlyList<VideoItem> oldList, IReadOnlyList<VideoItem> freshFirstPage, bool freshHasMore)
    {
        if (!freshHasMore) return SameItemSequence(oldList, freshFirstPage);
        if (freshFirstPage.Count == 0) return oldList.Count == 0;
        if (oldList.Count < freshFirstPage.Count) return false;
        for (int i = 0; i < freshFirstPage.Count; i++)
            if (!SameItemMeta(oldList[i], freshFirstPage[i]))
                return false;
        return true;
    }

    private static bool SameFavFolders(IReadOnlyList<FavFolder> a, IReadOnlyList<FavFolder> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Id != b[i].Id ||
                a[i].MediaCount != b[i].MediaCount ||
                a[i].IsDefault != b[i].IsDefault ||
                a[i].Privacy != b[i].Privacy ||
                !string.Equals(a[i].Title, b[i].Title, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private async Task RefreshActiveUserListSilentlyAsync(int expectedGen, CancellationToken token)
    {
        if (closed || editMode || loadingMore || activeSilentRefreshGen == expectedGen || !SessionManager.Instance.HasLogin) return;
        if (section is not ("历史" or "稍后再看" or "收藏")) return;

        activeSilentRefreshGen = expectedGen;
        try
        {
            if (section == "收藏")
            {
                long? targetFolderId = selectedFolderId;
                var fl = await api.GetFavFoldersAsync();
                if (!fl.ok || fl.folders is null || closed || expectedGen != generation || section != "收藏" || editMode) return;

                if (fl.folders.Count == 0)
                {
                    cachedFavFolders.Clear();
                    foreach (var favKey in userListSnapshots.Keys.Where(k => k.StartsWith("收藏:", StringComparison.Ordinal)).ToList())
                        userListSnapshots.Remove(favKey);
                    favFolderBar.IsVisible = false;
                    editBar.IsVisible = false;
                    cards.Children.Clear();
                    renderedKeys.Clear();
                    visibleItems.Clear();
                    listRevision++;
                    wallEndStatus.Text = "还没有收藏夹";
                    return;
                }

                bool foldersChanged = !SameFavFolders(cachedFavFolders, fl.folders);
                cachedFavFolders = fl.folders;
                var target = (targetFolderId.HasValue ? cachedFavFolders.FirstOrDefault(f => f.Id == targetFolderId.Value) : null)
                             ?? cachedFavFolders[0];
                if (target.Id != selectedFolderId)
                {
                    selectedFolderId = target.Id;
                    selectedFolderTitle = target.Title;
                    lastSelectedFavFolderId = target.Id;
                    lastSelectedFavFolderTitle = target.Title;
                    await LoadPageAsync(forceRefresh: true);
                    return;
                }
                selectedFolderTitle = target.Title;
                if (foldersChanged) RebuildFavFolderBar();

                var favRes = await api.GetFavResourcesAsync(target.Id, 1);
                if (!favRes.ok || favRes.items is null || closed || expectedGen != generation || section != "收藏" || selectedFolderId != target.Id || editMode)
                    return;

                var fresh = DeduplicateItems(favRes.items);
                bool unchanged = page == 1
                    ? SameItemSequence(visibleItems, fresh) && hasMorePages == favRes.hasMore
                    : SameItemPrefix(visibleItems, fresh, favRes.hasMore);
                if (unchanged)
                {
                    SaveCurrentUserListSnapshot();
                    return;
                }
                ApplySilentListReplacement(fresh, favRes.hasMore, token);
                return;
            }

            if (section == "稍后再看")
            {
                var later = await api.GetWatchLaterAsync();
                if (!later.ok || later.items is null || closed || expectedGen != generation || section != "稍后再看" || editMode)
                    return;
                var fresh = DeduplicateItems(later.items);
                if (SameItemSequence(visibleItems, fresh))
                {
                    SaveCurrentUserListSnapshot();
                    return;
                }
                ApplySilentListReplacement(fresh, hasMore: false, token);
                RebuildWatchLaterBar();
                return;
            }

            if (section == "历史")
            {
                bool liveKind = historyLiveMode;
                if (liveKind)
                {
                    var lh = await api.GetLiveHistoryPageAsync(null, token);
                    if (!lh.ok || lh.items is null || closed || expectedGen != generation || section != "历史" || !historyLiveMode || editMode)
                        return;
                    var fresh = DeduplicateItems(lh.items);
                    bool freshHasMore = lh.items.Count >= 20 && lh.nextCursor.ViewAt > 0;
                    if (SameItemPrefix(visibleItems, fresh, freshHasMore))
                    {
                        if (page == 1)
                        {
                            liveHistoryCursor = lh.nextCursor;
                            hasMorePages = freshHasMore;
                        }
                        SaveCurrentUserListSnapshot();
                        return;
                    }
                    liveHistoryCursor = lh.nextCursor;
                    ApplySilentListReplacement(fresh, hasMore: freshHasMore, token);
                }
                else
                {
                    var res = await api.GetCloudHistoryAsync(1);
                    if (!res.ok || res.items is null || closed || expectedGen != generation || section != "历史" || historyLiveMode || editMode)
                        return;
                    var fresh = DeduplicateItems(res.items);
                    bool freshHasMore = res.items.Count >= 20;
                    if (SameItemPrefix(visibleItems, fresh, freshHasMore))
                    {
                        if (page == 1) hasMorePages = freshHasMore;
                        SaveCurrentUserListSnapshot();
                        return;
                    }
                    ApplySilentListReplacement(fresh, hasMore: freshHasMore, token);
                }
            }
        }
        catch { /* 静默刷新失败保留已有列表与滚动位置，不替换为错误页 */ }
        finally
        {
            if (activeSilentRefreshGen == expectedGen)
                activeSilentRefreshGen = -1;
        }
    }

    private void ApplySilentListReplacement(List<VideoItem> fresh, bool hasMore, CancellationToken token)
    {
        double prevY = scroll.Offset.Y;
        int expectedGen = generation;
        int expectedRev = ++listRevision;
        page = 1;
        hasMorePages = hasMore;
        cards.MinCardWidth = 228;
        cards.Children.Clear();
        renderedKeys.Clear();
        visibleItems.Clear();
        foreach (var it in fresh)
            if (renderedKeys.Add(ItemDedupKey(it))) visibleItems.Add(it);
        editBar.IsVisible = (section == "历史" && !historyLiveMode) || section == "稍后再看" || (section == "收藏" && selectedFolderId.HasValue);
        ShowCards(visibleItems, token);
        wallEndStatus.Text = visibleItems.Count > 0
            ? $"已加载 {visibleItems.Count} 个视频 · {(hasMorePages ? "向下滑动自动加载更多" : "已经到底啦")}"
            : "这里暂时没有内容";
        SaveCurrentUserListSnapshot();
        Dispatcher.UIThread.Post(() =>
        {
            if (!closed && generation == expectedGen && listRevision == expectedRev)
                scroll.Offset = new Vector(0, prevY);
        }, DispatcherPriority.Loaded);
    }

    private void ShowCards(List<VideoItem> items, CancellationToken token)
    {
        var actions = MakeMainCardActions();
        bool applyFilter = section is "热门" or "推荐" or "历史" or "收藏";
        foreach (var item in items)
        {
            var card = new VideoCardControl(item, actions, token)
            {
                IsSelectable = editMode,
                IsVisible = !applyFilter || FilterService.Instance.Allows(item)
            };
            card.SelectionToggled += (_, _) => UpdateEditSelectionCount();
            cards.Children.Add(card);
        }
    }

    private void OpenDetails(string bvid)
    {
        if (closed) return;
        if (detailWindows.TryGetValue(bvid, out var existing)) { existing.Activate(); return; }
        var window = new VideoDetailsWindow(api, bvid, OpenVideoAsync, () => ShowDownloads(bvid)); detailWindows[bvid] = window;
        window.Closed += (_, _) => detailWindows.Remove(bvid);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate(); window.Show(this); window.Activate();
    }
    private Task OpenVideoAsync(string bvid) => StartPlaybackAsync(bvid);
    private Task PlayVideoItemAsync(VideoItem item) => item.RoomId > 0 ? StartLiveAsync(item.RoomId, item.Title) : OpenVideoAsync(item.Bvid);

    private async Task<bool> StartLiveAsync(long roomId, string title)
    {
        if (openingPlayer) return false; openingPlayer = true;
        LiveDanmakuBridge? liveBridge = null;
        string? path = null;
        try
        {
            NotifyToast("正在获取直播地址…");
            var r = await api.GetLivePlayInfoAsync(roomId); if (!r.ok || r.info is null || string.IsNullOrEmpty(r.info.Url)) throw new InvalidOperationException(r.err ?? "直播未开播");
            string helper = Path.Combine(AppContext.BaseDirectory, "BiliDeskPlayer"); if (!File.Exists(helper)) helper = Path.GetFullPath("native/build/BiliDeskPlayer");
            var dir = Path.Combine(AppPaths.DataDir, "Playback"); Directory.CreateDirectory(dir); path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json");
            var descriptor = new PlaybackDescriptor(
                title,
                r.info.Url,
                null,
                "https://live.bilibili.com/",
                BiliDesk.Helpers.HttpDefaults.UserAgent,
                volume: Math.Clamp(SettingsStore.Instance.PlayerVolume, 0, 100),
                qualityQn: r.info.ActualQn,
                qualityOptions: r.info.Qualities.Select(q => new PlaybackQuality(q.qn, q.label)).ToList(),
                backupUrls: r.info.Lines.Skip(1).ToList(),
                chromeHideSeconds: Math.Clamp(SettingsStore.Instance.PlayerChromeHideSeconds, 0.5, 8.0),
                chromeTheme: PlaybackSession.ResolveChromeTheme());
            liveBridge = new LiveDanmakuBridge(api, roomId);
            descriptor = liveBridge.Attach(descriptor).WithPlayerBar();
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write }; if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(path, options)) await JsonSerializer.SerializeAsync(stream, descriptor);
            var start = new ProcessStartInfo(helper) { UseShellExecute = false, RedirectStandardError = true };
            start.ArgumentList.Add(path);
            start.ArgumentList.Add("-AppleLanguages");
            start.ArgumentList.Add("(zh-Hans)");
            var process = Process.Start(start) ?? throw new InvalidOperationException("播放器启动失败");
            AttachPlayerStderrLogger(process, $"live:{roomId}");
            PlayerProcessManager.Track(process);
            playbackBridges.Add(liveBridge);
            _ = CleanupPlaybackAsync(process, path, liveBridge);
            liveBridge = null; path = null;
            NotifyToast("已打开直播：" + title);
            return true;
        }
        catch (Exception ex) { AppLogger.Error("Live", ex, $"roomId={roomId}"); liveBridge?.Dispose(); if (path is not null) File.Delete(path); NotifyToast("直播打开失败：" + ex.Message); return false; }
        finally { openingPlayer = false; }
    }

    private async Task<bool> StartPlaybackAsync(string? bvid, long? folderId = null, string? folderTitle = null, IReadOnlyList<VideoItem>? initialQueue = null, int part = 1)
    {
        if (openingPlayer) return false;
        openingPlayer = true;
        NotifyToast(folderId.HasValue || initialQueue is not null ? "正在创建播放全部队列…" : "正在获取视频与播放地址…");
        PlaybackBridge? bridge = null; string? path = null;
        try
        {
            var session = PlaybackSession.ForApi(api, QualityPreference.RequestQn(SettingsStore.Instance.PreferredQualityQn), folderId, folderTitle, initialQueue);
            var descriptor = await session.StartAsync(bvid, part);
            if (!SettingsStore.Instance.EnableAutoAdvance) descriptor = descriptor with { autoAdvance = false };
            bridge = new PlaybackBridge(
                session,
                video => { Dispatcher.UIThread.Post(() => OpenDetails(video)); return Task.CompletedTask; },
                () => DanmakuService.LoadAsync(api, session, bridge!.StoppingToken),
                (videoBvid, videoCid, ct) => SubtitleService.GetTracksAsync(api, videoBvid, videoCid, ct),
                (url, ct) => SubtitleService.GetCuesByUrlAsync(api, url, ct),
                api,
                mid =>
                {
                    Dispatcher.UIThread.Post(async () =>
                    {
                        if (closed) return;
                        ShowMainWindow();
                        await EnsureFeaturePages().ShowSpaceDialog(mid);
                    });
                    return Task.CompletedTask;
                },
                dlBvid =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (closed) return;
                        ShowMainWindow();
                        ShowDownloads(dlBvid);
                    });
                    return Task.CompletedTask;
                });
            bridge.OpenLink = value => Dispatcher.UIThread.Post(() => OpenInlineLink(value));
            descriptor = bridge.Attach(descriptor).WithPlayerBar();
            string helper = Path.Combine(AppContext.BaseDirectory, "BiliDeskPlayer");
            if (!File.Exists(helper)) helper = Path.GetFullPath("native/build/BiliDeskPlayer");
            if (!File.Exists(helper)) throw new FileNotFoundException("播放器组件尚未构建，请运行构建脚本。");
            string dir = Path.Combine(AppPaths.DataDir, "Playback"); Directory.CreateDirectory(dir);
            path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(path, options))
                await JsonSerializer.SerializeAsync(stream, descriptor);
            var info = new ProcessStartInfo(helper) { UseShellExecute = false, RedirectStandardError = true };
            info.ArgumentList.Add(path);
            info.ArgumentList.Add("-AppleLanguages");
            info.ArgumentList.Add("(zh-Hans)");
            var process = Process.Start(info) ?? throw new InvalidOperationException("播放器启动失败");
            AttachPlayerStderrLogger(process, bvid ?? $"folder:{folderId}");
            PlayerProcessManager.Track(process);
            playbackBridges.Add(bridge);
            _ = CleanupPlaybackAsync(process, path, bridge);
            bridge = null; path = null;
            return true;
        }
        catch (Exception ex) { AppLogger.Error("Playback", ex, $"bvid={bvid}"); bridge?.Dispose(); if (path is not null) File.Delete(path); NotifyToast("播放失败：" + ex.Message); return false; }
        finally { openingPlayer = false; }
    }

    private static void AttachPlayerStderrLogger(Process process, string tag)
    {
        try
        {
            AppLogger.Info("Player", $"Launched BiliDeskPlayer pid={process.Id} ({tag})");
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) AppLogger.Warn("Player", $"[pid={process.Id}] {e.Data}"); };
            process.BeginErrorReadLine();
        }
        catch { }
    }

    private async Task CleanupPlaybackAsync(Process process, string path, IDisposable? bridge)
    {
        int pid = 0; try { pid = process.Id; } catch { }
        try
        {
            await process.WaitForExitAsync();
            AppLogger.Info("Player", $"Exited BiliDeskPlayer pid={pid} code={process.ExitCode}");
            File.Delete(path);
        }
        catch { }
        finally
        {
            if (pid > 0) PlayerProcessManager.Untrack(pid);
            bridge?.Dispose();
            if (bridge is not null) playbackBridges.Remove(bridge);
            process.Dispose();
            if (!closed) Dispatcher.UIThread.Post(TriggerSilentReturnRefresh);
        }
    }

    internal async Task ShowAccountsAsync()
    {
        var manager = SessionManager.Instance;
        var dialog = new Window { Title = "切换账号", Width = 460, Height = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var rows = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        foreach (var account in manager.Accounts)
        {
            var row = new DockPanel { Height = 58 };
            var remove = new Button { Content = "删除" };
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var face = new Image { Width = 40, Height = 40 };
            var name = Text("", 14, true);
            name.MaxLines = 1;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            var label = new DockPanel { Children = { face, name } };
            name.VerticalAlignment = VerticalAlignment.Center;
            var choose = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
            bool active = account.Mid == manager.CurrentMid;
            if (active) choose.Classes.Add("accent-btn");
            row.Children.Add(choose);
            rows.Children.Add(row);
            async Task Populate()
            {
                void Render(Account a)
                {
                    name.Text = (active ? "  当前 · " : "  ") + (string.IsNullOrWhiteSpace(a.Name) ? $"UID {a.Mid}" : a.Name);
                    if (!string.IsNullOrEmpty(a.Face)) _ = CoverLoader.LoadAsync(a.Face, face, decodeWidth: 96);
                }
                Render(account);
                try
                {
                    if ((string.IsNullOrWhiteSpace(account.Face) || string.IsNullOrWhiteSpace(account.Name) ||
                        account.Name == account.Mid.ToString() || account.Name.StartsWith("UID ")) &&
                        await manager.RefreshProfileAsync(api, account.Mid) is { } updated) Render(updated);
                }
                catch (Exception ex) { AppLogger.Warn("Account", ex.Message); }
            }
            _ = Populate();
            choose.Click += async (_, _) =>
            {
                try { manager.SwitchTo(account.Mid); dialog.Close(); await RefreshAccountAsync(); }
                catch (Exception ex) { NotifyToast(ex.Message); }
            };
            remove.Click += async (_, _) =>
            {
                try
                {
                    manager.RemoveAccount(account.Mid);
                    rows.Children.Remove(row);
                    if (active) { dialog.Close(); await RefreshAccountAsync(); }
                }
                catch (Exception ex) { NotifyToast(ex.Message); }
            };
        }
        var add = new Button { Content = "添加账号" };
        add.Click += async (_, _) => { dialog.Close(); await ShowLoginAsync(fresh: true); };
        if (manager.HasLogin)
        {
            var repair = new Button { Content = "补全当前网页会话" };
            repair.Click += async (_, _) => { dialog.Close(); await ShowLoginAsync(); };
            rows.Children.Add(repair);
        }
        rows.Children.Add(add);
        dialog.Content = MacTheme.WrapDialog(dialog, new ScrollViewer { Content = rows }, "切换账号");
        await dialog.ShowDialog(this);
    }

    private long subscriptionVersion = -1;
    internal void ShowCollection(SeasonInfo season, string bvid) => EnsureFeaturePages().ShowCollection(season, bvid);
    private long? accountMid;
    private async Task RefreshAccountAsync()
    {
        var identity = SessionManager.Instance.Current;
        var mid = SessionManager.Instance.CurrentMid;
        if (accountMid != mid)
        {
            bool refresh = accountMid.HasValue;
            accountMid = mid;
            cachedUser = null;
            RefreshGreeting();
            cachedUserAvatar = null;
            cachedFavFolders.Clear();
            selectedFolderId = null;
            lastSelectedFavFolderId = null;
            lastSelectedFavFolderTitle = "";
            userListSnapshots.Clear();
            featurePages = null;
            featurePageCache.Clear();
            if (refresh)
            {
                CloseEmbedded();
                await LoadPageAsync(forceRefresh: true);
            }
        }
        if (!SessionManager.Instance.HasLogin)
        {
            cachedUser = null;
            cachedUserAvatar = null;
            cachedFavFolders.Clear();
            userListSnapshots.Clear();
            featurePageCache.Clear();
            if (section is "我的" or "动态" or "关注" or "消息" or "历史" or "收藏" or "稍后再看") _ = LoadPageAsync(forceRefresh: true);
            return;
        }
        var user = await api.GetUserStateAsync();
        if (identity != SessionManager.Instance.Current) return;
        if (user.ok && user.data?.IsLogin == true)
        {
            SessionManager.Instance.UpdateProfile(user.data);
            cachedUser = user.data;
            RefreshGreeting();
            featurePageCache.Clear();
            if (!string.IsNullOrWhiteSpace(user.data.Face))
            {
                var bmp = await CoverLoader.LoadBitmapAsync(user.data.Face, decodeWidth: 96);
                if (identity != SessionManager.Instance.Current) return;
                if (!closed && bmp is not null) cachedUserAvatar = bmp;
            }
            if (section is "我的" or "动态" or "关注" or "消息" or "历史" or "收藏" or "稍后再看") _ = LoadPageAsync(forceRefresh: true);
        }
    }

    private async Task ShowAccountDialogAsync()
    {
        if (!SessionManager.Instance.HasLogin) { await ShowAccountsAsync(); return; }
        var user = cachedUser;
        if (user is null)
        {
            var r = await api.GetUserStateAsync();
            if (r.ok && r.data?.IsLogin == true) { user = r.data; cachedUser = user; }
        }
        var dialog = new Window { Title = "账号管理", Width = 400, Height = 360, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var stack = new StackPanel { Margin = new Thickness(28), Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch };
        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, VerticalAlignment = VerticalAlignment.Center };
        if (cachedUserAvatar is not null)
        {
            headerRow.Children.Add(new Border
            {
                Width = 56, Height = 56, CornerRadius = new CornerRadius(28), ClipToBounds = true,
                Child = new Image { Source = cachedUserAvatar, Width = 56, Height = 56, Stretch = Stretch.UniformToFill }
            });
        }
        var infoStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(Text(user?.Name ?? "已登录用户", 18, true));
        infoStack.Children.Add(Text(user is not null ? $"LV{user.Level}  ·  硬币 {user.Coins:0.#}  ·  UID {user.Mid}" : "会话已保存", 12.5));
        headerRow.Children.Add(infoStack);
        stack.Children.Add(headerRow);

        var goSpace = new Button { Content = "前往个人空间", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        goSpace.Classes.Add("accent-btn");
        goSpace.Click += async (_, _) => { dialog.Close(); await SwitchSectionAsync("我的"); };
        stack.Children.Add(goSpace);

        var relogin = new Button { Content = "切换账号 / 添加账号", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        relogin.Click += async (_, _) => { dialog.Close(); await ShowAccountsAsync(); };
        stack.Children.Add(relogin);

        var logout = new Button { Content = "退出当前账号", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        logout.Classes.Add("danger-btn");
        logout.Click += async (_, _) => { SessionManager.Instance.Clear(); dialog.Close(); await RefreshAccountAsync(); NotifyToast("已退出当前账号"); };
        stack.Children.Add(logout);

        dialog.Content = MacTheme.WrapDialog(dialog, stack, "账号管理");
        await dialog.ShowDialog(this);
    }

    private async Task ShowLoginAsync(bool fresh = false)
    {
        double uiFactor = Math.Clamp(SettingsStore.Instance.UiScalePercent / 100.0, 0.8, 1.5);
        double loginW = Math.Round(440 * Math.Max(1.0, uiFactor));
        double loginH = Math.Round(640 * Math.Max(1.0, uiFactor));
        var loginScreen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (loginScreen is not null)
        {
            var area = loginScreen.WorkingArea;
            var scale = Math.Max(1.0, loginScreen.Scaling);
            loginW = Math.Max(380, Math.Min(loginW, area.Width / scale - 40));
            loginH = Math.Max(460, Math.Min(loginH, area.Height / scale - 40));
        }
        var dialog = new Window
        {
            Title = "哔哩哔哩登录",
            Width = loginW,
            Height = loginH,
            MinWidth = 380,
            MinHeight = 460,
            CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var stack = new StackPanel { Margin = new Thickness(28), Spacing = 16, HorizontalAlignment = HorizontalAlignment.Stretch };
        stack.Children.Add(Text("使用哔哩哔哩 App 扫码", 20, true));
        var qr = new Image { Width = 240, Height = 240 }; stack.Children.Add(qr);
        var message = Text("正在获取二维码…", 13); stack.Children.Add(message);
        var refresh = new Button { Content = "刷新二维码", HorizontalAlignment = HorizontalAlignment.Center }; stack.Children.Add(refresh);
        if (SessionManager.Instance.HasLogin)
        {
            var logout = new Button { Content = "退出当前账号", HorizontalAlignment = HorizontalAlignment.Center };
            logout.Click += async (_, _) => { SessionManager.Instance.Clear(); dialog.Close(); await RefreshAccountAsync(); NotifyToast("已退出当前账号"); };
            stack.Children.Add(logout);
        }
        using var cancel = new CancellationTokenSource(); Bitmap? qrBitmap = null; int qrGeneration = 0;
        var webLogin = new Button { Content = "官方网页登录 / 补全会话", HorizontalAlignment = HorizontalAlignment.Center }; stack.Children.Add(webLogin);
        webLogin.Click += async (_, _) =>
        {
            webLogin.IsEnabled = false; ++qrGeneration; message.Text = "已打开官方网页登录窗口…";
            try
            {
                if (await MacWebLogin.OpenAsync(fresh))
                {
                    await api.EnsureBuvidAsync();
                    SessionManager.Instance.BackfillRiskCookies(new Dictionary<string, string>());
                    await RefreshAccountAsync();
                    _ = api.WarmUpWriteAsync();
                    NotifyToast("网页登录成功");
                    dialog.Close();
                }
                else message.Text = "已关闭网页登录，可刷新二维码继续";
            }
            catch (Exception ex) { message.Text = "网页登录失败：" + ex.Message; }
            finally { webLogin.IsEnabled = true; refresh.IsEnabled = true; }
        };
        dialog.Content = MacTheme.WrapDialog(dialog, new ScrollViewer { Content = stack });
        dialog.Closed += (_, _) => { cancel.Cancel(); qrBitmap?.Dispose(); };

        async Task Generate()
        {
            var version = ++qrGeneration; refresh.IsEnabled = false; message.Text = "正在获取二维码…";
            try
            {
                _ = api.EnsureBuvidAsync();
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
                        message.Text = "登录成功，正在初始化安全设备指纹…";
                        SessionManager.Instance.UpdateFromCookies(state.cookies);
                        await api.EnsureBuvidAsync();
                        SessionManager.Instance.BackfillRiskCookies(new Dictionary<string, string>());
                        await RefreshAccountAsync();
                        _ = api.WarmUpWriteAsync();
                        featurePageCache.Clear();
                        NotifyToast("扫码登录成功");
                        dialog.Close();
                        return;
                    }
                    if (state.state == QrLoginState.Expired) { message.Text = "二维码已过期，请刷新"; return; }
                    message.Text = state.state == QrLoginState.Scanned ? "扫描成功，请在手机端确认" : state.message ?? "等待扫码，请在手机端确认登录";
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!cancel.IsCancellationRequested) message.Text = "登录失败：" + ex.Message; }
            finally { if (!cancel.IsCancellationRequested && version == qrGeneration) refresh.IsEnabled = true; }
        }
        refresh.Click += async (_, _) => await Generate();
        dialog.Opened += async (_, _) => await Generate();
        await dialog.ShowDialog(this);
    }

    private async Task CheckUpdatesAsync()
    {
        var settings = SettingsStore.Instance; if (!settings.AutoCheckUpdate || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BILIDESK_SCREENSHOT"))) return;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var found = await new MacUpdateService(http).CheckAsync(settings.MacUpdateRepository, settings.MacUpdateChannel);
            if (closed || !found.Available || found.Version == settings.SkippedVersion || found.ReleaseUrl is null) return;
            await ShowUpdatePrompt(this, found, showSkipButton: true);
        }
        catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
    }

    internal static Task ShowUpdatePrompt(Window owner, MacUpdateResult found, bool showSkipButton = true)
    {
        var settings = SettingsStore.Instance;
        var prompt = new Window { Title = "发现新版本", Width = 560, Height = 460, MinWidth = 460, MinHeight = 340, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var header = new StackPanel { Spacing = 4 };
        header.Children.Add(Text($"发现 BiliDesk for Mac {found.Version}", 18, true));
        string metaLine = $"当前版本 {MacUpdateService.CurrentVersion}";
        if (!string.IsNullOrWhiteSpace(found.PublishedAt) && DateTimeOffset.TryParse(found.PublishedAt, out var pub))
            metaLine += $" · 发布于 {pub.ToLocalTime():yyyy-MM-dd HH:mm}";
        if (found.AssetSize is long sz && sz > 0)
            metaLine += $" · {MacUpdateDownloader.FormatBytes(sz)}";
        header.Children.Add(Text(metaLine, 12));

        string notesText = string.IsNullOrWhiteSpace(found.ReleaseNotes) ? found.Message : found.ReleaseNotes.Trim();

        // In-app download progress panel
        var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 6, IsIndeterminate = false };
        var progressLabel = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        progressLabel[!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("MutedBrush");
        var downloadPanel = new StackPanel { Spacing = 6, IsVisible = false };
        downloadPanel.Children.Add(progressBar);
        downloadPanel.Children.Add(progressLabel);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        CancellationTokenSource? downloadCts = null;
        string? downloadedPath = null;

        if (showSkipButton)
        {
            var skip = new Button { Content = "跳过此版本" };
            skip.Click += (_, _) => { settings.SkippedVersion = found.Version; settings.Save(); prompt.Close(); };
            btns.Children.Add(skip);
        }

        if (!string.IsNullOrWhiteSpace(found.ReleaseUrl))
        {
            var openPage = new Button { Content = "打开发布页" };
            openPage.Click += (_, _) => Process.Start(new ProcessStartInfo(found.ReleaseUrl) { UseShellExecute = true });
            btns.Children.Add(openPage);
        }

        var revealBtn = new Button { Content = "在 Finder 中显示", IsVisible = false };
        revealBtn.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(downloadedPath) && File.Exists(downloadedPath))
                Process.Start(new ProcessStartInfo("open") { ArgumentList = { "-R", downloadedPath }, UseShellExecute = false });
        };
        btns.Children.Add(revealBtn);

        var later = new Button { Content = showSkipButton ? "以后再说" : "关闭" };
        later.Click += (_, _) => prompt.Close();
        btns.Children.Add(later);

        if (!string.IsNullOrWhiteSpace(found.AssetDownloadUrl))
        {
            var actionBtn = new Button { Content = "下载安装包" };
            actionBtn.Classes.Add("accent-btn");
            actionBtn.Click += async (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(downloadedPath) && File.Exists(downloadedPath))
                {
                    Process.Start(new ProcessStartInfo("open") { ArgumentList = { downloadedPath }, UseShellExecute = false });
                    return;
                }
                if (downloadCts is not null)
                {
                    downloadCts.Cancel();
                    return;
                }

                var cts = new CancellationTokenSource();
                downloadCts = cts;
                downloadPanel.IsVisible = true;
                revealBtn.IsVisible = false;
                actionBtn.Content = "取消下载";
                progressBar.IsIndeterminate = true;
                progressLabel.Text = "正在连接 GitHub 下载安装包…";

                try
                {
                    var path = await MacUpdateDownloader.DownloadAsync(found, p =>
                    {
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            if (p.TotalBytes is long tot && tot > 0)
                            {
                                progressBar.IsIndeterminate = false;
                                progressBar.Value = Math.Clamp(p.BytesReceived * 100.0 / tot, 0, 100);
                                var speedPart = p.BytesPerSecond > 0 ? $" · {MacUpdateDownloader.FormatBytes((long)p.BytesPerSecond)}/s" : "";
                                var etaPart = MacUpdateDownloader.FormatEta(p.Remaining);
                                if (!string.IsNullOrEmpty(etaPart)) etaPart = " · " + etaPart;
                                progressLabel.Text = $"{p.Phase}：{MacUpdateDownloader.FormatBytes(p.BytesReceived)} / {MacUpdateDownloader.FormatBytes(tot)}{speedPart}{etaPart}";
                            }
                            else
                            {
                                progressBar.IsIndeterminate = true;
                                var speedPart = p.BytesPerSecond > 0 ? $" · {MacUpdateDownloader.FormatBytes((long)p.BytesPerSecond)}/s" : "";
                                progressLabel.Text = $"{p.Phase}：{MacUpdateDownloader.FormatBytes(p.BytesReceived)}{speedPart}";
                            }
                        });
                    }, cts.Token);

                    downloadedPath = path;
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = 100;
                    progressLabel.Text = $"下载完成并已就绪：{path}";
                    actionBtn.Content = "打开安装包";
                    revealBtn.IsVisible = true;
                }
                catch (OperationCanceledException)
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = 0;
                    progressLabel.Text = "已取消下载并清理临时文件。";
                    actionBtn.Content = "下载安装包";
                }
                catch (Exception ex)
                {
                    progressBar.IsIndeterminate = false;
                    progressBar.Value = 0;
                    progressLabel.Text = $"下载失败：{ex.Message}（可点击「打开发布页」手动下载）";
                    actionBtn.Content = "重试下载";
                }
                finally
                {
                    downloadCts = null;
                    cts.Dispose();
                }
            };
            btns.Children.Add(actionBtn);
        }

        prompt.Closing += (_, _) => { try { downloadCts?.Cancel(); } catch { } };

        var footer = new StackPanel { Spacing = 10 };
        footer.Children.Add(downloadPanel);
        footer.Children.Add(btns);
        BuildAnnouncement(prompt, header, notesText, footer);
        return prompt.ShowDialog(owner);
    }

    private static SelectableTextBlock BuildAnnouncement(Window prompt, StackPanel header, string notesText, Control footer)
    {
        var body = new SelectableTextBlock { Text = notesText, FontSize = 13, TextWrapping = TextWrapping.Wrap, LineHeight = 20 };
        var notesBox = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 12),
            Child = new ScrollViewer { Content = body }
        };
        notesBox[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("CardBackground");
        notesBox[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SubtleBorderBrush");

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(22, 18), RowSpacing = 12 };
        layout.Children.Add(header);
        Grid.SetRow(notesBox, 1); layout.Children.Add(notesBox);
        Grid.SetRow(footer, 2); layout.Children.Add(footer);
        prompt.Content = MacTheme.WrapDialog(prompt, layout, "更新公告");
        return body;
    }

    internal static Task ShowAnnouncement(Window owner)
    {
        var prompt = new Window { Title = "更新公告", Width = 540, Height = 420, MinWidth = 440,
            MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var header = new StackPanel();
        var version = MacUpdateService.CurrentVersion;
        header.Children.Add(Text($"BiliDesk for Mac {version}", 18, true));
        var fetch = new Button { Content = "读取 GitHub 完整公告" };
        var close = new Button { Content = "关闭" };
        close.Click += (_, _) => prompt.Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { fetch, close } };
        const string highlights =
            "• 听视频按需补音轨 & 小窗自适应布局：从 ≤720P 单流切入「听视频」时自动按需补拉 DASH 独立音轨（无可用音轨时友好提示不中断播放）；重写听视频画布布局，在窄屏/小窗下自动切换紧凑模式，保证进度条与播放键完整可见可点击。\n\n" +
            "• 默认长按倍速（1.5× / 2.0× / 3.0×）与视频长按快进（#206）：支持在设置页自定义长按快进倍速，键盘 → 与视频画面左键长按共用并实时生效（常规倍速已达所选档位时自动升档，最高 3×）。\n\n" +
            "• 「我的」页默认展示自定义（#206）：可在设置页将「我的」下方内容区默认切换为我的收藏、观看记录或稍后再看，支持页内快捷切换与静默返回刷新。\n\n" +
            "• 设置页升级八分类 + 实时搜索 & 侧边栏微动效：设置页拆分为 8 个清晰分类卡片（外观与显示 / 常规与行为 / 播放与画质 / 弹幕与跳过 / 网络与解码 / 快捷键 / 下载与缓存 / 关于与诊断）并内置实时关键词搜索；主窗口左侧导航栏新增强调色竖条指示器与平滑过渡动画。\n\n" +
            "• 一键三连默认收藏夹匹配优化（#208）：三连时优先识别已在收藏夹及默认收藏夹，避免误加到非默认首夹。";
        var body = BuildAnnouncement(prompt, header, highlights, buttons);
        fetch.Click += async (_, _) =>
        {
            fetch.IsEnabled = false;
            try
            {
                string repo = SettingsStore.Instance.MacUpdateRepository;
                if (!Regex.IsMatch(repo, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")) throw new FormatException();
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("BiliDeskMac/" + version);
                foreach (string tag in new[] { "v" + version, version })
                {
                    using var response = await http.GetAsync($"https://api.github.com/repos/{repo}/releases/tags/{tag}");
                    if (response.StatusCode == HttpStatusCode.NotFound) continue;
                    response.EnsureSuccessStatusCode();
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var notes = doc.RootElement.GetProperty("body").GetString();
                    if (!string.IsNullOrWhiteSpace(notes)) { body.Text = notes; return; }
                }
                body.Text = highlights + "\n\n未找到当前版本的完整公告。";
            }
            catch (Exception ex) { CoreDiagnostics.ReportError(ex); body.Text = highlights + "\n\n在线读取失败，请稍后重试。"; }
            finally { fetch.IsEnabled = true; }
        };
        return prompt.ShowDialog(owner);
    }

    internal void ShowSettings() => _ = SwitchSectionAsync("设置");

    private async Task CaptureIfRequestedAsync()
    {
        var path = Environment.GetEnvironmentVariable("BILIDESK_SCREENSHOT"); if (string.IsNullOrWhiteSpace(path)) return;
        Window target = this;
        var capture = Environment.GetEnvironmentVariable("BILIDESK_CAPTURE_WINDOW");
        if (capture == "settings") target = new SettingsWindow(api);
        else if (capture == "downloads") { downloads ??= DownloadManager.ForApi(api); target = new DownloadsWindow(api, downloads); }
        else if (capture == "details") target = new VideoDetailsWindow(api, "BV1TgN8zdEim", OpenVideoAsync, () => ShowDownloads());
        if (target != this) target.Show(this);
        await Task.Delay(3500);
        using var bitmap = new RenderTargetBitmap(new PixelSize((int)target.Width, (int)target.Height), new Vector(96, 96));
        bitmap.Render(target); bitmap.Save(path); if (target != this) target.Close(); Close();
    }
}
