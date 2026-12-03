using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace BiliDesk.Mac;

/// <summary>
/// Animated Sun / Moon icon for the capsule rail Day/Night toggle.
/// - Sun (shown in Dark mode): smoothly rotates multiple turns on hover.
/// - Moon (shown in Light mode): crescent smoothly morphs into a full moon on hover.
/// </summary>
public sealed class DayNightIcon : Control
{
    public static readonly StyledProperty<IBrush?> StrokeBrushProperty =
        AvaloniaProperty.Register<DayNightIcon, IBrush?>(nameof(StrokeBrush));

    public IBrush? StrokeBrush
    {
        get => GetValue(StrokeBrushProperty);
        set => SetValue(StrokeBrushProperty, value);
    }

    private bool isDarkMode = true;
    private bool isHovered;

    // Sun spin animation state
    private double sunAngle;
    private double sunStartAngle;
    private double sunTargetAngle;
    private TimeSpan sunAnimStart;
    private TimeSpan sunAnimDuration = TimeSpan.FromMilliseconds(1350);
    private bool sunAnimating;

    // Moon phase animation state (0 = crescent, 1 = full moon)
    private double moonPhase;
    private double moonStartPhase;
    private double moonTargetPhase;
    private TimeSpan moonAnimStart;
    private TimeSpan moonAnimDuration = TimeSpan.FromMilliseconds(480);
    private bool moonAnimating;

    private bool frameScheduled;

    static DayNightIcon()
    {
        AffectsRender<DayNightIcon>(StrokeBrushProperty);
    }

    public DayNightIcon()
    {
        Width = 20;
        Height = 20;
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center;
        IsHitTestVisible = false;
    }

    public void SetDarkMode(bool dark)
    {
        if (isDarkMode == dark) return;
        isDarkMode = dark;
        sunAnimating = false;
        moonAnimating = false;
        moonPhase = 0;
        moonTargetPhase = 0;
        if (isHovered && !BiliDesk.Services.SettingsStore.Instance.MacReduceMotion)
        {
            if (isDarkMode) StartSunSpin(720, 1350);
            else StartMoonPhase(1.0, 480);
        }
        InvalidateVisual();
    }

    public void SetHovered(bool hovered)
    {
        if (isHovered == hovered) return;
        isHovered = hovered;
        if (BiliDesk.Services.SettingsStore.Instance.MacReduceMotion)
        {
            moonPhase = (!isDarkMode && hovered) ? 1.0 : 0.0;
            InvalidateVisual();
            return;
        }

        if (isDarkMode)
        {
            if (hovered) StartSunSpin(720, 1350);
        }
        else
        {
            StartMoonPhase(hovered ? 1.0 : 0.0, hovered ? 480 : 360);
        }
    }

    private void StartSunSpin(double deltaDegrees, double durationMs)
    {
        sunStartAngle = sunAngle;
        sunTargetAngle = sunAngle + deltaDegrees;
        sunAnimStart = default;
        sunAnimDuration = TimeSpan.FromMilliseconds(durationMs);
        sunAnimating = true;
        EnsureFrameLoop();
    }

    private void StartMoonPhase(double target, double durationMs)
    {
        moonStartPhase = moonPhase;
        moonTargetPhase = Math.Clamp(target, 0, 1);
        moonAnimStart = default;
        moonAnimDuration = TimeSpan.FromMilliseconds(durationMs);
        moonAnimating = true;
        EnsureFrameLoop();
    }

    private void EnsureFrameLoop()
    {
        if (frameScheduled) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            sunAngle = sunTargetAngle % 360;
            moonPhase = moonTargetPhase;
            sunAnimating = false;
            moonAnimating = false;
            InvalidateVisual();
            return;
        }
        frameScheduled = true;
        topLevel.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan now)
    {
        frameScheduled = false;
        bool needMore = false;

        if (sunAnimating)
        {
            if (sunAnimStart == default) sunAnimStart = now;
            double t = Math.Clamp((now - sunAnimStart).TotalMilliseconds / sunAnimDuration.TotalMilliseconds, 0, 1);
            double eased = EaseInOutCubic(t);
            sunAngle = sunStartAngle + (sunTargetAngle - sunStartAngle) * eased;
            if (t >= 1.0)
            {
                sunAngle %= 360.0;
                sunAnimating = false;
            }
            else needMore = true;
        }

        if (moonAnimating)
        {
            if (moonAnimStart == default) moonAnimStart = now;
            double t = Math.Clamp((now - moonAnimStart).TotalMilliseconds / moonAnimDuration.TotalMilliseconds, 0, 1);
            double eased = EaseOutCubic(t);
            moonPhase = moonStartPhase + (moonTargetPhase - moonStartPhase) * eased;
            if (t >= 1.0)
            {
                moonPhase = moonTargetPhase;
                moonAnimating = false;
            }
            else needMore = true;
        }

        InvalidateVisual();

        if (needMore)
        {
            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is not null)
            {
                frameScheduled = true;
                topLevel.RequestAnimationFrame(OnFrame);
            }
        }
    }

    public override void Render(DrawingContext context)
    {
        var stroke = StrokeBrush ?? Brushes.Gray;
        double s = Math.Max(0.5, Math.Min(Bounds.Width, Bounds.Height) / 20.0);
        var pen = new Pen(stroke, 1.75 * s, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        double cx = Bounds.Width * 0.5;
        double cy = Bounds.Height * 0.5;

        if (isDarkMode)
        {
            // Draw Sun centered at (cx, cy), rotated by sunAngle
            using (context.PushTransform(Matrix.CreateTranslation(-cx, -cy)
                                       * Matrix.CreateRotation(sunAngle * Math.PI / 180.0)
                                       * Matrix.CreateTranslation(cx, cy)))
            {
                context.DrawEllipse(null, pen, new Point(cx, cy), 3.4 * s, 3.4 * s);
                double innerR = 5.8 * s;
                double outerR = 8.2 * s;
                for (int i = 0; i < 8; i++)
                {
                    double rad = i * Math.PI / 4.0;
                    double cos = Math.Cos(rad);
                    double sin = Math.Sin(rad);
                    context.DrawLine(
                        pen,
                        new Point(cx + cos * innerR, cy + sin * innerR),
                        new Point(cx + cos * outerR, cy + sin * outerR));
                }
            }
        }
        else
        {
            // Draw Moon: crescent (moonPhase = 0) smoothly morphing into a full moon (moonPhase = 1)
            double moonR = 7.3 * s;
            var fullDisc = new EllipseGeometry(new Rect(cx - moonR, cy - moonR, moonR * 2, moonR * 2));

            IBrush? fill = null;
            if (stroke is ISolidColorBrush scb)
            {
                byte alpha = (byte)Math.Clamp((int)Math.Round((0.04 + 0.24 * moonPhase) * 255), 0, 255);
                fill = new SolidColorBrush(Color.FromArgb(alpha, scb.Color.R, scb.Color.G, scb.Color.B));
            }

            if (moonPhase >= 0.995)
            {
                context.DrawGeometry(fill, pen, fullDisc);
            }
            else
            {
                // Shadow cutout glides diagonally off the upper-right face of the moon
                double dx = Lerp(4.1, 14.2, moonPhase) * s;
                double dy = Lerp(3.5, 12.4, moonPhase) * s;
                double shadowR = Lerp(6.0, 3.4, moonPhase) * s;
                var shadowDisc = new EllipseGeometry(new Rect(cx + dx - shadowR, cy - dy - shadowR, shadowR * 2, shadowR * 2));
                var crescent = new CombinedGeometry(GeometryCombineMode.Exclude, fullDisc, shadowDisc);
                context.DrawGeometry(fill, pen, crescent);
            }
        }
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double EaseOutCubic(double t) => 1.0 - Math.Pow(1.0 - t, 3);
    private static double EaseInOutCubic(double t) => t < 0.5 ? 4 * t * t * t : 1.0 - Math.Pow(-2 * t + 2, 3) / 2.0;
}

/// <summary>
/// Full-window overlay that holds a snapshot of the previous theme and clips an expanding
/// circle out of it from the clicked Day/Night button, revealing the live new theme underneath.
/// </summary>
public sealed class ThemeRevealOverlay : Control
{
    private RenderTargetBitmap? snapshot;
    private Point origin;
    private double maxRadius;
    private double currentRadius;
    private double progress;
    private bool oldWasDark;
    private bool active;
    private TimeSpan animStart;
    private readonly TimeSpan duration = TimeSpan.FromMilliseconds(500);
    private Action? onFinished;

    public ThemeRevealOverlay()
    {
        IsHitTestVisible = false;
        IsVisible = false;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
    }

    public bool IsRevealActive => active;

    public void Start(RenderTargetBitmap oldThemeSnapshot, Point buttonCenter, Size stageSize, bool previousWasDark, Action? finished = null)
    {
        DisposeSnapshot();
        snapshot = oldThemeSnapshot;
        origin = buttonCenter;
        oldWasDark = previousWasDark;
        onFinished = finished;

        double dx = Math.Max(buttonCenter.X, stageSize.Width - buttonCenter.X);
        double dy = Math.Max(buttonCenter.Y, stageSize.Height - buttonCenter.Y);
        maxRadius = Math.Sqrt(dx * dx + dy * dy) + 18.0;
        // Dark -> Light expands outward from icon (0 -> maxRadius);
        // Light -> Dark shrinks inward from all edges toward icon (maxRadius -> 0).
        currentRadius = oldWasDark ? 0 : maxRadius;
        progress = 0;
        animStart = default;
        active = true;
        IsVisible = true;
        InvalidateVisual();

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not null)
        {
            topLevel.RequestAnimationFrame(OnFrame);
        }
        else
        {
            Complete();
        }
    }

    private void OnFrame(TimeSpan now)
    {
        if (!active) return;
        if (animStart == default) animStart = now;

        double raw = Math.Clamp((now - animStart).TotalMilliseconds / duration.TotalMilliseconds, 0, 1);
        progress = raw;
        double eased = raw < 0.5
            ? 4.0 * raw * raw * raw
            : 1.0 - Math.Pow(-2.0 * raw + 2.0, 3) / 2.0;
        currentRadius = oldWasDark
            ? maxRadius * eased
            : maxRadius * (1.0 - eased);
        InvalidateVisual();

        if (raw >= 1.0)
        {
            Complete();
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not null) topLevel.RequestAnimationFrame(OnFrame);
        else Complete();
    }

    private void Complete()
    {
        active = false;
        IsVisible = false;
        DisposeSnapshot();
        var cb = onFinished;
        onFinished = null;
        cb?.Invoke();
    }

    public void DisposeSnapshot()
    {
        snapshot?.Dispose();
        snapshot = null;
    }

    public override void Render(DrawingContext context)
    {
        if (!active || snapshot is null) return;
        double w = Bounds.Width;
        double h = Bounds.Height;
        if (w <= 0 || h <= 0) return;

        var fullRect = new Rect(0, 0, w, h);
        var srcRect = new Rect(0, 0, snapshot.Size.Width, snapshot.Size.Height);
        var oldBase = oldWasDark
            ? new SolidColorBrush(Color.Parse("#12151E"))
            : new SolidColorBrush(Color.Parse("#F4F6FB"));

        if (oldWasDark)
        {
            // Dark -> Light: clip a growing circular hole out of the old Dark snapshot
            Geometry clipGeometry;
            if (currentRadius <= 0.5)
            {
                clipGeometry = new RectangleGeometry(fullRect);
            }
            else
            {
                var outer = new PathFigure { StartPoint = new Point(0, 0), IsClosed = true, IsFilled = true };
                outer.Segments!.Add(new LineSegment { Point = new Point(w, 0) });
                outer.Segments.Add(new LineSegment { Point = new Point(w, h) });
                outer.Segments.Add(new LineSegment { Point = new Point(0, h) });

                double r = currentRadius;
                var hole = new PathFigure { StartPoint = new Point(origin.X - r, origin.Y), IsClosed = true, IsFilled = true };
                hole.Segments!.Add(new ArcSegment
                {
                    Point = new Point(origin.X + r, origin.Y),
                    Size = new Size(r, r),
                    SweepDirection = SweepDirection.Clockwise,
                    IsLargeArc = false
                });
                hole.Segments.Add(new ArcSegment
                {
                    Point = new Point(origin.X - r, origin.Y),
                    Size = new Size(r, r),
                    SweepDirection = SweepDirection.Clockwise,
                    IsLargeArc = false
                });

                var path = new PathGeometry { FillRule = FillRule.EvenOdd };
                path.Figures!.Add(outer);
                path.Figures.Add(hole);
                clipGeometry = path;
            }

            using (context.PushGeometryClip(clipGeometry))
            {
                context.FillRectangle(oldBase, fullRect);
                context.DrawImage(snapshot, srcRect, fullRect);
            }
        }
        else if (currentRadius > 0.5)
        {
            // Light -> Dark: clip the old Light snapshot inside a shrinking circle toward the icon
            var keepCircle = new EllipseGeometry(new Rect(
                origin.X - currentRadius,
                origin.Y - currentRadius,
                currentRadius * 2,
                currentRadius * 2));

            using (context.PushGeometryClip(keepCircle))
            {
                context.FillRectangle(oldBase, fullRect);
                context.DrawImage(snapshot, srcRect, fullRect);
            }
        }

        // Subtle luminous wavefront ring along the moving edge
        if (currentRadius > 2.0 && progress > 0.02 && progress < 0.96)
        {
            byte ringAlpha = (byte)Math.Clamp((int)Math.Round(95 * (1.0 - progress)), 0, 255);
            var ringColor = oldWasDark
                ? Color.FromArgb(ringAlpha, 255, 224, 150) // warm sunlight edge expanding into Day
                : Color.FromArgb(ringAlpha, 165, 185, 255); // cool moonlight edge closing into Night
            var ringPen = new Pen(new SolidColorBrush(ringColor), 1.6);
            context.DrawEllipse(null, ringPen, origin, currentRadius, currentRadius);
        }
    }
}
