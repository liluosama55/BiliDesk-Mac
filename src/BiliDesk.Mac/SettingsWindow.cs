using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;
public sealed class SettingsWindow : Window
{
    private readonly TextBlock result = Text("");
    private static TextBlock Text(string value,double size=14) => new() { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap };
    public SettingsWindow(ApiClient api)
    {
        Title = "设置与关于"; Width = 680; Height = 740; MinWidth = 520; MinHeight = 460; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var s = SettingsStore.Instance;
        var body = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        body.Children.Add(Text($"BiliDesk for Mac · {typeof(SettingsWindow).Assembly.GetName().Version?.ToString(3)} 预览版",24));
        body.Children.Add(Text("外观",18));
        var theme = new ComboBox { ItemsSource = new[] { "跟随系统", "亮色", "暗色" }, SelectedIndex = (int)s.ThemeMode, HorizontalAlignment = HorizontalAlignment.Stretch }; body.Children.Add(theme);
        body.Children.Add(Text("强调色（留空使用 B 站粉，例如 #FB7299）")); var accent = new TextBox { Text = s.AccentColor, Watermark = "#FB7299" }; body.Children.Add(accent);
        body.Children.Add(Text("界面缩放（80–150%，与系统 Retina 缩放独立）")); var uiScale = new Slider { Minimum = 80,Maximum = 150,Value = Math.Clamp(s.UiScalePercent,80,150),TickFrequency = 5,IsSnapToTickEnabled = true }; var uiLabel = Text(s.UiScalePercent + "%"); uiScale.PropertyChanged += (_,e) => { if (e.Property == Slider.ValueProperty) uiLabel.Text = (int)uiScale.Value + "%"; }; body.Children.Add(uiScale); body.Children.Add(uiLabel);
        var reduceMotion = new CheckBox { Content = "减少动画（关闭应用页面渐入，保留 macOS 系统窗口效果）",IsChecked = s.MacReduceMotion }; body.Children.Add(reduceMotion);
        body.Children.Add(Text("侧边栏分区显示（取消勾选即隐藏，「设置与外观」始终保留）", 18));
        var hiddenSet = new HashSet<string>(s.HiddenSidebarSections ?? new(), StringComparer.Ordinal);
        var sidebarBoxes = new List<(string key, CheckBox box)>();
        var sidebarWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var item in MainWindow.SidebarItems)
        {
            var cb = new CheckBox { Content = item.Label, IsChecked = !hiddenSet.Contains(item.Key), Margin = new Thickness(0, 0, 16, 8), MinWidth = 115 };
            sidebarBoxes.Add((item.Key, cb));
            sidebarWrap.Children.Add(cb);
        }
        var sidebarQuick = new WrapPanel { Orientation = Orientation.Horizontal };
        sidebarQuick.Children.Add(Action("全部显示", () => { foreach (var (_, cb) in sidebarBoxes) cb.IsChecked = true; return Task.CompletedTask; }));
        sidebarQuick.Children.Add(Action("只保留常用", () => {
            var common = new HashSet<string>(StringComparer.Ordinal) { "热门", "推荐", "动态", "历史", "收藏", "稍后再看" };
            foreach (var (key, cb) in sidebarBoxes) cb.IsChecked = common.Contains(key);
            return Task.CompletedTask;
        }));
        body.Children.Add(sidebarQuick);
        body.Children.Add(sidebarWrap);
        body.Children.Add(Text("播放",18));
        body.Children.Add(Text("默认画质：高档画质仍受账号权限及实际源限制；DASH 当前需要预载。",12));
        var quality = new ComboBox { ItemsSource = QualityPreference.All.Select(c => c.Label).ToArray(), SelectedIndex = Array.FindIndex(QualityPreference.All,c => c.Qn == QualityPreference.Normalize(s.PreferredQualityQn)), HorizontalAlignment = HorizontalAlignment.Stretch }; body.Children.Add(quality);
        var noLogin = new CheckBox { Content = "使用上游免登录 1080P 选流参数（服务端可能降级）", IsChecked = s.NoLogin1080P }; body.Children.Add(noLogin);
        body.Children.Add(Text("默认音量（新打开的视频使用）")); var volume = new Slider { Minimum = 0, Maximum = 100, Value = s.PlayerVolume, TickFrequency = 1, IsSnapToTickEnabled = true }; body.Children.Add(volume);
        body.Children.Add(Text("播放器悬浮组件自动隐藏时间（0.5–6.0 秒，播放器顶部菜单也可即时调整）"));
        var chromeHide = new Slider { Minimum = 0.5, Maximum = 6.0, Value = Math.Clamp(s.PlayerChromeHideSeconds, 0.5, 6.0), TickFrequency = 0.5, IsSnapToTickEnabled = true };
        var chromeHideLabel = Text(Math.Clamp(s.PlayerChromeHideSeconds, 0.5, 6.0).ToString("0.0") + " 秒");
        chromeHide.PropertyChanged += (_, e) => { if (e.Property == Slider.ValueProperty) chromeHideLabel.Text = chromeHide.Value.ToString("0.0") + " 秒"; };
        body.Children.Add(chromeHide); body.Children.Add(chromeHideLabel);
        var history = new CheckBox { Content = "登录后同步观看进度到云历史（本地断点始终保存）", IsChecked = s.MacReportCloudHistory }; body.Children.Add(history);
        body.Children.Add(Text("弹幕",18));
        var danmaku = new CheckBox { Content = "默认显示弹幕（播放器内也可临时开关）", IsChecked = s.DanmakuEnabled }; body.Children.Add(danmaku);
        body.Children.Add(Text("目前渲染普通滚动、逆向、顶部和底部弹幕；高级代码/BAS 暂不渲染。",12));
        Slider Range(string label,int min,int max,int value) { body.Children.Add(Text(label)); var slider = new Slider { Minimum = min, Maximum = max, Value = value, TickFrequency = 1, IsSnapToTickEnabled = true }; body.Children.Add(slider); return slider; }
        var area = Range("显示区域（25–100%）",25,100,s.DanmakuAreaPercent);
        var opacity = Range("不透明度（20–100%）",20,100,s.DanmakuOpacityPercent);
        var scale = Range("字号倍率（50–300%）",50,300,s.DanmakuFontScalePercent);
        var speed = new ComboBox { ItemsSource = new[] { "最慢", "较慢", "标准", "较快", "最快" }, SelectedIndex = Math.Clamp(s.DanmakuSpeedLevel,0,4), HorizontalAlignment = HorizontalAlignment.Stretch }; body.Children.Add(Text("滚动速度")); body.Children.Add(speed);
        var colorful = new CheckBox { Content = "使用原始弹幕颜色", IsChecked = s.DanmakuColorful }; body.Children.Add(colorful);
        var smart = new CheckBox { Content = "智能过滤超长、纯符号与重复刷屏弹幕", IsChecked = s.DanmakuSmartFilter }; body.Children.Add(smart);
        var scroll = new CheckBox { Content = "显示滚动 / 逆向弹幕", IsChecked = s.DanmakuFilterScroll }; body.Children.Add(scroll);
        var fixedDm = new CheckBox { Content = "显示顶部 / 底部弹幕", IsChecked = s.DanmakuFilterFixed }; body.Children.Add(fixedDm);
        var coloredDm = new CheckBox { Content = "保留彩色弹幕（关闭则过滤，不是改成白色）", IsChecked = s.DanmakuFilterColorful }; body.Children.Add(coloredDm);
        body.Children.Add(Text("屏蔽词：每行一条，也支持逗号分隔；re: 前缀使用正则")); var keywords = new TextBox { Text = s.DanmakuBlockKeywords, AcceptsReturn = true, MinHeight = 90, TextWrapping = TextWrapping.Wrap }; body.Children.Add(keywords);
        var sponsor = new CheckBox { Content = "启用 SponsorBlock 社区标注跳过（默认关）", IsChecked = s.SponsorBlockEnabled }; body.Children.Add(sponsor);
        body.Children.Add(Text("开启后，视频 BV 号会发给第三方 www.bsbsb.top；失败时按普通播放继续。类别用逗号分隔。",12));
        var categories = new TextBox { Text = s.SponsorBlockCategories, Watermark = "sponsor,intro,outro" }; body.Children.Add(categories);
        body.Children.Add(Text("CDN 线路策略")); var cdn = new ComboBox { ItemsSource = new[] { "自动测速", "手动指定", "跟随服务端" }, SelectedIndex = (int)s.CdnMode, HorizontalAlignment = HorizontalAlignment.Stretch }; body.Children.Add(cdn);
        var manual = new ComboBox { ItemsSource = CdnOption.All.Select(c => c.Name).ToArray(), SelectedIndex = Math.Max(0,Array.FindIndex(CdnOption.All,c => c.Id == s.CdnManualId)), HorizontalAlignment = HorizontalAlignment.Stretch }; body.Children.Add(manual);
        var block = new CheckBox { Content = "避免 PCDN 线路", IsChecked = s.BlockPcdn }; body.Children.Add(block);
        body.Children.Add(Text("下载目录",18)); string directory = AppPaths.DownloadDir;
        var path = new TextBox { Text = directory, IsReadOnly = true }; body.Children.Add(path);
        var folders = new WrapPanel(); folders.Children.Add(Action("选择目录",async () => {
            var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择下载目录", AllowMultiple = false });
            if (selected.FirstOrDefault() is { } folder && folder.Path.IsFile) { directory = folder.Path.LocalPath; path.Text = directory; }
        })); folders.Children.Add(Action("恢复默认",() => { directory = AppPaths.DefaultDownloadDir; path.Text = directory; return Task.CompletedTask; }));
        folders.Children.Add(Action("打开目录",() => { Directory.CreateDirectory(directory); Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true }); return Task.CompletedTask; })); body.Children.Add(folders);
        body.Children.Add(Text("缓存与诊断",18)); var shortCache = new CheckBox { Content = "自动合流并复用 3 分钟以内视频（总预算 1 GiB，单个最多 512 MiB，7 天清理）",IsChecked = s.MacShortVideoCache }; body.Children.Add(shortCache); var cache = Text(""); body.Children.Add(cache);
        void RefreshSize() { cache.Text = $"图片缓存：{Size(AppPaths.CacheDir)}\n自动视频缓存：{Size(AppPaths.VideoCacheDir)}\n只统计应用缓存，用户下载目录不计入，也不会被清理。"; }
        var cleanup = new WrapPanel(); cleanup.Children.Add(Action("清理图片缓存",async () => { if (await Confirm("只删除应用图片缓存，账号及下载文件保持原样。")) { ClearCache(AppPaths.CacheDir); RefreshSize(); } }));
        cleanup.Children.Add(Action("清理自动视频缓存",async () => { if (await Confirm("只删除应用自动视频缓存，不删除你主动保存的下载文件。请先关闭使用缓存的播放器。")) { ClearCache(AppPaths.VideoCacheDir); RefreshSize(); } }));
        cleanup.Children.Add(Action("打开日志目录",() => { Process.Start(new ProcessStartInfo(AppPaths.DataDir) { UseShellExecute = true }); return Task.CompletedTask; })); body.Children.Add(cleanup); RefreshSize();
        body.Children.Add(Text("更新",18));
        body.Children.Add(Text("当前 Mac 版本 " + MacUpdateService.CurrentVersion + "。仅检查发布记录，不自动运行安装器。",12));
        var autoUpdate = new CheckBox { Content = "启动后匿名检查 Mac 更新",IsChecked = s.AutoCheckUpdate }; body.Children.Add(autoUpdate);
        var updateChannel = new ComboBox { ItemsSource = new[] { "稳定版","包含预览版" },SelectedIndex = s.MacUpdateChannel == "preview" ? 1 : 0,HorizontalAlignment = HorizontalAlignment.Stretch }; body.Children.Add(updateChannel);
        var updateRepository = new TextBox { Text = s.MacUpdateRepository,Watermark = "owner/repo" }; body.Children.Add(Text("Mac 更新发布仓库（没有 Mac 安装包的发布会被忽略）",12)); body.Children.Add(updateRepository);
        body.Children.Add(Action("立即检查更新",async () => { using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) }; var found = await new MacUpdateService(http).CheckAsync(updateRepository.Text?.Trim() ?? "",updateChannel.SelectedIndex == 1 ? "preview" : "stable"); result.Text = found.Message; if (found.Available && found.ReleaseUrl is not null && await Confirm("发现 " + found.Version + "，是否打开 GitHub 发布页？","Mac 更新","打开发布页")) Process.Start(new ProcessStartInfo(found.ReleaseUrl) { UseShellExecute = true }); }));
        body.Children.Add(Text("系统",18));
        var tray = new CheckBox { Content = "关闭主窗口时收进 macOS 菜单栏（菜单内可退出）", IsChecked = s.CloseToTray }; body.Children.Add(tray);
        body.Children.Add(Text("保存后立即应用主题；播放设置在下次取流生效。",12));
        var saveBtn = Action("保存设置",() => {
            if (!string.IsNullOrWhiteSpace(accent.Text) && !Color.TryParse(accent.Text,out _)) throw new InvalidOperationException("强调色格式错误，请使用 #RRGGBB 或留空");
            s.UiScalePercent = (int)Math.Clamp(uiScale.Value,80,150); s.MacReduceMotion = reduceMotion.IsChecked == true;
            s.HiddenSidebarSections = sidebarBoxes.Where(x => x.box.IsChecked != true).Select(x => x.key).ToList();
            s.ThemeMode = (AppTheme)Math.Clamp(theme.SelectedIndex,0,2); s.AccentColor = accent.Text?.Trim() ?? "";
            s.PreferredQualityQn = QualityPreference.All[Math.Clamp(quality.SelectedIndex,0,QualityPreference.All.Length-1)].Qn;
            s.PlayerVolume = (int)Math.Clamp(volume.Value,0,100); s.PlayerChromeHideSeconds = Math.Round(Math.Clamp(chromeHide.Value,0.5,6.0), 1); s.NoLogin1080P = noLogin.IsChecked == true;
            s.DanmakuEnabled = danmaku.IsChecked == true; s.DanmakuAreaPercent = (int)area.Value; s.DanmakuOpacityPercent = (int)opacity.Value; s.DanmakuFontScalePercent = (int)scale.Value; s.DanmakuSpeedLevel = Math.Clamp(speed.SelectedIndex,0,4);
            s.DanmakuColorful = colorful.IsChecked == true; s.DanmakuSmartFilter = smart.IsChecked == true; s.DanmakuFilterScroll = scroll.IsChecked == true; s.DanmakuFilterFixed = fixedDm.IsChecked == true; s.DanmakuFilterColorful = coloredDm.IsChecked == true; s.DanmakuBlockKeywords = keywords.Text ?? "";
            s.CdnMode = (CdnSelectMode)Math.Clamp(cdn.SelectedIndex,0,2); s.CdnManualId = CdnOption.All[Math.Clamp(manual.SelectedIndex,0,CdnOption.All.Length-1)].Id; s.BlockPcdn = block.IsChecked == true;
            if (!System.Text.RegularExpressions.Regex.IsMatch(updateRepository.Text?.Trim() ?? "",@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")) throw new InvalidOperationException("更新仓库格式应为 owner/repo");
            s.AutoCheckUpdate = autoUpdate.IsChecked == true; s.MacUpdateChannel = updateChannel.SelectedIndex == 1 ? "preview" : "stable"; s.MacUpdateRepository = updateRepository.Text!.Trim();
            s.MacShortVideoCache = shortCache.IsChecked == true; s.MacReportCloudHistory = history.IsChecked == true;
            s.SponsorBlockEnabled = sponsor.IsChecked == true; s.SponsorBlockCategories = categories.Text?.Trim() ?? "sponsor";
            s.CloseToTray = tray.IsChecked == true; s.DownloadDir = directory; AppPaths.SetDownloadDir(directory); s.Save(); MacTheme.Apply(); result.Text = "设置已保存并应用"; return Task.CompletedTask;
        }); saveBtn.Classes.Add("accent-btn"); body.Children.Add(saveBtn); body.Children.Add(result);
        body.Children.Add(Action("查看上游与许可证",() => { Process.Start(new ProcessStartInfo("https://github.com/ABING1111/BiliDesk") { UseShellExecute = true }); return Task.CompletedTask; }));
        Content = MacTheme.WrapDialog(this, new ScrollViewer { Content = body }, "设置与关于");
    }
    private Button Action(string label,Func<Task> action)
    {
        var b = new Button { Content = label, Margin = new Thickness(0,0,8,6) }; b.Click += async (_,_) => { b.IsEnabled = false; try { await action(); } catch (Exception ex) { result.Text = ex.Message; } finally { b.IsEnabled = true; } }; return b;
    }
    private static readonly EnumerationOptions Options = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
    private static string Size(string dir) { try { return (Directory.EnumerateFiles(dir,"*",Options).Sum(p => new FileInfo(p).Length)/1048576.0).ToString("0.0") + " MiB"; } catch { return "统计失败"; } }
    private static void ClearCache(string dir) { if (!Directory.Exists(dir)) return; foreach (var p in Directory.EnumerateFiles(dir,"*",Options)) File.Delete(p); }
    private async Task<bool> Confirm(string message,string title = "确认清理",string positive = "确认清理")
    {
        var w = new Window { Title = title, Width = 440, Height = 210, WindowStartupLocation = WindowStartupLocation.CenterOwner }; var panel = new StackPanel { Margin = new Thickness(20), Spacing = 18 }; panel.Children.Add(Text(message));
        var yes = new Button { Content = positive }; yes.Click += (_,_) => w.Close(true); var no = new Button { Content = "取消" }; no.Click += (_,_) => w.Close(false); panel.Children.Add(yes); panel.Children.Add(no); w.Content = MacTheme.Wrap(new ScrollViewer { Content = panel }); return await w.ShowDialog<bool>(this);
    }
}
