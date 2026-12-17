using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace BiliDesk.Mac;

/// <summary>
/// Animated Sun / Moon icon for the capsule rail Day/Night toggle.
/// - Sun (shown in Dark mode): gently rotates 45° while rays bloom outward with a soft warm core glow on hover.
/// - Moon (shown in Light mode): crescent gently tilts while two 4-point sparkles bloom in the upper-right nook on hover.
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

    // Shared hover animation progress (0 = rest, 1 = hovered)
    private double hoverProgress;
    private double hoverStart;
    private double hoverTarget;
    private TimeSpan animStart;
    private TimeSpan animDuration = TimeSpan.FromMilliseconds(380);
    private bool animating;
    private bool animatingForward = true;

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
        animating = false;
        hoverProgress = 0;
        hoverTarget = 0;
        if (isHovered)
        {
            if (BiliDesk.Services.SettingsStore.Instance.MacReduceMotion)
            {
                hoverProgress = 1.0;
                hoverTarget = 1.0;
            }
            else
            {
                StartHoverAnimation(1.0, 380);
            }
        }
        InvalidateVisual();
    }

    public void SetHovered(bool hovered)
    {
        if (isHovered == hovered) return;
        isHovered = hovered;
        if (BiliDesk.Services.SettingsStore.Instance.MacReduceMotion)
        {
            animating = false;
            hoverProgress = hovered ? 1.0 : 0.0;
            hoverTarget = hoverProgress;
            InvalidateVisual();
            return;
        }

        StartHoverAnimation(hovered ? 1.0 : 0.0, hovered ? 380 : 280);
    }

    private void StartHoverAnimation(double target, double durationMs)
    {
        hoverStart = hoverProgress;
        hoverTarget = Math.Clamp(target, 0, 1);
        animatingForward = hoverTarget >= hoverStart;
        animStart = default;
        animDuration = TimeSpan.FromMilliseconds(durationMs);
        animating = true;
        EnsureFrameLoop();
    }

    private void EnsureFrameLoop()
    {
        if (frameScheduled) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            hoverProgress = hoverTarget;
            animating = false;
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

        if (animating)
        {
            if (animStart == default) animStart = now;
            double t = Math.Clamp((now - animStart).TotalMilliseconds / animDuration.TotalMilliseconds, 0, 1);
            double eased = EaseOutCubic(t);
            hoverProgress = hoverStart + (hoverTarget - hoverStart) * eased;
            if (t >= 1.0)
            {
                hoverProgress = hoverTarget;
                animating = false;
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
        var pen = new Pen(stroke, 1.7 * s, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        double cx = Bounds.Width * 0.5;
        double cy = Bounds.Height * 0.5;

        if (isDarkMode)
        {
            RenderSun(context, stroke, pen, cx, cy, s);
        }
        else
        {
            RenderMoon(context, stroke, pen, cx, cy, s);
        }
    }

    private void RenderSun(DrawingContext context, IBrush stroke, Pen pen, double cx, double cy, double s)
    {
        double p = hoverProgress;
        double bloom = animatingForward ? EaseOutBack(p, 1.25) : p;
        double angle = 45.0 * p;

        using (context.PushTransform(Matrix.CreateTranslation(-cx, -cy)
                                   * Matrix.CreateRotation(angle * Math.PI / 180.0)
                                   * Matrix.CreateTranslation(cx, cy)))
        {
            double coreR = Lerp(3.25, 3.75, bloom) * s;

            IBrush? coreFill = null;
            if (stroke is ISolidColorBrush scb)
            {
                byte r = (byte)Math.Clamp((int)Math.Round(Lerp(scb.Color.R, 255, 0.45 * p)), 0, 255);
                byte g = (byte)Math.Clamp((int)Math.Round(Lerp(scb.Color.G, 214, 0.45 * p)), 0, 255);
                byte b = (byte)Math.Clamp((int)Math.Round(Lerp(scb.Color.B, 102, 0.45 * p)), 0, 255);
                byte alpha = (byte)Math.Clamp((int)Math.Round(Lerp(0.06, 0.28, p) * 255), 0, 255);
                coreFill = new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
            }

            context.DrawEllipse(coreFill, pen, new Point(cx, cy), coreR, coreR);

            double innerR = Lerp(5.55, 5.95, bloom) * s;
            double outerR = Math.Min(9.0, Lerp(7.65, 8.75, bloom)) * s;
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

    private void RenderMoon(DrawingContext context, IBrush stroke, Pen pen, double cx, double cy, double s)
    {
        double p = hoverProgress;
        double tiltDeg = Lerp(0.0, -10.0, p);
        double moonScale = Lerp(1.0, 1.04, p);

        double mcx = cx - 0.5 * s;
        double mcy = cy + 0.4 * s;
        double moonR = 7.1 * s;
        double shadowR = 5.7 * s;

        var fullDisc = new EllipseGeometry(new Rect(mcx - moonR, mcy - moonR, moonR * 2, moonR * 2));
        var shadowDisc = new EllipseGeometry(new Rect(mcx + 3.8 * s - shadowR, mcy - 3.5 * s - shadowR, shadowR * 2, shadowR * 2));
        var crescent = new CombinedGeometry(GeometryCombineMode.Exclude, fullDisc, shadowDisc);

        IBrush? fill = null;
        if (stroke is ISolidColorBrush scb)
        {
            byte alpha = (byte)Math.Clamp((int)Math.Round(Lerp(0.06, 0.16, p) * 255), 0, 255);
            fill = new SolidColorBrush(Color.FromArgb(alpha, scb.Color.R, scb.Color.G, scb.Color.B));
        }

        using (context.PushTransform(Matrix.CreateTranslation(-mcx, -mcy)
                                   * Matrix.CreateScale(moonScale, moonScale)
                                   * Matrix.CreateRotation(tiltDeg * Math.PI / 180.0)
                                   * Matrix.CreateTranslation(mcx, mcy)))
        {
            context.DrawGeometry(fill, pen, crescent);
        }

        if (p > 0.01)
        {
            double t1 = Math.Clamp((p - 0.05) / 0.85, 0, 1);
            double s1 = animatingForward ? EaseOutBack(t1, 1.5) : EaseOutCubic(t1);
            DrawSparkle(context, stroke, cx + 4.3 * s, cy - 4.1 * s, 2.65 * s * Math.Max(0, s1), Lerp(-20.0, 0.0, t1), t1);

            double t2 = Math.Clamp((p - 0.22) / 0.78, 0, 1);
            double s2 = animatingForward ? EaseOutBack(t2, 1.5) : EaseOutCubic(t2);
            DrawSparkle(context, stroke, cx + 6.7 * s, cy - 1.0 * s, 1.55 * s * Math.Max(0, s2), Lerp(24.0, 0.0, t2), t2 * 0.88);
        }
    }

    private static void DrawSparkle(DrawingContext context, IBrush brush, double x, double y, double radius, double angleDeg, double opacity)
    {
        if (radius <= 0.15 || opacity <= 0.02) return;

        IBrush starBrush = brush;
        if (brush is ISolidColorBrush scb)
        {
            byte alpha = (byte)Math.Clamp((int)Math.Round(scb.Color.A * opacity), 0, 255);
            starBrush = new SolidColorBrush(Color.FromArgb(alpha, scb.Color.R, scb.Color.G, scb.Color.B));
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(0, -radius), true);
            ctx.QuadraticBezierTo(new Point(0, 0), new Point(radius, 0));
            ctx.QuadraticBezierTo(new Point(0, 0), new Point(0, radius));
            ctx.QuadraticBezierTo(new Point(0, 0), new Point(-radius, 0));
            ctx.QuadraticBezierTo(new Point(0, 0), new Point(0, -radius));
            ctx.EndFigure(true);
        }

        using (context.PushTransform(Matrix.CreateRotation(angleDeg * Math.PI / 180.0)
                                   * Matrix.CreateTranslation(x, y)))
        {
            context.DrawGeometry(starBrush, null, geo);
        }
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    private static double EaseOutCubic(double t) => 1.0 - Math.Pow(1.0 - t, 3);
    private static double EaseOutBack(double t, double overshoot = 1.4)
    {
        double c3 = overshoot + 1.0;
        double u = t - 1.0;
        return 1.0 + c3 * u * u * u + overshoot * u * u;
    }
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
