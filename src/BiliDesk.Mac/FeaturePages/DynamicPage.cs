using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

public sealed partial class FeaturePages
{
    private static Avalonia.Controls.Shapes.Path MakeDynIcon(string geom, double size = 16, double stroke = 1.65)
    {
        var p = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(geom),
            StrokeThickness = stroke,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        p.Bind(Avalonia.Controls.Shapes.Shape.StrokeProperty, new Avalonia.Data.Binding("Foreground")
        {
            RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) }
        });
        return p;
    }

    internal static Border MakeFloatingSquareBtn(string tip, string iconGeom, Func<Task> onClick, string? accentTintKey = null)
    {
        var btn = new Button
        {
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = MakeDynIcon(iconGeom, 17, 1.75)
        };
        btn.Classes.Add("floating-square-btn");
        btn[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension(accentTintKey ?? "HeadingBrush");
        ToolTip.SetTip(btn, tip);
        bool running = false;
        btn.Click += async (_, _) =>
        {
            if (running) return;
            running = true;
            try { await onClick(); }
            catch { }
            finally { running = false; }
        };
        var wrap = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 14, OffsetY = 4, Color = Color.Parse("#2B000000") }),
            Child = btn
        };
        wrap[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        wrap[!Border.BorderBrushProperty] = new DynamicResourceExtension("GlassSidebarBorder");
        return wrap;
    }

    private Control BuildRichDynamicsPage()
    {
        var scope = new PageScope();
        var rootGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("238,*"),
            ColumnSpacing = 18
        };
        rootGrid.DetachedFromVisualTree += (_, _) =>
        {
            scope.Active = false;
            scope.Cancel.Cancel();
        };

        // State
        var allUps = new List<DynamicUpEntry>();
        var liveUsers = new List<DynamicLiveUser>();
        var loadedPosts = new List<DynamicPost>();
        long? selectedUpMid = null;
        string selectedUpName = "全部动态";
        bool wallMode = SettingsStore.Instance.FollowCardWall;
        bool liveExpanded = false;
        bool feedBusy = false;
        bool hasMore = false;
        string? nextOffset = null;
        string upFilterText = "";
        string postFilterText = "";

        // ---- LEFT COLUMN: UP Search + All Dynamics + UP List ----
        var leftGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), RowSpacing = 10 };
        var upSearch = new TextBox
        {
            Watermark = "搜索已关注的 UP",
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12, 7),
            FontSize = 12.5
        };
        Grid.SetRow(upSearch, 0);
        leftGrid.Children.Add(upSearch);

        var allDynBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 8),
            BorderThickness = new Thickness(0)
        };
        var allDynIcon = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(16),
            Child = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M12 4A4 4 0 0 1 16 8C16 10.2 14.2 12 12 12M12 20A4 4 0 0 1 8 16C8 13.8 9.8 12 12 12M4 12A4 4 0 0 1 8 8C10.2 8 12 9.8 12 12M20 12A4 4 0 0 1 16 16C13.8 16 12 14.2 12 12"),
                StrokeThickness = 1.8,
                StrokeLineCap = PenLineCap.Round,
                Width = 17,
                Height = 17,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        allDynIcon[!Border.BackgroundProperty] = new DynamicResourceExtension("SelectedBackground");
        ((Avalonia.Controls.Shapes.Path)allDynIcon.Child)[!Avalonia.Controls.Shapes.Shape.StrokeProperty] = new DynamicResourceExtension("AccentBrush");
        var allDynRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        allDynRow.Children.Add(allDynIcon);
        allDynRow.Children.Add(Text("全部动态", 13.5, true));
        allDynBtn.Content = allDynRow;
        Grid.SetRow(allDynBtn, 1);
        leftGrid.Children.Add(allDynBtn);

        var upListStack = new StackPanel { Spacing = 4, Margin = new Thickness(0, 2, 4, 16) };
        var upScroll = new ScrollViewer
        {
            Content = upListStack,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(upScroll, 2);
        leftGrid.Children.Add(upScroll);
        Grid.SetColumn(leftGrid, 0);
        rootGrid.Children.Add(leftGrid);

        // ---- RIGHT COLUMN: Header + Collapsible Live Banner + Feed Scroll + Bottom-Right Floating Buttons ----
        var rightHost = new Grid();
        var rightLayout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"), RowSpacing = 10 };

        // Header bar: "{UP} 的动态"  |  🔍  [动态卡 | 卡片墙]
        var rightHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10 };
        var feedTitle = Text("全部动态", 15, true);
        feedTitle.VerticalAlignment = VerticalAlignment.Center;
        rightHeader.Children.Add(feedTitle);

        var postSearchBox = new TextBox
        {
            Watermark = "筛选当前动态关键词…",
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 6),
            FontSize = 12.5,
            IsVisible = false
        };

        var searchToggleBtn = new Button
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = MakeDynIcon("M11 19A8 8 0 1 0 11 3A8 8 0 0 0 11 19ZM21 21L16.65 16.65", 14, 1.7)
        };
        searchToggleBtn[!TemplatedControl.BackgroundProperty] = new DynamicResourceExtension("ControlBackground");
        searchToggleBtn[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        ToolTip.SetTip(searchToggleBtn, "搜索当前动态");
        searchToggleBtn.Click += (_, _) =>
        {
            postSearchBox.IsVisible = !postSearchBox.IsVisible;
            if (!postSearchBox.IsVisible) postSearchBox.Text = "";
            else postSearchBox.Focus();
        };
        Grid.SetColumn(searchToggleBtn, 1);
        rightHeader.Children.Add(searchToggleBtn);

        // Segmented toggle: 动态卡 | 卡片墙
        var modeCardBtn = new Button { Content = "动态卡", Padding = new Thickness(12, 5), FontSize = 12, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0) };
        var modeWallBtn = new Button { Content = "卡片墙", Padding = new Thickness(12, 5), FontSize = 12, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0) };
        var modeSegment = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        modeSegment.Children.Add(modeCardBtn);
        modeSegment.Children.Add(modeWallBtn);
        Grid.SetColumn(modeSegment, 2);
        rightHeader.Children.Add(modeSegment);

        Grid.SetRow(rightHeader, 0);
        rightLayout.Children.Add(rightHeader);

        Grid.SetRow(postSearchBox, 1);
        rightLayout.Children.Add(postSearchBox);

        // Collapsible "关注直播 · N" banner
        var liveHeaderLabel = Text("关注直播 · 0", 12.5, true);
        liveHeaderLabel.VerticalAlignment = VerticalAlignment.Center;
        var liveChevron = Text("⌄", 13);
        liveChevron.VerticalAlignment = VerticalAlignment.Center;
        var liveBannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8 };
        var liveDotIcon = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M12 12A1.5 1.5 0 1 0 12 12.01M8.5 8.5A5 5 0 0 0 8.5 15.5M15.5 8.5A5 5 0 0 1 15.5 15.5"),
            StrokeThickness = 1.6,
            StrokeLineCap = PenLineCap.Round,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };
        liveDotIcon[!Avalonia.Controls.Shapes.Shape.StrokeProperty] = new DynamicResourceExtension("AccentBrush");
        liveBannerGrid.Children.Add(liveDotIcon);
        Grid.SetColumn(liveHeaderLabel, 1); liveBannerGrid.Children.Add(liveHeaderLabel);
        Grid.SetColumn(liveChevron, 2); liveBannerGrid.Children.Add(liveChevron);

        var liveBannerBtn = new Button
        {
            Content = liveBannerGrid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(14, 9),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1)
        };
        liveBannerBtn[!TemplatedControl.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        liveBannerBtn[!TemplatedControl.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        var liveWrap = new WrapPanel { Orientation = Orientation.Horizontal, IsVisible = false, Margin = new Thickness(0, 8, 0, 2) };
        var liveSection = new StackPanel { IsVisible = false };
        liveSection.Children.Add(liveBannerBtn);
        liveSection.Children.Add(liveWrap);
        liveBannerBtn.Click += (_, _) =>
        {
            liveExpanded = !liveExpanded;
            liveWrap.IsVisible = liveExpanded;
            liveChevron.Text = liveExpanded ? "⌃" : "⌄";
        };
        Grid.SetRow(liveSection, 2);
        rightLayout.Children.Add(liveSection);

        // Feed container (switches between centered single-column StackPanel and multi-column WrapPanel)
        var feedHost = new StackPanel { Spacing = 14, Margin = new Thickness(0, 2, 0, 28) };
        var feedScroll = new ScrollViewer
        {
            Content = feedHost,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(feedScroll, 3);
        rightLayout.Children.Add(feedScroll);

        rightHost.Children.Add(rightLayout);

        // ---- UI Rendering Helpers ----
        void UpdateModeButtons()
        {
            modeCardBtn.Background = !wallMode ? MacTheme.BrushOf("SelectedBackground") : MacTheme.BrushOf("ControlBackground");
            modeCardBtn.Foreground = !wallMode ? MacTheme.BrushOf("AccentBrush") : MacTheme.BrushOf("MutedBrush");
            modeWallBtn.Background = wallMode ? MacTheme.BrushOf("SelectedBackground") : MacTheme.BrushOf("ControlBackground");
            modeWallBtn.Foreground = wallMode ? MacTheme.BrushOf("AccentBrush") : MacTheme.BrushOf("MutedBrush");
        }

        void RenderLiveBanner()
        {
            liveWrap.Children.Clear();
            liveHeaderLabel.Text = $"关注直播 · {liveUsers.Count}";
            liveSection.IsVisible = liveUsers.Count > 0;
            foreach (var live in liveUsers)
            {
                var l = live;
                var avImg = new Image { Width = 32, Height = 32, Stretch = Stretch.UniformToFill };
                var avClip = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(16), ClipToBounds = true, BorderThickness = new Thickness(1.5), Child = avImg };
                avClip[!Border.BorderBrushProperty] = new DynamicResourceExtension("AccentBrush");
                if (!string.IsNullOrEmpty(l.Face)) _ = LoadCoverAsync(l.Face, avImg, scope);
                var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 145 };
                var nameTb = Text(l.Name, 12, true); nameTb.TextTrimming = TextTrimming.CharacterEllipsis; nameTb.MaxLines = 1;
                var titleTb = Text(l.Title, 11); titleTb.TextTrimming = TextTrimming.CharacterEllipsis; titleTb.MaxLines = 1;
                info.Children.Add(nameTb);
                info.Children.Add(titleTb);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(avClip);
                row.Children.Add(info);
                var chip = new Button
                {
                    Content = row,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(10, 6),
                    Margin = new Thickness(0, 0, 8, 8)
                };
                chip.Click += async (_, _) => await play(new VideoItem { RoomId = l.RoomId, Title = string.IsNullOrEmpty(l.Title) ? $"{l.Name} 的直播" : l.Title, Author = l.Name, OwnerMid = l.Mid });
                liveWrap.Children.Add(chip);
            }
        }

        Func<bool, Task>? loadFeedFn = null;

        var updateRows = new List<Action>();
        void RefreshSelection()
        {
            allDynBtn.Background = selectedUpMid is null ? MacTheme.BrushOf("SelectedBackground") : Brushes.Transparent;
            foreach (var update in updateRows) update();
        }

        void RenderUpList()
        {
            allDynBtn.Background = selectedUpMid is null ? MacTheme.BrushOf("SelectedBackground") : Brushes.Transparent;
            updateRows.Clear();
            upListStack.Children.Clear();
            var q = upFilterText.Trim();
            foreach (var up in allUps)
            {
                if (q.Length > 0 && !up.Name.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                var u = up;
                bool active = selectedUpMid == u.Mid;
                bool unread = u.HasUpdate || u.UnreadCount > 0;

                var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("10,Auto,*,Auto"), ColumnSpacing = 8 };

                // Unread dot
                var dot = new Border
                {
                    Width = 6,
                    Height = 6,
                    CornerRadius = new CornerRadius(3),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    IsVisible = unread
                };
                dot[!Border.BackgroundProperty] = new DynamicResourceExtension("AccentBrush");
                Grid.SetColumn(dot, 0);
                rowGrid.Children.Add(dot);

                // Avatar + optional unread count badge
                var avBox = new Grid { Width = 36, Height = 36 };
                var avImg = new Image { Width = 34, Height = 34, Stretch = Stretch.UniformToFill };
                var avClip = new Border { Width = 34, Height = 34, CornerRadius = new CornerRadius(17), ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = avImg };
                avClip[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                if (!string.IsNullOrEmpty(u.Face)) _ = LoadCoverAsync(u.Face, avImg, scope);
                avBox.Children.Add(avClip);
                if (u.UnreadCount > 0)
                {
                    var badge = new Border
                    {
                        MinWidth = 15,
                        Height = 15,
                        CornerRadius = new CornerRadius(7.5),
                        Padding = new Thickness(3, 0),
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Child = new TextBlock { Text = u.UnreadCount > 99 ? "99" : u.UnreadCount.ToString(), FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                    };
                    badge[!Border.BackgroundProperty] = new DynamicResourceExtension("AccentBrush");
                    avBox.Children.Add(badge);
                }
                Grid.SetColumn(avBox, 1);
                rowGrid.Children.Add(avBox);

                // Name
                var nameTb = Text(u.Name, 13, active);
                nameTb.VerticalAlignment = VerticalAlignment.Center;
                nameTb.TextTrimming = TextTrimming.CharacterEllipsis;
                nameTb.MaxLines = 1;
                Grid.SetColumn(nameTb, 2);
                rowGrid.Children.Add(nameTb);

                // Relative time
                var timeTb = Text(u.LatestTimeText, 11);
                timeTb.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(timeTb, 3);
                rowGrid.Children.Add(timeTb);

                var btn = new Button
                {
                    Content = rowGrid,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(6, 6),
                    BorderThickness = new Thickness(0),
                    Background = active ? MacTheme.BrushOf("SelectedBackground") : Brushes.Transparent
                };
                updateRows.Add(() =>
                {
                    bool current = selectedUpMid == u.Mid;
                    btn.Background = current ? MacTheme.BrushOf("SelectedBackground") : Brushes.Transparent;
                    nameTb.FontWeight = current ? FontWeight.Bold : FontWeight.Normal;
                    if (current)
                    {
                        dot.IsVisible = false;
                        if (avBox.Children.Count > 1) avBox.Children[1].IsVisible = false;
                    }
                });
                var upMenu = new List<MenuItem>();
                var openSp = new MenuItem { Header = "打开 UP 主空间" };
                openSp.Click += async (_, _) => await ShowSpaceDialog(u.Mid);
                upMenu.Add(openSp);
                if (!string.IsNullOrWhiteSpace(u.Face))
                {
                    var viewAv = new MenuItem { Header = "查看头像大图" };
                    viewAv.Click += (_, _) => ImagePreviewWindow.Show(MainOwner, u.Face, u.Name + " 的头像");
                    upMenu.Add(viewAv);
                }
                var unfol = new MenuItem { Header = "取消关注" };
                unfol.Click += async (_, _) =>
                {
                    var res = await api.FollowUpAsync(u.Mid, false);
                    if (res.ok) { allUps.RemoveAll(x => x.Mid == u.Mid); RenderUpList(); report($"已取消关注 {u.Name}"); }
                    else report(res.err ?? "取消关注失败");
                };
                upMenu.Add(unfol);
                btn.ContextMenu = new ContextMenu { ItemsSource = upMenu };
                btn.Click += async (_, _) =>
                {
                    selectedUpMid = u.Mid;
                    selectedUpName = $"{u.Name} 的动态";
                    u.HasUpdate = false;
                    u.UnreadCount = 0;
                    if (!string.IsNullOrEmpty(u.LatestId))
                    {
                        DynamicSeenStore.MarkSeen(MyMid, u.Mid, u.LatestId);
                        DynamicSeenStore.Flush();
                    }
                    feedTitle.Text = selectedUpName;
                    RefreshSelection();
                    if (loadFeedFn is not null) await loadFeedFn(true);
                };
                upListStack.Children.Add(btn);
            }
        }

        Control MakeDynamicCard(DynamicPost post, bool compact)
        {
            var cardStack = new StackPanel { Spacing = 10 };

            // Card Header: Avatar + Name + Time·Action + More menu
            var hdr = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
            var avImg = new Image { Width = 38, Height = 38, Stretch = Stretch.UniformToFill };
            var avClip = new Border { Width = 38, Height = 38, CornerRadius = new CornerRadius(19), ClipToBounds = true, Child = avImg };
            avClip[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
            if (!string.IsNullOrEmpty(post.AuthorFace)) _ = LoadCoverAsync(post.AuthorFace, avImg, scope);
            var avBtn = new Button { Content = avClip, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, CornerRadius = new CornerRadius(19) };
            avBtn.Click += async (_, _) => { if (post.AuthorMid > 0) await ShowSpaceDialog(post.AuthorMid); };
            hdr.Children.Add(avBtn);

            var authorMeta = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var authorName = Text(post.AuthorName, 13.5, true);
            string subMeta = string.Join(" · ", new[] { post.PubTime, post.PubAction }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var authorSub = Text(subMeta, 11.5);
            authorMeta.Children.Add(authorName);
            if (!string.IsNullOrEmpty(subMeta)) authorMeta.Children.Add(authorSub);
            Grid.SetColumn(authorMeta, 1);
            hdr.Children.Add(authorMeta);

            var moreBtn = new Button
            {
                Content = "···",
                Padding = new Thickness(8, 2),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Top
            };
            ToolTip.SetTip(moreBtn, "在浏览器中打开原动态");
            moreBtn.Click += (_, _) =>
            {
                if (!string.IsNullOrEmpty(post.JumpUrl))
                {
                    var cvMatch = System.Text.RegularExpressions.Regex.Match(post.JumpUrl, @"/read/cv(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (cvMatch.Success)
                    {
                        ArticleWindow.Show(MainOwner, api, cvMatch.Groups[1].Value, onOpenSpace: m => _ = ShowSpaceDialog(m), onOpenVideo: bvid => play(new VideoItem { Bvid = bvid }), onOpenUrl: OpenUrl, onToast: report);
                        return;
                    }
                    OpenUrl(post.JumpUrl);
                }
            };
            Grid.SetColumn(moreBtn, 2);
            hdr.Children.Add(moreBtn);
            cardStack.Children.Add(hdr);

            // Title & Body Text
            if (!string.IsNullOrWhiteSpace(post.Title))
            {
                var titleTb = Text(post.Title, 14.5, true);
                cardStack.Children.Add(titleTb);
            }
            if (!string.IsNullOrWhiteSpace(post.Text))
            {
                var bodyTb = Text(post.Text.Trim(), 13.5);
                bodyTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
                bodyTb.LineHeight = 21;
                if (compact) bodyTb.MaxLines = 5;
                cardStack.Children.Add(bodyTb);
            }

            // Video embed
            if (post.Video is { } video)
            {
                var coverImg = new Image { Stretch = Stretch.UniformToFill };
                var coverGrid = new Grid { Height = compact ? 160 : 250 };
                coverGrid[!Grid.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                coverGrid.Children.Add(coverImg);
                if (!string.IsNullOrEmpty(video.Cover)) _ = LoadCoverAsync(video.Cover, coverImg, scope);
                if (!string.IsNullOrEmpty(video.Duration))
                {
                    var durBadge = new Border
                    {
                        Background = Brush.Parse("#B8000000"),
                        CornerRadius = new CornerRadius(5),
                        Padding = new Thickness(6, 2),
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(8),
                        Child = new TextBlock { Text = video.Duration, FontSize = 11, Foreground = Brushes.White }
                    };
                    coverGrid.Children.Add(durBadge);
                }
                var wlIcon = new Avalonia.Controls.Shapes.Path
                {
                    Data = Geometry.Parse("M12 6V12L16 14M21 12A9 9 0 1 1 3 12A9 9 0 0 1 21 12Z"),
                    Stroke = Brushes.White,
                    StrokeThickness = 1.6,
                    StrokeLineCap = PenLineCap.Round,
                    StrokeJoin = PenLineJoin.Round,
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform
                };
                var wlBtn = new Button
                {
                    Content = wlIcon,
                    Width = 28,
                    Height = 28,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(7),
                    BorderThickness = new Thickness(0),
                    Background = Brush.Parse("#B812151E"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(8),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Opacity = 0.0
                };
                ToolTip.SetTip(wlBtn, "加入稍后再看");
                wlBtn.Click += async (_, e) =>
                {
                    e.Handled = true;
                    wlBtn.IsEnabled = false;
                    try { await AddToWatchLaterAsync(video); }
                    finally { wlBtn.IsEnabled = true; }
                };
                coverGrid.Children.Add(wlBtn);
                var coverWrap = new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = coverGrid };
                coverWrap.PointerEntered += (_, _) => wlBtn.Opacity = 1.0;
                coverWrap.PointerExited += (_, _) => wlBtn.Opacity = 0.0;
                var vBox = new StackPanel { Spacing = 6 };
                vBox.Children.Add(coverWrap);
                var vTitle = Text(video.Title, 13.5, true);
                vTitle.MaxLines = 2; vTitle.TextTrimming = TextTrimming.CharacterEllipsis;
                vBox.Children.Add(vTitle);
                var vBtn = new Button
                {
                    Content = vBox,
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                vBtn.Click += async (_, _) => await play(video);
                cardStack.Children.Add(vBtn);
            }

            // Live room embed (matching Bilibili web horizontal live card)
            if (post.Live is { } liveCard)
            {
                var liveCoverImg = new Image { Stretch = Stretch.UniformToFill };
                double liveCoverW = compact ? 132 : 204;
                double liveCoverH = compact ? 80 : 116;
                var liveCoverGrid = new Grid { Width = liveCoverW, Height = liveCoverH };
                liveCoverGrid[!Grid.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                liveCoverGrid.Children.Add(liveCoverImg);
                if (!string.IsNullOrEmpty(liveCard.Cover)) _ = LoadCoverAsync(liveCard.Cover, liveCoverImg, scope);

                var liveStateBadge = new Border
                {
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(6, 2),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(6),
                    Child = new TextBlock
                    {
                        Text = liveCard.IsLive ? "直播中" : "已下播",
                        FontSize = 10.5,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Brushes.White
                    }
                };
                if (liveCard.IsLive)
                    liveStateBadge[!Border.BackgroundProperty] = new DynamicResourceExtension("AccentBrush");
                else
                    liveStateBadge.Background = Brush.Parse("#B812151E");
                liveCoverGrid.Children.Add(liveStateBadge);

                var liveCoverWrap = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    ClipToBounds = true,
                    Child = liveCoverGrid
                };

                var liveMetaGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12, 8, 12, 8) };
                var liveTitleTb = Text(string.IsNullOrWhiteSpace(liveCard.Title) ? $"{post.AuthorName} 的直播间" : liveCard.Title, 13.5, true);
                liveTitleTb.MaxLines = 2;
                liveTitleTb.TextTrimming = TextTrimming.CharacterEllipsis;
                liveTitleTb.VerticalAlignment = VerticalAlignment.Top;
                Grid.SetRow(liveTitleTb, 0);
                liveMetaGrid.Children.Add(liveTitleTb);

                var liveSubText = string.Join(" · ", new[] { liveCard.AreaName, liveCard.WatchedText }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (string.IsNullOrWhiteSpace(liveSubText)) liveSubText = $"直播间 {liveCard.RoomId}";
                var liveSubTb = Text(liveSubText, 11.5);
                liveSubTb.MaxLines = 1;
                liveSubTb.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetRow(liveSubTb, 1);
                liveMetaGrid.Children.Add(liveSubTb);

                var liveRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                Grid.SetColumn(liveCoverWrap, 0);
                liveRow.Children.Add(liveCoverWrap);
                Grid.SetColumn(liveMetaGrid, 1);
                liveRow.Children.Add(liveMetaGrid);

                var liveBox = new Border
                {
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(1),
                    ClipToBounds = true,
                    Child = liveRow
                };
                liveBox[!Border.BackgroundProperty] = new DynamicResourceExtension("InputBackground");
                liveBox[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

                var liveBtn = new Button
                {
                    Content = liveBox,
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                ToolTip.SetTip(liveBtn, "点击进入直播间");
                liveBtn.Click += async (_, _) => await play(new VideoItem
                {
                    RoomId = liveCard.RoomId,
                    Title = string.IsNullOrWhiteSpace(liveCard.Title) ? $"{post.AuthorName} 的直播" : liveCard.Title,
                    Author = post.AuthorName,
                    OwnerMid = post.AuthorMid,
                    AuthorFace = post.AuthorFace,
                    Cover = liveCard.Cover
                });
                cardStack.Children.Add(liveBtn);
            }

            // Pictures
            if (post.Pictures.Count > 0)
            {
                if (post.Pictures.Count == 1)
                {
                    var pUrl = post.Pictures[0];
                    var img = new Image { Stretch = Stretch.UniformToFill };
                    var box = new Border { MaxHeight = compact ? 190 : 320, CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = img };
                    box[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                    _ = LoadCoverAsync(pUrl, img, scope);
                    var pBtn = new Button { Content = box, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent };
                    pBtn.Click += (_, _) => ImagePreviewWindow.Show(MainOwner, pUrl, post.AuthorName + " · 动态图片");
                    cardStack.Children.Add(pBtn);
                }
                else
                {
                    var picWrap = new WrapPanel { Orientation = Orientation.Horizontal };
                    double tile = compact ? 86 : 128;
                    var gallery = post.Pictures.Take(9).ToList();
                    for (int pi = 0; pi < gallery.Count; pi++)
                    {
                        int picIndex = pi;
                        var url = gallery[pi];
                        var img = new Image { Width = tile, Height = tile, Stretch = Stretch.UniformToFill };
                        var tileBox = new Border { Width = tile, Height = tile, CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = img };
                        tileBox[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
                        _ = LoadCoverAsync(url, img, scope);
                        var pBtn = new Button { Content = tileBox, Padding = new Thickness(0), Margin = new Thickness(0, 0, 6, 6), BorderThickness = new Thickness(0), Background = Brushes.Transparent };
                        pBtn.Click += (_, _) => ImagePreviewWindow.ShowGallery(MainOwner, gallery, picIndex, post.AuthorName + " · 动态图片");
                        picWrap.Children.Add(pBtn);
                    }
                    cardStack.Children.Add(picWrap);
                }
            }

            // Forwarded origin
            if (post.Origin is { } orig)
            {
                var origStack = new StackPanel { Spacing = 6 };
                origStack.Children.Add(Text("@" + orig.AuthorName, 12.5, true));
                if (!string.IsNullOrWhiteSpace(orig.Text))
                {
                    var ot = Text(orig.Text.Trim(), 12.5);
                    ot.MaxLines = 3; ot.TextTrimming = TextTrimming.CharacterEllipsis;
                    origStack.Children.Add(ot);
                }
                if (orig.Video is { } ov)
                {
                    var ovBtn = Button("▶ " + ov.Title, () => play(ov));
                    origStack.Children.Add(ovBtn);
                }
                if (orig.Live is { } ol)
                {
                    var olBtn = Button((ol.IsLive ? "● 直播中 · " : "直播间 · ") + (string.IsNullOrWhiteSpace(ol.Title) ? orig.AuthorName : ol.Title),
                        () => play(new VideoItem { RoomId = ol.RoomId, Title = string.IsNullOrWhiteSpace(ol.Title) ? $"{orig.AuthorName} 的直播" : ol.Title, Author = orig.AuthorName, OwnerMid = orig.AuthorMid, Cover = ol.Cover }));
                    origStack.Children.Add(olBtn);
                }
                var origBorder = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10), Child = origStack };
                origBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("InputBackground");
                cardStack.Children.Add(origBorder);
            }

            // Footer action bar: 转发 | 评论 | 点赞 (matching preview-dynamic.png)
            var footerSep = new Border { Height = 1, Opacity = 0.6 };
            footerSep[!Border.BackgroundProperty] = new DynamicResourceExtension("BorderBrush");
            cardStack.Children.Add(footerSep);

            var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*") };
            Button MakeFooterAction(string iconGeom, string label, Func<Task> onTap, bool activeTint = false)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(MakeDynIcon(iconGeom, 14, 1.6));
                var tb = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(tb);
                var b = new Button
                {
                    Content = row,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Padding = new Thickness(6, 5),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    CornerRadius = new CornerRadius(8)
                };
                b[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension(activeTint ? "AccentBrush" : "MutedBrush");
                b.Click += async (_, _) => await onTap();
                return b;
            }

            // Inline expandable panels (Bilibili web style — no modal popups)
            var inlineRepostPanel = new Border
            {
                IsVisible = false,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10),
                Margin = new Thickness(0, 4, 0, 2)
            };
            inlineRepostPanel[!Border.BackgroundProperty] = new DynamicResourceExtension("InputBackground");

            var inlineCommentPanel = new Border
            {
                IsVisible = false,
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10),
                Margin = new Thickness(0, 4, 0, 2)
            };
            inlineCommentPanel[!Border.BackgroundProperty] = new DynamicResourceExtension("InputBackground");

            Button? shareBtn = null;
            bool repostBuilt = false;
            void BuildInlineRepostPanel()
            {
                if (repostBuilt) return;
                repostBuilt = true;
                var rpStack = new StackPanel { Spacing = 8 };
                var rpInput = new TextBox
                {
                    Watermark = "说点什么吧…（留空默认「转发动态」）",
                    AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLength = 1000,
                    MinHeight = 56,
                    MaxHeight = 110,
                    FontSize = 12.5
                };
                rpStack.Children.Add(rpInput);

                var rpStatus = Text("", 11.5);
                rpStatus.IsVisible = false;
                rpStack.Children.Add(rpStatus);

                var rpActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
                if (!string.IsNullOrEmpty(post.JumpUrl))
                {
                    var copyBtn = new Button { Content = "复制链接", Padding = new Thickness(10, 4), FontSize = 12 };
                    copyBtn.Click += async (_, _) =>
                    {
                        if (TopLevel.GetTopLevel(rootGrid)?.Clipboard is { } cb)
                        {
                            await cb.SetTextAsync(post.JumpUrl);
                            report("已复制动态链接");
                        }
                    };
                    rpActions.Children.Add(copyBtn);
                }
                var sendRepostBtn = new Button { Content = "转发", Padding = new Thickness(14, 4), FontSize = 12 };
                sendRepostBtn.Classes.Add("accent-btn");
                sendRepostBtn.Click += async (_, _) =>
                {
                    sendRepostBtn.IsEnabled = false;
                    rpStatus.IsVisible = false;
                    try
                    {
                        var res = await api.RepostDynamicAsync(post.Id, rpInput.Text);
                        if (!res.ok)
                        {
                            rpStatus.Text = res.err ?? "转发失败";
                            rpStatus.IsVisible = true;
                            return;
                        }
                        post.ForwardCount++;
                        if (shareBtn?.Content is StackPanel sp && sp.Children.LastOrDefault() is TextBlock tb)
                            tb.Text = $"转发 {post.ForwardCount}";
                        rpInput.Text = "";
                        inlineRepostPanel.IsVisible = false;
                        report("已转发到动态");
                    }
                    finally
                    {
                        sendRepostBtn.IsEnabled = true;
                    }
                };
                rpActions.Children.Add(sendRepostBtn);
                rpStack.Children.Add(rpActions);
                inlineRepostPanel.Child = rpStack;
            }

            shareBtn = MakeFooterAction("M4 12V19A1 1 0 0 0 5 20H19A1 1 0 0 0 20 19V12M16 6L12 2L8 6M12 2V15",
                post.ForwardCount > 0 ? $"转发 {post.ForwardCount}" : "转发",
                () =>
                {
                    BuildInlineRepostPanel();
                    bool nextOpen = !inlineRepostPanel.IsVisible;
                    inlineRepostPanel.IsVisible = nextOpen;
                    if (nextOpen) inlineCommentPanel.IsVisible = false;
                    return Task.CompletedTask;
                });
            Grid.SetColumn(shareBtn, 0); footer.Children.Add(shareBtn);

            Button? commentBtn = null;
            bool commentBuilt = false;
            Func<Task>? ensureCommentsLoaded = null;
            void BuildInlineCommentPanel()
            {
                if (commentBuilt) return;
                commentBuilt = true;
                long cOid = post.CommentOid;
                int cType = post.EffectiveCommentType;
                int cMode = 3;
                int cPage = 1;
                bool cBusy = false;
                bool cLoadedOnce = false;
                long replyRoot = 0, replyParent = 0;
                string replyName = "";
                var seenRpids = new HashSet<long>();

                var cmStack = new StackPanel { Spacing = 8 };
                var topBar = new DockPanel { LastChildFill = true };
                var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                var popOutBtn = new Button { Content = "独立窗口", Padding = new Thickness(8, 3), FontSize = 11.5 };
                popOutBtn.Click += (_, _) =>
                {
                    var owner = MainOwner ?? TopLevel.GetTopLevel(rootGrid) as Window;
                    var win = new DynamicCommentsWindow(api, post, play, total =>
                    {
                        if (commentBtn?.Content is StackPanel sp && sp.Children.LastOrDefault() is TextBlock tb)
                            tb.Text = total > 0 ? $"评论 {total}" : "评论";
                    });
                    if (owner is not null) win.Show(owner);
                    else win.Show();
                };
                rightBtns.Children.Add(popOutBtn);
                DockPanel.SetDock(rightBtns, Dock.Right);
                topBar.Children.Add(rightBtns);

                var sortTabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                var hotBtn = new Button { Content = "热门", Padding = new Thickness(8, 3), FontSize = 11.5 };
                var newBtn = new Button { Content = "最新", Padding = new Thickness(8, 3), FontSize = 11.5 };
                var cmStatus = Text("正在加载评论…", 11.5);
                cmStatus.VerticalAlignment = VerticalAlignment.Center;
                sortTabs.Children.Add(hotBtn);
                sortTabs.Children.Add(newBtn);
                sortTabs.Children.Add(cmStatus);
                topBar.Children.Add(sortTabs);
                cmStack.Children.Add(topBar);

                var replyHintRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
                var replyHintTb = Text("", 11.5);
                var cancelReplyBtn = new Button { Content = "取消回复", Padding = new Thickness(6, 2), FontSize = 11 };
                replyHintRow.Children.Add(replyHintTb);
                replyHintRow.Children.Add(cancelReplyBtn);
                cmStack.Children.Add(replyHintRow);

                var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 6 };
                var cmInput = new RichEmoteInputBox(api, scope.Cancel.Token) { Watermark = "发一条友善的评论…", MaxLength = 1000, FontSize = 12.5, MaxHeight = 96 };
                var cmEmoteBtn = DynamicCommentsWindow.CreateEmotePickerButton(api, cmInput, scope.Cancel.Token, fontSize: 12);
                var cmSendBtn = new Button { Content = "发布", Padding = new Thickness(12, 5), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                cmSendBtn.Classes.Add("accent-btn");
                cmEmoteBtn.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(cmInput, 0); inputRow.Children.Add(cmInput);
                Grid.SetColumn(cmEmoteBtn, 1); inputRow.Children.Add(cmEmoteBtn);
                Grid.SetColumn(cmSendBtn, 2); inputRow.Children.Add(cmSendBtn);
                cmStack.Children.Add(inputRow);

                var cmList = new StackPanel { Spacing = 8 };
                cmStack.Children.Add(cmList);

                var loadMoreBtn = new Button { Content = "加载更多评论", HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(12, 4), FontSize = 12, IsVisible = false };
                cmStack.Children.Add(loadMoreBtn);

                void ClearReplyTarget()
                {
                    replyRoot = replyParent = 0; replyName = "";
                    replyHintRow.IsVisible = false;
                    replyHintTb.Text = "";
                }
                cancelReplyBtn.Click += (_, _) => ClearReplyTarget();

                Control MakeInlineCommentRow(CommentItem item, long rootRpid)
                {
                    var rowStack = new StackPanel { Spacing = 4 };
                    var meta = $"{(item.IsPinned ? "[置顶] " : "")}{item.UserName} {item.LevelText}{(item.IsUp ? " [UP]" : "")} · {item.RcTime}";
                    rowStack.Children.Add(Text(meta, 11.5));
                    rowStack.Children.Add(DynamicCommentsWindow.BuildRichCommentBody(item, 12.5, MainOwner, scope.Cancel.Token, mid => _ = ShowSpaceDialog(mid)));

                    var actRow = new WrapPanel();
                    var lkBtn = new Button { Content = (item.IsLiked ? "已赞 " : "赞 ") + item.LikeCount, Padding = new Thickness(7, 2), FontSize = 11, Margin = new Thickness(0, 0, 6, 2) };
                    lkBtn.Click += async (_, _) =>
                    {
                        lkBtn.IsEnabled = false;
                        try
                        {
                            var r = await api.CommentLikeAsync(cOid, item.Rpid, !item.IsLiked, type: cType);
                            if (!r.ok) { report(r.err ?? "点赞失败"); return; }
                            item.IsLiked = !item.IsLiked;
                            item.LikeCount = Math.Max(0, item.LikeCount + (item.IsLiked ? 1 : -1));
                            lkBtn.Content = (item.IsLiked ? "已赞 " : "赞 ") + item.LikeCount;
                        }
                        finally { lkBtn.IsEnabled = true; }
                    };
                    actRow.Children.Add(lkBtn);

                    var rpBtn = new Button { Content = "回复", Padding = new Thickness(7, 2), FontSize = 11, Margin = new Thickness(0, 0, 6, 2) };
                    rpBtn.Click += (_, _) =>
                    {
                        replyRoot = rootRpid;
                        replyParent = item.Rpid; replyName = item.UserName;
                        replyHintTb.Text = "回复 @" + item.UserName;
                        replyHintRow.IsVisible = true;
                        cmInput.FocusInput();
                    };
                    actRow.Children.Add(rpBtn);

                    var subStack = new StackPanel { Spacing = 6, Margin = new Thickness(14, 4, 0, 0) };
                    var subSeen = new HashSet<long>();
                    if (item.Replies is { Count: > 0 })
                    {
                        foreach (var sr in item.Replies)
                            if (subSeen.Add(sr.Rpid)) subStack.Children.Add(MakeInlineCommentRow(sr, rootRpid));
                    }
                    int subPage = 1;
                    if (item.Rpid == rootRpid && item.ReplyCount > subSeen.Count)
                    {
                        var moreSubBtn = new Button { Content = $"展开回复 ({item.ReplyCount})", Padding = new Thickness(7, 2), FontSize = 11, Margin = new Thickness(0, 0, 6, 2) };
                        moreSubBtn.Click += async (_, _) =>
                        {
                            moreSubBtn.IsEnabled = false;
                            try
                            {
                                var r = await api.GetReplyRepliesAsync(cOid, rootRpid, subPage, type: cType);
                                if (!r.ok) { report(r.err ?? "加载回复失败"); return; }
                                subPage++;
                                foreach (var sr in r.items)
                                    if (subSeen.Add(sr.Rpid)) subStack.Children.Add(MakeInlineCommentRow(sr, rootRpid));
                                if (r.items.Count == 0) moreSubBtn.IsVisible = false;
                            }
                            finally { moreSubBtn.IsEnabled = true; }
                        };
                        actRow.Children.Add(moreSubBtn);
                    }

                    var itemBorder = new Border
                    {
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(10, 8),
                        Child = rowStack
                    };
                    itemBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");

                    if (item.CanDelete)
                    {
                        var delBtn = new Button { Content = "删除", Padding = new Thickness(7, 2), FontSize = 11, Margin = new Thickness(0, 0, 6, 2) };
                        delBtn.Click += async (_, _) =>
                        {
                            delBtn.IsEnabled = false;
                            try
                            {
                                var r = await api.DeleteCommentAsync(cOid, item.Rpid, type: cType);
                                if (!r.ok) { report(r.err ?? "删除失败"); return; }
                                itemBorder.IsVisible = false;
                                report("评论已删除");
                            }
                            finally { delBtn.IsEnabled = true; }
                        };
                        actRow.Children.Add(delBtn);
                    }

                    rowStack.Children.Add(actRow);
                    if (subStack.Children.Count > 0 || (item.Rpid == rootRpid && item.ReplyCount > 0))
                        rowStack.Children.Add(subStack);
                    return itemBorder;
                }

                async Task LoadInlineCommentsAsync(bool reset)
                {
                    if (cBusy || cOid <= 0) return;
                    cBusy = true;
                    cLoadedOnce = true;
                    try
                    {
                        if (reset) { cPage = 1; seenRpids.Clear(); cmList.Children.Clear(); cmStatus.Text = "加载中…"; }
                        var r = await api.GetCommentsAsync(cOid, 15, cMode, cPage, type: cType);
                        if (!scope.Active) return;
                        if (!r.ok) { cmStatus.Text = r.err ?? "评论加载失败"; return; }
                        int added = 0;
                        foreach (var item in r.items)
                        {
                            if (seenRpids.Add(item.Rpid))
                            {
                                cmList.Children.Add(MakeInlineCommentRow(item, item.Rpid));
                                added++;
                            }
                        }
                        if (r.total > 0)
                        {
                            post.CommentCount = r.total;
                            if (commentBtn?.Content is StackPanel sp && sp.Children.LastOrDefault() is TextBlock tb)
                                tb.Text = $"评论 {r.total}";
                        }
                        if (seenRpids.Count == 0)
                            cmList.Children.Add(Text("暂无评论，快来抢沙发吧～", 12));
                        cmStatus.Text = $"共 {r.total} 条";
                        loadMoreBtn.IsVisible = added > 0 && seenRpids.Count < r.total;
                        cPage++;
                    }
                    finally { cBusy = false; }
                }

                hotBtn.Click += async (_, _) => { cMode = 3; await LoadInlineCommentsAsync(true); };
                newBtn.Click += async (_, _) => { cMode = 2; await LoadInlineCommentsAsync(true); };
                loadMoreBtn.Click += async (_, _) => await LoadInlineCommentsAsync(false);
                cmSendBtn.Click += async (_, _) =>
                {
                    var text = cmInput.GetSerializedText().Trim();
                    if (string.IsNullOrEmpty(text)) return;
                    cmSendBtn.IsEnabled = false;
                    try
                    {
                        var r = await api.PostCommentAsync(cOid, text, replyRoot, replyParent, type: cType,
                            sourceTitle: string.IsNullOrWhiteSpace(post.Title) ? $"{post.AuthorName} 的动态" : post.Title,
                            replyToUser: replyName, targetUrl: $"https://t.bilibili.com/{post.Id}");
                        if (!r.ok) { report(r.err ?? "评论发送失败"); return; }
                        cmInput.Clear();
                        ClearReplyTarget();
                        report("评论已发送");
                        await LoadInlineCommentsAsync(true);
                    }
                    finally { cmSendBtn.IsEnabled = true; }
                };

                ensureCommentsLoaded = async () =>
                {
                    if (!cLoadedOnce) await LoadInlineCommentsAsync(true);
                };
                inlineCommentPanel.Child = cmStack;
            }

            commentBtn = MakeFooterAction("M21 15A2 2 0 0 1 19 17H7L3 21V5A2 2 0 0 1 5 3H19A2 2 0 0 1 21 5Z",
                post.CommentCount > 0 ? $"评论 {post.CommentCount}" : "评论",
                async () =>
                {
                    if (post.CommentOid > 0)
                    {
                        BuildInlineCommentPanel();
                        bool nextOpen = !inlineCommentPanel.IsVisible;
                        inlineCommentPanel.IsVisible = nextOpen;
                        if (nextOpen)
                        {
                            inlineRepostPanel.IsVisible = false;
                            if (ensureCommentsLoaded is not null) await ensureCommentsLoaded();
                        }
                    }
                    else if (post.Video is { } v && details is not null) details(v.Bvid);
                    else if (!string.IsNullOrEmpty(post.JumpUrl)) OpenUrl(post.JumpUrl);
                });
            Grid.SetColumn(commentBtn, 1); footer.Children.Add(commentBtn);

            Button? likeBtn = null;
            likeBtn = MakeFooterAction("M7 22H4A2 2 0 0 1 2 20V13A2 2 0 0 1 4 11H7M14 9V5A3 3 0 0 0 11 2L7 11V22H18.3A2 2 0 0 0 20.3 20.3L21.7 11.3A2 2 0 0 0 19.7 9Z",
                post.LikeCount > 0 ? post.LikeCount.ToString() : "点赞",
                async () =>
                {
                    bool nextLike = !post.Liked;
                    var res = await api.ToggleDynamicLikeAsync(post.Id, nextLike);
                    if (!res.ok) { report(res.err ?? "点赞失败"); return; }
                    post.Liked = nextLike;
                    post.LikeCount = Math.Max(0, post.LikeCount + (nextLike ? 1 : -1));
                    if (likeBtn is not null)
                    {
                        likeBtn[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension(post.Liked ? "AccentBrush" : "MutedBrush");
                        if (likeBtn.Content is StackPanel sp && sp.Children.LastOrDefault() is TextBlock tb)
                            tb.Text = post.LikeCount > 0 ? post.LikeCount.ToString() : "点赞";
                    }
                }, activeTint: post.Liked);
            Grid.SetColumn(likeBtn, 2); footer.Children.Add(likeBtn);

            cardStack.Children.Add(footer);
            cardStack.Children.Add(inlineRepostPanel);
            cardStack.Children.Add(inlineCommentPanel);

            var card = new Border
            {
                Padding = new Thickness(16, 14, 16, 10),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Child = cardStack
            };
            card[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
            card[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
            if (post.Video is { } pv)
            {
                var cMenu = new List<MenuItem>();
                if (details is not null) { var mi = new MenuItem { Header = "详情 / 评论 / 互动" }; mi.Click += (_, _) => details(pv.Bvid); cMenu.Add(mi); }
                var wl = new MenuItem { Header = "加入稍后再看" }; wl.Click += async (_, _) => await AddToWatchLaterAsync(pv); cMenu.Add(wl);
                if (downloadVideo is not null) { var dl = new MenuItem { Header = "下载视频到本地" }; dl.Click += (_, _) => downloadVideo(pv.Bvid); cMenu.Add(dl); }
                if (saveCover is not null && !string.IsNullOrWhiteSpace(pv.Cover)) { var sc = new MenuItem { Header = "下载封面到本地" }; sc.Click += async (_, _) => await saveCover(pv.Cover, pv.Title); cMenu.Add(sc); }
                if (cMenu.Count > 0) card.ContextMenu = new ContextMenu { ItemsSource = cMenu };
            }
            if (compact)
            {
                card.Width = 310;
                card.Margin = new Thickness(0, 0, 12, 12);
            }
            return card;
        }

        Panel? activeFeedPanel = null;
        Button? activeMoreBtn = null;

        bool MatchesPostFilter(DynamicPost p)
        {
            var q = postFilterText.Trim();
            return q.Length == 0 ||
                p.Text.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.AuthorName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (p.Video?.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        void UpdateMoreButton()
        {
            if (activeMoreBtn is not null) { feedHost.Children.Remove(activeMoreBtn); activeMoreBtn = null; }
            if (hasMore && !string.IsNullOrEmpty(nextOffset))
            {
                activeMoreBtn = Button("加载更多动态", () => loadFeedFn is not null ? loadFeedFn(false) : Task.CompletedTask);
                activeMoreBtn.HorizontalAlignment = HorizontalAlignment.Center;
                feedHost.Children.Add(activeMoreBtn);
            }
        }

        void RenderFeed()
        {
            feedHost.Children.Clear();
            activeFeedPanel = null;
            activeMoreBtn = null;
            var visible = loadedPosts.Where(MatchesPostFilter).ToList();

            if (visible.Count == 0)
            {
                if (feedBusy && loadedPosts.Count == 0)
                {
                    feedHost.Children.Add(new SkeletonHost(SkeletonKind.Feed) { IsActive = true });
                    return;
                }
                var empty = Text("暂无匹配的动态内容", 13.5);
                empty.HorizontalAlignment = HorizontalAlignment.Center;
                empty.Margin = new Thickness(0, 40, 0, 0);
                feedHost.Children.Add(empty);
                return;
            }

            if (wallMode)
            {
                var wrap = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                foreach (var p in visible) wrap.Children.Add(MakeDynamicCard(p, compact: true));
                activeFeedPanel = wrap;
                feedHost.Children.Add(wrap);
            }
            else
            {
                var col = new StackPanel { Spacing = 14, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Center };
                foreach (var p in visible) col.Children.Add(MakeDynamicCard(p, compact: false));
                activeFeedPanel = col;
                feedHost.Children.Add(col);
            }
            UpdateMoreButton();
        }

        void AppendFeedCards(List<DynamicPost> newlyAdded)
        {
            if (activeFeedPanel is null) { RenderFeed(); return; }
            foreach (var p in newlyAdded)
            {
                if (MatchesPostFilter(p))
                    activeFeedPanel.Children.Add(MakeDynamicCard(p, compact: wallMode));
            }
            UpdateMoreButton();
        }

        int feedVersion = 0;
        loadFeedFn = async reset =>
        {
            if (feedBusy && !reset) return;
            int version = ++feedVersion;
            feedBusy = true;
            try
            {
                if (reset)
                {
                    nextOffset = null;
                    feedScroll.Offset = default;
                    loadedPosts.Clear();
                    RenderFeed();
                }
                var r = await api.GetDynamicAllFeedAsync(nextOffset, selectedUpMid);
                if (version != feedVersion || !scope.Active) return;
                if (!r.ok) { report(r.err ?? "动态加载失败"); return; }

                var seenIds = new HashSet<string>(loadedPosts.Select(p => p.Id), StringComparer.Ordinal);
                var newlyAdded = new List<DynamicPost>();
                foreach (var p in r.items)
                {
                    if (seenIds.Add(p.Id)) { loadedPosts.Add(p); newlyAdded.Add(p); }
                }
                nextOffset = r.nextOffset;
                hasMore = r.hasMore && !string.IsNullOrEmpty(nextOffset);

                // Merge latest time & unread badge info back into left UP list when viewing all dynamics
                if (selectedUpMid is null && reset)
                {
                    var byMid = allUps.ToDictionary(x => x.Mid);
                    foreach (var grp in loadedPosts.Where(p => p.AuthorMid > 0).GroupBy(p => p.AuthorMid))
                    {
                        var newest = grp.First();
                        latestDynamicByUp[grp.Key] = newest.Id;
                        bool hasNew = DynamicSeenStore.Observe(MyMid, grp.Key, newest.Id);
                        if (!byMid.TryGetValue(grp.Key, out var entry))
                        {
                            entry = new DynamicUpEntry { Mid = grp.Key, Name = newest.AuthorName, Face = newest.AuthorFace };
                            allUps.Add(entry);
                            byMid[grp.Key] = entry;
                        }
                        if (string.IsNullOrEmpty(entry.LatestTimeText)) entry.LatestTimeText = newest.PubTime;
                        entry.LatestId = newest.Id;
                        if (hasNew)
                        {
                            entry.HasUpdate = true;
                            entry.UnreadCount = Math.Max(entry.UnreadCount, grp.Count());
                        }
                    }
                    DynamicSeenStore.Flush();
                    RenderUpList();
                }

                if (reset || activeFeedPanel is null) RenderFeed();
                else AppendFeedCards(newlyAdded);
            }
            catch (Exception ex)
            {
                if (version != feedVersion || !scope.Active) return;
                AppLogger.Error("Dynamic", ex);
                report("动态加载失败：" + ex.Message);
            }
            finally
            {
                if (version == feedVersion)
                {
                    feedBusy = false;
                    if (loadedPosts.Count == 0) RenderFeed();
                }
            }
        };

        async Task LoadAllAsync()
        {
            var portalTask = api.GetDynamicPortalAsync();
            var feedTask = loadFeedFn(true);
            var portal = await portalTask;
            if (!scope.Active) return;
            if (portal.ok)
            {
                allUps.Clear();
                allUps.AddRange(portal.ups);
                liveUsers.Clear();
                liveUsers.AddRange(portal.lives);
                RenderLiveBanner();
                RenderUpList();
            }
            await feedTask;
        }

        // Wire interactive events
        allDynBtn.Click += async (_, _) =>
        {
            selectedUpMid = null;
            selectedUpName = "全部动态";
            feedTitle.Text = "全部动态";
            RefreshSelection();
            await loadFeedFn(true);
        };
        upSearch.TextChanged += (_, _) => { upFilterText = upSearch.Text ?? ""; RenderUpList(); };
        postSearchBox.TextChanged += (_, _) => { postFilterText = postSearchBox.Text ?? ""; RenderFeed(); };
        modeCardBtn.Click += (_, _) => { if (wallMode) { wallMode = false; SettingsStore.Instance.FollowCardWall = false; SettingsStore.Instance.SaveDebounced(); UpdateModeButtons(); RenderFeed(); } };
        modeWallBtn.Click += (_, _) => { if (!wallMode) { wallMode = true; SettingsStore.Instance.FollowCardWall = true; SettingsStore.Instance.SaveDebounced(); UpdateModeButtons(); RenderFeed(); } };
        feedScroll.ScrollChanged += (_, _) =>
        {
            if (feedBusy || !hasMore || string.IsNullOrEmpty(nextOffset)) return;
            var remaining = feedScroll.Extent.Height - feedScroll.Viewport.Height - feedScroll.Offset.Y;
            if (feedScroll.Extent.Height > 0 && remaining <= 280) _ = loadFeedFn(false);
        };

        // Bottom-right 3 separate rounded-square floating buttons (matching preview-dynamic.png: Live / Mark All Read / Refresh)
        var floatingBtns = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 10, 10)
        };
        floatingBtns.Children.Add(MakeFloatingSquareBtn(
            "展开 / 收起关注直播",
            "M4 8.5A2.5 2.5 0 0 1 6.5 6H17.5A2.5 2.5 0 0 1 20 8.5V16.5A2.5 2.5 0 0 1 17.5 19H6.5A2.5 2.5 0 0 1 4 16.5ZM8.5 3L11.5 6L14.5 3M9 12.5V15M12 10.5V15M15 12V15",
            () =>
            {
                if (liveUsers.Count == 0) { report("当前没有关注的 UP 主正在直播"); return Task.CompletedTask; }
                liveExpanded = !liveExpanded;
                liveWrap.IsVisible = liveExpanded;
                liveChevron.Text = liveExpanded ? "⌃" : "⌄";
                feedScroll.Offset = default;
                return Task.CompletedTask;
            }));
        floatingBtns.Children.Add(MakeFloatingSquareBtn(
            "全部标为已读",
            "M5 13L9.5 17.5L19 7.5",
            () =>
            {
                foreach (var u in allUps)
                {
                    u.HasUpdate = false;
                    u.UnreadCount = 0;
                    if (!string.IsNullOrEmpty(u.LatestId)) DynamicSeenStore.MarkSeen(MyMid, u.Mid, u.LatestId);
                }
                DynamicSeenStore.Flush();
                RenderUpList();
                report("已将所有关注动态标为已读");
                return Task.CompletedTask;
            }));
        floatingBtns.Children.Add(MakeFloatingSquareBtn(
            "刷新动态",
            "M20 12A8 8 0 1 1 17.6 6.3M20 4V9H15",
            () => LoadAllAsync()));

        rightHost.Children.Add(floatingBtns);
        Grid.SetColumn(rightHost, 1);
        rootGrid.Children.Add(rightHost);

        rootGrid.AttachedToVisualTree += (_, _) =>
        {
            if (scope.Active) return;
            scope.ResetCovers();
            scope.Active = true;
            if (loadedPosts.Count == 0 && !feedBusy) _ = LoadAllAsync();
        };
        UpdateModeButtons();
        _ = LoadAllAsync();
        return rootGrid;
    }
}
