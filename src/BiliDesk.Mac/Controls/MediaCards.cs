using System.Net;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

public sealed record VideoCardActions(
    Func<VideoItem, Task> Play,
    Action<string>? OpenDetails,
    Func<VideoItem, Task>? OpenUpSpace,
    Func<VideoItem, Task>? AddWatchLater,
    Action<string>? DownloadVideo,
    Func<string, string, Task>? SaveCover,
    (string Label, Func<VideoItem, Task> Handler)? ExtraMenu = null);

/// <summary>
/// Upstream-grade borderless video card:
/// - 16:9 responsive cover (scales cleanly inside CardWallPanel)
/// - Hover zooms ONLY the cover (1.045x) and smoothly fades out cover badges
/// - Play count + Danmaku count + Duration / WatchProgress overlays
/// - Clickable UP author link + full right-click context menu
/// - Optional inline edit-mode selection bubble
/// </summary>
public sealed class VideoCardControl : Border
{
    public static Func<string, CancellationToken, Task<VideoShotInfo?>>? PreviewShotFetcher;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Bitmap> SpriteSheetCache = new(StringComparer.Ordinal);

    public VideoItem Item { get; }
    private readonly Border _coverFrame;
    private readonly Image _image;
    private readonly Image _previewImage;
    private readonly Border _previewBackdrop;
    private readonly Border _previewBar;
    private readonly Grid _badgesOverlay;
    private CancellationTokenSource? _hoverCts;
    private VideoShotInfo? _previewShot;
    private Bitmap? _previewSheet;
    private bool _pointerScrubbing;
    private int _previewFrameCount;
    private readonly Border _progressFill;
    private readonly TextBlock _titleBlock;
    private readonly TextBlock _authorBlock;
    private readonly Border _selectBubble;
    private readonly TextBlock _selectCheck;
    private readonly Border? _watchLaterBtn;
    private readonly ScaleTransform _coverScale = new(1, 1);

    private bool _selectable;
    private bool _selected;
    public event Action<VideoCardControl, bool>? SelectionToggled;

    public bool IsSelectable
    {
        get => _selectable;
        set
        {
            _selectable = value;
            _selectBubble.IsVisible = value;
            if (!value) IsSelected = false;
        }
    }

    public bool IsSelected
    {
        get => _selected;
        set
        {
            _selected = value;
            _selectBubble.Background = value ? MacTheme.BrushOf("AccentBrush") : Brush.Parse("#9912151E");
            _selectBubble.BorderBrush = value ? MacTheme.BrushOf("AccentBrush") : Brush.Parse("#CCFFFFFF");
            _selectCheck.IsVisible = value;
        }
    }

    public VideoCardControl(VideoItem item, VideoCardActions actions, CancellationToken token = default)
    {
        Item = item;
        Background = Brushes.Transparent;
        Cursor = new Cursor(StandardCursorType.Hand);

        _image = new Image
        {
            Stretch = Stretch.UniformToFill,
            RenderTransform = _coverScale,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative)
        };
        if (!SettingsStore.Instance.MacReduceMotion)
        {
            _coverScale.Transitions = new Transitions
            {
                new DoubleTransition { Property = ScaleTransform.ScaleXProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new QuadraticEaseOut() },
                new DoubleTransition { Property = ScaleTransform.ScaleYProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new QuadraticEaseOut() }
            };
        }

        // Bottom subtle scrim + play/danmaku/duration badges
        _badgesOverlay = new Grid { IsHitTestVisible = false };
        if (!SettingsStore.Instance.MacReduceMotion)
        {
            _badgesOverlay.Transitions = new Transitions
            {
                new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(130) }
            };
        }
        var scrim = new Border
        {
            Height = 46,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.Parse("#00000000"), 0),
                    new GradientStop(Color.Parse("#A6000000"), 1)
                }
            }
        };
        _badgesOverlay.Children.Add(scrim);

        var bottomRow = new DockPanel
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8, 0, 8, item.HasWatchProgress ? 9 : 7),
            LastChildFill = true
        };

        string rightBadgeText = item.IsLive ? "直播中" : (item.HasWatchProgress ? item.WatchProgressText : item.Duration);
        if (!string.IsNullOrWhiteSpace(rightBadgeText))
        {
            var rightBadge = new Border
            {
                Background = item.IsLive ? MacTheme.BrushOf("AccentBrush") : Brush.Parse("#B812151E"),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5.5, 1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = rightBadgeText, Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeight.Medium }
            };
            DockPanel.SetDock(rightBadge, Dock.Right);
            bottomRow.Children.Add(rightBadge);
        }

        var leftStats = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(item.ViewCountText))
        {
            leftStats.Children.Add(StatChip(
                "M5 3.5L13 8L5 12.5Z",
                item.IsLive ? item.ViewCountText : item.ViewCountText));
        }
        if (!item.IsLive && !string.IsNullOrWhiteSpace(item.DanmakuCountText) && item.DanmakuCountText != "0")
        {
            leftStats.Children.Add(StatChip(
                "M2.5 3.5H13.5V10.5H7.5L4.5 13V10.5H2.5Z",
                item.DanmakuCountText));
        }
        bottomRow.Children.Add(leftStats);
        _badgesOverlay.Children.Add(bottomRow);

        _progressFill = new Border
        {
            Height = 3.5,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = MacTheme.BrushOf("AccentBrush")
        };

        // Top-left selection bubble for inline Edit Mode
        _selectCheck = new TextBlock
        {
            Text = "✓",
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };
        _selectBubble = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1.8),
            BorderBrush = Brush.Parse("#CCFFFFFF"),
            Background = Brush.Parse("#9912151E"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8),
            IsVisible = false,
            Child = _selectCheck
        };

        _previewImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            IsHitTestVisible = false
        };
        _previewBackdrop = new Border
        {
            Background = Brush.Parse("#FF0B0E14"),
            IsVisible = false,
            IsHitTestVisible = false,
            Child = _previewImage
        };
        _previewBar = new Border
        {
            Height = 3,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = MacTheme.BrushOf("AccentBrush"),
            IsVisible = false,
            IsHitTestVisible = false
        };

        var coverGrid = new Grid { ClipToBounds = true };
        coverGrid[!Grid.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
        coverGrid.Children.Add(_image);
        coverGrid.Children.Add(_previewBackdrop);
        coverGrid.Children.Add(_previewBar);
        coverGrid.Children.Add(_badgesOverlay);
        if (item.HasWatchProgress)
        {
            var track = new Border
            {
                Height = 3.5,
                Background = Brush.Parse("#66000000"),
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsHitTestVisible = false,
                Child = _progressFill
            };
            coverGrid.Children.Add(track);
        }
        coverGrid.Children.Add(_selectBubble);

        if (!item.IsLive && actions.AddWatchLater is not null)
        {
            var wlIcon = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M12 6V12L16 14M21 12A9 9 0 1 1 3 12A9 9 0 0 1 21 12Z"),
                Stroke = Brushes.White,
                StrokeThickness = 1.65,
                StrokeLineCap = PenLineCap.Round,
                StrokeJoin = PenLineJoin.Round,
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var wlBtn = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(7),
                Background = Brush.Parse("#CC12151E"),
                BorderBrush = Brush.Parse("#33FFFFFF"),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(8),
                Cursor = new Cursor(StandardCursorType.Hand),
                Opacity = 0,
                IsHitTestVisible = false,
                Child = wlIcon
            };
            if (!SettingsStore.Instance.MacReduceMotion)
            {
                wlBtn.Transitions = new Transitions
                {
                    new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(130) }
                };
            }
            ToolTip.SetTip(wlBtn, "加入稍后再看");
            wlBtn.PointerEntered += (_, _) => wlBtn.Background = MacTheme.BrushOf("AccentBrush");
            wlBtn.PointerExited += (_, _) => wlBtn.Background = Brush.Parse("#CC12151E");
            bool wlBusy = false;
            wlBtn.PointerPressed += async (_, e) =>
            {
                if (!e.GetCurrentPoint(wlBtn).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                if (wlBusy) return;
                wlBusy = true;
                try
                {
                    await actions.AddWatchLater(item);
                }
                finally
                {
                    wlBusy = false;
                }
            };
            _watchLaterBtn = wlBtn;
            coverGrid.Children.Add(wlBtn);
        }

        _coverFrame = new Border
        {
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = coverGrid
        };

        var cleanTitle = WebUtility.HtmlDecode(Regex.Replace(item.Title ?? "", "<[^>]*>", ""));
        _titleBlock = new TextBlock
        {
            Text = cleanTitle,
            FontSize = 13.5,
            FontWeight = FontWeight.Medium,
            LineHeight = 19,
            Height = 38,
            MaxLines = 2,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 8, 2, 0)
        };
        _titleBlock[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
        _titleBlock.PointerEntered += (_, _) => _titleBlock.Foreground = MacTheme.BrushOf("AccentBrush");
        _titleBlock.PointerExited += (_, _) => _titleBlock[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");

        var authorRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Margin = new Thickness(2, 4, 2, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        _authorBlock = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(item.Author) ? "未知 UP" : item.Author,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        _authorBlock[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        _authorBlock.PointerEntered += (_, _) => _authorBlock.Foreground = MacTheme.BrushOf("AccentBrush");
        _authorBlock.PointerExited += (_, _) => _authorBlock[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        _authorBlock.PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(_authorBlock).Properties.IsLeftButtonPressed) return;
            if (_selectable) return;
            e.Handled = true;
            if (actions.OpenUpSpace is not null) await actions.OpenUpSpace(item);
        };
        authorRow.Children.Add(_authorBlock);

        string dateMeta = !string.IsNullOrWhiteSpace(item.ViewTimeText)
            ? item.ViewTimeText
            : item.PubdateText;
        if (!string.IsNullOrWhiteSpace(dateMeta))
        {
            var dotDate = new TextBlock
            {
                Text = "· " + dateMeta,
                FontSize = 11.5,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            dotDate[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
            dotDate.Opacity = 0.85;
            authorRow.Children.Add(dotDate);
        }

        var stack = new StackPanel { Orientation = Orientation.Vertical };
        stack.Children.Add(_coverFrame);
        stack.Children.Add(_titleBlock);
        stack.Children.Add(authorRow);
        Child = stack;

        ToolTip.SetTip(this, cleanTitle);

        // Hover: zoom cover + fade cover badges + show Watch Later quick button + silent frame preview
        PointerEntered += (_, _) =>
        {
            if (!SettingsStore.Instance.MacReduceMotion)
            {
                _coverScale.ScaleX = 1.045;
                _coverScale.ScaleY = 1.045;
                _badgesOverlay.Opacity = 0;
            }
            if (_watchLaterBtn is not null && !_selectable)
            {
                _watchLaterBtn.Opacity = 1;
                _watchLaterBtn.IsHitTestVisible = true;
            }
            if (SettingsStore.Instance.EnableHoverPreview && !item.IsLive && !_selectable && !string.IsNullOrWhiteSpace(item.Bvid) && PreviewShotFetcher is not null)
            {
                StartHoverPreview(item.Bvid);
            }
        };
        PointerMoved += (_, e) =>
        {
            if (SettingsStore.Instance.EnableHoverPreview && _previewImage.IsVisible && _previewShot is not null && _previewSheet is not null && _previewFrameCount > 0 && _coverFrame.Bounds.Width > 10)
            {
                var pt = e.GetPosition(_coverFrame);
                if (pt.Y >= 0 && pt.Y <= _coverFrame.Bounds.Height)
                {
                    _pointerScrubbing = true;
                    double ratio = Math.Clamp(pt.X / _coverFrame.Bounds.Width, 0.0, 0.999);
                    int frameIdx = Math.Clamp((int)(ratio * _previewFrameCount), 0, _previewFrameCount - 1);
                    ShowPreviewFrame(frameIdx, ratio);
                }
            }
        };
        PointerExited += (_, _) =>
        {
            StopHoverPreview();
            _coverScale.ScaleX = 1.0;
            _coverScale.ScaleY = 1.0;
            _badgesOverlay.Opacity = 1;
            if (_watchLaterBtn is not null)
            {
                _watchLaterBtn.Opacity = 0;
                _watchLaterBtn.IsHitTestVisible = false;
            }
        };
        DetachedFromVisualTree += (_, _) => StopHoverPreview();

        // Click card → toggle selection (in edit mode) OR play video
        PointerPressed += async (_, e) =>
        {
            if (e.Handled) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            if (_selectable)
            {
                IsSelected = !IsSelected;
                SelectionToggled?.Invoke(this, IsSelected);
                e.Handled = true;
                return;
            }
            await actions.Play(item);
        };

        // Full context menu matching upstream
        var menuItems = new List<MenuItem>();
        if (!item.IsLive && actions.OpenDetails is not null)
        {
            var m = new MenuItem { Header = "详情 / 评论 / 互动" };
            m.Click += (_, _) => actions.OpenDetails(item.Bvid);
            menuItems.Add(m);
        }
        if (!item.IsLive && actions.AddWatchLater is not null)
        {
            var m = new MenuItem { Header = "加入稍后再看" };
            m.Click += async (_, _) => await actions.AddWatchLater(item);
            menuItems.Add(m);
        }
        if (!item.IsLive && actions.DownloadVideo is not null)
        {
            var m = new MenuItem { Header = "下载视频到本地" };
            m.Click += (_, _) => actions.DownloadVideo(item.Bvid);
            menuItems.Add(m);
        }
        if (actions.SaveCover is not null && !string.IsNullOrWhiteSpace(item.Cover))
        {
            var m = new MenuItem { Header = "下载封面到本地" };
            m.Click += async (_, _) => await actions.SaveCover(item.Cover, cleanTitle);
            menuItems.Add(m);
        }
        if (actions.OpenUpSpace is not null && (item.OwnerMid > 0 || !item.IsLive))
        {
            var m = new MenuItem { Header = "打开 UP 主空间" };
            m.Click += async (_, _) => await actions.OpenUpSpace(item);
            menuItems.Add(m);
        }
        if (actions.ExtraMenu is { } extra)
        {
            var m = new MenuItem { Header = extra.Label };
            m.Click += async (_, _) => await extra.Handler(item);
            menuItems.Add(m);
        }
        if (menuItems.Count > 0)
            ContextMenu = new ContextMenu { ItemsSource = menuItems };

        _ = CoverLoader.LoadAsync(item.Cover, _image, decodeWidth: 520, token: token);
    }

    private static StackPanel StatChip(string iconGeom, string text)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(iconGeom),
            Fill = Brushes.Transparent,
            Stroke = Brushes.White,
            StrokeThickness = 1.35,
            Width = 11.5,
            Height = 11.5,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        });
        row.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center
        });
        return row;
    }

    private void StartHoverPreview(string bvid)
    {
        StopHoverPreview();
        var cts = new CancellationTokenSource();
        _hoverCts = cts;
        SettingsStore.Instance.HoverPreviewDisabled += StopHoverPreview;
        var ct = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(420, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !SettingsStore.Instance.EnableHoverPreview || PreviewShotFetcher is null) return;
                var shot = _previewShot ?? await PreviewShotFetcher(bvid, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || shot is null || !shot.IsUsable || shot.ImageUrls.Count == 0) return;

                string sheetUrl = shot.ImageUrls[0];
                Bitmap? sheet = _previewSheet;
                if (sheet is null && !SpriteSheetCache.TryGetValue(sheetUrl, out sheet))
                {
                    var bytes = await CoverLoader.FetchRawBytesAsync(sheetUrl, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested || bytes is null || bytes.Length == 0) return;
                    using var ms = new MemoryStream(bytes);
                    sheet = new Bitmap(ms);
                    if (SpriteSheetCache.Count >= 32) SpriteSheetCache.Clear();
                    SpriteSheetCache[sheetUrl] = sheet;
                }
                if (ct.IsCancellationRequested || sheet is null) return;

                int cols = Math.Max(1, shot.XLen);
                int rows = Math.Max(1, shot.YLen);
                int xSize = Math.Max(1, shot.XSize);
                int ySize = Math.Max(1, shot.YSize);
                int maxColsByPx = Math.Max(1, sheet.PixelSize.Width / xSize);
                int maxRowsByPx = Math.Max(1, sheet.PixelSize.Height / ySize);
                int usableCols = Math.Min(cols, maxColsByPx);
                int usableRows = Math.Min(rows, maxRowsByPx);
                int maxFrames = usableCols * usableRows;
                int count = shot.IndexSeconds.Count > 0 ? Math.Min(shot.IndexSeconds.Count, maxFrames) : maxFrames;
                if (count <= 0) return;

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested) return;
                    _previewShot = shot;
                    _previewSheet = sheet;
                    _previewFrameCount = count;
                    _pointerScrubbing = false;
                    _previewBackdrop.IsVisible = true;
                    _previewImage.IsVisible = true;
                    _previewBar.IsVisible = true;
                    ShowPreviewFrame(0, 0.05);
                });

                int idx = 1;
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(650, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) break;
                    int next = idx % count;
                    idx++;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested || _pointerScrubbing || !_previewImage.IsVisible) return;
                        double ratio = count > 1 ? (double)next / (count - 1) : 1.0;
                        ShowPreviewFrame(next, Math.Max(0.05, ratio));
                    });
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    private void ShowPreviewFrame(int frameIndex, double progressRatio)
    {
        if (_previewShot is null || _previewSheet is null) return;
        int cols = Math.Max(1, _previewShot.XLen);
        int xSize = Math.Max(1, _previewShot.XSize);
        int ySize = Math.Max(1, _previewShot.YSize);
        int col = frameIndex % cols;
        int row = frameIndex / cols;
        int px = col * xSize;
        int py = row * ySize;
        if (px + xSize > _previewSheet.PixelSize.Width || py + ySize > _previewSheet.PixelSize.Height) return;
        _previewImage.Source = new CroppedBitmap(_previewSheet, new PixelRect(px, py, xSize, ySize));
        double w = _coverFrame.Bounds.Width > 0 ? _coverFrame.Bounds.Width : _coverFrame.Width;
        if (w > 0) _previewBar.Width = Math.Max(6, Math.Round(w * Math.Clamp(progressRatio, 0, 1)));
    }

    private void StopHoverPreview()
    {
        if (_hoverCts is not null)
        {
            SettingsStore.Instance.HoverPreviewDisabled -= StopHoverPreview;
            try { _hoverCts.Cancel(); } catch { }
            _hoverCts.Dispose();
            _hoverCts = null;
        }
        _pointerScrubbing = false;
        _previewBackdrop.IsVisible = false;
        _previewImage.IsVisible = false;
        _previewImage.Source = null;
        _previewBar.IsVisible = false;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0 ? 240 : availableSize.Width;
        double h = Math.Round(w * 9.0 / 16.0);
        _coverFrame.Width = w;
        _coverFrame.Height = h;
        if (Item.HasWatchProgress)
            _progressFill.Width = Math.Max(4, Math.Round(w * Item.WatchProgressRatio));
        return base.MeasureOverride(new Size(w, availableSize.Height));
    }
}

/// <summary>3:4 portrait Bangumi poster card matching upstream BangumiCard.</summary>
public sealed class BangumiCardControl : Border
{
    private readonly Border _coverFrame;
    private readonly Image _image;
    private readonly Grid _badgesOverlay;
    private readonly ScaleTransform _coverScale = new(1, 1);

    public BangumiCardControl(BangumiItem item, Func<BangumiItem, Task> onOpen, Func<string, string, Task>? saveCover = null, CancellationToken token = default)
    {
        Background = Brushes.Transparent;
        Cursor = new Cursor(StandardCursorType.Hand);

        _image = new Image
        {
            Stretch = Stretch.UniformToFill,
            RenderTransform = _coverScale,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative)
        };
        if (!SettingsStore.Instance.MacReduceMotion)
        {
            _coverScale.Transitions = new Transitions
            {
                new DoubleTransition { Property = ScaleTransform.ScaleXProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new QuadraticEaseOut() },
                new DoubleTransition { Property = ScaleTransform.ScaleYProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new QuadraticEaseOut() }
            };
        }

        _badgesOverlay = new Grid { IsHitTestVisible = false };
        if (!SettingsStore.Instance.MacReduceMotion)
        {
            _badgesOverlay.Transitions = new Transitions
            {
                new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(130) }
            };
        }

        var scrim = new Border
        {
            Height = 44,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.Parse("#00000000"), 0),
                    new GradientStop(Color.Parse("#B0000000"), 1)
                }
            }
        };
        _badgesOverlay.Children.Add(scrim);

        if (!string.IsNullOrWhiteSpace(item.Badge))
        {
            IBrush badgeBg = MacTheme.BrushOf("AccentBrush");
            if (!string.IsNullOrWhiteSpace(item.BadgeColor) && Color.TryParse(item.BadgeColor, out var c))
                badgeBg = new SolidColorBrush(c);
            var topBadge = new Border
            {
                Background = badgeBg,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2),
                Margin = new Thickness(7),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock { Text = item.Badge, Foreground = Brushes.White, FontSize = 10.5, FontWeight = FontWeight.SemiBold }
            };
            _badgesOverlay.Children.Add(topBadge);
        }

        var bottomRow = new DockPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 8, 7) };
        if (!string.IsNullOrWhiteSpace(item.IndexShow))
        {
            var ep = new TextBlock { Text = item.IndexShow, Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeight.Medium };
            DockPanel.SetDock(ep, Dock.Right);
            bottomRow.Children.Add(ep);
        }
        if (!string.IsNullOrWhiteSpace(item.SeasonTypeText))
        {
            bottomRow.Children.Add(new TextBlock { Text = item.SeasonTypeText, Foreground = Brush.Parse("#E6FFFFFF"), FontSize = 11 });
        }
        _badgesOverlay.Children.Add(bottomRow);

        var coverGrid = new Grid { ClipToBounds = true };
        coverGrid[!Grid.BackgroundProperty] = new DynamicResourceExtension("PlaceholderBrush");
        coverGrid.Children.Add(_image);
        coverGrid.Children.Add(_badgesOverlay);

        _coverFrame = new Border
        {
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = coverGrid
        };

        var title = new TextBlock
        {
            Text = item.Title,
            FontSize = 13.5,
            FontWeight = FontWeight.Medium,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 8, 2, 0)
        };
        title[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");

        var sub = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(item.CardSubText) ? item.SeasonTypeText : item.CardSubText,
            FontSize = 11.5,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 3, 2, 0)
        };
        sub[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");

        var stack = new StackPanel();
        stack.Children.Add(_coverFrame);
        stack.Children.Add(title);
        stack.Children.Add(sub);
        Child = stack;

        ToolTip.SetTip(this, item.Title);

        PointerEntered += (_, _) =>
        {
            if (!SettingsStore.Instance.MacReduceMotion)
            {
                _coverScale.ScaleX = 1.045;
                _coverScale.ScaleY = 1.045;
                _badgesOverlay.Opacity = 0;
            }
            title.Foreground = MacTheme.BrushOf("AccentBrush");
        };
        PointerExited += (_, _) =>
        {
            _coverScale.ScaleX = 1.0;
            _coverScale.ScaleY = 1.0;
            _badgesOverlay.Opacity = 1;
            title[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HeadingBrush");
        };
        PointerPressed += async (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            await onOpen(item);
        };

        if (saveCover is not null && !string.IsNullOrWhiteSpace(item.Cover))
        {
            var m = new MenuItem { Header = "下载封面到本地" };
            m.Click += async (_, _) => await saveCover(item.Cover, item.Title);
            ContextMenu = new ContextMenu { ItemsSource = new[] { m } };
        }

        _ = CoverLoader.LoadAsync(item.Cover, _image, decodeWidth: 360, token: token);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0 ? 185 : availableSize.Width;
        double h = Math.Round(w * 4.0 / 3.0);
        _coverFrame.Width = w;
        _coverFrame.Height = h;
        return base.MeasureOverride(new Size(w, availableSize.Height));
    }
}
