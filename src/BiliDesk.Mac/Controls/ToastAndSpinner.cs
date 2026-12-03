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
            if (value) _timer.Start();
            else _timer.Stop();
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
        DetachedFromVisualTree += (_, _) => _timer.Stop();
        AttachedToVisualTree += (_, _) => { if (_active) _timer.Start(); };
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
public sealed class ImagePreviewWindow : Window
{
    private double _scale = 1.0;
    private double _tx, _ty;
    private bool _dragging;
    private Point _dragStart;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _status = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly LoadingRing _spinner = new(32) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TranslateTransform _translate = new();
    private readonly ScaleTransform _scaleTransform = new(1, 1);

    public ImagePreviewWindow(string imageUrl, string title = "图片预览")
    {
        Title = title;
        Width = 900;
        Height = 680;
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _status[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        RenderOptions.SetBitmapInterpolationMode(_image, BitmapInterpolationMode.HighQuality);
        _image.RenderTransform = new TransformGroup { Children = { _scaleTransform, _translate } };
        _image.RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative);

        var stage = new Grid { ClipToBounds = true, Background = Brush.Parse("#E60D1017") };
        stage.Children.Add(_image);
        stage.Children.Add(_spinner);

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
        stage.PointerReleased += (_, _) =>
        {
            _dragging = false;
            stage.Cursor = Cursor.Default;
        };

        var resetBtn = new Button { Content = "重置视图" };
        resetBtn.Click += (_, _) => { _scale = 1; _tx = 0; _ty = 0; _scaleTransform.ScaleX = 1; _scaleTransform.ScaleY = 1; _translate.X = 0; _translate.Y = 0; _status.Text = "缩放 100%"; };

        var saveBtn = new Button { Content = "保存到本地" };
        saveBtn.Classes.Add("accent-btn");
        saveBtn.Click += async (_, _) =>
        {
            saveBtn.IsEnabled = false;
            try
            {
                var saved = await CoverLoader.SaveImageWithPickerAsync(this, imageUrl, title);
                if (!string.IsNullOrEmpty(saved)) _status.Text = "已保存到：" + saved;
            }
            catch (Exception ex) { _status.Text = "保存失败：" + ex.Message; }
            finally { saveBtn.IsEnabled = true; }
        };

        var bar = new DockPanel { Margin = new Thickness(16, 10), LastChildFill = true };
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        rightBtns.Children.Add(resetBtn);
        rightBtns.Children.Add(saveBtn);
        DockPanel.SetDock(rightBtns, Dock.Right);
        bar.Children.Add(rightBtns);
        bar.Children.Add(_status);

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        root.Children.Add(stage);
        Grid.SetRow(bar, 1);
        root.Children.Add(bar);

        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Content = MacTheme.WrapDialog(this, root, title);

        Opened += async (_, _) =>
        {
            _spinner.IsActive = true;
            _status.Text = "正在加载高清原图…";
            var bmp = await CoverLoader.LoadBitmapAsync(imageUrl, decodeWidth: 0);
            _spinner.IsActive = false;
            if (bmp is not null)
            {
                _image.Source = bmp;
                _status.Text = $"{bmp.PixelSize.Width}×{bmp.PixelSize.Height} · 滚轮缩放，拖动平移，右键关闭";
            }
            else
            {
                _status.Text = "图片加载失败";
            }
        };
    }

    public static void Show(Window? owner, string imageUrl, string title = "图片预览")
    {
        if (string.IsNullOrWhiteSpace(imageUrl)) return;
        var win = new ImagePreviewWindow(imageUrl, title);
        if (owner is not null) win.Show(owner);
        else win.Show();
    }
}
