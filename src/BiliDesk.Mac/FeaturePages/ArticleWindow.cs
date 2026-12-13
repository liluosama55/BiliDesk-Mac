using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>B站专栏阅读与文集浏览窗口（支持富文本块、图片画廊、收藏与专栏评论）。</summary>
public sealed class ArticleWindow : Window
{
    private readonly ApiClient _api;
    private readonly Action<long>? _onOpenSpace;
    private readonly Action<string>? _onOpenVideo;
    private readonly Action<string>? _onOpenUrl;
    private readonly Action<string>? _onToast;

    private readonly StackPanel _bodyStack = new() { Spacing = 12 };
    private readonly TextBlock _statusLabel = new() { FontSize = 12.5 };
    private readonly ScrollViewer _scroll = new();
    private readonly CancellationTokenSource _cts = new();

    private string _articleId;
    private ArticleDocument? _doc;
    private bool _favorited;
    private Button? _favBtn;

    private ArticleWindow(
        ApiClient api,
        string articleId,
        Action<long>? onOpenSpace,
        Action<string>? onOpenVideo,
        Action<string>? onOpenUrl,
        Action<string>? onToast)
    {
        _api = api;
        _articleId = articleId;
        _onOpenSpace = onOpenSpace;
        _onOpenVideo = onOpenVideo;
        _onOpenUrl = onOpenUrl;
        _onToast = onToast;

        Title = $"专栏阅读 · cv{articleId}";
        Width = 860;
        Height = 760;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _statusLabel[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");

        var contentWrap = new Border
        {
            MaxWidth = 760,
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(24, 18, 24, 32),
            Child = _bodyStack
        };
        _scroll.Content = contentWrap;

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(_scroll);
        var footer = new Border
        {
            Padding = new Thickness(18, 8),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = _statusLabel
        };
        footer[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => _cts.Cancel();

        Content = MacTheme.WrapDialog(this, root, Title);
        Opened += async (_, _) => await LoadArticleAsync(_articleId);
    }

    public static void Show(
        Window? owner,
        ApiClient api,
        string articleId,
        Action<long>? onOpenSpace = null,
        Action<string>? onOpenVideo = null,
        Action<string>? onOpenUrl = null,
        Action<string>? onToast = null)
    {
        if (string.IsNullOrWhiteSpace(articleId)) return;
        var win = new ArticleWindow(api, articleId.Trim(), onOpenSpace, onOpenVideo, onOpenUrl, onToast);
        if (owner is not null) win.Show(owner);
        else win.Show();
    }

    private async Task LoadArticleAsync(string articleId)
    {
        _articleId = articleId;
        _bodyStack.Children.Clear();
        var spinner = new LoadingRing(28) { HorizontalAlignment = HorizontalAlignment.Center, IsActive = true };
        _bodyStack.Children.Add(new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 80, 0, 0),
            Children = { spinner, new TextBlock { Text = "正在加载专栏正文…", FontSize = 13 } }
        });
        _statusLabel.Text = $"正在读取 cv{articleId}…";

        var artTask = _api.GetArticleAsync(articleId);
        var statsTask = _api.GetArticleStatsAsync(articleId);
        await Task.WhenAll(artTask, statsTask);
        if (_cts.IsCancellationRequested) return;

        spinner.IsActive = false;
        _bodyStack.Children.Clear();

        var (ok, err, doc) = artTask.Result;
        if (!ok || doc is null)
        {
            var errText = new TextBlock
            {
                Text = err ?? "加载专栏失败",
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 60, 0, 12)
            };
            var retryBtn = new Button { Content = "重试", HorizontalAlignment = HorizontalAlignment.Center };
            retryBtn.Classes.Add("accent-btn");
            retryBtn.Click += async (_, _) => await LoadArticleAsync(articleId);
            _bodyStack.Children.Add(errText);
            _bodyStack.Children.Add(retryBtn);
            _statusLabel.Text = err ?? "加载失败";
            return;
        }

        if (statsTask.Result.ok && statsTask.Result.stats is not null)
            doc.Stats = statsTask.Result.stats;

        _doc = doc;
        _favorited = doc.Stats?.Favorited == true;
        Title = string.IsNullOrWhiteSpace(doc.Title) ? $"专栏 cv{doc.Id}" : doc.Title;
        _statusLabel.Text = $"cv{doc.Id} · {doc.PubText}";
        _scroll.Offset = new Vector(0, 0);

        if (SettingsStore.Instance.MacReportCloudHistory && SessionManager.Instance.HasLogin)
            _ = _api.ReportArticleHistoryAsync(doc.Id);

        RenderDocument(doc);
    }

    private void RenderDocument(ArticleDocument doc)
    {
        // Title
        var titleBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(doc.Title) ? $"专栏 cv{doc.Id}" : doc.Title,
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            TextWrapping = TextWrapping.Wrap
        };
        titleBlock[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
        _bodyStack.Children.Add(titleBlock);

        // Author + actions row
        var authorRow = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 2, 0, 6) };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

        if (doc.Collection is { Id: > 0 } col)
        {
            var colBtn = new Button
            {
                Content = string.IsNullOrWhiteSpace(col.Name) ? "查看所属文集" : $"文集：{col.Name}",
                Padding = new Thickness(10, 5),
                FontSize = 12
            };
            colBtn.Classes.Add("glass-chip");
            colBtn.Click += async (_, _) => await ShowCollectionDialogAsync(col.Id);
            rightBtns.Children.Add(colBtn);
        }

        if (SessionManager.Instance.HasLogin)
        {
            _favBtn = new Button
            {
                Content = _favorited ? "★ 已收藏" : "☆ 收藏",
                Padding = new Thickness(12, 5),
                FontSize = 12
            };
            _favBtn.Classes.Set("accent-btn", _favorited);
            _favBtn.Click += async (_, _) => await ToggleFavoriteAsync();
            rightBtns.Children.Add(_favBtn);
        }

        if (!string.IsNullOrWhiteSpace(doc.WebUrl))
        {
            var webBtn = new Button { Content = "网页打开", Padding = new Thickness(10, 5), FontSize = 12 };
            webBtn.Click += (_, _) => _onOpenUrl?.Invoke(doc.WebUrl);
            rightBtns.Children.Add(webBtn);
        }

        DockPanel.SetDock(rightBtns, Dock.Right);
        authorRow.Children.Add(rightBtns);

        var authorLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        var avImg = new Image { Width = 36, Height = 36, Stretch = Stretch.UniformToFill };
        var avBorder = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(18), ClipToBounds = true,
            Cursor = doc.AuthorMid > 0 ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
            Child = avImg
        };
        avBorder[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
        if (!string.IsNullOrWhiteSpace(doc.AuthorFace))
            _ = LoadImageIntoAsync(doc.AuthorFace, avImg, 96);

        var authorName = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(doc.Author) ? $"UP {doc.AuthorMid}" : doc.Author,
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Cursor = doc.AuthorMid > 0 ? new Cursor(StandardCursorType.Hand) : Cursor.Default
        };
        authorName[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");

        var metaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.PubText)) metaParts.Add(doc.PubText);
        if (doc.Stats is { } st)
        {
            if (st.Likes > 0) metaParts.Add($"{VideoItem.FormatCount(st.Likes)} 点赞");
            if (st.Favorites > 0) metaParts.Add($"{VideoItem.FormatCount(st.Favorites)} 收藏");
            if (st.Comments > 0) metaParts.Add($"{VideoItem.FormatCount(st.Comments)} 评论");
        }
        var metaText = new TextBlock { Text = string.Join(" · ", metaParts), FontSize = 12 };
        metaText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");

        if (doc.AuthorMid > 0)
        {
            void OpenAuthor() => _onOpenSpace?.Invoke(doc.AuthorMid);
            avBorder.PointerPressed += (_, e) => { if (e.GetCurrentPoint(avBorder).Properties.IsLeftButtonPressed) OpenAuthor(); };
            authorName.PointerPressed += (_, e) => { if (e.GetCurrentPoint(authorName).Properties.IsLeftButtonPressed) OpenAuthor(); };
        }

        var authorInfo = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        authorInfo.Children.Add(authorName);
        authorInfo.Children.Add(metaText);
        authorLeft.Children.Add(avBorder);
        authorLeft.Children.Add(authorInfo);
        authorRow.Children.Add(authorLeft);
        _bodyStack.Children.Add(authorRow);

        var sep = new Border { Height = 1, Margin = new Thickness(0, 4, 0, 8) };
        sep[!Border.BackgroundProperty] = new DynamicResourceExtension("BorderBrush");
        _bodyStack.Children.Add(sep);

        // Collect all image URLs for gallery navigation
        var allImages = doc.Blocks
            .Where(b => b.Kind == ArticleBlockKind.Image && b.Image is not null && !string.IsNullOrWhiteSpace(b.Image.Url))
            .Select(b => b.Image!.Url)
            .ToList();
        int imageIdx = 0;

        foreach (var block in doc.Blocks)
        {
            switch (block.Kind)
            {
                case ArticleBlockKind.Divider:
                {
                    var line = new Border { Height = 1, Margin = new Thickness(0, 8) };
                    line[!Border.BackgroundProperty] = new DynamicResourceExtension("BorderBrush");
                    _bodyStack.Children.Add(line);
                    break;
                }
                case ArticleBlockKind.Heading:
                {
                    var tb = BuildRunsTextBlock(block.Text, 17, FontWeight.Bold);
                    tb.Margin = new Thickness(0, 8, 0, 2);
                    _bodyStack.Children.Add(tb);
                    break;
                }
                case ArticleBlockKind.Quote:
                {
                    var tb = BuildRunsTextBlock(block.Text, 13.5, FontWeight.Normal);
                    var quoteBox = new Border
                    {
                        Padding = new Thickness(12, 8),
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        CornerRadius = new CornerRadius(4),
                        Child = tb
                    };
                    quoteBox[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleBackground");
                    quoteBox[!Border.BorderBrushProperty] = new DynamicResourceExtension("AccentBrush");
                    _bodyStack.Children.Add(quoteBox);
                    break;
                }
                case ArticleBlockKind.Code:
                {
                    var codeText = new SelectableTextBlock
                    {
                        Text = block.PlainText,
                        FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"),
                        FontSize = 12.5,
                        TextWrapping = TextWrapping.Wrap
                    };
                    var codeBox = new Border
                    {
                        Padding = new Thickness(12, 10),
                        CornerRadius = new CornerRadius(8),
                        BorderThickness = new Thickness(1),
                        Child = codeText
                    };
                    codeBox[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleBackground");
                    codeBox[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
                    _bodyStack.Children.Add(codeBox);
                    break;
                }
                case ArticleBlockKind.Image when block.Image is { } imgInfo:
                {
                    int currentIdx = imageIdx++;
                    var imgCtrl = new Image
                    {
                        Stretch = Stretch.Uniform,
                        MaxHeight = 520,
                        HorizontalAlignment = HorizontalAlignment.Center
                    };
                    RenderOptions.SetBitmapInterpolationMode(imgCtrl, BitmapInterpolationMode.HighQuality);
                    var imgBtn = new Button
                    {
                        Content = imgCtrl,
                        Padding = new Thickness(0),
                        BorderThickness = new Thickness(0),
                        Background = Brushes.Transparent,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Cursor = new Cursor(StandardCursorType.Hand)
                    };
                    imgBtn.Click += (_, _) => ImagePreviewWindow.ShowGallery(this, allImages, currentIdx, doc.Title);
                    _bodyStack.Children.Add(imgBtn);
                    var loadUrl = string.IsNullOrWhiteSpace(imgInfo.DetailUrl) ? imgInfo.Url : imgInfo.DetailUrl;
                    _ = LoadImageIntoAsync(loadUrl, imgCtrl, 1080);
                    break;
                }
                default:
                {
                    if (block.Text.Count > 0)
                    {
                        var tb = BuildRunsTextBlock(block.Text, 14.5, FontWeight.Normal);
                        tb[!TextBlock.LineHeightProperty] = new DynamicResourceExtension("BodyLineHeight14");
                        _bodyStack.Children.Add(tb);
                    }
                    break;
                }
            }
        }

        // Inline comments section for the article (type = 12, oid = cvId)
        if (doc.CommentOid > 0)
        {
            var cmtSep = new Border { Height = 1, Margin = new Thickness(0, 16, 0, 8) };
            cmtSep[!Border.BackgroundProperty] = new DynamicResourceExtension("BorderBrush");
            _bodyStack.Children.Add(cmtSep);

            var cmtHeader = new TextBlock
            {
                Text = doc.Stats is { Comments: > 0 } ? $"专栏评论（{doc.Stats.Comments}）" : "专栏评论",
                FontSize = 16,
                FontWeight = FontWeight.SemiBold
            };
            cmtHeader[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
            _bodyStack.Children.Add(cmtHeader);

            var cmtList = new StackPanel { Spacing = 10 };
            _bodyStack.Children.Add(cmtList);
            _ = LoadArticleCommentsAsync(doc.CommentOid, cmtList);
        }
    }

    private Control BuildRunsTextBlock(List<ArticleTextRun> runs, double fontSize, FontWeight baseWeight)
    {
        // If any run has a link, render clickable buttons / inline text in a WrapPanel or SelectableTextBlock
        bool hasLinks = runs.Any(r => !string.IsNullOrWhiteSpace(r.Link));
        var tb = new SelectableTextBlock
        {
            FontSize = fontSize,
            FontWeight = baseWeight,
            TextWrapping = TextWrapping.Wrap
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
        tb.Inlines ??= new InlineCollection();
        foreach (var r in runs)
        {
            var run = new Run(r.Text);
            if (r.Bold) run.FontWeight = FontWeight.Bold;
            if (r.Italic) run.FontStyle = FontStyle.Italic;
            if (r.Strike) run.TextDecorations = TextDecorations.Strikethrough;
            if (!string.IsNullOrWhiteSpace(r.Link))
            {
                run.Foreground = MacTheme.BrushOf("AccentBrush");
                run.TextDecorations = TextDecorations.Underline;
            }
            tb.Inlines.Add(run);
        }

        if (!hasLinks) return tb;

        var container = new StackPanel { Spacing = 4 };
        container.Children.Add(tb);
        var linkWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var r in runs.Where(x => !string.IsNullOrWhiteSpace(x.Link)).DistinctBy(x => x.Link))
        {
            var linkUrl = r.Link;
            var chip = new Button
            {
                Content = "↗ " + (r.Text.Length > 32 ? r.Text[..32] + "…" : r.Text),
                Padding = new Thickness(8, 3),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 6, 4)
            };
            chip.Classes.Add("glass-chip");
            chip.Click += async (_, _) => await OpenArticleLinkAsync(linkUrl);
            linkWrap.Children.Add(chip);
        }
        container.Children.Add(linkWrap);
        return container;
    }

    private async Task OpenArticleLinkAsync(string url)
    {
        try
        {
            var target = await BiliInputRouter.ResolveAsync(url);
            if (target.Kind == "video" && _onOpenVideo is not null) { _onOpenVideo(target.Value); return; }
            if (target.Kind == "space" && long.TryParse(target.Value, out var mid) && _onOpenSpace is not null) { _onOpenSpace(mid); return; }
            if (target.Kind == "article") { await LoadArticleAsync(target.Value); return; }
            _onOpenUrl?.Invoke(url);
        }
        catch (Exception ex)
        {
            _onToast?.Invoke("打开链接失败：" + ex.Message);
        }
    }

    private async Task ToggleFavoriteAsync()
    {
        if (_doc is null || _favBtn is null) return;
        _favBtn.IsEnabled = false;
        try
        {
            bool next = !_favorited;
            var (ok, err) = await _api.SetArticleFavoriteAsync(_doc.Id, next);
            if (!ok) { _onToast?.Invoke(err ?? "操作失败"); return; }
            _favorited = next;
            _favBtn.Content = _favorited ? "★ 已收藏" : "☆ 收藏";
            _favBtn.Classes.Set("accent-btn", _favorited);
            _onToast?.Invoke(_favorited ? "已收藏专栏" : "已取消收藏");
        }
        finally { _favBtn.IsEnabled = true; }
    }

    private async Task ShowCollectionDialogAsync(long collectionId)
    {
        var (ok, err, col) = await _api.GetArticleCollectionAsync(collectionId);
        if (!ok || col is null)
        {
            _onToast?.Invoke(err ?? "加载文集失败");
            return;
        }
        var win = new Window
        {
            Title = string.IsNullOrWhiteSpace(col.Name) ? $"文集 #{col.Id}" : $"文集 · {col.Name}",
            Width = 640,
            Height = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var listPanel = new StackPanel { Spacing = 8, Margin = new Thickness(18, 14) };
        var header = new TextBlock { Text = $"{col.Name}  ({col.MetaText})", FontSize = 15, FontWeight = FontWeight.SemiBold };
        header[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
        listPanel.Children.Add(header);

        foreach (var entry in col.Entries)
        {
            var eId = entry.ArticleId;
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 10),
                Content = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = entry.Title, FontSize = 13.5, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Text = string.IsNullOrWhiteSpace(entry.Summary) ? entry.ViewsText : $"{entry.ViewsText}  {entry.Summary}", FontSize = 12, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis }
                    }
                }
            };
            if (eId == _articleId) btn.Classes.Add("accent-btn");
            btn.Click += async (_, _) =>
            {
                win.Close();
                await LoadArticleAsync(eId);
            };
            listPanel.Children.Add(btn);
        }

        win.Content = MacTheme.WrapDialog(win, new ScrollViewer { Content = listPanel }, win.Title);
        win.Show(this);
    }

    private async Task LoadArticleCommentsAsync(long oid, StackPanel target)
    {
        var loading = new TextBlock { Text = "正在加载评论…", FontSize = 12.5 };
        loading[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        target.Children.Add(loading);

        var (ok, err, items, _) = await _api.GetCommentsAsync(oid, count: 20, mode: 3, page: 1, type: 12);
        if (_cts.IsCancellationRequested) return;
        target.Children.Clear();

        if (!ok)
        {
            var e = new TextBlock { Text = err ?? "加载评论失败", FontSize = 12.5 };
            e[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
            target.Children.Add(e);
            return;
        }
        if (items.Count == 0)
        {
            var empty = new TextBlock { Text = "暂无评论", FontSize = 12.5 };
            empty[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
            target.Children.Add(empty);
            return;
        }
        foreach (var item in items)
        {
            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10),
                BorderThickness = new Thickness(1)
            };
            card[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
            card[!Border.BorderBrushProperty] = new DynamicResourceExtension("CardBorderBrush");

            var col = new StackPanel { Spacing = 4 };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var name = new TextBlock { Text = item.UserName, FontSize = 12.5, FontWeight = FontWeight.SemiBold };
            name[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
            var ctimeStr = item.Ctime > 0 ? DateTimeOffset.FromUnixTimeSeconds(item.Ctime).LocalDateTime.ToString("yyyy-MM-dd HH:mm") : "";
            var time = new TextBlock { Text = string.IsNullOrEmpty(ctimeStr) ? $"👍 {item.LikeCount}" : $"{ctimeStr} · 👍 {item.LikeCount}", FontSize = 11.5 };
            time[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
            top.Children.Add(name);
            top.Children.Add(time);
            col.Children.Add(top);

            var body = new SelectableTextBlock { Text = item.Content, FontSize = 13, TextWrapping = TextWrapping.Wrap };
            body[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
            col.Children.Add(body);
            card.Child = col;
            target.Children.Add(card);
        }
    }

    private async Task LoadImageIntoAsync(string url, Image target, int decodeWidth)
    {
        var bmp = await CoverLoader.LoadBitmapAsync(url, decodeWidth: decodeWidth, token: _cts.Token);
        if (bmp is not null && !_cts.IsCancellationRequested)
            target.Source = bmp;
    }
}
