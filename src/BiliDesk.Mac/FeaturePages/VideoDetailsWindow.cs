using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

public sealed class VideoDetailsWindow : Window
{
    private readonly ApiClient api;
    private readonly string bvid;
    private readonly Func<string,Task> play;
    private readonly TextBlock status = Text("正在获取视频…");
    private readonly StackPanel info = new() { Spacing = 12 };
    private readonly StackPanel comments = new() { Spacing = 12 };
    private readonly StackPanel related = new() { Spacing = 10 };
    private readonly RichEmoteInputBox entry;
    private readonly TextBlock replying = Text("");
    private readonly WrapPanel pendingImageChips = new() { Margin = new Thickness(0, 2, 0, 2) };
    private readonly List<string> pendingImagePaths = new();
    private readonly Button like = new() { Content = "点赞" };
    private readonly Button later = new() { Content = "添加稍后再看" };
    private readonly Button follow = new() { Content = "关注 UP 主" };
    private VideoDetail? detail;
    private bool alive = true, commentsBusy, relatedLoaded, liked, inLater, followed;
    private int commentPage = 1, mode = 3;
    private long replyRoot, replyParent;
    private string replyName = "";
    private readonly HashSet<long> commentIds = new();
    private static TextBlock Text(string text, double size = 14) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
    public VideoDetailsWindow(ApiClient api, string bvid, Func<string,Task> play, System.Action? download = null)
    {
        this.api = api; this.bvid = bvid; this.play = play;
        entry = new RichEmoteInputBox(api) { Watermark = "评论内容，点击发送才提交（支持表情与图片）", MaxLength = 1000, AcceptsReturn = true, MinHeight = 80, MaxHeight = 140 };
        Title = "视频详情与互动"; Width = 900; Height = 760; MinWidth = 640; MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(22) }; DockPanel.SetDock(status, Dock.Top); root.Children.Add(status);
        var actions = new WrapPanel { Margin = new Thickness(0,12,0,12) };
        actions.Children.Add(Action("播放", () => play(bvid)));
        if (download is not null) actions.Children.Add(Action("下载 / 分P",() => { download(); return Task.CompletedTask; }));
        like.Click += async (_,_) => await Run(like, async () => { RequireDetail(); var r = await api.LikeVideoAsync(bvid, !liked); Ensure(r.ok,r.err); liked = !liked; like.Content = liked ? "取消点赞" : "点赞"; }); actions.Children.Add(like);
        actions.Children.Add(Action("投 1 币", () => Coin(1))); actions.Children.Add(Action("投 2 币", () => Coin(2)));
        actions.Children.Add(Action("选择收藏夹", Favorites));
        later.Click += async (_,_) => await Run(later, async () => { RequireDetail(); var r = inLater ? await api.RemoveWatchLaterAsync(detail!.Aid) : await api.AddWatchLaterAsync(detail!.Aid); Ensure(r.ok,r.err); inLater = !inLater; later.Content = inLater ? "移出稍后再看" : "添加稍后再看"; }); actions.Children.Add(later);
        follow.Click += async (_,_) => await Run(follow, async () => { RequireDetail(); var r = await api.FollowUpAsync(detail!.OwnerMid,!followed); Ensure(r.ok,r.err); followed = !followed; follow.Content = followed ? "取消关注" : "关注 UP 主"; }); actions.Children.Add(follow);
        actions.Children.Add(Action("复制视频链接", async () => { if (Clipboard is not null) await Clipboard.SetTextAsync("https://www.bilibili.com/video/" + bvid); status.Text = "链接已复制"; }));
        foreach (var button in actions.Children.OfType<Button>()) {
            button.Height = 36; button.MinWidth = 64; button.Padding = new Thickness(12,6);
            button.Margin = new Thickness(0,0,8,8); button.VerticalAlignment = VerticalAlignment.Center;
            button.HorizontalContentAlignment = HorizontalAlignment.Center; button.VerticalContentAlignment = VerticalAlignment.Center;
        }
        DockPanel.SetDock(actions,Dock.Top); root.Children.Add(actions);
        var tabs = new TabControl();
        var commentBody = new StackPanel { Spacing = 10 };
        var sort = new WrapPanel(); sort.Children.Add(Action("热门评论", async () => { if (commentsBusy) return; mode = 3; commentPage = 1; await LoadComments(); })); sort.Children.Add(Action("最新评论", async () => { if (commentsBusy) return; mode = 2; commentPage = 1; await LoadComments(); }));
        sort.Children.Add(Action("更多评论", async () => { if (commentsBusy) return; commentPage++; await LoadComments(); })); commentBody.Children.Add(sort);
        commentBody.Children.Add(replying); commentBody.Children.Add(entry); commentBody.Children.Add(pendingImageChips);
        var send = new WrapPanel();
        var emoteBtn = DynamicCommentsWindow.CreateEmotePickerButton(api, entry);
        emoteBtn.Margin = new Thickness(0, 0, 8, 6);
        send.Children.Add(emoteBtn);
        send.Children.Add(Action("添加图片", async () =>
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
        send.Children.Add(Action("发送评论 / 回复", async () =>
        {
            RequireDetail();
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
            var r = await api.PostCommentAsync(detail!.Aid, value, replyRoot, replyParent, uploaded,
                bvid: bvid, sourceTitle: detail.Title, replyToUser: replyName);
            Ensure(r.ok, r.err);
            entry.Clear();
            pendingImagePaths.Clear();
            RebuildImageChips();
            ClearReply();
            status.Text = uploaded is { Count: > 0 } ? "带图评论已发送" : "评论已发送";
            commentPage = 1;
            await LoadComments();
        }));
        send.Children.Add(Action("取消回复对象", () => { ClearReply(); return Task.CompletedTask; }));
        commentBody.Children.Add(send); commentBody.Children.Add(comments);
        var commentScroll = new ScrollViewer { Content = commentBody };
        commentScroll.ScrollChanged += async (_, _) =>
        {
            if (!alive || commentsBusy || !commentsHasMore || detail is null || commentIds.Count == 0) return;
            if (commentScroll.Extent.Height <= commentScroll.Viewport.Height + 1) return;
            double remaining = commentScroll.Extent.Height - (commentScroll.Offset.Y + commentScroll.Viewport.Height);
            if (remaining <= 160)
            {
                commentPage++;
                await LoadComments();
            }
        };
        tabs.ItemsSource = new[] { new TabItem { Header = "简介", Content = new ScrollViewer { Content = info } }, new TabItem { Header = "评论", Content = commentScroll }, new TabItem { Header = "相关推荐", Content = new ScrollViewer { Content = related } } };
        tabs.SelectionChanged += async (_,_) => { if (detail is null) return; if (tabs.SelectedIndex == 1 && comments.Children.Count == 0) await LoadComments(); if (tabs.SelectedIndex == 2 && !relatedLoaded) await LoadRelated(); };
        root.Children.Add(tabs); Content = MacTheme.WrapDialog(this, root, "视频详情与互动"); Opened += async (_,_) => await Load(); Closed += (_,_) => alive = false;
    }
    private Button Action(string text,Func<Task> action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0,0,8,6) };
        button.Click += async (_,_) => await Run(button,action); return button;
    }
    private async Task Run(Button button,Func<Task> action)
    {
        if (!button.IsEnabled) return; button.IsEnabled = false;
        try { await action(); } catch (Exception ex) { if (alive) status.Text = ex.Message; }
        finally { if (alive) button.IsEnabled = true; }
    }
    private static void Ensure(bool ok,string? err) { if (!ok) throw new InvalidOperationException(err ?? "操作未成功"); }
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
            chip.Click += (_, _) => { if (idx < pendingImagePaths.Count) { pendingImagePaths.RemoveAt(idx); RebuildImageChips(); } };
            pendingImageChips.Children.Add(chip);
        }
    }
    private void RequireDetail() { if (detail is null) throw new InvalidOperationException("视频信息尚未加载"); }
    private async Task Load()
    {
        try {
            var r = await api.GetVideoAsync(bvid); if (!alive) return; Ensure(r.ok,r.err); detail = r.data ?? throw new InvalidOperationException("视频不存在");
            Title = detail.Title; info.Children.Clear(); info.Children.Add(Text(detail.Title,23)); info.Children.Add(Text($"UP：{detail.Owner} · {detail.ViewCount} 播放 · {detail.LikeCount} 赞 · {detail.CoinCount} 硬币 · {detail.FavoriteCount} 收藏")); info.Children.Add(DynamicCommentsWindow.BuildRichCommentBody(new CommentItem { Content = detail.Desc }, 14, this));
            if (detail.Season is { SeasonId: > 0 } season)
            {
                info.Children.Add(FeaturePages.SubscriptionButton(api, season, bvid, message => status.Text = message));
                info.Children.Add(Action("合集 · " + season.Title, async () =>
                {
                    var complete = await api.GetSeasonAsync(bvid);
                    if (Owner is MainWindow main) { main.ShowCollection(complete.data ?? season, bvid); Close(); }
                }));
            }
            status.Text = SessionManager.Instance.HasLogin ? "写操作仅在点击对应按钮后提交" : "未登录：可以浏览简介和评论，互动请先扫码登录";
            if (SessionManager.Instance.HasLogin) {
                var l = await api.HasLikedAsync(detail.Aid); if (l.ok) liked = l.value;
                var w = await api.IsInWatchLaterAsync(detail.Aid); if (w.ok) inLater = w.value;
                var f = await api.GetRelationAsync(detail.OwnerMid); if (f.ok) followed = f.value;
                if (!alive) return;
                like.Content = liked ? "取消点赞" : "点赞"; later.Content = inLater ? "移出稍后再看" : "添加稍后再看"; follow.Content = followed ? "取消关注" : "关注 UP 主";
            }
        } catch (Exception ex) { if (alive) status.Text = ex.Message; }
    }
    private async Task Coin(int count)
    {
        RequireDetail(); if (!await Confirm($"确认给此视频投 {count} 枚硬币？这会消耗账户硬币。")) return;
        var r = await api.CoinVideoAsync(detail!.Aid,count,bvid); Ensure(r.ok,r.err); status.Text = $"已投 {count} 枚硬币";
    }
    private async Task<bool> Confirm(string message)
    {
        var dialog = new Window { Title = "确认操作", Width = 450, Height = 200, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new StackPanel { Margin = new Thickness(20), Spacing = 18 }; body.Children.Add(Text(message)); var actions = new WrapPanel();
        var yes = new Button { Content = "确认", Margin = new Thickness(0,0,12,0) }; yes.Click += (_,_) => dialog.Close(true); var no = new Button { Content = "取消" }; no.Click += (_,_) => dialog.Close(false); actions.Children.Add(yes); actions.Children.Add(no); body.Children.Add(actions); dialog.Content = MacTheme.Wrap(new ScrollViewer { Content = body }); return await dialog.ShowDialog<bool>(this);
    }
    private async Task Favorites()
    {
        RequireDetail(); var r = await api.GetVideoFavFoldersAsync(detail!.Aid); Ensure(r.ok,r.err);
        var dialog = new Window { Title = "选择收藏夹", Width = 480, Height = 480, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(20) }; var boxes = new List<(FavFolder folder,CheckBox box)>();
        foreach (var folder in r.folders ?? new()) { var box = new CheckBox { Content = folder.DisplayText, IsChecked = folder.HasVideo }; boxes.Add((folder,box)); body.Children.Add(box); }
        var result = Text(""); body.Children.Add(result);
        var save = new Button { Content = "保存收藏夹选择" }; save.Click += async (_,_) => { save.IsEnabled = false; try {
            var adds = boxes.Where(x => x.box.IsChecked == true && !x.folder.HasVideo).Select(x => x.folder.Id).ToArray(); var dels = boxes.Where(x => x.box.IsChecked != true && x.folder.HasVideo).Select(x => x.folder.Id).ToArray();
            if (adds.Length + dels.Length == 0) { dialog.Close(); return; }
            var apply = await api.DealFavoriteAsync(detail.Aid,adds,dels); Ensure(apply.ok,apply.err); dialog.Close(); status.Text = "收藏夹选择已保存";
        } catch (Exception ex) { result.Text = ex.Message; } finally { save.IsEnabled = true; } }; body.Children.Add(save); dialog.Content = MacTheme.Wrap(new ScrollViewer { Content = body }); await dialog.ShowDialog(this);
    }
    private async Task LoadRelated()
    {
        relatedLoaded = true;
        try { var r = await api.GetRelatedAsync(bvid); if (!alive) return; Ensure(r.ok,r.err); related.Children.Clear(); foreach (var item in r.items ?? new()) related.Children.Add(Action(item.Title + " · " + item.Author, () => play(item.Bvid))); if (related.Children.Count == 0) related.Children.Add(Text("暂无相关推荐")); }
        catch (Exception ex) { relatedLoaded = false; if (alive) status.Text = ex.Message; }
    }
    private void ClearReply() { replyRoot = replyParent = 0; replyName = ""; replying.Text = ""; entry.Watermark = "评论内容，点击发送才提交"; }
    private bool commentsHasMore = true;
    private async Task LoadComments()
    {
        if (commentsBusy || detail is null) return; commentsBusy = true;
        try { var r = await api.GetCommentsAsync(detail.Aid,20,mode,commentPage); if (!alive) return; Ensure(r.ok,r.err);
            if (commentPage == 1) { comments.Children.Clear(); commentIds.Clear(); commentsHasMore = true; }
            int added = 0; foreach (var item in r.items) if (commentIds.Add(item.Rpid)) { comments.Children.Add(CommentRow(item,item.Rpid)); added++; }
            commentsHasMore = added > 0 && (r.total <= 0 || commentIds.Count < r.total);
            status.Text = $"共 {r.total} 条评论 · 已展示 {commentIds.Count}" + (!commentsHasMore && commentIds.Count > 0 ? " · 已加载全部" : added == 0 && commentPage > 1 ? " · 本页无新评论" : "");
        } catch (Exception ex) { if (alive) status.Text = ex.Message; } finally { commentsBusy = false; }
    }
    private Control CommentRow(CommentItem item,long root)
    {
        var body = new StackPanel { Spacing = 7 }; body.Children.Add(Text($"{(item.IsPinned ? "[置顶] " : "")}{item.UserName} {item.LevelText}{(item.IsUp ? " [UP]" : "")} · {item.RcTime} · {item.Location}",12)); body.Children.Add(DynamicCommentsWindow.BuildRichCommentBody(item, 14, this));
        var actions = new WrapPanel(); Button? commentLike = null, dislike = null;
        commentLike = Action((item.IsLiked ? "已赞 " : "赞 ") + item.LikeCount, async () => { var r = await api.CommentLikeAsync(detail!.Aid,item.Rpid,!item.IsLiked); Ensure(r.ok,r.err); item.IsLiked = !item.IsLiked; item.LikeCount = Math.Max(0, item.LikeCount + (item.IsLiked ? 1 : -1)); if (item.IsLiked) item.IsDisliked = false; commentLike!.Content = (item.IsLiked ? "已赞 " : "赞 ") + item.LikeCount; });
        dislike = Action(item.IsDisliked ? "取消点踩" : "点踩", async () => { var r = await api.CommentDislikeAsync(detail!.Aid,item.Rpid,!item.IsDisliked); Ensure(r.ok,r.err); item.IsDisliked = !item.IsDisliked; if (item.IsDisliked) item.IsLiked = false; dislike!.Content = item.IsDisliked ? "取消点踩" : "点踩"; }); actions.Children.Add(commentLike); actions.Children.Add(dislike);
        actions.Children.Add(Action("回复", () => { replyRoot = root; replyParent = item.Rpid; replyName = item.UserName; replying.Text = "回复 @" + item.UserName; entry.FocusInput(); return Task.CompletedTask; }));
        var replies = new StackPanel { Spacing = 8, Margin = new Thickness(16,0,0,0) }; int page = 1; var seen = new HashSet<long>();
        if (item.Rpid == root) actions.Children.Add(Action("查看更多回复", async () => { var r = await api.GetReplyRepliesAsync(detail!.Aid,root,page); Ensure(r.ok,r.err); page++; foreach (var reply in r.items) if (seen.Add(reply.Rpid)) replies.Children.Add(CommentRow(reply,root)); }));
        var card = new Border { Child = body, Padding = new Thickness(14), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };
        card[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("CardBackground");
        card[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BorderBrush");
        if (item.CanDelete)
        {
            actions.Children.Add(Action("删除", async () => {
                var r = await api.DeleteCommentAsync(detail!.Aid, item.Rpid);
                Ensure(r.ok, r.err);
                card.IsVisible = false;
                status.Text = "评论已删除";
            }));
        }
        body.Children.Add(actions); body.Children.Add(replies);
        return card;
    }
}
