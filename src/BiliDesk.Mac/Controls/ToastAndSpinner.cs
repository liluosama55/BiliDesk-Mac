using BiliDesk.Models;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>Floating top-right animated toast notification host for MainWindow.</summary>
public sealed class ToastHost : Border
{
    private readonly TextBlock _label;
    private readonly Border _dot;
    private readonly DispatcherTimer _timer;
    private int _epoch;

    public ToastHost()
    {
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 18, 22, 0);
        Padding = new Thickness(14, 10);
        CornerRadius = new CornerRadius(12);
        BorderThickness = new Thickness(1);
        MaxWidth = 420;
        IsVisible = false;
        Opacity = 0;
        BoxShadow = new BoxShadows(new BoxShadow { Blur = 20, OffsetY = 6, Color = Color.Parse("#44000000") });
        this[!BackgroundProperty] = new DynamicResourceExtension("CardBackground");
        this[!BorderBrushProperty] = new DynamicResourceExtension("GlassSidebarBorder");
        Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) }
        };

        _dot = new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center
        };
        _label = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeight.Medium,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        _label[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(_dot);
        row.Children.Add(_label);
        Child = row;

        PointerPressed += (_, _) => HideNow();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2800) };
        _timer.Tick += (_, _) => HideNow();
    }

    public void Show(string message, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        void Run()
        {
            _epoch++;
            _timer.Stop();
            _label.Text = message;
            _dot.Background = isError ? Brush.Parse("#FF5C5C") : MacTheme.BrushOf("AccentBrush");
            IsVisible = true;
            Opacity = 1;
            _timer.Interval = TimeSpan.FromMilliseconds(isError ? 4000 : 2800);
            _timer.Start();
        }
        if (Dispatcher.UIThread.CheckAccess()) Run();
        else Dispatcher.UIThread.Post(Run);
    }

    private void HideNow()
    {
        _timer.Stop();
        int cur = _epoch;
        Opacity = 0;
        _ = Task.Delay(200).ContinueWith(_ =>
            Dispatcher.UIThread.Post(() => { if (_epoch == cur) IsVisible = false; }));
    }
}

/// <summary>Smooth vector loading ring spinner; auto-stops timer when hidden or detached.</summary>
public sealed class LoadingRing : Control
{
    private readonly DispatcherTimer _timer;
    private double _angle;
    private bool _active;

    public bool IsActive
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            IsVisible = value;
        }
    }

    public LoadingRing(double size = 28)
    {
        Width = size;
        Height = size;
        IsVisible = false;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) =>
        {
            _angle = (_angle + 7.5) % 360.0;
            InvalidateVisual();
        };
        VisibleAnimation.Bind(this, _timer, () => _active);
    }

    public override void Render(DrawingContext context)
    {
        if (!_active) return;
        double sz = Math.Min(Bounds.Width, Bounds.Height);
        if (sz <= 2) return;
        double cx = Bounds.Width * 0.5;
        double cy = Bounds.Height * 0.5;
        double stroke = Math.Max(2.2, sz * 0.11);
        double r = (sz - stroke) * 0.5;

        var trackColor = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark
            ? Color.Parse("#26FFFFFF") : Color.Parse("#1F182238");
        context.DrawEllipse(null, new Pen(new SolidColorBrush(trackColor), stroke), new Point(cx, cy), r, r);

        var accent = MacTheme.BrushOf("AccentBrush");
        var pen = new Pen(accent, stroke, lineCap: PenLineCap.Round);
        double startRad = _angle * Math.PI / 180.0;
        double sweepRad = 250.0 * Math.PI / 180.0;
        var p0 = new Point(cx + r * Math.Cos(startRad), cy + r * Math.Sin(startRad));
        var p1 = new Point(cx + r * Math.Cos(startRad + sweepRad), cy + r * Math.Sin(startRad + sweepRad));
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(p0, false);
            ctx.ArcTo(p1, new Size(r, r), 0, true, SweepDirection.Clockwise);
            ctx.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geo);
    }
}

/// <summary>In-app image preview lightbox with wheel zoom, drag pan, and save-as.</summary>
/// <summary>
/// 沉浸式图片查看器：支持 1280 预览先上屏并自动升级原图（32 MiB 保护）、
/// 多图翻页（按钮/键盘/拖动）、邻图预取、滚轮缩放、平移、复制链接与保存本地。
/// </summary>
public sealed class ImagePreviewWindow : Window
{
    internal static event Action? ThemeChanged;
    internal static void SetTheme(ImageViewerThemeMode mode)
    {
        var settings = SettingsStore.Instance;
        if (settings.ImageViewerTheme == mode) return;
        settings.ImageViewerTheme = mode;
        settings.Save();
        ThemeChanged?.Invoke();
    }

    private const int MaxOriginalBytes = 32 * 1024 * 1024;
    private double _scale = 1.0;
    private double _tx, _ty;
    private bool _dragging;
    private Point _dragStart;
    private Point _pressOrigin;
    private readonly List<string> _urls;
    private int _index;
    private readonly string _baseTitle;
    private CancellationTokenSource? _loadCts;

    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _status = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly LoadingRing _spinner = new(32) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TranslateTransform _translate = new();
    private readonly ScaleTransform _scaleTransform = new(1, 1);
    private readonly Button _prevBtn;
    private readonly Button _nextBtn;

    public ImagePreviewWindow(string imageUrl, string title = "图片预览")
        : this(new[] { imageUrl }, 0, title) { }

    public ImagePreviewWindow(IReadOnlyList<string> imageUrls, int startIndex = 0, string title = "图片预览")
    {
        _urls = imageUrls.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
        if (_urls.Count == 0) _urls.Add("");
        _index = Math.Clamp(startIndex, 0, _urls.Count - 1);
        _baseTitle = string.IsNullOrWhiteSpace(title) ? "图片预览" : title;

        Title = FormatWindowTitle();
        MouseNavigation.Bind(this, _ => Close());
        var settings = SettingsStore.Instance;
        PixelPoint? saved = settings.ImagePreviewX is int x && settings.ImagePreviewY is int y ? new(x, y) : null;
        var screen = saved is { } point ? Screens.ScreenFromPoint(point) ?? Screens.Primary : Screens.Primary;
        Width = settings.ImagePreviewWidth;
        Height = settings.ImagePreviewHeight;
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (screen != null)
        {
            var area = screen.WorkingArea;
            var scale = screen.Scaling;
            Width = Math.Max(MinWidth, Math.Min(Width, area.Width / scale));
            Height = Math.Max(MinHeight, Math.Min(Height, area.Height / scale));
            if (saved is { } pos)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = new PixelPoint(
                    Math.Clamp(pos.X, area.X, Math.Max(area.X, area.Right - (int)Math.Ceiling(Width * scale))),
                    Math.Clamp(pos.Y, area.Y, Math.Max(area.Y, area.Bottom - (int)Math.Ceiling(Height * scale))));
            }
        }
        if (settings.ImagePreviewMaximized) WindowState = WindowState.Maximized;
        bool ready = false;
        void Remember()
        {
            if (!ready || WindowState == WindowState.Minimized) return;
            settings.ImagePreviewMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal && Bounds.Width >= MinWidth && Bounds.Height >= MinHeight)
            {
                settings.ImagePreviewWidth = Bounds.Width;
                settings.ImagePreviewHeight = Bounds.Height;
                settings.ImagePreviewX = Position.X;
                settings.ImagePreviewY = Position.Y;
            }
            settings.SaveDebounced(350);
        }
        Opened += (_, _) => ready = true;
        SizeChanged += (_, _) => Remember();
        PositionChanged += (_, _) => Remember();
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) Remember(); };
        Closing += (_, _) => { Remember(); ready = false; settings.Flush(); };

        _status.TextTrimming = TextTrimming.CharacterEllipsis;
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.HighQuality);
        _image.RenderTransform = new TransformGroup { Children = { _scaleTransform, _translate } };
        _image.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        _prevBtn = new Button
        {
            Content = "‹",
            FontSize = 24,
            Width = 42,
            Height = 64,
            CornerRadius = new CornerRadius(10),
            Background = Brush.Parse("#8812151E"),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(14, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsVisible = _urls.Count > 1
        };
        _prevBtn.Click += (_, _) => StepImage(-1);

        _nextBtn = new Button
        {
            Content = "›",
            FontSize = 24,
            Width = 42,
            Height = 64,
            CornerRadius = new CornerRadius(10),
            Background = Brush.Parse("#8812151E"),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsVisible = _urls.Count > 1
        };
        _nextBtn.Click += (_, _) => StepImage(1);

        var stage = new Grid { ClipToBounds = true, Background = Brush.Parse("#E60D1017") };
        stage.Children.Add(_image);
        stage.Children.Add(_spinner);
        stage.Children.Add(_prevBtn);
        stage.Children.Add(_nextBtn);

        stage.PointerWheelChanged += (_, e) =>
        {
            double delta = e.Delta.Y > 0 ? 1.15 : 1.0 / 1.15;
            _scale = Math.Clamp(_scale * delta, 0.35, 6.0);
            _scaleTransform.ScaleX = _scale;
            _scaleTransform.ScaleY = _scale;
            _status.Text = $"缩放 {(int)Math.Round(_scale * 100)}% · 滚轮缩放，拖动平移，右键关闭";
            e.Handled = true;
        };
        stage.PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(stage).Properties;
            if (props.IsRightButtonPressed) { Close(); return; }
            if (props.IsLeftButtonPressed)
            {
                _dragging = true;
                _dragStart = e.GetPosition(stage);
                _pressOrigin = _dragStart;
                stage.Cursor = new Cursor(StandardCursorType.Hand);
            }
        };
        stage.PointerMoved += (_, e) =>
        {
            if (!_dragging) return;
            var pos = e.GetPosition(stage);
            _tx += pos.X - _dragStart.X;
            _ty += pos.Y - _dragStart.Y;
            _dragStart = pos;
            _translate.X = _tx;
            _translate.Y = _ty;
        };
        stage.PointerReleased += (_, e) =>
        {
            if (!_dragging) return;
            _dragging = false;
            stage.Cursor = Cursor.Default;
            var endPos = e.GetPosition(stage);
            double dx = endPos.X - _pressOrigin.X;
            if (_urls.Count > 1 && Math.Abs(_scale - 1.0) < 0.05 && Math.Abs(dx) >= 70)
            {
                StepImage(dx < 0 ? 1 : -1);
            }
        };

        var resetBtn = new Button { Content = "重置视图" };
        resetBtn.Click += (_, _) => ResetTransform();

        var copyBtn = new Button { Content = "复制链接" };
        copyBtn.Click += async (_, _) =>
        {
            var currentUrl = _urls[_index];
            if (Clipboard is not null && !string.IsNullOrWhiteSpace(currentUrl))
            {
                await Clipboard.SetTextAsync(currentUrl);
                _status.Text = "已复制图片链接";
            }
        };

        var saveBtn = new Button { Content = "保存到本地" };
        saveBtn.Classes.Add("accent-btn");
        saveBtn.Click += async (_, _) =>
        {
            saveBtn.IsEnabled = false;
            try
            {
                var saved = await CoverLoader.SaveImageWithPickerAsync(this, _urls[_index], _baseTitle);
                if (!string.IsNullOrEmpty(saved)) _status.Text = "已保存到：" + saved;
            }
            catch (Exception ex) { _status.Text = "保存失败：" + ex.Message; }
            finally { saveBtn.IsEnabled = true; }
        };

        var bar = new DockPanel { Margin = new Thickness(16, 10), LastChildFill = true };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var button in new[] { resetBtn, copyBtn, saveBtn })
            button.CornerRadius = new CornerRadius(18);
        var themeButton = new Button { FontSize = 18, Width = 40, HorizontalContentAlignment = HorizontalAlignment.Center };
        rightBtns.Children.Add(themeButton);
        rightBtns.Children.Add(resetBtn);
        rightBtns.Children.Add(copyBtn);
        rightBtns.Children.Add(saveBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        bar.Children.Add(rightBtns);
        bar.Children.Add(_status);

        var root = new Grid();
        root.Children.Add(stage);
        var footer = new Border { Child = bar, VerticalAlignment = VerticalAlignment.Bottom };
        root.RowDefinitions = new RowDefinitions("*,Auto");
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);
        bool Dark() => settings.ImageViewerTheme switch
        {
            ImageViewerThemeMode.Dark => true,
            ImageViewerThemeMode.Light => false,
            _ => ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark
        };
        void ApplyViewerTheme()
        {
            bool dark = Dark();
            stage.Background = Brush.Parse(dark ? "#101219" : "#F1F2F5");
            footer.Background = Brush.Parse(dark ? "#20232B" : "#FFFFFF");
            _status.Foreground = Brush.Parse(dark ? "#E3E6EF" : "#343641");
            themeButton.Content = dark ? "☀" : "☾";
            ToolTip.SetTip(themeButton, dark ? "切换至浅色" : "切换至深色");
        }
        themeButton.Click += (_, _) => SetTheme(Dark() ? ImageViewerThemeMode.Light : ImageViewerThemeMode.Dark);
        ActualThemeVariantChanged += (_, _) => ApplyViewerTheme();
        Opened += (_, _) => { ThemeChanged += ApplyViewerTheme; ApplyViewerTheme(); };
        Closed += (_, _) => ThemeChanged -= ApplyViewerTheme;
        ApplyViewerTheme();

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
            else if (e.Key == Key.Left && _urls.Count > 1) { StepImage(-1); e.Handled = true; }
            else if (e.Key == Key.Right && _urls.Count > 1) { StepImage(1); e.Handled = true; }
        };
        Closed += (_, _) => { _loadCts?.Cancel(); _loadCts?.Dispose(); };

        Content = MacTheme.WrapDialog(this, root, Title);
        Opened += (_, _) => _ = LoadCurrentAsync();
    }

    private string FormatWindowTitle()
        => _urls.Count > 1 ? $"{_baseTitle} ({_index + 1}/{_urls.Count})" : _baseTitle;

    private void ResetTransform()
    {
        _scale = 1;
        _tx = 0;
        _ty = 0;
        _scaleTransform.ScaleX = 1;
        _scaleTransform.ScaleY = 1;
        _translate.X = 0;
        _translate.Y = 0;
    }

    private void StepImage(int delta)
    {
        if (_urls.Count <= 1) return;
        _index = (_index + delta + _urls.Count) % _urls.Count;
        Title = FormatWindowTitle();
        ResetTransform();
        _ = LoadCurrentAsync();
    }

    private async Task LoadCurrentAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        var url = _urls[_index];
        _prevBtn.IsEnabled = _urls.Count > 1;
        _nextBtn.IsEnabled = _urls.Count > 1;
        _image.Source = null;
        _spinner.IsActive = true;
        _status.Text = _urls.Count > 1 ? $"({_index + 1}/{_urls.Count}) 正在加载预览图…" : "正在加载预览图…";

        // 1. Preview first (1280px) for instant display
        var previewUrl = BiliDesk.Helpers.ArticleParser.MakeThumb(url, 1280);
        Bitmap? previewBmp = null;
        if (!string.Equals(previewUrl, url, StringComparison.Ordinal))
        {
            previewBmp = await CoverLoader.LoadBitmapAsync(previewUrl, decodeWidth: 1280, token: ct);
            if (!ct.IsCancellationRequested && previewBmp is not null)
            {
                _image.Source = previewBmp;
                _spinner.IsActive = false;
                _status.Text = $"预览图 {previewBmp.PixelSize.Width}×{previewBmp.PixelSize.Height} · 正在加载原图…";
            }
        }

        // 2. Upgrade to original with bounded 32 MiB streaming cap
        try
        {
            var (raw, tooLarge) = await CoverLoader.FetchRawBytesBoundedAsync(url, MaxOriginalBytes, ct);
            if (ct.IsCancellationRequested) return;
            if (tooLarge)
            {
                _spinner.IsActive = false;
                _status.Text = previewBmp is not null
                    ? "原图超过 32 MB 保护上限，保持预览图显示"
                    : "原图超过 32 MB 保护上限且无法加载预览图";
            }
            else if (raw is { Length: > 0 })
            {
                using var ms = new MemoryStream(raw);
                var orig = new Bitmap(ms);
                if (!ct.IsCancellationRequested)
                {
                    _image.Source = orig;
                    _spinner.IsActive = false;
                    var pageHint = _urls.Count > 1 ? $" ({_index + 1}/{_urls.Count} · ←/→翻页)" : "";
                    _status.Text = $"原图 {orig.PixelSize.Width}×{orig.PixelSize.Height} · {raw.Length / 1024} KB{pageHint}";
                }
            }
            else if (previewBmp is null)
            {
                _spinner.IsActive = false;
                _status.Text = "图片加载失败";
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!ct.IsCancellationRequested && previewBmp is null)
            {
                _spinner.IsActive = false;
                _status.Text = "图片加载失败";
            }
        }

        // 3. Prefetch adjacent preview images silently
        if (!ct.IsCancellationRequested && _urls.Count > 1)
        {
            int nextIdx = (_index + 1) % _urls.Count;
            int prevIdx = (_index - 1 + _urls.Count) % _urls.Count;
            _ = CoverLoader.LoadBitmapAsync(BiliDesk.Helpers.ArticleParser.MakeThumb(_urls[nextIdx], 1280), decodeWidth: 1280, token: ct);
            if (prevIdx != nextIdx)
                _ = CoverLoader.LoadBitmapAsync(BiliDesk.Helpers.ArticleParser.MakeThumb(_urls[prevIdx], 1280), decodeWidth: 1280, token: ct);
        }
    }

    public static void Show(Window? owner, string imageUrl, string title = "图片预览")
    {
        if (string.IsNullOrWhiteSpace(imageUrl)) return;
        var win = new ImagePreviewWindow(imageUrl, title);
        if (owner is not null) win.Show(owner);
        else win.Show();
    }

    public static void ShowGallery(Window? owner, IReadOnlyList<string> imageUrls, int startIndex = 0, string title = "图片预览")
    {
        if (imageUrls is null || imageUrls.Count == 0) return;
        var win = new ImagePreviewWindow(imageUrls, startIndex, title);
        if (owner is not null) win.Show(owner);
        else win.Show();
    }
}

internal static class MouseNavigation
{
    public static void Bind(Window window, Action<bool> navigate)
    {
        window.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            var s = SettingsStore.Instance;
            if (!s.EnableMouseSideKeys) return;
            string? key = e.GetCurrentPoint(window).Properties.PointerUpdateKind switch
            {
                PointerUpdateKind.XButton1Pressed => "XButton1",
                PointerUpdateKind.XButton2Pressed => "XButton2",
                _ => null
            };
            if (key == null || (key != s.MouseBackButton && key != s.MouseForwardButton)) return;
            e.Handled = true;
            navigate(key == s.MouseBackButton);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }
}
