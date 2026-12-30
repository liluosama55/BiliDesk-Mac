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
    private readonly TextBox input = new() { Watermark = "输入 BV 号或番剧 ss 号", MinWidth = 210 };
    private record Part(string Bvid, long Cid, string Name, string Cover, string Owner = "", long Pubdate = 0, int EpisodeIndex = 0, string AlbumTitle = "")
    {
        public override string ToString() => Name;
    }
    private static readonly string[] FormatLabels = ["合并 MP4", "音视频分轨", "仅音频 (.m4a)", "仅封面图片"];
    private static readonly string[] FormatCodes = ["mp4", "split", "audio", "cover"];
    private readonly ListBox parts = new() { Width = 380, MaxHeight = 108, SelectionMode = SelectionMode.Multiple | SelectionMode.Toggle };
    private readonly StackPanel qualities = new() { Spacing = 4 };
    private readonly ComboBox audio = new() { MinWidth = 120 };
    private readonly ComboBox format = new() { ItemsSource = FormatLabels };
    private readonly CheckBox dm = new() { Content = "保存弹幕" };
    private readonly CheckBox subs = new() { Content = "保存字幕" };
    private readonly CheckBox cover = new() { Content = "保存封面", IsChecked = true };
    private ComboBox? selectedCodec;
    private int selectedQuality;
    private int[] audioIds = [];
    private string[] audioLabels = [];
    private bool optionsLoaded;
    private bool optionsIsPreview;
    private bool hasVideoTracks;
    private readonly Button download = new() { Content = "下载所选分P / 剧集", IsEnabled = false };
    private readonly Button load = new() { Content = "读取分P" };
    private readonly Button cancelAllBtn = new() { Content = "中断全部进行中任务", IsVisible = false, Margin = new Thickness(0, 0, 8, 8) };
    private long videoRequest, qualityRequest;
    private string? loadedInput;
    private bool alive = true;
    public DownloadsWindow(ApiClient api,DownloadManager manager,string? bvid = null)
    {
        this.api = api; this.manager = manager; Title = "下载与离线播放"; Width = 920; Height = 720; MinWidth = 700; MinHeight = 620; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(20) }; var top = new StackPanel { Spacing = 10 }; DockPanel.SetDock(top,Dock.Top); root.Children.Add(top);
        top.Children.Add(new TextBlock { Text = "下载管理", FontSize = 24 });
        var settings = SettingsStore.Instance;
        dm.IsChecked = settings.DownloadSaveDanmaku;
        subs.IsChecked = settings.DownloadSaveSubtitles;
        cover.IsChecked = settings.DownloadSaveCover;
        int fmtIdx = Array.IndexOf(FormatCodes, settings.DownloadSaveFormat);
        format.SelectedIndex = fmtIdx >= 0 ? fmtIdx : 0;
        format.SelectionChanged += (_, _) =>
        {
            UpdateFormatModeUi();
            if (CurrentFormatCode() != "cover" && !optionsLoaded && parts.SelectedItem is Part)
                _ = LoadQualities();
        };
        var source = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        source.Children.Add(input); source.Children.Add(load); source.Children.Add(parts);
        source.Children.Add(Action("全选",() => { parts.SelectAll(); return Task.CompletedTask; }));
        top.Children.Add(source);
        top.Children.Add(new ScrollViewer { Content = qualities, MaxHeight = 120 });
        var choose = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        foreach (var control in new Control[] { new TextBlock { Text = "音质" }, audio,format,dm,subs,cover,download }) choose.Children.Add(control);
        top.Children.Add(choose);
        load.Click += async (_,_) => await Load();
        input.TextChanged += (_,_) => {
            if (!StringComparer.Ordinal.Equals(input.Text?.Trim(), loadedInput)) ResetSource();
        };
        parts.SelectionChanged += async (_,_) => await LoadQualities();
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
        parts.ItemsSource = null;
        ResetQualities();
        status.Text = "";
    }

    private void ResetQualities()
    {
        ++qualityRequest;
        qualities.Children.Clear();
        selectedCodec = null;
        audio.ItemsSource = null;
        audioIds = [];
        audioLabels = [];
        optionsLoaded = false;
        optionsIsPreview = false;
        hasVideoTracks = false;
        UpdateFormatModeUi();
    }

    private string CurrentFormatCode() =>
        format.SelectedIndex >= 0 && format.SelectedIndex < FormatCodes.Length ? FormatCodes[format.SelectedIndex] : "mp4";

    private void UpdateFormatModeUi()
    {
        string fmt = CurrentFormatCode();
        bool isAudioOnly = fmt == "audio";
        bool isCoverOnly = fmt == "cover";
        bool videoDisabled = isAudioOnly || isCoverOnly;

        qualities.IsEnabled = !videoDisabled;
        dm.IsEnabled = !videoDisabled;
        subs.IsEnabled = !videoDisabled;
        cover.IsEnabled = !isCoverOnly;
        audio.IsEnabled = !isCoverOnly && audioIds.Length > 0;

        bool hasSelection = (parts.SelectedItems?.Count ?? 0) > 0;
        if (isCoverOnly)
        {
            download.IsEnabled = hasSelection;
            if (hasSelection)
                status.Text = "只保存视频封面原图，不下载音视频；同一稿件多选分 P 也只保存一张。";
        }
        else if (isAudioOnly)
        {
            download.IsEnabled = hasSelection && optionsLoaded && !optionsIsPreview && audioIds.Length > 0;
            if (optionsLoaded)
            {
                status.Text = optionsIsPreview
                    ? "仅有试看片段，无法下载完整音频；可切换为「仅封面图片」保存封面。"
                    : audioIds.Length == 0
                        ? "当前没有独立 DASH 音轨，无法仅下载音频；可改用合并 MP4 或仅封面图片。"
                        : "只下载所选音质并封装为 .m4a，自动写入标题、UP 主、封面等音频标签；不保存弹幕和字幕。";
            }
        }
        else
        {
            download.IsEnabled = hasSelection && optionsLoaded && !optionsIsPreview && hasVideoTracks && selectedCodec?.SelectedItem is string;
            if (optionsLoaded)
            {
                status.Text = optionsIsPreview
                    ? "仅有试看片段，无法下载完整版；可切换为「仅封面图片」保存封面。"
                    : !hasVideoTracks
                        ? "没有可下载的画质。"
                        : $"已选 {parts.SelectedItems?.Count} 项 · 按首项显示档位，逐项校验，不自动降级。";
            }
        }
    }

    private async Task Load()
    {
        ResetSource();
        string bv = input.Text?.Trim() ?? "";
        if (bv.Length == 0) { status.Text = "请输入 BV 号或番剧 ss 号。"; return; }
        loadedInput = bv;
        long request = videoRequest;
        status.Text = "正在读取视频…";
        try {
            if (bv.StartsWith("ss",StringComparison.OrdinalIgnoreCase) && long.TryParse(bv[2..],out var seasonId))
            {
                var season = await api.GetBangumiDetailAsync(seasonId);
                if (!alive || request != videoRequest) return;
                var episodes = season.data?.Episodes.Where(e => e.Cid > 0 && e.Bvid.Length > 0)
                    .Select((e, idx) => new Part(e.Bvid, e.Cid, $"{e.Title} · {e.LongTitle}", e.Cover,
                        Owner: "", Pubdate: 0, EpisodeIndex: idx + 1, AlbumTitle: season.data?.Title ?? e.Title)).ToList();
                if (episodes == null || episodes.Count == 0) { status.Text = "没有可选剧集。"; return; }
                parts.ItemsSource = episodes;
                parts.SelectedIndex = 0;
                return;
            }
            var r = await api.GetVideoAsync(bv);
            if (!alive || request != videoRequest) return;
            if (!r.ok || r.data is null) { status.Text = "读取视频失败，请检查 BV 号或稍后重试。"; return; }
            var detail = r.data;
            var list = detail.Pages.Select(p => new Part(
                detail.Bvid,
                p.Cid,
                detail.Pages.Count > 1 && !string.IsNullOrWhiteSpace(p.Part)
                    ? $"P{p.Page} · {detail.Title} · {p.Part}"
                    : detail.Title,
                detail.Pic,
                Owner: detail.Owner,
                Pubdate: detail.Pubdate,
                EpisodeIndex: p.Page,
                AlbumTitle: detail.Title)).ToList();
            if (list.Count == 0)
                list.Add(new(detail.Bvid, detail.Cid, detail.Title, detail.Pic,
                    Owner: detail.Owner, Pubdate: detail.Pubdate, EpisodeIndex: 1, AlbumTitle: detail.Title));
            var collection = detail.Season;
            if (collection != null && collection.EpCount > collection.Episodes.Count)
            {
                collection = (await api.GetSeasonAsync(bv)).data ?? collection;
                if (!alive || request != videoRequest) return;
            }
            if (collection != null)
                list.AddRange(collection.Episodes.Where(e => e.Cid > 0 && e.Bvid.Length > 0)
                    .Select((e, idx) => new Part(e.Bvid, e.Cid, e.Title,
                        string.IsNullOrWhiteSpace(e.Cover) ? detail.Pic : e.Cover,
                        Owner: detail.Owner, Pubdate: 0, EpisodeIndex: idx + 1, AlbumTitle: collection.Title)));
            parts.ItemsSource = list.DistinctBy(x => (x.Bvid,x.Cid)).ToList();
            parts.SelectedIndex = 0;
        } catch (Exception ex) {
            if (alive && request == videoRequest) status.Text = "读取视频失败，请稍后重试。";
            Debug.WriteLine(ex.GetType().Name);
        }
    }

    private async Task LoadQualities()
    {
        ResetQualities();
        if (parts.SelectedItem is not Part page) return;
        if (CurrentFormatCode() == "cover")
        {
            UpdateFormatModeUi();
            return;
        }
        long request = qualityRequest;
        status.Text = "正在读取当前分P可下载的画质…";
        try {
            var options = await api.GetDownloadOptionsAsync(page.Bvid,page.Cid);
            if (!alive || request != qualityRequest) return;
            int preferred = QualityPreference.RequestQn(SettingsStore.Instance.PreferredQualityQn);
            var groups = options.Videos.GroupBy(x => x.Id).ToArray();
            var initial = groups.FirstOrDefault(g => g.Key <= preferred) ?? groups.LastOrDefault();
            foreach (var group in groups)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                var button = new RadioButton { Content = ApiClient.QnToLabel(group.Key), GroupName = "downloadQuality", MinWidth = 165 };
                var codec = new ComboBox { ItemsSource = group.Select(v => v.Label).ToArray(), SelectedIndex = 0, MinWidth = 120 };
                button.IsCheckedChanged += (_,_) => {
                    if (button.IsChecked == true) { selectedQuality = group.Key; selectedCodec = codec; UpdateFormatModeUi(); }
                };
                codec.SelectionChanged += (_,_) => button.IsChecked = true;
                row.Children.Add(button); row.Children.Add(codec); qualities.Children.Add(row);
                if (group == initial) button.IsChecked = true;
            }
            audioIds = options.Audios.Select(a => a.Id).ToArray();
            audioLabels = options.Audios.Select(a => a.Label).ToArray();
            string preview = options.IsPreview ? "（试看片段）" : "";
            audio.ItemsSource = audioIds.Length == 0 ? new[] { "随视频"+preview } : options.Audios.Select(a => a.Label+preview).ToArray();
            audio.SelectedIndex = 0;
            optionsLoaded = true;
            optionsIsPreview = options.IsPreview;
            hasVideoTracks = initial != null;
            UpdateFormatModeUi();
        } catch (Exception ex) {
            if (alive && request == qualityRequest)
            {
                UpdateFormatModeUi();
                if (CurrentFormatCode() != "cover")
                    status.Text = ex is InvalidOperationException ? ex.Message : "读取画质失败，请重试（或切换为「仅封面图片」）。";
            }
        }
    }

    private void PersistChoices(string fmt)
    {
        var s = SettingsStore.Instance;
        bool saveDm = dm.IsChecked == true;
        bool saveSubs = subs.IsChecked == true;
        bool saveCov = cover.IsChecked == true;
        if (s.DownloadSaveFormat != fmt || s.DownloadSaveDanmaku != saveDm ||
            s.DownloadSaveSubtitles != saveSubs || s.DownloadSaveCover != saveCov)
        {
            s.DownloadSaveFormat = fmt;
            s.DownloadSaveDanmaku = saveDm;
            s.DownloadSaveSubtitles = saveSubs;
            s.DownloadSaveCover = saveCov;
            s.Save();
        }
    }

    private void Enqueue()
    {
        if (parts.SelectedItems == null || parts.SelectedItems.Count == 0) return;
        string fmt = CurrentFormatCode();
        bool isAudioOnly = fmt == "audio";
        bool isCoverOnly = fmt == "cover";
        string? codec = null;
        if (!isAudioOnly && !isCoverOnly)
        {
            if (selectedCodec?.SelectedItem is not string c) return;
            codec = c;
        }
        PersistChoices(fmt);
        int count = 0;
        try {
            var targets = parts.SelectedItems.OfType<Part>().ToList();
            if (isCoverOnly)
            {
                // 同一稿件(相同 BV 号)多选分 P 也只保存一张封面
                targets = targets.DistinctBy(p => p.Bvid, StringComparer.OrdinalIgnoreCase).ToList();
            }
            int chosenAudioId = audioIds.ElementAtOrDefault(audio.SelectedIndex);
            string? chosenAudioLabel = audioLabels.ElementAtOrDefault(audio.SelectedIndex);
            foreach (var page in targets)
            {
                string itemTitle = isCoverOnly && !string.IsNullOrWhiteSpace(page.AlbumTitle) ? page.AlbumTitle : page.Name;
                manager.Add(page.Bvid, page.Cid, itemTitle, isAudioOnly || isCoverOnly ? 0 : selectedQuality,
                    exactQuality: !isAudioOnly && !isCoverOnly,
                    coverUrl: page.Cover,
                    codec: codec,
                    audioId: chosenAudioId,
                    format: fmt,
                    saveDanmaku: dm.IsChecked == true,
                    saveSubtitles: subs.IsChecked == true,
                    saveCover: cover.IsChecked == true,
                    ownerName: page.Owner,
                    pubdate: page.Pubdate,
                    episodeIndex: page.EpisodeIndex,
                    albumTitle: page.AlbumTitle,
                    audioLabel: chosenAudioLabel);
                count++;
            }
            status.Text = isCoverOnly ? $"已加入 {count} 张封面保存任务"
                        : isAudioOnly ? $"已加入 {count} 项音频 (.m4a) 下载"
                        : $"已加入 {count} 项下载";
        } catch (Exception ex) { status.Text = $"已加入 {count} 项：{ex.Message}"; }
    }
    private void Changed() => Dispatcher.UIThread.Post(() => { if (alive) Render(); });
    private void Render()
    {
        cancelAllBtn.IsVisible = manager.ActiveCount > 0;
        rows.Children.Clear();
        foreach (var group in manager.Snapshot().GroupBy(x => x.State == "已完成").OrderBy(g => g.Key)) {
        rows.Children.Add(new TextBlock { Text = group.Key ? "已完成 · 离线缓存" : "未完成", FontSize = 18 });
        foreach (var item in group) {
            var body = new StackPanel { Spacing = 8 }; body.Children.Add(new TextBlock { Text = item.Title, FontSize = 15.5, FontWeight = Avalonia.Media.FontWeight.Medium, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            int qn = item.ActualQuality > 0 ? item.ActualQuality : item.ExactQuality ? item.Quality : 0;
            string badge = item.Format switch
            {
                "audio" => string.IsNullOrWhiteSpace(item.AudioLabel) ? "仅音频 (.m4a) · " : $"仅音频 {item.AudioLabel} (.m4a) · ",
                "cover" => "仅封面图片 · ",
                _ => qn > 0 ? ApiClient.QnToLabel(qn) + " · " : ""
            };
            string count = item.Total > 0
                ? (item.Format == "cover" && item.Total < 1048576
                    ? $"{item.Received * 100 / item.Total}% · {item.Total / 1024.0:0.0} KB"
                    : $"{item.Received * 100 / item.Total}% · {item.Received / 1048576.0:0.0}/{item.Total / 1048576.0:0.0} MB")
                : $"{item.Received / 1048576.0:0.0} MB";
            body.Children.Add(new TextBlock { Text = $"{badge}{item.State} · {count}", FontSize = 12.5 });
            if (!string.IsNullOrWhiteSpace(item.Error)) body.Children.Add(new TextBlock { Text = item.Error, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            bool isRunning = manager.IsRunning(item.Id);
            if (item.State.StartsWith("下载") || item.State == "合流导出") body.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = item.Total > 0 ? item.Received * 100.0 / item.Total : 0, IsIndeterminate = item.Total == 0 || item.State == "合流导出", Height = 5 });
            var actions = new WrapPanel(); if (item.State == "已完成") {
                if (item.Format != "cover")
                    actions.Children.Add(Action(item.Format == "audio" ? "内置收听" : "内置播放", () => Play(item)));
                else if (!string.IsNullOrWhiteSpace(item.ExportPath) && File.Exists(item.ExportPath))
                    actions.Children.Add(Action("打开封面", () => { Reveal(item.ExportPath); return Task.CompletedTask; }));
                if (!string.IsNullOrWhiteSpace(item.ExportPath) && File.Exists(item.ExportPath))
                    actions.Children.Add(Action("定位导出文件",() => { Process.Start(new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, ArgumentList = { "-R", item.ExportPath } })?.Dispose(); return Task.CompletedTask; }));
            }
            else if (isRunning) {
                var abortBtn = Action("中断下载",() => { manager.Cancel(item.Id); status.Text = $"已请求中断：{item.Title}"; return Task.CompletedTask; });
                abortBtn.Classes.Add("accent-btn");
                actions.Children.Add(abortBtn);
            }
            else {
                actions.Children.Add(Action("放弃",() => { manager.Abandon(item.Id); return Task.CompletedTask; }));
                actions.Children.Add(Action("重试 / 继续",() => { manager.Retry(item.Id); return Task.CompletedTask; })); }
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
        }
        if (rows.Children.Count == 0) rows.Children.Add(new TextBlock { Text = "还没有下载任务。可从视频详情点击下载，或在上方输入 BV 号。" });
    }
    private async Task Play(DownloadEntry entry)
    {
        var descriptor = await Task.Run(() => manager.Offline(entry));
        Directory.CreateDirectory(manager.Folder(entry));
        string path = Path.Combine(manager.Folder(entry),"offline.json");
        await File.WriteAllTextAsync(path,JsonSerializer.Serialize(descriptor));
        string helper = Path.Combine(AppContext.BaseDirectory,"BiliDeskPlayer"); if (!File.Exists(helper)) helper = Path.GetFullPath("native/build/BiliDeskPlayer");
        var info = new ProcessStartInfo(helper) { UseShellExecute = false }; info.ArgumentList.Add(path);
        var proc = Process.Start(info);
        if (proc is not null)
        {
            PlayerProcessManager.Track(proc);
            int pid = proc.Id;
            _ = Task.Run(async () => { try { await proc.WaitForExitAsync(); } catch { } finally { PlayerProcessManager.Untrack(pid); proc.Dispose(); } });
        }
    }
    private static void Reveal(string path) { var info = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false }; info.ArgumentList.Add(path); Process.Start(info)?.Dispose(); }
}
