using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BiliDesk.Helpers;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>Searchable macOS settings. Each category owns its live settings controls.</summary>
public sealed class SettingsView : Grid
{
    private readonly ApiClient _api;
    private readonly Action<string>? _toast;
    private readonly Action<long>? _openAuthorSpace;
    private readonly Action? _minimizeToTray;

    public SettingsView(ApiClient api, Action<string>? toast = null, Action<long>? openAuthorSpace = null, Action? minimizeToTray = null, Func<Task>? accounts = null)
    {
        _api = api;
        _toast = toast;
        _openAuthorSpace = openAuthorSpace;
        _minimizeToTray = minimizeToTray;

        RowDefinitions = new RowDefinitions("Auto,*");
        Margin = new Thickness(0, 4, 0, 12);

        var header = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 16, 12) };
        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        var search = new TextBox { Watermark = "搜索设置、说明或分类", Width = 245 };
        actions.Children.Add(search);
        var clear = new Button { Content = "清除", IsVisible = false };
        clear.Click += (_, _) => { search.Text = ""; search.Focus(); };
        actions.Children.Add(clear);
        var topFeedbackBtn = new Button { Content = "问题反馈", Padding = new Thickness(14, 7), VerticalAlignment = VerticalAlignment.Center };
        topFeedbackBtn.Classes.Add("glass-chip");
        topFeedbackBtn.Click += (_, _) => MacStatusItem.OpenFeedback();
        if (accounts != null)
        {
            var switcher = new Button { Content = "切换账号 / 添加账号" };
            switcher.Click += async (_, _) => await accounts();
            actions.Children.Add(switcher);
        }
        actions.Children.Add(topFeedbackBtn);
        var nav = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        header.Children.Add(actions);
        header.Children.Add(nav);
        Children.Add(header);

        var pages = new StackPanel();
        var empty = Label("没有匹配的设置，请换个关键词。");
        pages.Children.Add(empty);
        var scroll = new ScrollViewer
        {
            Content = pages,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        SetRow(scroll, 1);
        Children.Add(scroll);
        var categories = new List<(string Title, Button Button, StackPanel Page)>();
        int selected = 0;

        void Select(int index)
        {
            selected = index;
            for (int i = 0; i < categories.Count; i++)
            {
                var (_, button, page) = categories[i];
                button.Classes.Set("accent-btn", i == index);
                button.Classes.Set("glass-chip", i != index);
                page.IsVisible = i == index;
            }
            empty.IsVisible = index < 0;
            scroll.Offset = default;
        }

        void Add(string title, StackPanel page)
        {
            var index = categories.Count;
            var button = new Button { Content = title, Padding = new Thickness(12, 6), CornerRadius = new CornerRadius(16) };
            button.Click += (_, _) => Select(index);
            categories.Add((title, button, page));
            nav.Children.Add(button);
            pages.Children.Add(page);
        }

        Add("外观与显示", BuildAppearance());
        Add("常规与行为", BuildGeneral());
        Add("播放与画质", BuildPlayback());
        Add("弹幕与跳过", BuildDanmaku());
        Add("网络与解码", BuildNetwork());
        Add("快捷键", BuildShortcuts());
        Add("下载与缓存", BuildDownloads());
        Add("关于与诊断", BuildAbout());
        Select(0);

        search.TextChanged += (_, _) =>
        {
            var term = search.Text?.Trim() ?? "";
            clear.IsVisible = term.Length > 0;
            bool Match(string? text) => text?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
            foreach (var (title, button, page) in categories)
            {
                foreach (var card in page.Children.OfType<Border>())
                {
                    if (card.Child is not StackPanel rows) continue;
                    var all = Match(title) || Match(((TextBlock)rows.Children[0]).Text);
                    foreach (var row in rows.Children.Skip(1))
                        row.IsVisible = all || Match(SearchText(row));
                    card.IsVisible = rows.Children.Skip(1).Any(row => row.IsVisible);
                }
                button.IsEnabled = page.Children.Any(card => card.IsVisible);
            }
            Select(selected >= 0 && categories[selected].Button.IsEnabled
                ? selected : categories.FindIndex(c => c.Button.IsEnabled));
        };
    }

    // Index captions and descriptions, never editable values such as paths or block lists.
    private static string SearchText(Control control) => control switch
    {
        TextBlock text => text.Text ?? "",
        ContentControl { Content: string label } => label,
        ContentControl { Content: Control child } => SearchText(child),
        Border { Child: Control child } => SearchText(child),
        Panel panel => string.Join(" ", panel.Children.Select(SearchText)),
        _ => ""
    };

    private static StackPanel Group(params Control[] controls)
    {
        var group = new StackPanel { Spacing = 8 };
        foreach (var control in controls) group.Children.Add(control);
        return group;
    }

    private Window? OwnerWindow => TopLevel.GetTopLevel(this) as Window;

    private static TextBlock Label(string text, double size = 13.5, bool bold = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        tb[!TextBlock.ForegroundProperty] = new DynamicResourceExtension(bold ? "HeadingBrush" : "MutedBrush");
        return tb;
    }

    private static Border SectionCard(string heading, params Control[] rows)
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.Add(Label(heading, 15.5, true));
        foreach (var r in rows) stack.Children.Add(r);
        var card = new Border
        {
            Padding = new Thickness(18, 16),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            Child = stack
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        return card;
    }

    private static Grid SettingRow(string title, string? subtitle, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 16 };
        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Label(title, 13.5, true));
        if (!string.IsNullOrWhiteSpace(subtitle)) left.Children.Add(Label(subtitle, 12));
        control.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(left);
        SetColumn(control, 1);
        grid.Children.Add(control);
        grid.RowDefinitions = new RowDefinitions("Auto,Auto");
        grid.SizeChanged += (_, e) =>
        {
            bool compact = e.NewSize.Width < 540;
            SetRow(control, compact ? 1 : 0);
            SetColumn(control, compact ? 0 : 1);
            SetColumnSpan(control, compact ? 2 : 1);
            SetColumnSpan(left, compact ? 2 : 1);
            grid.RowSpacing = compact ? 6 : 0;
        };
        return grid;
    }

    private StackPanel BuildAppearance()
    {
        var s = SettingsStore.Instance;
        var root = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 16, 24) };

        // Theme
        var themeCombo = new ComboBox { ItemsSource = new[] { "跟随系统", "亮色", "暗色" }, SelectedIndex = (int)s.ThemeMode, MinWidth = 150 };
        themeCombo.SelectionChanged += (_, _) =>
        {
            if (themeCombo.SelectedIndex < 0) return;
            s.ThemeMode = (AppTheme)Math.Clamp(themeCombo.SelectedIndex, 0, 2);
            s.Save();
            MacTheme.Apply();
        };

        var imageTheme = new ComboBox
        {
            ItemsSource = new[] { "跟随应用主题", "始终深色", "始终浅色" },
            SelectedIndex = (int)s.ImageViewerTheme, MinWidth = 150
        };
        void SyncImageTheme() => imageTheme.SelectedIndex = (int)s.ImageViewerTheme;
        imageTheme.AttachedToVisualTree += (_, _) =>
        {
            SyncImageTheme();
            ImagePreviewWindow.ThemeChanged += SyncImageTheme;
        };
        imageTheme.DetachedFromVisualTree += (_, _) => ImagePreviewWindow.ThemeChanged -= SyncImageTheme;
        imageTheme.SelectionChanged += (_, _) =>
        {
            if (imageTheme.SelectedIndex >= 0)
                ImagePreviewWindow.SetTheme((ImageViewerThemeMode)imageTheme.SelectedIndex);
        };

        // Player Theme (renamed from 播放器控制栏配色 & moved into General -> Appearance)
        var playerThemeCombo = new ComboBox
        {
            ItemsSource = new[] { "跟随应用主题", "始终深色", "始终浅色" },
            SelectedIndex = (int)s.PlayerChromeTheme,
            MinWidth = 150
        };
        bool syncingPlayerTheme = false;
        playerThemeCombo.SelectionChanged += (_, _) =>
        {
            if (syncingPlayerTheme || playerThemeCombo.SelectedIndex < 0) return;
            s.PlayerChromeTheme = (PlayerChromeThemeMode)Math.Clamp(playerThemeCombo.SelectedIndex, 0, 2);
            s.Save();
            s.NotifyPlayerChromeChanged();
        };
        void OnPlayerChromeChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            syncingPlayerTheme = true;
            try { playerThemeCombo.SelectedIndex = Math.Clamp((int)s.PlayerChromeTheme, 0, 2); }
            finally { syncingPlayerTheme = false; }
        });
        playerThemeCombo.AttachedToVisualTree += (_, _) => s.PlayerChromeChanged += OnPlayerChromeChanged;
        playerThemeCombo.DetachedFromVisualTree += (_, _) => s.PlayerChromeChanged -= OnPlayerChromeChanged;

        // Accent presets + system follow + HSV visual color palette + custom HEX
        var accentRow = new StackPanel { Spacing = 10 };
        var swatchWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        var hexBox = new TextBox { Text = s.AccentColor, Watermark = "#FB7299 或 system", Width = 170 };
        var previewDot = new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };
        previewDot[!Border.BackgroundProperty] = new DynamicResourceExtension("AccentBrush");
        previewDot[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        Action<Color>? syncHsvFromColor = null;
        bool updatingFromHsv = false;

        static string ResolveSystemAccentHex()
        {
            try
            {
                var c = Application.Current?.PlatformSettings?.GetColorValues().AccentColor1;
                if (c is { A: > 0 } accent)
                    return $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
            }
            catch { }
            return "#007AFF";
        }

        string ResolveDisplayAccentHex(string val) =>
            string.IsNullOrWhiteSpace(val) ? "#FB7299"
            : val.Equals("system", StringComparison.OrdinalIgnoreCase) ? ResolveSystemAccentHex()
            : val;

        void ApplyAccent(string val, bool debouncedSave = false)
        {
            s.AccentColor = val;
            hexBox.Text = val;
            if (debouncedSave) s.SaveDebounced();
            else s.Save();
            MacTheme.UpdatePalette();
            if (!updatingFromHsv && syncHsvFromColor is not null)
            {
                if (Color.TryParse(ResolveDisplayAccentHex(val), out var parsed)) syncHsvFromColor(parsed);
            }
        }

        var hsvPalette = BuildHsvPaletteControl(
            initialHex: ResolveDisplayAccentHex(s.AccentColor),
            onColorPicked: (hex, finalCommit) =>
            {
                updatingFromHsv = true;
                try { ApplyAccent(hex, debouncedSave: !finalCommit); }
                finally { updatingFromHsv = false; }
            },
            registerSync: fn => syncHsvFromColor = fn);

        var presets = new (string Name, string Val, string Preview)[]
        {
            ("B 站粉", "", "#FB7299"),
            ("跟随系统", "system", "#007AFF"),
            ("天蓝", "#00A1D6", "#00A1D6"),
            ("翡翠", "#22C55E", "#22C55E"),
            ("琥珀", "#F59E0B", "#F59E0B"),
            ("暮紫", "#8B5CF6", "#8B5CF6"),
            ("珊瑚", "#FF5C5C", "#FF5C5C"),
        };
        foreach (var (name, val, prevHex) in presets)
        {
            var dot = new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = Brush.Parse(prevHex), VerticalAlignment = VerticalAlignment.Center };
            var inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            inner.Children.Add(dot);
            inner.Children.Add(new TextBlock { Text = name, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            var btn = new Button { Content = inner, Padding = new Thickness(10, 5) };
            btn.Classes.Add("glass-chip");
            btn.Click += (_, _) => ApplyAccent(val);
            swatchWrap.Children.Add(btn);
        }
        var hexRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var applyHex = new Button { Content = "应用色值" };
        applyHex.Click += (_, _) =>
        {
            var v = hexBox.Text?.Trim() ?? "";
            if (v.Length > 0 && !v.Equals("system", StringComparison.OrdinalIgnoreCase) && !Color.TryParse(v, out _))
            {
                _toast?.Invoke("强调色格式错误，请使用 #RRGGBB、system 或留空");
                return;
            }
            ApplyAccent(v);
            _toast?.Invoke("已更新主题强调色");
        };
        hexRow.Children.Add(previewDot);
        hexRow.Children.Add(hexBox);
        hexRow.Children.Add(applyHex);
        accentRow.Children.Add(swatchWrap);
        accentRow.Children.Add(hsvPalette);
        accentRow.Children.Add(hexRow);

        // UI scale
        var uiLabel = Label(s.UiScalePercent + "%", 13, true);
        var uiSlider = new Slider { Minimum = 80, Maximum = 150, Value = Math.Clamp(s.UiScalePercent, 80, 150), TickFrequency = 5, IsSnapToTickEnabled = true, Width = 180 };
        uiSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty) return;
            int v = (int)Math.Clamp(uiSlider.Value, 80, 150);
            uiLabel.Text = v + "%";
            if (s.UiScalePercent != v) { s.UiScalePercent = v; s.SaveDebounced(); MacTheme.Apply(); }
        };
        var uiRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        uiRow.Children.Add(uiSlider);
        uiRow.Children.Add(uiLabel);

        // Card Columns
        var colOptions = new[] { "自动适应宽度", "固定 2 列", "固定 3 列", "固定 4 列", "固定 5 列", "固定 6 列", "固定 7 列", "固定 8 列" };
        int colIdx = s.CardColumns is >= 2 and <= 8 ? s.CardColumns - 1 : 0;
        var colCombo = new ComboBox { ItemsSource = colOptions, SelectedIndex = colIdx, MinWidth = 150 };
        colCombo.SelectionChanged += (_, _) =>
        {
            if (colCombo.SelectedIndex < 0) return;
            s.CardColumns = colCombo.SelectedIndex == 0 ? 0 : colCombo.SelectedIndex + 1;
            s.Save();
            s.NotifyLayoutChanged();
        };

        var reduceMotion = new ToggleSwitch { IsChecked = s.MacReduceMotion, OnContent = "开", OffContent = "关" };
        reduceMotion.IsCheckedChanged += (_, _) => { s.MacReduceMotion = reduceMotion.IsChecked == true; s.Save(); s.NotifyLayoutChanged(); MacTheme.Apply(); };

        // Custom UI Font (lazy-load system fonts when dropdown opens to keep Settings page instant)
        const string defaultFontLabel = "跟随系统默认";
        var currentFont = s.UiFontFamily?.Trim() ?? "";
        var fontOptions = new List<string> { defaultFontLabel };
        if (!string.IsNullOrEmpty(currentFont) && !fontOptions.Contains(currentFont, StringComparer.OrdinalIgnoreCase))
            fontOptions.Add(currentFont);
        int selectedFontIdx = string.IsNullOrEmpty(currentFont)
            ? 0
            : Math.Max(0, fontOptions.FindIndex(f => f.Equals(currentFont, StringComparison.OrdinalIgnoreCase)));

        var fontCombo = new ComboBox { ItemsSource = fontOptions, SelectedIndex = selectedFontIdx, MinWidth = 190, MaxWidth = 240 };
        var fontBox = new TextBox { Text = currentFont, Watermark = "输入字体名或留空恢复默认", Width = 175 };
        bool syncingFontUi = false;
        bool systemFontsLoaded = false;

        fontCombo.DropDownOpened += (_, _) =>
        {
            if (systemFontsLoaded) return;
            systemFontsLoaded = true;
            var systemFontNames = FontManager.Current.SystemFonts
                .Select(f => f.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            var merged = new List<string> { defaultFontLabel };
            merged.AddRange(systemFontNames);
            var cur = s.UiFontFamily?.Trim() ?? "";
            if (!string.IsNullOrEmpty(cur) && !merged.Contains(cur, StringComparer.OrdinalIgnoreCase))
                merged.Insert(1, cur);
            syncingFontUi = true;
            try
            {
                fontOptions = merged;
                fontCombo.ItemsSource = fontOptions;
                int idx = string.IsNullOrEmpty(cur)
                    ? 0
                    : Math.Max(0, fontOptions.FindIndex(f => f.Equals(cur, StringComparison.OrdinalIgnoreCase)));
                fontCombo.SelectedIndex = idx;
            }
            finally { syncingFontUi = false; }
        };

        void ApplyFontChoice(string fontName, bool notify)
        {
            var trimmed = (fontName ?? "").Trim();
            s.UiFontFamily = trimmed;
            s.Save();
            MacTheme.ApplyFont();
            syncingFontUi = true;
            try
            {
                fontBox.Text = trimmed;
                int idx = string.IsNullOrEmpty(trimmed)
                    ? 0
                    : fontOptions.FindIndex(f => f.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) fontCombo.SelectedIndex = idx;
            }
            finally { syncingFontUi = false; }
            if (notify) _toast?.Invoke(string.IsNullOrEmpty(trimmed) ? "已恢复系统默认字体" : $"已切换字体：{trimmed}");
        }

        fontCombo.SelectionChanged += (_, _) =>
        {
            if (syncingFontUi || fontCombo.SelectedIndex < 0) return;
            var picked = fontOptions[fontCombo.SelectedIndex];
            ApplyFontChoice(picked == defaultFontLabel ? "" : picked, notify: true);
        };
        var applyFontBtn = new Button { Content = "应用" };
        applyFontBtn.Click += (_, _) => ApplyFontChoice(fontBox.Text ?? "", notify: true);
        var resetFontBtn = new Button { Content = "恢复默认" };
        resetFontBtn.Click += (_, _) => ApplyFontChoice("", notify: true);

        var fontRow = new StackPanel { Spacing = 8 };
        var fontPickerLine = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        fontPickerLine.Children.Add(fontCombo);
        fontPickerLine.Children.Add(resetFontBtn);
        var fontCustomLine = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        fontCustomLine.Children.Add(fontBox);
        fontCustomLine.Children.Add(applyFontBtn);
        fontRow.Children.Add(fontPickerLine);
        fontRow.Children.Add(fontCustomLine);

        // Text line height presets + live preview
        var lhPresets = new (int Pct, string Name)[] { (90, "紧凑 90%"), (100, "标准 100%"), (115, "宽松 115%"), (130, "舒展 130%") };
        var lhButtons = new List<(int Pct, Button Btn)>();
        var lhRow = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, MaxWidth = 380 };
        var lhPreviewText = new TextBlock
        {
            Text = "行距实时预览：BiliDesk for Mac 专注纯净、流畅的 B 站桌面端观影与评论阅读体验。切换上方档位可立即查看多行评论、私信与简介文本的行间距变化。",
            FontSize = 13.5,
            TextWrapping = TextWrapping.Wrap
        };
        lhPreviewText[!TextBlock.LineHeightProperty] = new DynamicResourceExtension("BodyLineHeight13");
        lhPreviewText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        var lhPreviewCard = new Border
        {
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Child = lhPreviewText
        };
        lhPreviewCard[!Border.BackgroundProperty] = new DynamicResourceExtension("SubtleBackground");
        lhPreviewCard[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        void SyncLhButtons()
        {
            foreach (var (pct, btn) in lhButtons)
            {
                bool active = Math.Abs(s.UiLineHeightPercent - pct) <= 4;
                btn.Classes.Set("accent-btn", active);
            }
        }
        foreach (var (pct, name) in lhPresets)
        {
            int p = pct;
            var b = new Button { Content = name, Padding = new Thickness(10, 4) };
            b.Click += (_, _) =>
            {
                s.UiLineHeightPercent = p;
                s.Save();
                MacTheme.ApplyLineHeight();
                SyncLhButtons();
            };
            lhButtons.Add((p, b));
            lhRow.Children.Add(b);
        }
        SyncLhButtons();

        var hoverPreview = new ToggleSwitch { IsChecked = s.EnableHoverPreview, OnContent = "开", OffContent = "关" };
        hoverPreview.IsCheckedChanged += (_, _) => s.SetHoverPreview(hoverPreview.IsChecked == true);

        string[] modes = ["follow", "always", "never"];
        var skeleton = new ComboBox { ItemsSource = new[] { "跟随减少动画设置", "始终开启", "始终关闭" },
            SelectedIndex = Array.IndexOf(modes, s.SkeletonAnimationMode) };
        skeleton.SelectionChanged += (_, _) =>
        {
            if (skeleton.SelectedIndex < 0) return;
            s.SkeletonAnimationMode = modes[skeleton.SelectedIndex];
            s.Save();
            s.NotifyLayoutChanged();
        };
        root.Children.Add(SectionCard("外观与布局",
            SettingRow("骨架屏动效", "控制首屏加载时的明暗变化", skeleton),
            SettingRow("应用主题", "切换明暗外观或跟随 macOS 系统设置", themeCombo),
            SettingRow("播放器主题", "控制栏、弹层、提示气泡、视频边带与听视频画布配色（浅色采用压暗中性白 #E5E5E5，播放器右上角也可一键切换）", playerThemeCombo),
            SettingRow("图片查看器主题", "图片预览窗口也可随时切换", imageTheme),
            SettingRow("卡片列数", "控制首页、分区、历史、收藏等视频墙的每行列数", colCombo),
            SettingRow("界面缩放", "80–150%，与系统 Retina 缩放独立", uiRow),
            Group(SettingRow("文字行距", "独立调节评论、私信与简介等正文的阅读行距，即时生效", lhRow),
                lhPreviewCard),
            SettingRow("自定义字体", "选择系统已安装字体或手动输入字体名称，实时生效", fontRow),
            SettingRow("封面悬停预览", "鼠标停留在视频封面上时自动预览，左右移动可浏览不同画面", hoverPreview),
            SettingRow("减少动画", "关闭应用页面与卡片过渡动画，保留系统窗口动画", reduceMotion),
            Group(Label("主题强调色（HSV 调色盘、预设、跟随系统或自定义 HEX）", 13.5, true), accentRow)));
        return root;
    }

    private StackPanel BuildGeneral()
    {
        var s = SettingsStore.Instance;
        var root = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 16, 24) };

        string[] minePages = [MineSectionPreference.Folders, MineSectionPreference.History, MineSectionPreference.WatchLater];
        var mine = new ComboBox
        {
            ItemsSource = minePages.Select(MineSectionPreference.LabelOf).ToArray(),
            SelectedIndex = Array.IndexOf(minePages, s.MineDefaultPage), MinWidth = 150
        };
        mine.SelectionChanged += (_, _) =>
        {
            if (mine.SelectedIndex >= 0) s.SetMineDefaultPage(minePages[mine.SelectedIndex]);
        };

        var record = new ToggleSwitch { IsChecked = s.RecordComments };
        record.IsCheckedChanged += (_, _) => { s.RecordComments = record.IsChecked == true; s.Save(); };
        root.Children.Add(SectionCard("常规与隐私",
            SettingRow("「我的」默认展示", "在资料卡下方显示我的收藏、观看记录或稍后再看", mine),
            SettingRow("记录评论", "本地保存自己发表的评论与回复，可在「我的 → 评论记录」查看", record)));

        var closeToTray = new ToggleSwitch { IsEnabled = _minimizeToTray is not null, IsChecked = s.CloseToTray, OnContent = "开", OffContent = "关" };
        closeToTray.IsCheckedChanged += (_, _) => { s.CloseToTray = closeToTray.IsChecked == true; s.Save(); };
        var trayRows = new List<Control>
        {
            SettingRow("关闭主窗口时常驻菜单栏", _minimizeToTray is null ? "菜单栏不可用，关闭主窗口将退出应用" : "开启后点击红叉仅隐藏主窗口，关闭后点击红叉退出应用", closeToTray)
        };
        if (_minimizeToTray is not null)
        {
            var minBtn = new Button { Content = "立即收进菜单栏" };
            minBtn.Click += (_, _) => _minimizeToTray();
            trayRows.Add(SettingRow("快速隐藏窗口", "仅隐藏本次，可从菜单栏或程序坞重新打开", minBtn));
        }
        root.Children.Add(SectionCard("系统与托盘", trayRows.ToArray()));
        return root;
    }

    private StackPanel BuildPlayback()
    {
        var s = SettingsStore.Instance;
        var root = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 16, 24) };

        var rates = FastForwardSpeedPolicy.Presets.ToArray();
        var hold = new ComboBox
        {
            ItemsSource = rates.Select(FastForwardSpeedPolicy.LabelOf).ToArray(),
            SelectedIndex = Array.IndexOf(rates, s.FastForwardRate), MinWidth = 150
        };
        hold.SelectionChanged += (_, _) =>
        {
            if (hold.SelectedIndex >= 0) s.SetFastForwardRate(rates[hold.SelectedIndex]);
        };

        var qualityCombo = new ComboBox
        {
            ItemsSource = QualityPreference.All.Select(c => c.Label).ToArray(),
            SelectedIndex = Math.Max(0, Array.FindIndex(QualityPreference.All, c => c.Qn == QualityPreference.Normalize(s.PreferredQualityQn))),
            MinWidth = 170
        };
        qualityCombo.SelectionChanged += (_, _) =>
        {
            if (qualityCombo.SelectedIndex < 0) return;
            s.PreferredQualityQn = QualityPreference.All[qualityCombo.SelectedIndex].Qn;
            s.Save();
        };

        var noLogin = new ToggleSwitch { IsChecked = s.NoLogin1080P, OnContent = "开", OffContent = "关" };
        noLogin.IsCheckedChanged += (_, _) => { s.NoLogin1080P = noLogin.IsChecked == true; s.Save(); };

        var volLabel = Label(s.PlayerVolume + "%", 13, true);
        var volSlider = new Slider { Minimum = 0, Maximum = 100, Value = s.PlayerVolume, TickFrequency = 1, IsSnapToTickEnabled = true, Width = 180 };
        volSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty) return;
            int v = (int)Math.Clamp(volSlider.Value, 0, 100);
            volLabel.Text = v + "%";
            if (s.PlayerVolume != v) { s.PlayerVolume = v; s.SaveDebounced(); }
        };
        var volRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        volRow.Children.Add(volSlider); volRow.Children.Add(volLabel);

        var hideLabel = Label(s.PlayerChromeHideSeconds.ToString("0.0") + " 秒", 13, true);
        var hideSlider = new Slider { Minimum = 0.5, Maximum = 6.0, Value = Math.Clamp(s.PlayerChromeHideSeconds, 0.5, 6.0), TickFrequency = 0.5, IsSnapToTickEnabled = true, Width = 180 };
        hideSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty) return;
            double v = Math.Round(Math.Clamp(hideSlider.Value, 0.5, 6.0), 1);
            hideLabel.Text = v.ToString("0.0") + " 秒";
            if (Math.Abs(s.PlayerChromeHideSeconds - v) > 0.01) { s.PlayerChromeHideSeconds = v; s.SaveDebounced(); }
        };
        var hideRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        hideRow.Children.Add(hideSlider); hideRow.Children.Add(hideLabel);

        var cloudHistory = new ToggleSwitch { IsChecked = s.MacReportCloudHistory, OnContent = "开", OffContent = "关" };
        cloudHistory.IsCheckedChanged += (_, _) => { s.MacReportCloudHistory = cloudHistory.IsChecked == true; s.Save(); };

        var autoOpenComments = new ToggleSwitch { IsChecked = s.AutoOpenCommentsOnPlay, OnContent = "开", OffContent = "关" };
        autoOpenComments.IsCheckedChanged += (_, _) => { s.AutoOpenCommentsOnPlay = autoOpenComments.IsChecked == true; s.Save(); };

        bool isClassicInitial = string.Equals(s.PlayerUiStyle, "classic", StringComparison.OrdinalIgnoreCase);
        var uiStyleCombo = new ComboBox
        {
            ItemsSource = new[] { "新版网页端风格（单行一体化底栏）", "经典悬浮风格（原生 HUD + 底部胶囊）" },
            SelectedIndex = isClassicInitial ? 1 : 0,
            MinWidth = 250
        };

        var webCustomizerCard = PlayerBarCustomizer.CreateCard(s, _toast);
        var classicInfoCard = PlayerBarCustomizer.CreateClassicCard(s, _toast);

        void SyncUiStyleCards(bool classic)
        {
            webCustomizerCard.IsVisible = !classic;
            classicInfoCard.IsVisible = classic;
        }
        SyncUiStyleCards(isClassicInitial);

        uiStyleCombo.SelectionChanged += (_, _) =>
        {
            if (uiStyleCombo.SelectedIndex < 0) return;
            bool classic = uiStyleCombo.SelectedIndex == 1;
            string next = classic ? "classic" : "web";
            if (!string.Equals(s.PlayerUiStyle, next, StringComparison.OrdinalIgnoreCase))
            {
                s.PlayerUiStyle = next;
                s.Save();
                _toast?.Invoke(classic
                    ? "已切换为经典悬浮风格（旧版 UI，新开视频生效）"
                    : "已切换为新版网页端风格（新开视频生效）");
            }
            SyncUiStyleCards(classic);
        };

        root.Children.Add(SectionCard("视频播放",
            SettingRow("播放器界面风格", "自由切换新版网页端一体化底栏或旧版经典悬浮 HUD，下方自动显示对应专属配置", uiStyleCombo),
            SettingRow("默认画质", "高档画质取决于账号大会员权限及片源支持", qualityCombo),
            SettingRow("免登录 1080P 参数", "未登录时尝试请求 1080P（服务端可能自动降级）", noLogin),
            SettingRow("默认长按倍速", "长按 → 或视频画面临时快进，松开恢复。常规速度已达到所选档位时自动升档，最高 3×。", hold),
            SettingRow("默认音量", "在播放器内调整音量也会自动同步到这里", volRow),
            SettingRow("悬浮控制栏自动隐藏", "0.5–6.0 秒无操作后隐藏底部控制栏", hideRow),
            SettingRow("打开视频时默认展开评论区", "开启后，每次进入视频播放器时自动打开右侧评论区", autoOpenComments),
            SettingRow("同步观看进度到 B 站云历史", "本地断点续播始终保存，关闭后不再上报云端", cloudHistory)));

        root.Children.Add(SectionCard("播放器底栏自定义", Group(webCustomizerCard, classicInfoCard)));
        return root;
    }

    private StackPanel BuildDanmaku()
    {
        var s = SettingsStore.Instance;
        var root = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 16, 24) };

        // Danmaku
        var dmEnabled = new ToggleSwitch { IsChecked = s.DanmakuEnabled, OnContent = "开", OffContent = "关" };
        dmEnabled.IsCheckedChanged += (_, _) => { s.DanmakuEnabled = dmEnabled.IsChecked == true; s.Save(); s.NotifyDanmakuChanged(); };

        Control SliderRow(string title, int min, int max, int cur, string suffix, Action<int> apply)
        {
            var valLbl = Label(cur + suffix, 13, true);
            var sl = new Slider { Minimum = min, Maximum = max, Value = Math.Clamp(cur, min, max), TickFrequency = 1, IsSnapToTickEnabled = true, Width = 180 };
            sl.PropertyChanged += (_, e) =>
            {
                if (e.Property != Slider.ValueProperty) return;
                int v = (int)Math.Clamp(sl.Value, min, max);
                valLbl.Text = v + suffix;
                apply(v);
                s.SaveDebounced();
                s.NotifyDanmakuChanged();
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            row.Children.Add(sl); row.Children.Add(valLbl);
            return SettingRow(title, null, row);
        }

        var speedCombo = new ComboBox { ItemsSource = new[] { "最慢", "较慢", "标准", "较快", "最快" }, SelectedIndex = Math.Clamp(s.DanmakuSpeedLevel, 0, 4), MinWidth = 140 };
        speedCombo.SelectionChanged += (_, _) => { if (speedCombo.SelectedIndex >= 0) { s.DanmakuSpeedLevel = speedCombo.SelectedIndex; s.Save(); s.NotifyDanmakuChanged(); } };

        var dmFlags = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 16, LineSpacing = 6 };
        void AddDmFlag(string text, bool init, Action<bool> set)
        {
            var cb = new CheckBox { Content = text, IsChecked = init };
            cb.IsCheckedChanged += (_, _) => { set(cb.IsChecked == true); s.Save(); s.NotifyDanmakuChanged(); };
            dmFlags.Children.Add(cb);
        }
        var effects = new[] { "heavy_ink", "outline", "shadow", "none" };
        var effect = new ComboBox
        {
            ItemsSource = new[] { "重墨", "描边", "45° 投影", "关" },
            SelectedIndex = Math.Max(0, Array.IndexOf(effects, s.DanmakuTextEffect)), MinWidth = 140
        };
        effect.SelectionChanged += (_, _) =>
        {
            if (effect.SelectedIndex < 0) return;
            s.DanmakuTextEffect = effects[effect.SelectedIndex];
            s.Save();
            s.NotifyDanmakuChanged();
        };
        AddDmFlag("弹幕胶囊底衬", s.DanmakuPillBackground, v => s.DanmakuPillBackground = v);
        AddDmFlag("使用原始弹幕颜色", s.DanmakuColorful, v => s.DanmakuColorful = v);
        AddDmFlag("智能过滤刷屏/超长/纯符号", s.DanmakuSmartFilter, v => s.DanmakuSmartFilter = v);
        AddDmFlag("显示滚动/逆向弹幕", s.DanmakuFilterScroll, v => s.DanmakuFilterScroll = v);
        AddDmFlag("显示顶部/底部弹幕", s.DanmakuFilterFixed, v => s.DanmakuFilterFixed = v);
        AddDmFlag("保留彩色弹幕", s.DanmakuFilterColorful, v => s.DanmakuFilterColorful = v);

        var ruleCountLbl = Label("", 12);
        void UpdateRuleCount(string text)
        {
            int n = text.Split(new[] { '\n', '\r', ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
            ruleCountLbl.Text = $"当前共 {n} 条屏蔽规则（支持换行或逗号分隔，re: 前缀表示正则）";
        }
        UpdateRuleCount(s.DanmakuBlockKeywords);
        var kwBox = new TextBox { Text = s.DanmakuBlockKeywords, AcceptsReturn = true, MinHeight = 76, TextWrapping = TextWrapping.Wrap, Watermark = "剧透\nre:^\\d+$" };
        kwBox.TextChanged += (_, _) =>
        {
            s.DanmakuBlockKeywords = kwBox.Text ?? "";
            UpdateRuleCount(s.DanmakuBlockKeywords);
            s.SaveDebounced(400);
            s.NotifyDanmakuChanged();
        };

        root.Children.Add(SectionCard("弹幕外观与屏蔽（播放器底栏也可实时调节）",
            SettingRow("默认开启弹幕", "渲染滚动、逆向、顶部、底部及直播间实时弹幕", dmEnabled),
            SliderRow("显示区域", 25, 100, s.DanmakuAreaPercent, "%", v => s.DanmakuAreaPercent = v),
            SliderRow("不透明度", 20, 100, s.DanmakuOpacityPercent, "%", v => s.DanmakuOpacityPercent = v),
            SliderRow("字号倍率", 50, 300, s.DanmakuFontScalePercent, "%", v => s.DanmakuFontScalePercent = v),
            SettingRow("滚动速度", null, speedCombo),
            SettingRow("弹幕文字效果", null, effect),
            dmFlags,
            Group(ruleCountLbl, kwBox)));


        // SponsorBlock (community BiliFlashDrop server)
        var sbEnabled = new ToggleSwitch { IsChecked = s.SponsorBlockEnabled, OnContent = "开", OffContent = "关" };
        var sbSelected = SponsorBlockService.SplitCsv(s.SponsorBlockCategories);
        var sbCatWrap = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = s.SponsorBlockEnabled, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var cat in SponsorCategories.All)
        {
            var cb = new CheckBox
            {
                Content = cat.Label,
                IsChecked = sbSelected.Contains(cat.Key),
                Margin = new Thickness(0, 0, 18, 6),
                FontSize = 12.5
            };
            var catKey = cat.Key;
            cb.IsCheckedChanged += (_, _) =>
            {
                if (cb.IsChecked == true) sbSelected.Add(catKey);
                else sbSelected.Remove(catKey);
                s.SponsorBlockCategories = string.Join(",", SponsorCategories.All.Where(c => sbSelected.Contains(c.Key)).Select(c => c.Key));
                s.Save();
                s.NotifySponsorBlockChanged();
            };
            sbCatWrap.Children.Add(cb);
        }
        sbEnabled.IsCheckedChanged += (_, _) =>
        {
            s.SponsorBlockEnabled = sbEnabled.IsChecked == true;
            sbCatWrap.IsEnabled = s.SponsorBlockEnabled;
            s.Save();
            s.NotifySponsorBlockChanged();
        };
        var sbCatBlock = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                Label("跳过类别", 13.5, true),
                Label("勾选需要自动跳过并在进度条高亮的片段类型", 12),
                sbCatWrap
            }
        };
        root.Children.Add(SectionCard("SponsorBlock 跳过赞助片段",
            SettingRow("自动跳过社区标注片段", "开启后向第三方社区节点查询当前视频 BV/CID 的标注区间，不含账号 Cookie；可随时点击提示条撤回", sbEnabled),
            sbCatBlock));
        return root;
    }

    private StackPanel BuildNetwork()
    {
        var s = SettingsStore.Instance;
        var root = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 16, 24) };

        // CDN & Speed Test
        var manualCombo = new ComboBox
        {
            ItemsSource = CdnOption.All.Select(c => c.Name).ToArray(),
            SelectedIndex = Math.Max(0, Array.FindIndex(CdnOption.All, c => c.Id == s.CdnManualId)),
            MinWidth = 190,
            IsEnabled = s.CdnMode == CdnSelectMode.Manual
        };
        var cdnCombo = new ComboBox { ItemsSource = new[] { "自动测速", "手动指定", "跟随服务端" }, SelectedIndex = (int)s.CdnMode, MinWidth = 150 };
        cdnCombo.SelectionChanged += (_, _) =>
        {
            if (cdnCombo.SelectedIndex < 0) return;
            s.CdnMode = (CdnSelectMode)Math.Clamp(cdnCombo.SelectedIndex, 0, 2);
            manualCombo.IsEnabled = s.CdnMode == CdnSelectMode.Manual;
            s.Save();
            s.NotifyCdnChanged();
        };
        manualCombo.SelectionChanged += (_, _) =>
        {
            if (manualCombo.SelectedIndex < 0) return;
            s.CdnManualId = CdnOption.All[manualCombo.SelectedIndex].Id;
            s.Save();
            s.NotifyCdnChanged();
        };
        var blockPcdn = new ToggleSwitch { IsChecked = s.BlockPcdn, OnContent = "开", OffContent = "关" };
        blockPcdn.IsCheckedChanged += (_, _) => { s.BlockPcdn = blockPcdn.IsChecked == true; s.Save(); s.NotifyCdnChanged(); };

        var cdnStatus = Label(string.IsNullOrWhiteSpace(CdnService.Instance.LastReport) ? "点击测速检查各镜像线路下载速度（实时生效）" : CdnService.Instance.LastReport, 12);
        var testCdnBtn = new Button { Content = "立即测速" };
        testCdnBtn.Click += async (_, _) =>
        {
            testCdnBtn.IsEnabled = false;
            cdnStatus.Text = "正在获取测试样本并并发测速…";
            try
            {
                CdnService.Instance.InvalidateCache();
                var pop = await _api.GetPopularAsync(1);
                var first = pop.items?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Bvid));
                if (first is null) { cdnStatus.Text = "获取测速样本失败，请检查网络连接"; return; }
                var det = await _api.GetVideoAsync(first.Bvid);
                if (!det.ok || det.data is null || det.data.Cid <= 0) { cdnStatus.Text = "获取样本视频详情失败"; return; }
                var sample = await _api.GetCdnSampleUrlsAsync(det.data.Bvid, det.data.Cid, 80);
                if (sample.Count == 0) { cdnStatus.Text = "未获取到测速线路样本"; return; }
                await CdnService.Instance.RankAsync(sample);
                cdnStatus.Text = string.IsNullOrWhiteSpace(CdnService.Instance.LastReport) ? "测速完成" : CdnService.Instance.LastReport;
                _toast?.Invoke("CDN 测速完成");
            }
            catch (Exception ex) { cdnStatus.Text = "测速失败：" + ex.Message; }
            finally { testCdnBtn.IsEnabled = true; }
        };

        root.Children.Add(SectionCard("CDN 线路与测速",
            SettingRow("线路策略", "切换策略会自动清空旧测速缓存，下次起播立即生效", cdnCombo),
            SettingRow("手动指定节点", "仅在「手动指定」模式下生效", manualCombo),
            SettingRow("屏蔽 PCDN 节点", "跳过慢速/限流 PCDN，优先官方镜像", blockPcdn),
            Group(SettingRow("线路测速", null, testCdnBtn), cdnStatus)));


        root.Children.Add(SectionCard("解码与兼容性",
            Label("视频由 macOS AVKit 播放。可用的编码和 HDR 画质取决于片源、设备与系统支持。")));
        return root;
    }

    private StackPanel BuildShortcuts()
    {
        var s = SettingsStore.Instance;
        var root = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 16, 24) };

        var pageNav = new ToggleSwitch { IsChecked = s.EnableMouseSideKeyPageNav };
        pageNav.IsCheckedChanged += (_, _) => { s.EnableMouseSideKeyPageNav = pageNav.IsChecked == true; s.Save(); };
        var sideKeys = new ToggleSwitch { IsChecked = s.EnableMouseSideKeys };
        var mapping = new ComboBox { ItemsSource = new[] { "XButton1 返回 · XButton2 前进", "XButton2 返回 · XButton1 前进" },
            SelectedIndex = s.MouseBackButton == "XButton1" ? 0 : 1, IsEnabled = s.EnableMouseSideKeys };
        sideKeys.IsCheckedChanged += (_, _) => { mapping.IsEnabled = s.EnableMouseSideKeys = sideKeys.IsChecked == true; s.Save(); };
        mapping.SelectionChanged += (_, _) =>
        {
            if (mapping.SelectedIndex < 0) return;
            s.MouseBackButton = mapping.SelectedIndex == 0 ? "XButton1" : "XButton2";
            s.MouseForwardButton = mapping.SelectedIndex == 0 ? "XButton2" : "XButton1";
            s.Save();
        };
        root.Children.Add(SectionCard("快捷键 · 鼠标侧键",
            SettingRow("启用鼠标侧键", "在图片预览和动态评论窗口中，任一侧键均可关闭窗口", sideKeys),
            SettingRow("页面翻页", "关闭后返回侧键仅关闭弹层/返回上一级，前进侧键停用", pageNav),
            SettingRow("主窗口导航", null, mapping)));

        root.Children.Add(SectionCard("播放器快捷键",
            Label("空格  播放 / 暂停　　← / →  后退 / 前进 5 秒　　长按 →  临时倍速"),
            Label("↑ / ↓  调节音量　　M  静音　　B  弹幕开关　　D  输入弹幕"),
            Label("F  全屏　　T  置顶　　C  评论　　I  简介　　L  点赞　　U  UP 主空间")));
        return root;
    }

    private StackPanel BuildDownloads()
    {
        var s = SettingsStore.Instance;
        var root = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 16, 24) };

        var pathBox = new TextBox { Text = AppPaths.DownloadDir, IsReadOnly = true };
        var pickDir = new Button { Content = "选择目录" };
        pickDir.Click += async (_, _) =>
        {
            if (OwnerWindow is null) return;
            var selected = await OwnerWindow.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择下载目录", AllowMultiple = false });
            var local = selected.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(local)) return;
            s.DownloadDir = AppPaths.SetDownloadDir(local);
            s.Save();
            s.NotifyDownloadDirChanged();
            pathBox.Text = s.DownloadDir;
            _toast?.Invoke("下载目录已更新");
        };
        var resetDir = new Button { Content = "恢复默认" };
        resetDir.Click += (_, _) =>
        {
            s.DownloadDir = AppPaths.SetDownloadDir(AppPaths.DefaultDownloadDir);
            s.Save();
            s.NotifyDownloadDirChanged();
            pathBox.Text = s.DownloadDir;
            _toast?.Invoke("已恢复默认下载目录");
        };
        var openDir = new Button { Content = "在访达中打开" };
        openDir.Click += (_, _) => { Directory.CreateDirectory(AppPaths.DownloadDir); Process.Start(new ProcessStartInfo("/usr/bin/open", AppPaths.DownloadDir) { UseShellExecute = false }); };
        var dirBtns = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        dirBtns.Children.Add(pickDir); dirBtns.Children.Add(resetDir); dirBtns.Children.Add(openDir);

        var formatCodes = new[] { "mp4", "split", "audio", "cover" };
        int initFmtIdx = Array.IndexOf(formatCodes, s.DownloadSaveFormat);
        var saveDm = new CheckBox { Content = "默认保存弹幕", IsChecked = s.DownloadSaveDanmaku };
        var saveSubs = new CheckBox { Content = "默认保存字幕", IsChecked = s.DownloadSaveSubtitles };
        var saveCover = new CheckBox { Content = "默认保存封面图片（仅下载音频时封面始终自动内嵌进 .m4a 标签）", IsChecked = s.DownloadSaveCover };
        var saveFormat = new ComboBox
        {
            ItemsSource = new[] { "合并 MP4", "音视频分轨", "仅音频 (.m4a)", "仅封面图片" },
            SelectedIndex = initFmtIdx >= 0 ? initFmtIdx : 0,
            MinWidth = 170
        };
        saveDm.IsCheckedChanged += (_,_) => { s.DownloadSaveDanmaku = saveDm.IsChecked == true; s.Save(); };
        saveSubs.IsCheckedChanged += (_,_) => { s.DownloadSaveSubtitles = saveSubs.IsChecked == true; s.Save(); };
        saveCover.IsCheckedChanged += (_,_) => { s.DownloadSaveCover = saveCover.IsChecked == true; s.Save(); };
        saveFormat.SelectionChanged += (_,_) =>
        {
            int idx = saveFormat.SelectedIndex;
            s.DownloadSaveFormat = idx >= 0 && idx < formatCodes.Length ? formatCodes[idx] : "mp4";
            s.Save();
        };
        root.Children.Add(SectionCard("下载目录与默认保存格式",
            SettingRow("下载保存格式", "合并 MP4 可直接播放；音视频分轨保留原始轨道；也可只下载音频 (.m4a) 或只存封面图", saveFormat),
            saveDm, saveSubs, saveCover,
            Group(Label("下载目录"), pathBox, dirBtns)));

        var shortCache = new ToggleSwitch { IsChecked = s.MacShortVideoCache, OnContent = "开", OffContent = "关" };
        shortCache.IsCheckedChanged += (_, _) => { s.MacShortVideoCache = shortCache.IsChecked == true; s.Save(); };

        var cacheStats = Label("", 13);
        void RefreshSizes()
        {
            double imgMb = CoverLoader.GetDiskCacheBytes() / 1048576.0;
            double vidMb = DirSizeBytes(AppPaths.VideoCacheDir) / 1048576.0;
            cacheStats.Text = $"封面图片磁盘缓存：{imgMb:0.1} MiB\n短视频自动缓存：{vidMb:0.1} MiB\n（不会影响你主动下载保存的视频文件）";
        }
        RefreshSizes();

        var clearImg = new Button { Content = "清理图片缓存" };
        clearImg.Click += (_, _) => { CoverLoader.ClearDiskCache(); RefreshSizes(); _toast?.Invoke("已清理封面图片缓存"); };
        var clearVid = new Button { Content = "清理短视频缓存" };
        clearVid.Click += (_, _) => { ClearDir(AppPaths.VideoCacheDir); RefreshSizes(); _toast?.Invoke("已清理短视频自动缓存"); };
        var cacheBtns = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        cacheBtns.Children.Add(clearImg); cacheBtns.Children.Add(clearVid);

        root.Children.Add(SectionCard("本地缓存",
            SettingRow("3 分钟内短视频后台自动缓存", "总预算 1 GiB、单个 512 MiB、7 天自动淘汰，不阻塞起播", shortCache),
            Group(cacheStats, cacheBtns)));
        return root;
    }

    private StackPanel BuildAbout()
    {
        var s = SettingsStore.Instance;
        var root = new StackPanel { Spacing = 14, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 16, 24) };

        var autoUpd = new ToggleSwitch { IsChecked = s.AutoCheckUpdate, OnContent = "开", OffContent = "关" };
        autoUpd.IsCheckedChanged += (_, _) => { s.AutoCheckUpdate = autoUpd.IsChecked == true; s.Save(); };

        var chanCombo = new ComboBox { ItemsSource = new[] { "稳定版", "包含预览版" }, SelectedIndex = s.MacUpdateChannel == "preview" ? 1 : 0, MinWidth = 140 };
        chanCombo.SelectionChanged += (_, _) => { s.MacUpdateChannel = chanCombo.SelectedIndex == 1 ? "preview" : "stable"; s.Save(); };

        var repoBox = new TextBox { Text = s.MacUpdateRepository, Watermark = "owner/repo", MinWidth = 220 };
        repoBox.TextChanged += (_, _) =>
        {
            var v = repoBox.Text?.Trim() ?? "";
            if (System.Text.RegularExpressions.Regex.IsMatch(v, @"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$"))
            {
                s.MacUpdateRepository = v;
                s.SaveDebounced();
            }
        };

        var updateStatus = Label($"当前版本：v{MacUpdateService.CurrentVersion} · Apple Silicon / macOS", 12.5);
        var checkBtn = new Button { Content = "立即检查更新" };
        checkBtn.Classes.Add("accent-btn");
        checkBtn.Click += async (_, _) =>
        {
            checkBtn.IsEnabled = false;
            updateStatus.Text = "正在检查 GitHub 发布记录…";
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                var found = await new MacUpdateService(http).CheckAsync(s.MacUpdateRepository, s.MacUpdateChannel);
                updateStatus.Text = found.Message;
                if (found.Available && found.ReleaseUrl is not null)
                {
                    if (OwnerWindow is { } owner)
                        await MainWindow.ShowUpdatePrompt(owner, found, showSkipButton: false);
                    else
                        _toast?.Invoke($"发现新版本 {found.Version}，可前往 GitHub 下载");
                }
            }
            catch (Exception ex) { updateStatus.Text = "检查失败：" + ex.Message; }
            finally { checkBtn.IsEnabled = true; }
        };

        var notes = new Button { Content = "查看更新公告" };
        notes.Click += async (_, _) => { if (OwnerWindow is { } owner) await MainWindow.ShowAnnouncement(owner); };
        var wizard = new Button { Content = "重新打开设置向导" };
        wizard.Click += async (_, _) => { if (OwnerWindow is { } owner) await new OnboardingWindow().ShowDialog(owner); };
        root.Children.Add(SectionCard("版本与更新",
            SettingRow("启动后自动匿名检查更新", "仅查询 GitHub Release 列表，不自动下载或执行安装器", autoUpd),
            SettingRow("更新通道", null, chanCombo),
            SettingRow("发布仓库", "仅匹配对应架构的 Mac 安装包", repoBox),
            Group(SettingRow("检查更新", null, checkBtn), updateStatus),
            SettingRow("当前版本", null, notes),
            SettingRow("个性化设置", null, wizard)));

        var linkBtns = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        if (_openAuthorSpace is not null)
        {
            var authorBtn = new Button { Content = "原作者 B 站主页 (_ABing_)" };
            authorBtn.Classes.Add("accent-btn");
            authorBtn.Click += (_, _) => _openAuthorSpace(697238372);
            linkBtns.Children.Add(authorBtn);
        }
        var feedbackBtn = new Button { Content = "问题反馈 (提交 Issue)" };
        feedbackBtn.Classes.Add("accent-btn");
        feedbackBtn.Click += (_, _) => MacStatusItem.OpenFeedback();
        linkBtns.Children.Add(feedbackBtn);
        var upstreamBtn = new Button { Content = "上游仓库 ABING1111/BiliDesk" };
        upstreamBtn.Click += (_, _) => Process.Start(new ProcessStartInfo("https://github.com/ABING1111/BiliDesk") { UseShellExecute = true });
        linkBtns.Children.Add(upstreamBtn);

        root.Children.Add(SectionCard("关于与免责声明",
            Label("BiliDesk for Mac 基于原作者 ABING1111/BiliDesk 开源项目移植，沿用 GNU GPL v3.0 协议开源。", 13, true),
            Label("本软件为非官方、非商业的第三方开源客户端，与哔哩哔哩官方无任何关联。所有视频、弹幕、评论与直播内容版权均归哔哩哔哩及原作者所有；您的账号凭证仅保存在本机 0600 私有文件中，不会上传到任何第三方服务器。", 12.5),
            linkBtns));


        var viewLog = new Button { Content = "查看实时日志" };
        viewLog.Click += (_, _) => ShowLogViewer();
        var exportLog = new Button { Content = "导出脱敏日志…" };
        exportLog.Click += async (_, _) => await ExportLogAsync();
        var openLogDir = new Button { Content = "打开日志目录" };
        openLogDir.Click += (_, _) => { Directory.CreateDirectory(AppLogger.LogsDir); Process.Start(new ProcessStartInfo("/usr/bin/open", AppLogger.LogsDir) { UseShellExecute = false }); };
        var logBtns = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        logBtns.Children.Add(viewLog); logBtns.Children.Add(exportLog); logBtns.Children.Add(openLogDir);

        root.Children.Add(SectionCard("诊断与排错",
            Label("所有日志导出均会自动脱敏 Cookie、Token 等敏感凭据。", 12),
            logBtns));
        return root;
    }

    private async Task ExportLogAsync()
    {
        if (OwnerWindow is null) return;
        var suggested = $"BiliDesk-Mac-Log-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
        var file = await OwnerWindow.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出 BiliDesk 诊断日志（已自动脱敏 Cookie 与凭证）",
            SuggestedFileName = suggested,
            DefaultExtension = "txt",
            FileTypeChoices = new[] { new FilePickerFileType("日志文件") { Patterns = new[] { "*.txt", "*.log" } } }
        });
        var dest = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(dest)) return;
        AppLogger.ExportToFile(dest, MacUpdateService.CurrentVersion);
        _toast?.Invoke("诊断日志已导出（已脱敏）");
    }

    private void ShowLogViewer()
    {
        var w = new Window { Title = "实时诊断日志", Width = 760, Height = 520, MinWidth = 520, MinHeight = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var box = new TextBox
        {
            Text = AppLogger.GetRecentText(300),
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Menlo, SF Mono, Monaco, Courier New"),
            FontSize = 11.5
        };
        var statusLine = Label("日志已自动脱敏 Cookie、Token 等敏感信息。", 12);
        var refreshBtn = new Button { Content = "刷新" };
        refreshBtn.Click += (_, _) => { box.Text = AppLogger.GetRecentText(300); statusLine.Text = $"已刷新（{DateTime.Now:HH:mm:ss}）"; };
        var copyBtn = new Button { Content = "复制全部" };
        copyBtn.Click += async (_, _) =>
        {
            if (w.Clipboard is not null)
            {
                await w.Clipboard.SetTextAsync(AppLogger.BuildDiagnosticBundle(MacUpdateService.CurrentVersion));
                statusLine.Text = "已复制完整诊断日志到剪贴板";
            }
        };
        var exportBtn = new Button { Content = "导出日志…" };
        exportBtn.Classes.Add("accent-btn");
        exportBtn.Click += async (_, _) => await ExportLogAsync();

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        bar.Children.Add(refreshBtn); bar.Children.Add(copyBtn); bar.Children.Add(exportBtn);

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(16), RowSpacing = 10 };
        layout.Children.Add(bar);
        SetRow(box, 1); layout.Children.Add(box);
        SetRow(statusLine, 2); layout.Children.Add(statusLine);
        w.Content = MacTheme.WrapDialog(w, layout, "实时诊断日志");
        if (OwnerWindow is not null) w.Show(OwnerWindow);
        else w.Show();
    }

    private static Control BuildHsvPaletteControl(
        string initialHex,
        Action<string, bool> onColorPicked,
        Action<Action<Color>> registerSync)
    {
        const double svW = 224, svH = 124;
        const double hueHostW = 36, hueBarW = 26, hueH = 124;

        double h = 343, sat = 0.54, val = 0.98;
        if (Color.TryParse(initialHex, out var initColor))
            (h, sat, val) = RgbToHsv(initColor, h);

        var hueBaseBrush = new SolidColorBrush(HsvToRgb(h, 1, 1));
        var pickedFillBrush = new SolidColorBrush(HsvToRgb(h, sat, val));

        var svLayers = new Grid();
        svLayers.Children.Add(new Border { Background = hueBaseBrush });
        svLayers.Children.Add(new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Colors.White, 0),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1)
                }
            }
        });
        svLayers.Children.Add(new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0, 0, 0, 0), 0),
                    new GradientStop(Colors.Black, 1)
                }
            }
        });

        var svSurface = new Border
        {
            Width = svW,
            Height = svH,
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            Child = svLayers
        };
        svSurface[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        var svThumb = new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(8),
            Background = pickedFillBrush,
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(2.5),
            IsHitTestVisible = false,
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 5, OffsetY = 1, Color = Color.Parse("#88000000") })
        };

        var svHost = new Canvas
        {
            Width = svW,
            Height = svH,
            ClipToBounds = false,
            Background = Brushes.Transparent,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Cross)
        };
        svHost.Children.Add(svSurface);
        svHost.Children.Add(svThumb);

        var hueSurface = new Border
        {
            Width = hueBarW,
            Height = hueH,
            CornerRadius = new CornerRadius(13),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#FF0000"), 0.0),
                    new GradientStop(Color.Parse("#FFFF00"), 1.0 / 6.0),
                    new GradientStop(Color.Parse("#00FF00"), 2.0 / 6.0),
                    new GradientStop(Color.Parse("#00FFFF"), 3.0 / 6.0),
                    new GradientStop(Color.Parse("#0000FF"), 4.0 / 6.0),
                    new GradientStop(Color.Parse("#FF00FF"), 5.0 / 6.0),
                    new GradientStop(Color.Parse("#FF0000"), 1.0),
                }
            }
        };
        hueSurface[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        Canvas.SetLeft(hueSurface, (hueHostW - hueBarW) / 2.0);

        var hueThumb = new Border
        {
            Width = hueHostW - 2,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(2.5),
            IsHitTestVisible = false,
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 5, OffsetY = 1, Color = Color.Parse("#88000000") })
        };
        Canvas.SetLeft(hueThumb, 1);

        var hueHost = new Canvas
        {
            Width = hueHostW,
            Height = hueH,
            ClipToBounds = false,
            Background = Brushes.Transparent,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };
        hueHost.Children.Add(hueSurface);
        hueHost.Children.Add(hueThumb);

        void SyncVisuals()
        {
            hueBaseBrush.Color = HsvToRgb(h, 1, 1);
            pickedFillBrush.Color = HsvToRgb(h, sat, val);
            Canvas.SetLeft(svThumb, sat * svW - 8);
            Canvas.SetTop(svThumb, (1.0 - val) * svH - 8);
            Canvas.SetTop(hueThumb, (h / 360.0) * hueH - 5);
        }

        void Emit(bool finalCommit)
        {
            var c = HsvToRgb(h, sat, val);
            SyncVisuals();
            onColorPicked($"#{c.R:X2}{c.G:X2}{c.B:X2}", finalCommit);
        }

        Avalonia.Input.IPointer? svPointer = null, huePointer = null;
        void ApplySvPoint(Point pt, bool finalCommit)
        {
            sat = Math.Clamp(pt.X / svW, 0, 1);
            val = 1.0 - Math.Clamp(pt.Y / svH, 0, 1);
            Emit(finalCommit);
        }
        void ApplyHuePoint(Point pt, bool finalCommit)
        {
            h = Math.Clamp(pt.Y / hueH, 0, 1) * 359.9;
            Emit(finalCommit);
        }

        svHost.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(svHost).Properties.IsLeftButtonPressed) return;
            svPointer = e.Pointer;
            e.Pointer.Capture(svHost);
            ApplySvPoint(e.GetPosition(svHost), finalCommit: false);
            e.Handled = true;
        };
        svHost.PointerMoved += (_, e) =>
        {
            if (!ReferenceEquals(e.Pointer, svPointer)) return;
            ApplySvPoint(e.GetPosition(svHost), finalCommit: false);
            e.Handled = true;
        };
        svHost.PointerReleased += (_, e) =>
        {
            if (!ReferenceEquals(e.Pointer, svPointer)) return;
            svPointer = null;
            ApplySvPoint(e.GetPosition(svHost), finalCommit: true);
            e.Pointer.Capture(null);
            e.Handled = true;
        };
        svHost.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Pointer, svPointer)) svPointer = null;
        };

        hueHost.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(hueHost).Properties.IsLeftButtonPressed) return;
            huePointer = e.Pointer;
            e.Pointer.Capture(hueHost);
            ApplyHuePoint(e.GetPosition(hueHost), finalCommit: false);
            e.Handled = true;
        };
        hueHost.PointerMoved += (_, e) =>
        {
            if (!ReferenceEquals(e.Pointer, huePointer)) return;
            ApplyHuePoint(e.GetPosition(hueHost), finalCommit: false);
            e.Handled = true;
        };
        hueHost.PointerReleased += (_, e) =>
        {
            if (!ReferenceEquals(e.Pointer, huePointer)) return;
            huePointer = null;
            ApplyHuePoint(e.GetPosition(hueHost), finalCommit: true);
            e.Pointer.Capture(null);
            e.Handled = true;
        };
        hueHost.PointerCaptureLost += (_, e) =>
        {
            if (ReferenceEquals(e.Pointer, huePointer)) huePointer = null;
        };

        registerSync(c =>
        {
            (h, sat, val) = RgbToHsv(c, h);
            SyncVisuals();
        });

        SyncVisuals();

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            Margin = new Thickness(4, 6, 4, 6)
        };
        panel.Children.Add(svHost);
        panel.Children.Add(hueHost);
        return panel;
    }

    private static (double H, double S, double V) RgbToHsv(Color c, double fallbackHue)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double d = max - min;
        double s = max <= 0 ? 0 : d / max;
        double v = max;
        if (d <= 1e-6) return (fallbackHue, s, v);
        double h = max == r ? ((g - b) / d + (g < b ? 6 : 0))
                 : max == g ? ((b - r) / d + 2)
                 : ((r - g) / d + 4);
        return (Math.Clamp(h * 60.0, 0, 359.9), s, v);
    }

    private static Color HsvToRgb(double h, double s, double v)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        double c = v * s;
        double x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        double m = v - c;
        (double r1, double g1, double b1) = (int)(h / 60.0) switch
        {
            0 => (c, x, 0.0),
            1 => (x, c, 0.0),
            2 => (0.0, c, x),
            3 => (0.0, x, c),
            4 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return Color.FromRgb(
            (byte)Math.Clamp(Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp(Math.Round((b1 + m) * 255.0), 0, 255));
    }

    private static readonly EnumerationOptions EnumOpts = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
    private static long DirSizeBytes(string dir) { try { return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", EnumOpts).Sum(p => new FileInfo(p).Length) : 0; } catch { return 0; } }
    private static void ClearDir(string dir) { if (!Directory.Exists(dir)) return; foreach (var p in Directory.EnumerateFiles(dir, "*", EnumOpts)) try { File.Delete(p); } catch { } }
}
