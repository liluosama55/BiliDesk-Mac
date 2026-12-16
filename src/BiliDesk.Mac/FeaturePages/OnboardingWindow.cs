using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

internal sealed class OnboardingWindow : Window
{
    private readonly SettingsStore settings = SettingsStore.Instance;
    private readonly StackPanel page = new() { Spacing = 16 };
    private readonly Button back = new() { Content = "上一步" };
    private readonly Button next = new();
    private readonly string[] titles = ["选择主题", "强调色", "字体与字号", "默认画质", "弹幕预览", "连播与托盘"];
    private int index;

    public OnboardingWindow()
    {
        Title = "BiliDesk 设置向导";
        Width = 520;
        Height = 440;
        MinWidth = 400;
        MinHeight = 340;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new Grid { Margin = new Thickness(26), RowDefinitions = new("*,Auto"), RowSpacing = 12 };
        layout.Children.Add(new ScrollViewer { Content = page });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10, Children = { back, next } };
        Grid.SetRow(actions, 1);
        layout.Children.Add(actions);
        next.Classes.Add("accent-btn");
        next.Click += (_, _) => { if (index == titles.Length - 1) Close(); else { index++; RenderPage(); } };
        back.Click += (_, _) => { index--; RenderPage(); };
        Closed += (_, _) => { settings.OnboardingSeen = true; settings.Save(); };
        Content = MacTheme.WrapDialog(this, layout, Title);
        RenderPage();
    }

    private void Choice(string label, string[] options, int selected, Action<int> apply)
    {
        page.Children.Add(new TextBlock { Text = label });
        var box = new ComboBox { ItemsSource = options, SelectedIndex = selected, MinWidth = 220 };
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
        if (index == 4) settings.NotifyDanmakuChanged();
    }

    private void RenderPage()
    {
        page.Children.Clear();
        back.IsEnabled = index > 0;
        next.Content = index == titles.Length - 1 ? "完成" : "下一步";
        page.Children.Add(new TextBlock { Text = $"{index + 1} / {titles.Length}    {titles[index]}",
            FontSize = 21, FontWeight = FontWeight.SemiBold });
        var s = settings;
        switch (index)
        {
            case 0:
                Choice("界面外观", ["跟随系统", "亮色", "暗色"], (int)s.ThemeMode, i => s.ThemeMode = (AppTheme)i);
                break;
            case 1:
                string[] colors = ["", "system", "#007AFF", "#7855CC", "#00866C"];
                Choice("主题强调色", ["默认粉", "跟随系统", "海蓝", "紫罗兰", "松绿"],
                    Array.IndexOf(colors, s.AccentColor), i => s.AccentColor = colors[i]);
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
                var qualities = QualityPreference.All;
                Choice("实际画质取决于账号权限和片源", qualities.Select(q => q.Label).ToArray(),
                    Array.FindIndex(qualities, q => q.Qn == s.PreferredQualityQn), i => s.PreferredQualityQn = qualities[i].Qn);
                break;
            case 4:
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
            case 5:
                Toggle("队列及多分 P 视频默认顺序连播", s.EnableAutoAdvance, on => s.EnableAutoAdvance = on);
                Toggle("关闭主窗口时常驻菜单栏", s.CloseToTray, on => s.CloseToTray = on);
                break;
        }
    }
}
