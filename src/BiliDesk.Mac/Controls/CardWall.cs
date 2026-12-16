using Avalonia;
using Avalonia.Controls;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>
/// Responsive full-width card grid panel matching upstream CardWall:
/// automatically computes column count (with hysteresis) or respects SettingsStore.CardColumns (2–8),
/// stretching every card evenly across 100% of available width with zero side gaps.
/// </summary>
public sealed class CardWallPanel : Panel
{
    public double MinCardWidth { get; set; } = 228;
    public double ColumnGap { get; set; } = 16;
    public double RowGap { get; set; } = 18;
    public int MaxAutoColumns { get; set; } = 7;

    private int _lastCols;

    public CardWallPanel()
    {
        AttachedToVisualTree += (_, _) => SettingsStore.Instance.LayoutChanged += OnLayoutChanged;
        DetachedFromVisualTree += (_, _) => SettingsStore.Instance.LayoutChanged -= OnLayoutChanged;
    }

    private void OnLayoutChanged()
    {
        _lastCols = 0;
        Avalonia.Threading.Dispatcher.UIThread.Post(InvalidateMeasure);
    }

    private int ComputeColumns(double width)
    {
        if (width <= 0 || double.IsInfinity(width) || double.IsNaN(width))
            return Math.Max(1, _lastCols > 0 ? _lastCols : 4);

        int fixedCols = SettingsStore.Instance.CardColumns;
        if (fixedCols is >= 2 and <= 8)
        {
            return _lastCols = fixedCols;
        }

        // Grow at the natural breakpoint; shrink only after crossing back by 24px.
        int Fit(double w) => Math.Clamp((int)((w + ColumnGap) / (MinCardWidth + ColumnGap)), 2, Math.Max(2, MaxAutoColumns));
        return _lastCols = Math.Clamp(_lastCols, Fit(width), Fit(width + 24));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? Math.Max(600, Bounds.Width)
            : availableSize.Width;

        int cols = ComputeColumns(width);
        double cellWidth = Math.Max(0, (width - ColumnGap * (cols - 1)) / cols);

        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return new Size(width, 0);

        double totalHeight = 0;
        double rowHeight = 0;
        int col = 0;

        foreach (var child in visible)
        {
            child.Measure(new Size(cellWidth, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            col++;
            if (col == cols)
            {
                totalHeight += rowHeight + RowGap;
                rowHeight = 0;
                col = 0;
            }
        }
        if (col > 0) totalHeight += rowHeight;
        else if (totalHeight > RowGap) totalHeight -= RowGap;

        return new Size(width, Math.Max(0, totalHeight));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double width = finalSize.Width;
        int cols = ComputeColumns(width);
        double cellWidth = Math.Max(0, (width - ColumnGap * (cols - 1)) / cols);

        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return finalSize;

        double y = 0;
        int idx = 0;
        while (idx < visible.Count)
        {
            int count = Math.Min(cols, visible.Count - idx);
            double rowHeight = 0;
            for (int i = 0; i < count; i++)
                rowHeight = Math.Max(rowHeight, visible[idx + i].DesiredSize.Height);

            for (int i = 0; i < count; i++)
            {
                double x = i * (cellWidth + ColumnGap);
                visible[idx + i].Arrange(new Rect(x, y, cellWidth, rowHeight));
            }
            y += rowHeight + RowGap;
            idx += count;
        }

        return new Size(width, Math.Max(0, y - RowGap));
    }
}
