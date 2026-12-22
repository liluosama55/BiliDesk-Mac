using System.Diagnostics;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>
/// 应用内动态评论窗口：支持任意类型动态（图文、文字、转发、视频、专栏）的评论浏览、排序、楼中楼、点赞/点踩、发评（含配图）与删除。
/// </summary>
public sealed class DynamicCommentsWindow : Window
{
    private readonly ApiClient api;
    private readonly DynamicPost post;
    private readonly long oid;
    private readonly int commentType;
    private readonly Func<VideoItem, Task>? playVideo;
    private readonly Action<long>? onCommentCountChanged;
    private readonly TextBlock status = Text("正在加载动态评论…");
    private readonly StackPanel comments = new() { Spacing = 10 };
    private readonly RichEmoteInputBox entry;
    private readonly TextBlock replying = Text("", 12.5);
    private readonly WrapPanel pendingImageChips = new() { Margin = new Thickness(0, 2, 0, 2) };
    private readonly List<string> pendingImagePaths = new();
    private bool alive = true, commentsBusy;
    private int commentPage = 1, mode = 3;
    private long replyRoot, replyParent;
    private string replyName = "";
    private readonly HashSet<long> commentIds = new();

    private static TextBlock Text(string text, double size = 13.5, bool bold = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(bold ? "HeadingBrush" : "MutedBrush");
        return tb;
    }

    /// <summary>
    /// 渲染带 B 站表情（[doge]、[大哭] 等内联图片）、@提及直达 UP 主页与评论附图的富文本评论内容。
    /// </summary>
    public static Control BuildRichCommentBody(CommentItem item, double fontSize, Window? owner, CancellationToken token = default, Action<long>? onOpenSpace = null)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap
        };
        string lhKey = fontSize >= 13.8 ? "BodyLineHeight14" : fontSize >= 13.0 ? "BodyLineHeight13" : "BodyLineHeight12";
        tb[!TextBlock.LineHeightProperty] = new DynamicResourceExtension(lhKey);
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");

        string text = item.Content ?? "";
        var tokenPatterns = new List<string>();
        foreach (var k in item.Emotes.Keys.Where(k => !string.IsNullOrEmpty(k)))
            tokenPatterns.Add(k);
        var atTokens = new Dictionary<string, long>(StringComparer.Ordinal);
        if (onOpenSpace is not null && item.AtNameToMid.Count > 0)
        {
            foreach (var kv in item.AtNameToMid)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value > 0)
                {
                    var atTok = "@" + kv.Key;
                    if (text.Contains(atTok, StringComparison.Ordinal))
                    {
                        atTokens[atTok] = kv.Value;
                        tokenPatterns.Add(atTok);
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(text) || (tokenPatterns.Count == 0 && !Regex.IsMatch(text, BiliInputRouter.LinkPattern)))
        {
            tb.Text = text;
        }
        else
        {
            var keys = tokenPatterns
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(k => k.Length)
                .Select(Regex.Escape)
                .ToArray();
            var rx = new Regex(BiliInputRouter.LinkPattern + (keys.Length == 0 ? "" : "|" + string.Join("|", keys)),  RegexOptions.CultureInvariant);
            var inlines = tb.Inlines ??= new InlineCollection();
            int pos = 0;
            foreach (Match m in rx.Matches(text))
            {
                if (m.Index > pos)
                    inlines.Add(new Run(text[pos..m.Index]));
                if (item.Emotes.TryGetValue(m.Value, out var emote) && !string.IsNullOrWhiteSpace(emote.Url))
                {
                    double dim = emote.Size >= 2 ? Math.Max(34, fontSize * 2.6) : Math.Max(18, fontSize * 1.45);
                    var img = new Image
                    {
                        Width = dim,
                        Height = dim,
                        Stretch = Stretch.Uniform,
                        Margin = new Thickness(1, 0, 1, -3),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    ToolTip.SetTip(img, m.Value);
                    _ = CoverLoader.LoadAsync(emote.Url, img, decodeWidth: (int)(dim * 2), token: token);
                    inlines.Add(new InlineUIContainer { Child = img, BaselineAlignment = BaselineAlignment.Center });
                }
                else if (onOpenSpace is not null && atTokens.TryGetValue(m.Value, out var mentionMid))
                {
                    long targetMid = mentionMid;
                    var linkBtn = new Button
                    {
                        Content = m.Value,
                        Padding = new Thickness(2, 0),
                        MinHeight = 0,
                        MinWidth = 0,
                        FontSize = fontSize,
                        FontWeight = FontWeight.Medium,
                        Background = Brushes.Transparent,
                        BorderThickness = new Thickness(0),
                        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
                    };
                    linkBtn[!Button.ForegroundProperty] = new DynamicResourceExtension("AccentBrush");
                    ToolTip.SetTip(linkBtn, $"打开 {m.Value} 的个人空间");
                    linkBtn.Click += (_, _) => onOpenSpace(targetMid);
                    inlines.Add(new InlineUIContainer { Child = linkBtn, BaselineAlignment = BaselineAlignment.Baseline });
                }
                else if (!Regex.IsMatch(m.Value, BiliInputRouter.LinkPattern))
                {
                    inlines.Add(new Run(m.Value));
                }
                else
                {
                    var link = new Button { Content = m.Value, FontSize = fontSize, MinHeight = 0, Padding = new Thickness(0),
                        Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
                    link[!Button.ForegroundProperty] = new DynamicResourceExtension("AccentBrush");
                    link.Click += (_, _) => MainWindow.OpenInlineLink(m.Value);
                    inlines.Add(new InlineUIContainer { Child = link, BaselineAlignment = BaselineAlignment.Baseline });
                }
                pos = m.Index + m.Length;
            }
            if (pos < text.Length)
                inlines.Add(new Run(text[pos..]));
        }

        if (item.Pictures.Count == 0)
            return tb;

        var wrap = new StackPanel { Spacing = 6 };
        wrap.Children.Add(tb);
        var picPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var picUrl in item.Pictures.Take(9))
        {
            var url = picUrl;
            var img = new Image { Width = 78, Height = 78, Stretch = Stretch.UniformToFill };
            var box = new Border
            {
                Width = 78,
                Height = 78,
                CornerRadius = new CornerRadius(7),
                ClipToBounds = true,
                Child = img
            };
            box[!Border.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
            _ = CoverLoader.LoadAsync(url, img, decodeWidth: 200, token: token);
            var btn = new Button
            {
                Content = box,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 6, 6),
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent
            };
            btn.Click += (_, _) => ImagePreviewWindow.Show(owner, url, item.UserName + " · 评论图片");
            picPanel.Children.Add(btn);
        }
        wrap.Children.Add(picPanel);
        return wrap;
    }

    /// <summary>
    /// 创建带 B 站评论表情包选择的「☺ 表情」按钮（弹出 Flyout，点击表情直接在输入框内插入表情图片）。
    /// </summary>
    public static Button CreateEmotePickerButton(ApiClient api, RichEmoteInputBox targetInput, CancellationToken token = default, double fontSize = 12.5)
    {
        var btn = new Button
        {
            Content = "☺ 表情",
            Padding = new Thickness(9, 5),
            FontSize = fontSize
        };
        ToolTip.SetTip(btn, "插入 B 站表情");

        var recentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var recentScroll = new ScrollViewer
        {
            Content = recentRow,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        var recentSep = new Border { Height = 1, Opacity = 0.6, Margin = new Thickness(0, 2, 0, 0) };
        recentSep[!Border.BackgroundProperty] = new DynamicResourceExtension("BorderBrush");
        var recentSection = new StackPanel { Spacing = 4, IsVisible = false };
        recentSection.Children.Add(Text("最近使用", 11.5));
        recentSection.Children.Add(recentScroll);
        recentSection.Children.Add(recentSep);

        var tabStrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var tabScroll = new ScrollViewer
        {
            Content = tabStrip,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            MaxHeight = 36
        };
        var gridPanel = new WrapPanel { Orientation = Orientation.Horizontal };
        var gridScroll = new ScrollViewer
        {
            Content = gridPanel,
            Height = 230,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        var statusTb = Text("正在加载表情包…", 12);
        statusTb.HorizontalAlignment = HorizontalAlignment.Center;
        statusTb.Margin = new Thickness(0, 24, 0, 0);

        var root = new StackPanel { Width = 356, Spacing = 8 };
        root.Children.Add(recentSection);
        root.Children.Add(tabScroll);
        root.Children.Add(statusTb);
        root.Children.Add(gridScroll);
        gridScroll.IsVisible = false;

        var flyout = new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedLeft,
            Content = root
        };
        btn.Flyout = flyout;

        bool loaded = false;
        bool loading = false;
        List<ApiClient.ReplyEmotePackage> packages = new();
        var emoteLookup = new Dictionary<string, ApiClient.ReplyEmoteItem>(StringComparer.Ordinal);
        int selectedPkg = 0;
        var tabBtns = new List<Button>();

        Action? refreshRecent = null;

        Button MakeEmoteButton(ApiClient.ReplyEmoteItem item, bool compact)
        {
            Button emBtn;
            if (!string.IsNullOrWhiteSpace(item.url))
            {
                double dim = compact ? 26 : (item.size >= 2 ? 44 : 28);
                var img = new Image { Width = dim, Height = dim, Stretch = Stretch.Uniform };
                _ = CoverLoader.LoadAsync(item.url, img, decodeWidth: (int)(dim * 2), token: token);
                emBtn = new Button
                {
                    Content = img,
                    Width = dim + 10,
                    Height = dim + 10,
                    Padding = new Thickness(4),
                    Margin = compact ? new Thickness(0) : new Thickness(0, 0, 4, 4),
                    CornerRadius = new CornerRadius(7),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                emBtn = new Button
                {
                    Content = new TextBlock { Text = item.text, FontSize = 12 },
                    Padding = new Thickness(8, 4),
                    Margin = compact ? new Thickness(0) : new Thickness(0, 0, 4, 4),
                    CornerRadius = new CornerRadius(7),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent
                };
            }
            ToolTip.SetTip(emBtn, item.text);
            emBtn.Click += (_, _) =>
            {
                targetInput.InsertEmote(item.text, item.url);

                var recent = SettingsStore.Instance.RecentReplyEmotes;
                recent.RemoveAll(x => string.Equals(x, item.text, StringComparison.Ordinal));
                recent.Insert(0, item.text);
                if (recent.Count > 12) recent.RemoveRange(12, recent.Count - 12);
                SettingsStore.Instance.SaveDebounced();
                refreshRecent?.Invoke();
            };
            return emBtn;
        }

        refreshRecent = () =>
        {
            recentRow.Children.Clear();
            var list = SettingsStore.Instance.RecentReplyEmotes;
            int shown = 0;
            foreach (var code in list)
            {
                if (emoteLookup.TryGetValue(code, out var found))
                {
                    recentRow.Children.Add(MakeEmoteButton(found, compact: true));
                    shown++;
                    if (shown >= 12) break;
                }
            }
            recentSection.IsVisible = shown > 0;
        };

        void RenderPackage(int index)
        {
            selectedPkg = index;
            for (int i = 0; i < tabBtns.Count; i++)
            {
                bool active = i == index;
                tabBtns[i].Classes.Set("accent-btn", active);
            }
            gridPanel.Children.Clear();
            if (index < 0 || index >= packages.Count) return;
            var pkg = packages[index];
            foreach (var em in pkg.items)
            {
                gridPanel.Children.Add(MakeEmoteButton(em, compact: false));
            }
        }

        flyout.Opened += async (_, _) =>
        {
            if (loaded)
            {
                refreshRecent();
                return;
            }
            if (loading) return;
            loading = true;
            statusTb.Text = "正在加载表情包…";
            statusTb.IsVisible = true;
            gridScroll.IsVisible = false;
            try
            {
                var res = await api.GetReplyEmotesAsync();
                if (!res.ok || res.packages.Count == 0)
                {
                    statusTb.Text = res.err ?? "暂无可用表情包";
                    return;
                }
                packages = res.packages;
                emoteLookup.Clear();
                foreach (var p in packages)
                    foreach (var em in p.items)
                        emoteLookup.TryAdd(em.text, em);
                loaded = true;
                tabStrip.Children.Clear();
                tabBtns.Clear();
                for (int i = 0; i < packages.Count; i++)
                {
                    int idx = i;
                    var p = packages[i];
                    var tb = new Button
                    {
                        Content = p.name,
                        Padding = new Thickness(9, 4),
                        FontSize = 11.5,
                        CornerRadius = new CornerRadius(7)
                    };
                    tb.Click += (_, _) => RenderPackage(idx);
                    tabBtns.Add(tb);
                    tabStrip.Children.Add(tb);
                }
                statusTb.IsVisible = false;
                gridScroll.IsVisible = true;
                refreshRecent();
                RenderPackage(0);
            }
            catch (Exception ex)
            {
                statusTb.Text = "加载表情失败：" + ex.Message;
            }
            finally
            {
                loading = false;
            }
        };

        return btn;
    }

    public DynamicCommentsWindow(
        ApiClient api,
        DynamicPost post,
        Func<VideoItem, Task>? playVideo = null,
        Action<long>? onCommentCountChanged = null)
    {
        this.api = api;
        MouseNavigation.Bind(this, _ => Close());
        this.post = post;
        this.oid = post.CommentOid;
        this.commentType = post.EffectiveCommentType;
        this.playVideo = playVideo;
        this.onCommentCountChanged = onCommentCountChanged;
        entry = new RichEmoteInputBox(api)
        {
            Watermark = "发表动态评论…（支持表情与图片）",
            MaxLength = 1000,
            AcceptsReturn = true,
            MinHeight = 76,
            MaxHeight = 140
        };

        Title = $"{post.AuthorName} 的动态评论";
        Width = 780;
        Height = 720;
        MinWidth = 560;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new DockPanel { Margin = new Thickness(20), LastChildFill = true };

        // Header summary card
        var headerStack = new StackPanel { Spacing = 6 };
        var authorLine = new DockPanel { LastChildFill = true };
        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (post.Video is { } v && playVideo is not null)
        {
            headerActions.Children.Add(MakeAction("播放视频", () => playVideo(v)));
        }
        if (!string.IsNullOrWhiteSpace(post.JumpUrl))
        {
            headerActions.Children.Add(MakeAction("浏览器打开", () =>
            {
                try { MainWindow.OpenInlineLink(post.JumpUrl); } catch { }
                return Task.CompletedTask;
            }));
        }
        DockPanel.SetDock(headerActions, Dock.Right);
        authorLine.Children.Add(headerActions);
        var metaText = string.Join(" · ", new[] { post.AuthorName, post.PubTime, post.PubAction }.Where(x => !string.IsNullOrWhiteSpace(x)));
        authorLine.Children.Add(Text(metaText, 13.5, true));
        headerStack.Children.Add(authorLine);

        var previewText = !string.IsNullOrWhiteSpace(post.Title)
            ? post.Title
            : (!string.IsNullOrWhiteSpace(post.Text) ? post.Text.Trim() : post.Video?.Title ?? "");
        if (!string.IsNullOrWhiteSpace(previewText))
        {
            var previewTb = Text(previewText, 13);
            previewTb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
            previewTb.MaxLines = 3;
            previewTb.TextTrimming = TextTrimming.CharacterEllipsis;
            headerStack.Children.Add(previewTb);
        }
        headerStack.Children.Add(status);

        var headerCard = new Border
        {
            Padding = new Thickness(14, 12),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 0, 12),
            Child = headerStack
        };
        headerCard[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        headerCard[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        DockPanel.SetDock(headerCard, Dock.Top);
        root.Children.Add(headerCard);

        // Comment composer + list
        var commentBody = new StackPanel { Spacing = 10 };
        var sortRow = new WrapPanel();
        sortRow.Children.Add(MakeAction("热门评论", async () => { if (commentsBusy) return; mode = 3; commentPage = 1; await LoadCommentsAsync(); }));
        sortRow.Children.Add(MakeAction("最新评论", async () => { if (commentsBusy) return; mode = 2; commentPage = 1; await LoadCommentsAsync(); }));
        sortRow.Children.Add(MakeAction("加载更多", async () => { if (commentsBusy) return; commentPage++; await LoadCommentsAsync(); }));
        commentBody.Children.Add(sortRow);

        replying.IsVisible = false;
        commentBody.Children.Add(replying);
        commentBody.Children.Add(entry);
        commentBody.Children.Add(pendingImageChips);

        var sendRow = new WrapPanel();
        var emoteBtn = CreateEmotePickerButton(api, entry);
        emoteBtn.Margin = new Thickness(0, 0, 8, 6);
        sendRow.Children.Add(emoteBtn);
        sendRow.Children.Add(MakeAction("添加图片", async () =>
        {
            if (pendingImagePaths.Count >= 9) { status.Text = "评论最多添加 9 张图片"; return; }
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择评论图片（最多 9 张）",
                AllowMultiple = true,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("图片文件") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp" } }
                }
            });
            foreach (var f in files)
            {
                if (pendingImagePaths.Count >= 9) break;
                var localPath = f.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
                    pendingImagePaths.Add(localPath);
            }
            RebuildImageChips();
        }));
        var sendBtn = MakeAction("发送评论 / 回复", async () =>
        {
            if (oid <= 0) throw new InvalidOperationException("无法识别该动态的评论区 ID");
            var value = entry.GetSerializedText().Trim();
            if (string.IsNullOrEmpty(value) && pendingImagePaths.Count == 0)
                throw new InvalidOperationException("请输入评论内容或添加图片");

            List<ApiClient.UploadedCommentImage>? uploaded = null;
            if (pendingImagePaths.Count > 0)
            {
                uploaded = new List<ApiClient.UploadedCommentImage>();
                for (int i = 0; i < pendingImagePaths.Count; i++)
                {
                    status.Text = $"正在上传图片 ({i + 1}/{pendingImagePaths.Count})…";
                    var path = pendingImagePaths[i];
                    var bytes = await File.ReadAllBytesAsync(path);
                    var ext = Path.GetExtension(path).ToLowerInvariant();
                    var mime = ext switch { ".png" => "image/png", ".gif" => "image/gif", ".webp" => "image/webp", _ => "image/jpeg" };
                    var up = await api.UploadCommentImageAsync(bytes, Path.GetFileName(path), mime);
                    Ensure(up.ok && up.image is not null, up.err);
                    uploaded.Add(up.image!);
                }
            }
            var r = await api.PostCommentAsync(oid, value, replyRoot, replyParent, uploaded, type: commentType,
                sourceTitle: string.IsNullOrWhiteSpace(post.Title) ? $"{post.AuthorName} 的动态" : post.Title,
                replyToUser: replyName, targetUrl: $"https://t.bilibili.com/{post.Id}");
            Ensure(r.ok, r.err);
            entry.Clear();
            pendingImagePaths.Clear();
            RebuildImageChips();
            ClearReply();
            status.Text = uploaded is { Count: > 0 } ? "带图评论已发送" : "评论已发送";
            commentPage = 1;
            await LoadCommentsAsync();
        });
        sendBtn.Classes.Add("accent-btn");
        sendRow.Children.Add(sendBtn);
        sendRow.Children.Add(MakeAction("取消回复", () => { ClearReply(); return Task.CompletedTask; }));
        commentBody.Children.Add(sendRow);
        commentBody.Children.Add(comments);

        root.Children.Add(new ScrollViewer { Content = commentBody });
        Content = MacTheme.WrapDialog(this, root, Title);

        Opened += async (_, _) => await LoadCommentsAsync();
        Closed += (_, _) => alive = false;
    }

    private Button MakeAction(string text, Func<Task> action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(11, 5), FontSize = 12.5 };
        button.Click += async (_, _) => await RunAsync(button, action);
        return button;
    }

    private async Task RunAsync(Button button, Func<Task> action)
    {
        if (!button.IsEnabled) return;
        button.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) { if (alive) status.Text = ex.Message; }
        finally { if (alive) button.IsEnabled = true; }
    }

    private static void Ensure(bool ok, string? err)
    {
        if (!ok) throw new InvalidOperationException(err ?? "操作未成功");
    }

    private void RebuildImageChips()
    {
        pendingImageChips.Children.Clear();
        for (int i = 0; i < pendingImagePaths.Count; i++)
        {
            var idx = i;
            var name = Path.GetFileName(pendingImagePaths[i]);
            var chip = new Button
            {
                Content = $"{name} ×",
                FontSize = 12,
                Padding = new Thickness(8, 3),
                Margin = new Thickness(0, 0, 6, 4)
            };
            chip.Click += (_, _) =>
            {
                if (idx < pendingImagePaths.Count)
                {
                    pendingImagePaths.RemoveAt(idx);
                    RebuildImageChips();
                }
            };
            pendingImageChips.Children.Add(chip);
        }
    }

    private void ClearReply()
    {
        replyRoot = replyParent = 0; replyName = "";
        replying.Text = "";
        replying.IsVisible = false;
        entry.Watermark = "发表动态评论…（支持添加图片）";
    }

    private async Task LoadCommentsAsync()
    {
        if (commentsBusy) return;
        if (oid <= 0)
        {
            status.Text = "无法识别该动态的评论区 ID，可点击右上角「浏览器打开」查看";
            return;
        }
        commentsBusy = true;
        try
        {
            var r = await api.GetCommentsAsync(oid, 20, mode, commentPage, type: commentType);
            if (!alive) return;
            Ensure(r.ok, r.err);
            if (commentPage == 1)
            {
                comments.Children.Clear();
                commentIds.Clear();
            }
            int added = 0;
            foreach (var item in r.items)
            {
                if (commentIds.Add(item.Rpid))
                {
                    comments.Children.Add(CommentRow(item, item.Rpid));
                    added++;
                }
            }
            if (r.total > 0)
            {
                post.CommentCount = r.total;
                onCommentCountChanged?.Invoke(r.total);
            }
            if (commentIds.Count == 0)
            {
                comments.Children.Add(Text("暂无评论，快来抢沙发吧～", 13));
            }
            status.Text = $"共 {r.total} 条评论 · 已展示 {commentIds.Count}" + (added == 0 && commentPage > 1 ? " · 已加载全部" : "");
        }
        catch (Exception ex)
        {
            if (alive) status.Text = ex.Message;
        }
        finally
        {
            commentsBusy = false;
        }
    }

    private Control CommentRow(CommentItem item, long root)
    {
        var body = new StackPanel { Spacing = 6 };
        var metaParts = new List<string>
        {
            $"{(item.IsPinned ? "[置顶] " : "")}{item.UserName} {item.LevelText}{(item.IsUp ? " [UP]" : "")}",
            item.RcTime
        };
        if (!string.IsNullOrWhiteSpace(item.Location)) metaParts.Add(item.Location);
        body.Children.Add(Text(string.Join(" · ", metaParts.Where(x => !string.IsNullOrWhiteSpace(x))), 12));

        body.Children.Add(BuildRichCommentBody(item, 13.5, this));

        var actions = new WrapPanel();
        Button? commentLike = null, dislike = null;
        commentLike = MakeAction((item.IsLiked ? "已赞 " : "赞 ") + item.LikeCount, async () =>
        {
            var r = await api.CommentLikeAsync(oid, item.Rpid, !item.IsLiked, type: commentType);
            Ensure(r.ok, r.err);
            item.IsLiked = !item.IsLiked;
            item.LikeCount = Math.Max(0, item.LikeCount + (item.IsLiked ? 1 : -1));
            if (item.IsLiked) item.IsDisliked = false;
            commentLike!.Content = (item.IsLiked ? "已赞 " : "赞 ") + item.LikeCount;
            if (dislike is not null) dislike.Content = item.IsDisliked ? "取消点踩" : "点踩";
        });
        dislike = MakeAction(item.IsDisliked ? "取消点踩" : "点踩", async () =>
        {
            var r = await api.CommentDislikeAsync(oid, item.Rpid, !item.IsDisliked, type: commentType);
            Ensure(r.ok, r.err);
            item.IsDisliked = !item.IsDisliked;
            if (item.IsDisliked) item.IsLiked = false;
            dislike!.Content = item.IsDisliked ? "取消点踩" : "点踩";
            if (commentLike is not null) commentLike.Content = (item.IsLiked ? "已赞 " : "赞 ") + item.LikeCount;
        });
        actions.Children.Add(commentLike);
        actions.Children.Add(dislike);
        actions.Children.Add(MakeAction("回复", () =>
        {
            replyRoot = root;
            replyParent = item.Rpid; replyName = item.UserName;
            replying.Text = "回复 @" + item.UserName;
            replying.IsVisible = true;
            entry.FocusInput();
            return Task.CompletedTask;
        }));

        var replies = new StackPanel { Spacing = 8, Margin = new Thickness(16, 0, 0, 0) };
        int subPage = 1;
        var seen = new HashSet<long>();
        if (item.Replies is { Count: > 0 })
        {
            foreach (var inlineReply in item.Replies)
            {
                if (seen.Add(inlineReply.Rpid))
                    replies.Children.Add(CommentRow(inlineReply, root));
            }
        }
        if (item.Rpid == root && (item.ReplyCount > seen.Count || item.ReplyCount > 0))
        {
            actions.Children.Add(MakeAction(item.ReplyCount > 0 ? $"展开回复 ({item.ReplyCount})" : "查看更多回复", async () =>
            {
                var r = await api.GetReplyRepliesAsync(oid, root, subPage, type: commentType);
                Ensure(r.ok, r.err);
                subPage++;
                foreach (var reply in r.items)
                {
                    if (seen.Add(reply.Rpid))
                        replies.Children.Add(CommentRow(reply, root));
                }
            }));
        }

        var card = new Border
        {
            Child = body,
            Padding = new Thickness(12, 10),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10)
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        if (item.CanDelete)
        {
            actions.Children.Add(MakeAction("删除", async () =>
            {
                var r = await api.DeleteCommentAsync(oid, item.Rpid, type: commentType);
                Ensure(r.ok, r.err);
                card.IsVisible = false;
                status.Text = "评论已删除";
            }));
        }

        body.Children.Add(actions);
        if (replies.Children.Count > 0 || item.Rpid == root)
            body.Children.Add(replies);
        return card;
    }
}
