using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

internal sealed class OnboardingWindow : Window
{
    private readonly SettingsStore settings = SettingsStore.Instance;
    private readonly Grid progressGrid = new() { ColumnSpacing = 6, Margin = new Thickness(0, 0, 0, 6) };
    private readonly StackPanel page = new() { Spacing = 16 };
    private readonly Button skip = new() { Content = "跳过" };
    private readonly Button back = new() { Content = "上一步" };
    private readonly Button next = new();
    private readonly string[] titles =
    [
        "界面外观",
        "主题强调色",
        "字体与缩放",
        "广告片段自动跳过",
        "默认画质",
        "弹幕预览",
        "连播、预览与菜单栏",
        "准备就绪"
    ];
    private int index;

    public OnboardingWindow()
    {
        Title = "BiliDesk 设置向导";
        Width = 580;
        Height = 470;
        MinWidth = 440;
        MinHeight = 380;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        for (int i = 0; i < titles.Length; i++)
            progressGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        var layout = new Grid { Margin = new Thickness(26, 20, 26, 22), RowDefinitions = new("Auto,*,Auto"), RowSpacing = 14 };
        layout.Children.Add(progressGrid);

        var bodyScroll = new ScrollViewer { Content = page };
        Grid.SetRow(bodyScroll, 1);
        layout.Children.Add(bodyScroll);

        var footer = new DockPanel { LastChildFill = false };
        skip.Classes.Add("glass-chip");
        skip.Click += (_, _) => Close();
        DockPanel.SetDock(skip, Dock.Left);
        footer.Children.Add(skip);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { back, next }
        };
        DockPanel.SetDock(actions, Dock.Right);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);

        next.Classes.Add("accent-btn");
        next.Click += (_, _) =>
        {
            if (index >= titles.Length - 1) Close();
            else { index++; RenderPage(); }
        };
        back.Click += (_, _) => { if (index > 0) { index--; RenderPage(); } };
        Closed += (_, _) => { settings.OnboardingSeen = true; settings.Save(); };
        Content = MacTheme.WrapDialog(this, layout, Title);
        RenderPage();
    }

    private void UpdateProgressBars()
    {
        progressGrid.Children.Clear();
        for (int i = 0; i < titles.Length; i++)
        {
            var bar = new Border
            {
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Opacity = i <= index ? 1.0 : 0.25
            };
            bar[!Border.BackgroundProperty] = new DynamicResourceExtension(i <= index ? "AccentBrush" : "MutedBrush");
            Grid.SetColumn(bar, i);
            progressGrid.Children.Add(bar);
        }
    }

    private void Choice(string label, string[] options, int selected, Action<int> apply)
    {
        page.Children.Add(new TextBlock { Text = label, FontWeight = FontWeight.Medium });
        var box = new ComboBox { ItemsSource = options, SelectedIndex = Math.Max(0, selected), MinWidth = 240 };
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex < 0) return;
            apply(box.SelectedIndex);
            Save();
        };
        page.Children.Add(box);
    }

    private void Toggle(string label, bool initial, Action<bool> apply)
    {
        var check = new CheckBox { Content = label, IsChecked = initial };
        check.IsCheckedChanged += (_, _) => { apply(check.IsChecked == true); Save(); };
        page.Children.Add(check);
    }

    private void Save()
    {
        settings.Save();
        if (index <= 2) MacTheme.Apply();
        if (index == 5) settings.NotifyDanmakuChanged();
    }

    private void RenderPage()
    {
        page.Children.Clear();
        UpdateProgressBars();

        bool isFirst = index == 0;
        bool isDone = index == titles.Length - 1;
        skip.IsVisible = isFirst;
        back.IsVisible = !isFirst;
        back.IsEnabled = index > 0;
        next.Content = isDone ? "开始使用" : "下一步";

        if (isDone)
        {
            RenderDonePage();
            return;
        }

        page.Children.Add(new TextBlock
        {
            Text = $"{index + 1} / {titles.Length}    {titles[index]}",
            FontSize = 21,
            FontWeight = FontWeight.SemiBold
        });
        var s = settings;
        switch (index)
        {
            case 0:
                Choice("应用界面主题", ["跟随系统", "亮色", "暗色"], (int)s.ThemeMode, i => s.ThemeMode = (AppTheme)i);
                Choice("播放器主题", ["跟随应用主题", "始终深色", "始终浅色"], (int)s.PlayerChromeTheme,
                    i => { s.PlayerChromeTheme = (PlayerChromeThemeMode)i; s.NotifyPlayerChromeChanged(); });
                break;
            case 1:
                var colorVals = new List<string> { "", "system", "#00A1D6", "#22C55E", "#F59E0B", "#8B5CF6", "#FF5C5C" };
                var colorNames = new List<string> { "B 站粉（默认）", "跟随系统", "天蓝", "翡翠", "琥珀", "暮紫", "珊瑚" };
                var curAccent = (s.AccentColor ?? "").Trim();
                int colorIdx = colorVals.FindIndex(c => string.Equals(c, curAccent, StringComparison.OrdinalIgnoreCase));
                if (colorIdx < 0 && !string.IsNullOrEmpty(curAccent))
                {
                    colorVals.Add(curAccent);
                    colorNames.Add($"当前自定义 ({curAccent})");
                    colorIdx = colorVals.Count - 1;
                }
                Choice("主题强调色（可在设置中使用 HSV 调色盘任选颜色）",
                    colorNames.ToArray(),
                    colorIdx >= 0 ? colorIdx : 0,
                    i => s.AccentColor = colorVals[i]);
                break;
            case 2:
                var fonts = FontManager.Current.SystemFonts.Select(f => f.Name).Order().Prepend("").ToList();
                Choice("界面字体", fonts.Select(f => f == "" ? "系统默认" : f).ToArray(),
                    fonts.IndexOf(s.UiFontFamily ?? ""), i => s.UiFontFamily = fonts[i]);
                var sizes = Enumerable.Range(0, 15).Select(i => 80 + 5 * i).Append(s.UiScalePercent).Distinct().Order().ToArray();
                Choice("界面字号缩放", sizes.Select(v => $"{v}%").ToArray(), Array.IndexOf(sizes, s.UiScalePercent),
                    i => s.UiScalePercent = sizes[i]);
                break;
            case 3:
                page.Children.Add(new TextBlock
                {
                    Text = "开启后，网友标注的赞助广告片段会在开始时直接跳到结尾。会向社区标注服务发送视频编号，不含账号信息。",
                    FontSize = 13,
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.8
                });
                Choice("广告片段，自动跳过吗？",
                    ["自动跳过（直接跳到结尾）", "原样播放（广告照常播放）"],
                    s.SponsorBlockEnabled ? 0 : 1,
                    i => s.SponsorBlockEnabled = i == 0);
                break;
            case 4:
                var qualities = QualityPreference.All;
                Choice("实际画质取决于账号权限和片源", qualities.Select(q => q.Label).ToArray(),
                    Array.FindIndex(qualities, q => q.Qn == s.PreferredQualityQn), i => s.PreferredQualityQn = qualities[i].Qn);
                break;
            case 5:
                var preview = new Grid { Height = 86, Background = Brush.Parse("#637894"), ClipToBounds = true };
                void Update()
                {
                    preview.Children.Clear();
                    void Layer(int x, int y, IBrush brush) => preview.Children.Add(new TextBlock
                    {
                        Text = s.DanmakuEnabled ? "这是一条示例弹幕" : "弹幕已关闭",
                        FontSize = 20 * s.DanmakuFontScalePercent / 100d, Foreground = brush,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                        RenderTransform = new TranslateTransform(x, y)
                    });
                    if (s.DanmakuEnabled && s.DanmakuTextEffect == "shadow") Layer(2, 2, Brushes.Black);
                    if (s.DanmakuEnabled && s.DanmakuTextEffect is "heavy_ink" or "outline")
                    {
                        int r = s.DanmakuTextEffect == "heavy_ink" ? 2 : 1;
                        for (int x = -r; x <= r; x++)
                            for (int y = -r; y <= r; y++) Layer(x, y, Brushes.Black);
                    }
                    Layer(0, 0, Brushes.White);
                }
                Toggle("默认显示弹幕", s.DanmakuEnabled, on => { s.DanmakuEnabled = on; Update(); });
                string[] effects = ["heavy_ink", "outline", "shadow", "none"];
                Choice("文字效果", ["重墨", "描边", "45° 投影", "无"], Array.IndexOf(effects, s.DanmakuTextEffect),
                    i => { s.DanmakuTextEffect = effects[i]; Update(); });
                page.Children.Add(preview);
                Update();
                break;
            case 6:
                Toggle("队列及多分 P 视频默认顺序连播", s.EnableAutoAdvance, on => s.EnableAutoAdvance = on);
                Toggle("鼠标悬停视频封面时自动静音预览", s.EnableHoverPreview, on => s.EnableHoverPreview = on);
                Toggle("关闭主窗口时常驻顶部菜单栏", s.CloseToTray, on => s.CloseToTray = on);
                break;
        }
    }

    private void RenderDonePage()
    {
        var center = new StackPanel
        {
            Spacing = 14,
            Margin = new Thickness(0, 36, 0, 16),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 480
        };

        var eyebrowRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var checkDot = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Child = new TextBlock
            {
                Text = "✓",
                FontSize = 12,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        checkDot[!Border.BackgroundProperty] = new DynamicResourceExtension("AccentBrush");
        var eyebrowText = new TextBlock
        {
            Text = "准备就绪",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        eyebrowText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentBrush");
        eyebrowRow.Children.Add(checkDot);
        eyebrowRow.Children.Add(eyebrowText);
        center.Children.Add(eyebrowRow);

        var title = new TextBlock
        {
            Text = "一切就绪，正片开场",
            FontSize = 28,
            FontWeight = FontWeight.Bold,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        title[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
        center.Children.Add(title);

        var body = new TextBlock
        {
            Text = "偏好已经保存，之后想微调，随时回「设置」。",
            FontSize = 14.5,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        body[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        center.Children.Add(body);

        var chips = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        foreach (var chipLabel in new[] { "外观已保存", "播放已保存", "窗口已保存" })
        {
            var mark = new TextBlock { Text = "✓", FontSize = 11, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
            mark[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AccentBrush");
            var txt = new TextBlock { Text = chipLabel, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            txt[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(mark);
            row.Children.Add(txt);
            var pill = new Border
            {
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 5),
                Child = row
            };
            pill[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
            pill[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
            chips.Children.Add(pill);
        }
        center.Children.Add(chips);
        page.Children.Add(center);
    }
}
