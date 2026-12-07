using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

public sealed class DownloadsWindow : Window
{
    private readonly DownloadManager manager;
    private readonly ApiClient api;
    private readonly StackPanel rows = new() { Spacing = 12 };
    private readonly TextBlock status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBox input = new() { Watermark = "输入视频 BV 号", MinWidth = 210 };
    private readonly ComboBox parts = new() { MinWidth = 260, MaxWidth = 490 };
    private readonly ComboBox qualities = new() { MinWidth = 150, IsEnabled = false };
    private readonly Button download = new() { Content = "下载所选分P", IsEnabled = false };
    private readonly Button load = new() { Content = "读取分P" };
    private readonly Button cancelAllBtn = new() { Content = "中断全部进行中任务", IsVisible = false, Margin = new Thickness(0, 0, 8, 8) };
    private VideoDetail? detail;
    private long videoRequest, qualityRequest;
    private string? loadedInput;
    private bool alive = true;
    public DownloadsWindow(ApiClient api,DownloadManager manager,string? bvid = null)
    {
        this.api = api; this.manager = manager; Title = "下载与离线播放"; Width = 920; Height = 720; MinWidth = 700; MinHeight = 480; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(20) }; var top = new StackPanel { Spacing = 10 }; DockPanel.SetDock(top,Dock.Top); root.Children.Add(top);
        top.Children.Add(new TextBlock { Text = "下载管理", FontSize = 24 });
        top.Children.Add(new TextBlock { Text = "最多并发2个任务；完成后自动无损合流导出标准单文件 .mp4（QuickTime / IINA / VLC 可直接播放），同时保留内置离线播放。", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        parts.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<VideoPage>((p,_) => new TextBlock { Text = $"P{p?.Page} · {p?.Part}" });
        qualities.PlaceholderText = "选择下载画质";
        qualities.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PlaybackQuality>((q,_) => new TextBlock { Text = q?.label });
        var source = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 }; source.Children.Add(input); source.Children.Add(load); source.Children.Add(parts); top.Children.Add(source);
        var choose = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 }; choose.Children.Add(qualities); choose.Children.Add(download); top.Children.Add(choose);
        load.Click += async (_,_) => await Load();
        input.TextChanged += (_,_) => {
            if (!StringComparer.Ordinal.Equals(input.Text?.Trim(), loadedInput)) ResetSource();
        };
        parts.SelectionChanged += async (_,_) => await LoadQualities();
        qualities.SelectionChanged += (_,_) => download.IsEnabled = detail is not null && parts.SelectedItem is VideoPage && qualities.SelectedItem is PlaybackQuality;
        download.Click += (_,_) => Enqueue();
        var folders = new WrapPanel(); folders.Children.Add(Action("选择下载目录",async () => { var selected = await StorageProvider.OpenFolderPickerAsync(new() { Title = "选择下载目录", AllowMultiple = false }); if (selected.Count == 0) return; var local = selected[0].TryGetLocalPath(); if (local is null) return; SettingsStore.Instance.DownloadDir = AppPaths.SetDownloadDir(local); SettingsStore.Instance.Save(); status.Text = "新任务目录：" + local; }));
        folders.Children.Add(Action("打开当前下载目录",() => { Directory.CreateDirectory(AppPaths.DownloadDir); Reveal(AppPaths.DownloadDir); return Task.CompletedTask; }));
        cancelAllBtn.Click += (_, _) => { manager.CancelAll(); status.Text = "已请求中断所有进行中的下载任务"; };
        folders.Children.Add(cancelAllBtn);
        top.Children.Add(folders); top.Children.Add(status);
        root.Children.Add(new ScrollViewer { Content = rows }); Content = MacTheme.WrapDialog(this, root, "下载与离线播放");
        manager.Changed += Changed; Closed += (_,_) => { alive = false; manager.Changed -= Changed; }; Opened += async (_,_) => { Render(); if (bvid is not null) { input.Text = bvid; await Load(); } };
    }
    private Button Action(string title,Func<Task> action)
    {
        var b = new Button { Content = title, Margin = new Thickness(0,0,8,8) }; b.Click += async (_,_) => { if (!b.IsEnabled) return; b.IsEnabled = false; try { await action(); } catch (Exception ex) { if (alive) status.Text = ex.Message; } finally { if (alive) b.IsEnabled = true; } }; return b;
    }
    private void ResetSource()
    {
        ++videoRequest;
        loadedInput = null;
        detail = null;
        parts.ItemsSource = null;
        ResetQualities();
        status.Text = "";
    }

    private void ResetQualities()
    {
        ++qualityRequest;
        qualities.ItemsSource = null;
        qualities.IsEnabled = download.IsEnabled = false;
    }

    private async Task Load()
    {
        ResetSource();
        string bv = input.Text?.Trim() ?? "";
        if (bv.Length == 0) { status.Text = "请输入视频 BV 号。"; return; }
        loadedInput = bv;
        long request = videoRequest;
        status.Text = "正在读取视频…";
        try {
            var r = await api.GetVideoAsync(bv);
            if (!alive || request != videoRequest) return;
            if (!r.ok || r.data is null) { status.Text = "读取视频失败，请检查 BV 号或稍后重试。"; return; }
            detail = r.data;
            parts.ItemsSource = detail.Pages.Count > 0 ? detail.Pages : new() { new VideoPage { Cid = detail.Cid, Page = 1, Part = detail.Title } };
            parts.SelectedIndex = 0;
        } catch (Exception ex) {
            if (alive && request == videoRequest) status.Text = "读取视频失败，请稍后重试。";
            Debug.WriteLine(ex.GetType().Name);
        }
    }

    private async Task LoadQualities()
    {
        ResetQualities();
        if (detail is not { } video || parts.SelectedItem is not VideoPage page) return;
        long request = qualityRequest;
        status.Text = "正在读取当前分P可下载的画质…";
        try {
            var options = await DownloadManager.GetQualitiesAsync(api, video.Bvid, page.Cid);
            if (!alive || request != qualityRequest) return;
            int preferred = QualityPreference.RequestQn(SettingsStore.Instance.PreferredQualityQn);
            qualities.ItemsSource = options;
            qualities.IsEnabled = options.Count > 0;
            qualities.SelectedItem = options.FirstOrDefault(q => q.qn <= preferred) ?? options.LastOrDefault();
            status.Text = options.Count > 0 ? "选择画质后加入下载。档位取决于视频和当前账号。" : "当前分P没有可下载的画质。";
        } catch (Exception ex) {
            if (alive && request == qualityRequest) status.Text = ex is InvalidOperationException ? ex.Message : "读取画质失败，请重试。";
        }
    }

    private void Enqueue()
    {
        if (detail is not { } video || parts.SelectedItem is not VideoPage page || qualities.SelectedItem is not PlaybackQuality quality) return;
        try {
            manager.Add(video.Bvid,page.Cid,video.Title + " · " + page.Part,quality.qn,exactQuality:true,coverUrl:video.Pic);
            status.Text = $"已加入下载：P{page.Page} · {quality.label}";
        } catch (Exception ex) { status.Text = ex.Message; }
    }
    private void Changed() => Dispatcher.UIThread.Post(() => { if (alive) Render(); });
    private void Render()
    {
        cancelAllBtn.IsVisible = manager.ActiveCount > 0;
        rows.Children.Clear(); foreach (var item in manager.Snapshot()) {
            var body = new StackPanel { Spacing = 8 }; body.Children.Add(new TextBlock { Text = item.Title, FontSize = 15.5, FontWeight = Avalonia.Media.FontWeight.Medium, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            string count = item.Total > 0 ? $"{item.Received * 100 / item.Total}% · {item.Received / 1048576.0:0.0}/{item.Total / 1048576.0:0.0} MB" : $"{item.Received / 1048576.0:0.0} MB";
            int qn = item.ActualQuality > 0 ? item.ActualQuality : item.ExactQuality ? item.Quality : 0;
            string quality = qn > 0 ? ApiClient.QnToLabel(qn) + " · " : "";
            body.Children.Add(new TextBlock { Text = $"{quality}{item.State} · {count}", FontSize = 12.5 });
            if (!string.IsNullOrWhiteSpace(item.Error)) body.Children.Add(new TextBlock { Text = item.Error, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            bool isRunning = manager.IsRunning(item.Id);
            if (item.State.StartsWith("下载") || item.State == "合流导出") body.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = item.Total > 0 ? item.Received * 100.0 / item.Total : 0, IsIndeterminate = item.Total == 0 || item.State == "合流导出", Height = 5 });
            var actions = new WrapPanel(); if (item.State == "已完成") {
                actions.Children.Add(Action("内置播放",() => Play(item)));
                if (!string.IsNullOrWhiteSpace(item.ExportPath) && File.Exists(item.ExportPath))
                    actions.Children.Add(Action("定位导出 MP4",() => { Process.Start(new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, ArgumentList = { "-R", item.ExportPath } })?.Dispose(); return Task.CompletedTask; }));
            }
            else if (isRunning) {
                var abortBtn = Action("中断下载",() => { manager.Cancel(item.Id); status.Text = $"已请求中断：{item.Title}"; return Task.CompletedTask; });
                abortBtn.Classes.Add("accent-btn");
                actions.Children.Add(abortBtn);
            }
            else { actions.Children.Add(Action("重试 / 继续",() => { manager.Retry(item.Id); return Task.CompletedTask; })); }
            actions.Children.Add(Action("访达定位",() => { if (!Directory.Exists(manager.Folder(item))) throw new InvalidOperationException("任务目录尚未创建"); Reveal(manager.Folder(item)); return Task.CompletedTask; }));
            if (!isRunning)
                actions.Children.Add(Action("移除记录（保留文件）",() => { manager.RemoveRecord(item.Id); return Task.CompletedTask; }));
            body.Children.Add(actions);

            var rowLayout = new DockPanel { LastChildFill = true };
            var thumb = new Image { Width = 128, Height = 72, Stretch = Avalonia.Media.Stretch.UniformToFill };
            var thumbBox = new Border
            {
                Width = 128,
                Height = 72,
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Margin = new Thickness(0, 0, 14, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Child = thumb
            };
            thumbBox[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("PlaceholderBrush");
            if (!string.IsNullOrWhiteSpace(item.CoverUrl))
                _ = CoverLoader.LoadAsync(item.CoverUrl, thumb, decodeWidth: 260);
            DockPanel.SetDock(thumbBox, Dock.Left);
            rowLayout.Children.Add(thumbBox);
            rowLayout.Children.Add(body);

            var rowCard = new Border { Child = rowLayout, Padding = new Thickness(14), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12) };
            rowCard[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("CardBackground");
            rowCard[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BorderBrush");
            rows.Children.Add(rowCard);
        }
        if (rows.Children.Count == 0) rows.Children.Add(new TextBlock { Text = "还没有下载任务。可从视频详情点击下载，或在上方输入 BV 号。" });
    }
    private Task Play(DownloadEntry entry)
    {
        var descriptor = manager.Offline(entry); string path = Path.Combine(manager.Folder(entry),"offline.json"); File.WriteAllText(path,JsonSerializer.Serialize(descriptor));
        string helper = Path.Combine(AppContext.BaseDirectory,"BiliDeskPlayer"); if (!File.Exists(helper)) helper = Path.GetFullPath("native/build/BiliDeskPlayer");
        var info = new ProcessStartInfo(helper) { UseShellExecute = false }; info.ArgumentList.Add(path);
        var proc = Process.Start(info);
        if (proc is not null)
        {
            PlayerProcessManager.Track(proc);
            int pid = proc.Id;
            _ = Task.Run(async () => { try { await proc.WaitForExitAsync(); } catch { } finally { PlayerProcessManager.Untrack(pid); proc.Dispose(); } });
        }
        return Task.CompletedTask;
    }
    private static void Reveal(string path) { var info = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false }; info.ArgumentList.Add(path); Process.Start(info)?.Dispose(); }
}
