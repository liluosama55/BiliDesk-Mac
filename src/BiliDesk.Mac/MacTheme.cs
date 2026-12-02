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
        accentStyle.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, Brushes.White));
        accentStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        accentStyle.Setters.Add(new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold));
        app.Styles.Add(accentStyle);

        var accentHover = new Style(x => x.OfType<Button>().Class("accent-btn").Class(":pointerover"));
        accentHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("AccentHoverBrush")));
        app.Styles.Add(accentHover);

        var navStyle = new Style(x => x.OfType<Button>().Class("nav-item"));
        navStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(9)));
        navStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        navStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        navStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 7.5)));
        app.Styles.Add(navStyle);

        var navHover = new Style(x => x.OfType<Button>().Class("nav-item").Class(":pointerover"));
        navHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("NavHoverBackground")));
        app.Styles.Add(navHover);

        var cardBtnStyle = new Style(x => x.OfType<Button>().Class("video-card"));
        cardBtnStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        cardBtnStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(0)));
        cardBtnStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(0)));
        cardBtnStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(14)));
        app.Styles.Add(cardBtnStyle);

        var cardBtnHover = new Style(x => x.OfType<Button>().Class("video-card").Class(":pointerover"));
        cardBtnHover.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent));
        cardBtnHover.Setters.Add(new Setter(Visual.OpacityProperty, 0.96));
        app.Styles.Add(cardBtnHover);

        var textBoxStyle = new Style(x => x.OfType<TextBox>());
        textBoxStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(10)));
        textBoxStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 8)));
        textBoxStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("InputBackground")));
        textBoxStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("SubtleBorderBrush")));
        app.Styles.Add(textBoxStyle);

        var comboStyle = new Style(x => x.OfType<ComboBox>());
        comboStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(10)));
        comboStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("InputBackground")));
        comboStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("SubtleBorderBrush")));
        app.Styles.Add(comboStyle);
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
            host.Opacity = 0.88;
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
        UpdatePalette();
    }

    public static void UpdatePalette()
    {
        if (Application.Current is not { } app) return;
        bool dark = app.ActualThemeVariant == ThemeVariant.Dark;
        string accentHex = "#FB7299";
        string accentHoverHex = "#FF85A8";
        if (!string.IsNullOrWhiteSpace(SettingsStore.Instance.AccentColor) && Color.TryParse(SettingsStore.Instance.AccentColor, out var parsed))
        {
            accentHex = parsed.ToString();
            accentHoverHex = Color.FromArgb(parsed.A,
                (byte)Math.Min(255, parsed.R + 18),
                (byte)Math.Min(255, parsed.G + 18),
                (byte)Math.Min(255, parsed.B + 18)).ToString();
        }

        var colors = new Dictionary<string, string>
        {
            ["PageBackground"] = dark ? "#EB12151E" : "#EDF4F6FB",
            ["SidebarBackground"] = dark ? "#C4181C28" : "#D4FFFFFF",
            ["SurfaceBackground"] = dark ? "#1B202E" : "#FFFFFF",
            ["CardBackground"] = dark ? "#1C2130" : "#FFFFFF",
            ["ControlBackground"] = dark ? "#242A3B" : "#FFFFFF",
            ["ControlHoverBackground"] = dark ? "#2E364B" : "#F1F4FA",
            ["NavHoverBackground"] = dark ? "#22FFFFFF" : "#12182238",
            ["InputBackground"] = dark ? "#181D29" : "#FFFFFF",
            ["HeadingBrush"] = dark ? "#F2F5FC" : "#1C2233",
            ["MutedBrush"] = dark ? "#9AA5BE" : "#6B748C",
            ["BorderBrush"] = dark ? "#2A3145" : "#E4E8F2",
            ["SubtleBorderBrush"] = dark ? "#333C54" : "#DCE2EE",
            ["PlaceholderBrush"] = dark ? "#262D40" : "#E6EBF5",
            ["SelectedBackground"] = dark ? "#38FB7299" : "#24FB7299",
            ["AccentBrush"] = accentHex,
            ["AccentHoverBrush"] = accentHoverHex
        };

        foreach (var (key, color) in colors) app.Resources[key] = Brush.Parse(color);
        Changed?.Invoke();
    }

    public static IBrush BrushOf(string key) => Application.Current?.Resources[key] as IBrush ?? Brushes.Gray;
}
