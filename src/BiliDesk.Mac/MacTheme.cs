using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

public static class MacTheme
{
    public static event Action? Changed;
    private static readonly List<WeakReference<LayoutTransformControl>> scaled = new();
    private static bool stylesInstalled;

    public static void StyleWindow(Window window, bool extendTitleBar = true)
    {
        window.TransparencyLevelHint = new[]
        {
            WindowTransparencyLevel.AcrylicBlur,
            WindowTransparencyLevel.Blur,
            WindowTransparencyLevel.None
        };
        window.Background = Brushes.Transparent;
        if (extendTitleBar)
        {
            window.ExtendClientAreaToDecorationsHint = true;
            window.ExtendClientAreaChromeHints = Avalonia.Platform.ExtendClientAreaChromeHints.PreferSystemChrome;
            window.ExtendClientAreaTitleBarHeightHint = -1;
        }
    }

    public static Control WrapDialog(Window window, Control content, string? title = null)
    {
        StyleWindow(window, extendTitleBar: true);
        var dock = new DockPanel { LastChildFill = true };
        var titleText = new TextBlock
        {
            Text = title ?? window.Title ?? "",
            FontSize = 13,
            FontWeight = FontWeight.Medium,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        titleText[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        var header = new Border
        {
            Height = 38,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = titleText
        };
        header[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");
        header.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(window).Properties.IsLeftButtonPressed) window.BeginMoveDrag(e);
        };
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(content);
        return Wrap(dock);
    }

    public static void InstallStyles(Application app)
    {
        if (stylesInstalled) return;
        stylesInstalled = true;

        var buttonStyle = new Style(x => x.OfType<Button>());
        buttonStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(9)));
        buttonStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 7)));
        buttonStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)));
        buttonStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("SubtleBorderBrush")));
        buttonStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("ControlBackground")));
        buttonStyle.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("HeadingBrush")));
        app.Styles.Add(buttonStyle);

        var buttonHover = new Style(x => x.OfType<Button>().Class(":pointerover"));
        buttonHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("ControlHoverBackground")));
        app.Styles.Add(buttonHover);

        var accentStyle = new Style(x => x.OfType<Button>().Class("accent-btn"));
        accentStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("AccentBrush")));
        accentStyle.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("TextOnAccentBrush")));
        accentStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        accentStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(16)));
        accentStyle.Setters.Add(new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold));
        app.Styles.Add(accentStyle);

        var accentHover = new Style(x => x.OfType<Button>().Class("accent-btn").Class(":pointerover"));
        accentHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("AccentHoverBrush")));
        app.Styles.Add(accentHover);

        var dangerStyle = new Style(x => x.OfType<Button>().Class("danger-btn"));
        dangerStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("DangerSoftBrush")));
        dangerStyle.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("DangerTextBrush")));
        dangerStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("DangerBorderBrush")));
        dangerStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(9)));
        app.Styles.Add(dangerStyle);

        var authorNavStyle = new Style(x => x.OfType<Button>().Class("author-nav"));
        authorNavStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)));
        authorNavStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        authorNavStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        authorNavStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
        authorNavStyle.Setters.Add(new Setter(Avalonia.Layout.Layoutable.HeightProperty, 58.0));
        authorNavStyle.Setters.Add(new Setter(Avalonia.Input.InputElement.CursorProperty, new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)));
        app.Styles.Add(authorNavStyle);

        var authorNavHover = new Style(x => x.OfType<Button>().Class("author-nav").Class(":pointerover"));
        authorNavHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("NavHoverBackground")));
        app.Styles.Add(authorNavHover);

        var floatingSqStyle = new Style(x => x.OfType<Button>().Class("floating-square-btn"));
        floatingSqStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(10)));
        floatingSqStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        floatingSqStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        floatingSqStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
        floatingSqStyle.Setters.Add(new Setter(Avalonia.Layout.Layoutable.HorizontalAlignmentProperty, Avalonia.Layout.HorizontalAlignment.Stretch));
        floatingSqStyle.Setters.Add(new Setter(Avalonia.Layout.Layoutable.VerticalAlignmentProperty, Avalonia.Layout.VerticalAlignment.Stretch));
        floatingSqStyle.Setters.Add(new Setter(Avalonia.Input.InputElement.CursorProperty, new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)));
        app.Styles.Add(floatingSqStyle);

        var floatingSqPressed = new Style(x => x.OfType<Button>().Class("floating-square-btn").Class(":pressed"));
        floatingSqPressed.Setters.Add(new Setter(Visual.RenderTransformProperty, null));
        app.Styles.Add(floatingSqPressed);

        var partitionItemStyle = new Style(x => x.OfType<Button>().Class("partition-item"));
        partitionItemStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)));
        partitionItemStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        partitionItemStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        partitionItemStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(6, 0)));
        partitionItemStyle.Setters.Add(new Setter(Avalonia.Layout.Layoutable.HeightProperty, 34.0));
        partitionItemStyle.Setters.Add(new Setter(Avalonia.Input.InputElement.CursorProperty, new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)));
        app.Styles.Add(partitionItemStyle);

        var partitionItemHover = new Style(x => x.OfType<Button>().Class("partition-item").Class(":pointerover"));
        partitionItemHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("NavHoverBackground")));
        app.Styles.Add(partitionItemHover);

        var subTabStyle = new Style(x => x.OfType<Button>().Class("sub-tab"));
        subTabStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(8)));
        subTabStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        subTabStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        subTabStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(10, 6)));
        app.Styles.Add(subTabStyle);

        var subTabHover = new Style(x => x.OfType<Button>().Class("sub-tab").Class(":pointerover"));
        subTabHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("NavHoverBackground")));
        app.Styles.Add(subTabHover);

        var chipStyle = new Style(x => x.OfType<Button>().Class("glass-chip"));
        chipStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(15)));
        chipStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)));
        chipStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("SubtleBorderBrush")));
        chipStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        chipStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(13, 5.5)));
        app.Styles.Add(chipStyle);

        var cardBtnStyle = new Style(x => x.OfType<Button>().Class("video-card"));
        cardBtnStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        cardBtnStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        cardBtnStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
        cardBtnStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(12)));
        app.Styles.Add(cardBtnStyle);

        var cardBtnHover = new Style(x => x.OfType<Button>().Class("video-card").Class(":pointerover"));
        cardBtnHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        app.Styles.Add(cardBtnHover);

        var textBoxStyle = new Style(x => x.OfType<TextBox>());
        textBoxStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(10)));
        textBoxStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 8)));
        textBoxStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("InputBackground")));
        textBoxStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("SubtleBorderBrush")));
        app.Styles.Add(textBoxStyle);

        var inlineTb = new Style(x => x.OfType<TextBox>().Class("rich-inline-tb"));
        inlineTb.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        inlineTb.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, Brushes.Transparent));
        inlineTb.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        inlineTb.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(0)));
        inlineTb.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(2, 3, 4, 3)));
        inlineTb.Setters.Add(new Setter(Avalonia.Layout.Layoutable.MinHeightProperty, 0.0));
        app.Styles.Add(inlineTb);

        var inlineTbBorder = new Style(x => x.OfType<TextBox>().Class("rich-inline-tb").Template().OfType<Border>().Name("PART_BorderElement"));
        inlineTbBorder.Setters.Add(new Setter(Border.BackgroundProperty, Brushes.Transparent));
        inlineTbBorder.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.Transparent));
        inlineTbBorder.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(0)));
        app.Styles.Add(inlineTbBorder);

        var inlineTbHoverBorder = new Style(x => x.OfType<TextBox>().Class("rich-inline-tb").Class(":pointerover").Template().OfType<Border>().Name("PART_BorderElement"));
        inlineTbHoverBorder.Setters.Add(new Setter(Border.BackgroundProperty, Brushes.Transparent));
        inlineTbHoverBorder.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.Transparent));
        inlineTbHoverBorder.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(0)));
        app.Styles.Add(inlineTbHoverBorder);

        var inlineTbFocusBorder = new Style(x => x.OfType<TextBox>().Class("rich-inline-tb").Class(":focus").Template().OfType<Border>().Name("PART_BorderElement"));
        inlineTbFocusBorder.Setters.Add(new Setter(Border.BackgroundProperty, Brushes.Transparent));
        inlineTbFocusBorder.Setters.Add(new Setter(Border.BorderBrushProperty, Brushes.Transparent));
        inlineTbFocusBorder.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(0)));
        app.Styles.Add(inlineTbFocusBorder);

        var comboStyle = new Style(x => x.OfType<ComboBox>());
        comboStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(10)));
        comboStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("InputBackground")));
        comboStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("SubtleBorderBrush")));
        app.Styles.Add(comboStyle);

        var templatedFontStyle = new Style(x => x.OfType<TemplatedControl>());
        templatedFontStyle.Setters.Add(new Setter(TemplatedControl.FontFamilyProperty, new DynamicResourceExtension("AppFontFamily")));
        app.Styles.Add(templatedFontStyle);

        var textBlockFontStyle = new Style(x => x.OfType<TextBlock>());
        textBlockFontStyle.Setters.Add(new Setter(TextBlock.FontFamilyProperty, new DynamicResourceExtension("AppFontFamily")));
        app.Styles.Add(textBlockFontStyle);

        ApplyFont();
    }

    public static void ApplyFont()
    {
        if (Application.Current is not { } app) return;
        var name = SettingsStore.Instance.UiFontFamily?.Trim() ?? "";
        var family = string.IsNullOrEmpty(name) ? FontFamily.Default : new FontFamily(name);
        app.Resources["AppFontFamily"] = family;
        app.Resources["ContentControlThemeFontFamily"] = family;
        if (app.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var w in desktop.Windows)
            {
                w.FontFamily = family;
            }
        }
    }

    public static Control Wrap(Control content)
    {
        var surface = new Border { Child = content };
        surface[!Border.BackgroundProperty] = new DynamicResourceExtension("PageBackground");
        var host = new LayoutTransformControl { Child = surface };
        scaled.Add(new(host));
        ApplyScale();
        if (!SettingsStore.Instance.MacReduceMotion)
        {
            host.Opacity = 0.90;
            host.AttachedToVisualTree += (_, _) => host.Opacity = 1;
        }
        return host;
    }

    private static void ApplyScale()
    {
        double factor = Math.Clamp(SettingsStore.Instance.UiScalePercent, 80, 150) / 100.0;
        for (int i = scaled.Count - 1; i >= 0; i--)
        {
            if (scaled[i].TryGetTarget(out var host))
            {
                host.LayoutTransform = new ScaleTransform(factor, factor);
                host.Transitions = SettingsStore.Instance.MacReduceMotion
                    ? null
                    : new Transitions { new DoubleTransition { Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(140) } };
                host.Opacity = 1;
            }
            else scaled.RemoveAt(i);
        }
    }

    public static double BodyLineHeight(double fontSize)
    {
        double factor = Math.Clamp(SettingsStore.Instance.UiLineHeightPercent, 85, 140) / 100.0;
        return Math.Round(fontSize * 1.48 * factor, 1);
    }

    public static void ApplyLineHeight()
    {
        if (Application.Current is not { } app) return;
        app.Resources["BodyLineHeight12"] = BodyLineHeight(12.5);
        app.Resources["BodyLineHeight13"] = BodyLineHeight(13.5);
        app.Resources["BodyLineHeight14"] = BodyLineHeight(14.0);
        app.Resources["BodyLineHeight15"] = BodyLineHeight(15.0);
    }

    public static void Apply()
    {
        if (Application.Current is not { } app) return;
        app.RequestedThemeVariant = SettingsStore.Instance.ThemeMode switch
        {
            AppTheme.Light => ThemeVariant.Light,
            AppTheme.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        ApplyScale();
        ApplyFont();
        ApplyLineHeight();
        UpdatePalette();
    }

    private static double RelativeLuminance(Color c)
    {
        static double Lin(byte ch)
        {
            double s = ch / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    public static void UpdatePalette()
    {
        if (Application.Current is not { } app) return;
        bool dark = app.ActualThemeVariant == ThemeVariant.Dark;

        Color accent = Color.Parse("#FB7299");
        var rawAccent = SettingsStore.Instance.AccentColor?.Trim() ?? "";
        if (rawAccent.Equals("system", StringComparison.OrdinalIgnoreCase))
        {
            if (app.PlatformSettings?.GetColorValues() is { AccentColor1: var sys } && sys.A > 0)
                accent = Color.FromRgb(sys.R, sys.G, sys.B);
        }
        else if (!string.IsNullOrWhiteSpace(rawAccent) && Color.TryParse(rawAccent, out var parsed))
        {
            accent = Color.FromRgb(parsed.R, parsed.G, parsed.B);
        }

        var accentHover = Color.FromRgb(
            (byte)Math.Min(255, accent.R + 18),
            (byte)Math.Min(255, accent.G + 18),
            (byte)Math.Min(255, accent.B + 18));
        var accentSoft = Color.FromArgb((byte)(dark ? 0x38 : 0x22), accent.R, accent.G, accent.B);
        var accentBorder = Color.FromArgb((byte)(dark ? 0x66 : 0x44), accent.R, accent.G, accent.B);
        var textOnAccent = RelativeLuminance(accent) > 0.42 ? Color.Parse("#141824") : Colors.White;

        var brushes = new Dictionary<string, SolidColorBrush>
        {
            ["PageBackground"] = new(Color.Parse(dark ? "#EB12151E" : "#EDF4F6FB")),
            ["SidebarBackground"] = new(Color.Parse(dark ? "#B8191E2D" : "#CCFFFFFF")),
            ["GlassSidebarBorder"] = new(Color.Parse(dark ? "#24FFFFFF" : "#66FFFFFF")),
            ["GlassHoverBorder"] = new(Color.Parse(dark ? "#1CFFFFFF" : "#22182238")),
            ["GlassActiveBackground"] = new(accentSoft),
            ["GlassActiveBorder"] = new(accentBorder),
            ["SurfaceBackground"] = new(Color.Parse(dark ? "#1B202E" : "#FFFFFF")),
            ["CardBackground"] = new(Color.Parse(dark ? "#1C2130" : "#FFFFFF")),
            ["ControlBackground"] = new(Color.Parse(dark ? "#242A3B" : "#FFFFFF")),
            ["ControlHoverBackground"] = new(Color.Parse(dark ? "#2E364B" : "#F1F4FA")),
            ["NavHoverBackground"] = new(Color.Parse(dark ? "#18FFFFFF" : "#10182238")),
            ["InputBackground"] = new(Color.Parse(dark ? "#181D29" : "#FFFFFF")),
            ["HeadingBrush"] = new(Color.Parse(dark ? "#F2F5FC" : "#1C2233")),
            ["MutedBrush"] = new(Color.Parse(dark ? "#9AA5BE" : "#6B748C")),
            ["BorderBrush"] = new(Color.Parse(dark ? "#2A3145" : "#E4E8F2")),
            ["SubtleBorderBrush"] = new(Color.Parse(dark ? "#333C54" : "#DCE2EE")),
            ["PlaceholderBrush"] = new(Color.Parse(dark ? "#262D40" : "#E6EBF5")),
            ["SelectedBackground"] = new(accentSoft),
            ["AccentBrush"] = new(accent),
            ["AccentHoverBrush"] = new(accentHover),
            ["TextOnAccentBrush"] = new(textOnAccent),
            ["DangerSoftBrush"] = new(Color.Parse(dark ? "#33FF5C5C" : "#1AFF3B30")),
            ["DangerBorderBrush"] = new(Color.Parse(dark ? "#55FF5C5C" : "#44FF3B30")),
            ["DangerTextBrush"] = new(Color.Parse(dark ? "#FF8080" : "#D92626")),
        };
        foreach (var (key, brush) in brushes) app.Resources[key] = brush;
        Changed?.Invoke();
    }

    public static IBrush BrushOf(string key)
    {
        if (Application.Current is { } app && app.Resources.TryGetValue(key, out var val) && val is IBrush b)
            return b;
        return Brushes.Transparent;
    }
}
