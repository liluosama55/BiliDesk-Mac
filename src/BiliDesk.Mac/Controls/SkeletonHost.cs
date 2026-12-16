using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BiliDesk.Services;

namespace BiliDesk.Mac;

internal static class VisibleAnimation
{
    internal static void Bind(Control host, DispatcherTimer timer, Func<bool> enabled)
    {
        Visual[] chain = [];
        void Sync()
        {
            if (chain.Length != 0 && enabled() && chain.All(v => v.IsVisible)) timer.Start();
            else timer.Stop();
        }
        void Changed(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.IsVisibleProperty) Sync();
        }
        host.AttachedToVisualTree += (_, _) =>
        {
            chain = host.GetVisualAncestors().Prepend(host).ToArray();
            foreach (var v in chain) v.PropertyChanged += Changed;
            SettingsStore.Instance.LayoutChanged += Sync;
            Sync();
        };
        host.DetachedFromVisualTree += (_, _) =>
        {
            foreach (var v in chain) v.PropertyChanged -= Changed;
            SettingsStore.Instance.LayoutChanged -= Sync;
            chain = [];
            timer.Stop();
        };
    }
}

internal enum SkeletonKind { Grid, List, Feed }

internal sealed class SkeletonHost : Border
{
    public bool IsActive { get => IsVisible; set => IsVisible = value; }

    public SkeletonHost(SkeletonKind kind = SkeletonKind.Grid)
    {
        IsVisible = false;
        IsHitTestVisible = false;
        static Border Block(double height, double width = double.NaN)
        {
            var b = new Border { Height = height, Width = width, CornerRadius = new(8),
                HorizontalAlignment = double.IsNaN(width) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left };
            b[!BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
            return b;
        }
        Panel panel = kind == SkeletonKind.Grid ? new CardWallPanel() : new StackPanel { Spacing = 18 };
        if (kind == SkeletonKind.Feed) panel.MaxWidth = 640;
        for (int i = 0; i < (kind == SkeletonKind.Feed ? 3 : 8); i++)
        {
            var item = new StackPanel { Spacing = 10 };
            if (kind == SkeletonKind.Feed) item.Children.Add(Block(34, 146));
            if (kind != SkeletonKind.List) item.Children.Add(Block(kind == SkeletonKind.Feed ? 176 : 130));
            item.Children.Add(Block(16));
            item.Children.Add(Block(12, 96));
            panel.Children.Add(item);
        }
        Child = panel;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) => Opacity = .74 + .24 * Math.Sin(Environment.TickCount64 / 240d);
        VisibleAnimation.Bind(this, timer, () =>
        {
            var s = SettingsStore.Instance;
            bool animate = s.SkeletonAnimationMode == "always" || (s.SkeletonAnimationMode == "follow" && !s.MacReduceMotion);
            if (!animate) Opacity = 1;
            return animate;
        });
    }
}
