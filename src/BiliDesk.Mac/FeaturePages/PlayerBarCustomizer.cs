using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BiliDesk.Models;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>
/// Interactive bottom player bar customizer with 1:1 live preview, in-app floating icon ghost drag,
/// zero-jitter overlay insertion indicator, center Chinese-label toggle, and button fine-tuning.
/// </summary>
internal static class PlayerBarCustomizer
{
    private sealed record ItemMeta(
        string Id,
        string Name,
        string Icon,
        string CenterLabel,
        string RightLabel,
        bool HasIconToggle,
        bool DefaultInRight);

    private static readonly ItemMeta[] Catalog =
    [
        new("danmaku_toggle", "弹幕开关", "💬", "弹幕", "弹幕", true, false),
        new("danmaku_settings", "弹幕设置", "⚙", "弹幕设置", "", true, false),
        new("danmaku_input", "弹幕输入框", "✎", "发个友善的弹幕…", "发个友善的弹幕…", false, false),
        new("listen", "听视频", "🎧", "听视频", "听视频", true, false),
        new("episodes", "选集", "☰", "选集", "选集", true, false),
        new("details", "简介", "ⓘ", "简介", "简介", true, false),
        new("comments", "评论", "💭", "评论", "评论", true, false),
        new("sleep_timer", "定时停止", "⏱", "定时", "", true, false),
        new("rotate", "画面旋转", "↻", "旋转", "", true, false),
        new("quality", "画质", "HD", "1080P", "1080P", false, true),
        new("rate", "倍速", "1×", "倍速", "倍速", false, true),
        new("subtitle", "字幕", "▤", "字幕", "字幕", true, true),
        new("chapter", "章节", "≡", "章节", "章节", true, true),
        new("volume", "音量", "🔊", "音量", "", false, true),
        new("pin", "窗口置顶", "📌", "置顶", "", true, true),
        new("fullscreen", "全屏", "⛶", "全屏", "", true, true),
    ];

    private static readonly ItemMeta[] ClassicCatalog =
    [
        new("episodes", "选集", "☰", "选集", "选集", true, false),
        new("next", "下一集", "⏭", "下一集", "", true, false),
        new("quality", "画质", "HD", "1080P", "1080P", false, false),
        new("rate", "倍速", "1×", "倍速", "倍速", false, false),
        new("listen", "听视频", "🎧", "听视频", "听视频", true, false),
        new("subtitle", "字幕", "▤", "字幕", "字幕", true, false),
        new("chapter", "章节", "≡", "章节", "章节", true, false),
        new("danmaku_toggle", "弹幕开关", "💬", "弹幕", "弹幕", true, false),
        new("danmaku_settings", "弹幕设置", "⚙", "弹幕设置", "", true, false),
        new("danmaku_input", "弹幕输入框", "✎", "发条弹幕…", "发条弹幕…", false, false),
        new("details", "简介", "ⓘ", "简介", "简介", true, false),
        new("comments", "评论", "💭", "评论", "评论", true, false),
        new("sleep_timer", "定时停止", "⏱", "定时", "", true, false),
        new("rotate", "画面旋转", "↻", "旋转", "", true, false),
        new("pin", "窗口置顶", "📌", "置顶", "", true, false),
        new("fullscreen", "全屏", "⛶", "全屏", "", true, false),
    ];

    private static readonly Dictionary<string, ItemMeta> CatalogMap =
        Catalog.ToDictionary(x => x.Id, StringComparer.Ordinal);

    private static readonly Dictionary<string, ItemMeta> ClassicCatalogMap =
        ClassicCatalog.ToDictionary(x => x.Id, StringComparer.Ordinal);

    private static TextBlock Label(string text, double size = 13.5, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap,
        Opacity = bold ? 1.0 : 0.82
    };

    private static Border SectionCard(string heading, params Control[] rows)
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(Label(heading, 15.5, true));
        foreach (var r in rows) stack.Children.Add(r);
        var card = new Border { Child = stack, Padding = new Thickness(18, 16) };
        card.Classes.Add("glass-panel");
        return card;
    }

    private static Control CreateHorizontalScrollHost(Control content, HorizontalAlignment scrollHorizontalAlignment = HorizontalAlignment.Stretch)
    {
        var scroll = new ScrollViewer
        {
            Content = content,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = scrollHorizontalAlignment
        };

        Button MakeArrow(string glyph, string tip)
        {
            var btn = new Button
            {
                Content = new TextBlock
                {
                    Text = glyph,
                    FontSize = 13,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, -1, 0, 0)
                },
                Width = 18,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255)),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = new Cursor(StandardCursorType.Hand),
                IsVisible = false
            };
            ToolTip.SetTip(btn, tip);
            return btn;
        }

        var leftBtn = MakeArrow("‹", "向左滚动");
        var rightBtn = MakeArrow("›", "向右滚动");

        void SyncArrows()
        {
            double maxOffset = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
            leftBtn.IsVisible = maxOffset > 1 && scroll.Offset.X > 1;
            rightBtn.IsVisible = maxOffset > 1 && scroll.Offset.X < maxOffset - 1;
        }

        leftBtn.Click += (_, _) =>
        {
            double maxOffset = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
            scroll.Offset = new Vector(Math.Clamp(scroll.Offset.X - 120, 0, maxOffset), 0);
            SyncArrows();
        };
        rightBtn.Click += (_, _) =>
        {
            double maxOffset = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
            scroll.Offset = new Vector(Math.Clamp(scroll.Offset.X + 120, 0, maxOffset), 0);
            SyncArrows();
        };

        scroll.ScrollChanged += (_, _) => SyncArrows();
        scroll.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ExtentProperty ||
                e.Property == ScrollViewer.ViewportProperty ||
                e.Property == ScrollViewer.OffsetProperty)
            {
                SyncArrows();
            }
        };
        scroll.PointerWheelChanged += (_, e) =>
        {
            double maxOffset = Math.Max(0, scroll.Extent.Width - scroll.Viewport.Width);
            if (maxOffset <= 1) return;
            double delta = Math.Abs(e.Delta.X) > 0.001
                ? -e.Delta.X * 48
                : (e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -e.Delta.Y * 48 : 0);
            if (Math.Abs(delta) > 0.001)
            {
                scroll.Offset = new Vector(Math.Clamp(scroll.Offset.X + delta, 0, maxOffset), 0);
                SyncArrows();
                e.Handled = true;
            }
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center
        };
        leftBtn.Margin = new Thickness(0, 0, 4, 0);
        rightBtn.Margin = new Thickness(4, 0, 0, 0);
        Grid.SetColumn(leftBtn, 0);
        Grid.SetColumn(scroll, 1);
        Grid.SetColumn(rightBtn, 2);
        grid.Children.Add(leftBtn);
        grid.Children.Add(scroll);
        grid.Children.Add(rightBtn);
        return grid;
    }

    public static Control CreateCard(SettingsStore s, Action<string>? toast)
    {
        var (centerItems, rightItems) = PlayerBarDefaults.Sanitize(s.PlayerBarCenterItems, s.PlayerBarRightItems);
        bool showCenterLabels = s.PlayerBarShowCenterLabels;
        string? selectedId = centerItems.FirstOrDefault() ?? rightItems.FirstOrDefault();

        // In-app drag session state (no OS file drag!)
        string? draggingId = null;
        Border? draggingSourceChip = null;
        Border? ghostChip = null;
        bool? pendingTargetRightZone = null;
        int pendingInsertIndex = -1;

        var pinkBrush = new SolidColorBrush(Color.Parse("#FB7299"));
        var pinkSoftBrush = new SolidColorBrush(Color.FromArgb(56, 251, 114, 153));
        var white92 = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255));
        var white65 = new SolidColorBrush(Color.FromArgb(165, 255, 255, 255));
        var white16 = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));

        var countBadge = new TextBlock
        {
            FontSize = 11.5,
            Foreground = white65,
            VerticalAlignment = VerticalAlignment.Center
        };

        var centerStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var centerScrollHost = CreateHorizontalScrollHost(centerStack);
        var centerDropZone = new Border
        {
            Child = centerScrollHost,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Padding = new Thickness(6, 2),
            Margin = new Thickness(8, 0),
            MinHeight = 32,
            VerticalAlignment = VerticalAlignment.Center
        };

        var rightStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center
        };
        var rightScrollHost = CreateHorizontalScrollHost(rightStack, HorizontalAlignment.Left);
        var rightDropZone = new Border
        {
            Child = rightScrollHost,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 2),
            MinHeight = 32,
            MaxWidth = 360,
            VerticalAlignment = VerticalAlignment.Center
        };

        // Dedicated overlay Canvas for floating ghost icon + zero-jitter insertion indicator line
        var dragOverlayCanvas = new Canvas
        {
            IsHitTestVisible = false,
            ClipToBounds = false
        };
        var insertionBar = new Border
        {
            Width = 2.5,
            Height = 24,
            CornerRadius = new CornerRadius(1.25),
            Background = pinkBrush,
            IsVisible = false,
            IsHitTestVisible = false,
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 6, Color = Color.FromArgb(180, 251, 114, 153) })
        };
        dragOverlayCanvas.Children.Add(insertionBar);

        var showLabelsToggle = new ToggleSwitch
        {
            IsChecked = showCenterLabels,
            OnContent = "开",
            OffContent = "关",
            VerticalAlignment = VerticalAlignment.Center
        };

        var selectionLabel = Label("点击预览栏中的任意功能，可用按钮微调或直接拖拽图标排序", 12);
        var moveLeftBtn = new Button { Content = "← 左移", Padding = new Thickness(10, 4), FontSize = 12 };
        var moveRightBtn = new Button { Content = "右移 →", Padding = new Thickness(10, 4), FontSize = 12 };
        var swapZoneBtn = new Button { Content = "移到右侧", Padding = new Thickness(10, 4), FontSize = 12 };
        var hideBtn = new Button { Content = "隐藏", Padding = new Thickness(10, 4), FontSize = 12 };
        var resetBtn = new Button { Content = "恢复默认", Padding = new Thickness(10, 4), FontSize = 12 };
        foreach (var b in new[] { moveLeftBtn, moveRightBtn, swapZoneBtn, hideBtn, resetBtn })
            b.Classes.Add("glass-chip");

        var togglePool = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };

        void Persist()
        {
            var (c, r) = PlayerBarDefaults.Sanitize(centerItems, rightItems);
            centerItems = c;
            rightItems = r;
            s.PlayerBarCenterItems = new List<string>(centerItems);
            s.PlayerBarRightItems = new List<string>(rightItems);
            s.PlayerBarShowCenterLabels = showCenterLabels;
            s.SaveDebounced();
        }

        bool IsShowingChineseText(ItemMeta meta, bool inRightZone)
        {
            if (!meta.HasIconToggle) return true;
            if (!inRightZone) return showCenterLabels;
            return !string.IsNullOrEmpty(meta.RightLabel);
        }

        Control BuildPreviewVisual(ItemMeta meta, bool inRightZone)
        {
            bool withText = IsShowingChineseText(meta, inRightZone);
            if (meta.Id == "danmaku_toggle")
            {
                return new Border
                {
                    Background = pinkSoftBrush,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(withText ? 7 : 6, 3),
                    Child = new TextBlock
                    {
                        Text = withText ? $"{meta.Icon} {meta.CenterLabel}" : meta.Icon,
                        FontSize = 11.5,
                        FontWeight = FontWeight.Medium,
                        Foreground = pinkBrush
                    }
                };
            }
            if (meta.Id == "danmaku_input")
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new Border
                {
                    Background = white16,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(52, 255, 255, 255)),
                    BorderThickness = new Thickness(0.75),
                    CornerRadius = new CornerRadius(11),
                    Padding = new Thickness(9, 3),
                    Child = new TextBlock { Text = "发个友善的弹幕…", FontSize = 11, Foreground = white65 }
                });
                row.Children.Add(new Border
                {
                    Background = pinkBrush,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(8, 3),
                    Child = new TextBlock { Text = "发送", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White }
                });
                return row;
            }
            if (meta.Id == "volume")
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new TextBlock { Text = "🔊", FontSize = 12, Foreground = white92, VerticalAlignment = VerticalAlignment.Center });
                var track = new Grid { Width = 38, Height = 12, VerticalAlignment = VerticalAlignment.Center };
                track.Children.Add(new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = white16, VerticalAlignment = VerticalAlignment.Center });
                track.Children.Add(new Border { Width = 22, Height = 3, CornerRadius = new CornerRadius(1.5), Background = pinkBrush, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center });
                track.Children.Add(new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Brushes.White, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(18, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(track);
                return row;
            }
            string display;
            if (!meta.HasIconToggle)
            {
                display = inRightZone ? meta.RightLabel : meta.CenterLabel;
            }
            else if (withText)
            {
                string text = inRightZone ? meta.RightLabel : meta.CenterLabel;
                display = string.IsNullOrEmpty(text) ? meta.Icon : $"{meta.Icon} {text}";
            }
            else
            {
                display = meta.Icon;
            }
            return new TextBlock
            {
                Text = display,
                FontSize = 11.5,
                FontWeight = FontWeight.Medium,
                Foreground = white92,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 2)
            };
        }

        void ClearDragVisuals()
        {
            if (ghostChip is not null)
            {
                dragOverlayCanvas.Children.Remove(ghostChip);
                ghostChip = null;
            }
            if (draggingSourceChip is not null)
            {
                draggingSourceChip.Opacity = 1.0;
                draggingSourceChip = null;
            }
            insertionBar.IsVisible = false;
            centerDropZone.BorderBrush = Brushes.Transparent;
            centerDropZone.Background = Brushes.Transparent;
            rightDropZone.BorderBrush = Brushes.Transparent;
            rightDropZone.Background = Brushes.Transparent;
            draggingId = null;
            pendingTargetRightZone = null;
            pendingInsertIndex = -1;
        }

        void UpdateDragFeedback(Point ptInOverlay)
        {
            if (ghostChip is not null)
            {
                double gw = ghostChip.Bounds.Width > 0 ? ghostChip.Bounds.Width : 34;
                double gh = ghostChip.Bounds.Height > 0 ? ghostChip.Bounds.Height : 26;
                Canvas.SetLeft(ghostChip, ptInOverlay.X - gw / 2);
                Canvas.SetTop(ghostChip, ptInOverlay.Y - gh / 2);
            }

            Rect? ZoneRect(Border zone)
            {
                var tl = zone.TranslatePoint(new Point(0, 0), dragOverlayCanvas);
                return tl.HasValue ? new Rect(tl.Value, zone.Bounds.Size) : null;
            }

            var cRect = ZoneRect(centerDropZone);
            var rRect = ZoneRect(rightDropZone);
            bool? hitRight = null;
            if (cRect.HasValue && cRect.Value.Inflate(10).Contains(ptInOverlay)) hitRight = false;
            else if (rRect.HasValue && rRect.Value.Inflate(10).Contains(ptInOverlay)) hitRight = true;

            centerDropZone.BorderBrush = hitRight == false ? pinkBrush : Brushes.Transparent;
            centerDropZone.Background = hitRight == false ? new SolidColorBrush(Color.FromArgb(24, 251, 114, 153)) : Brushes.Transparent;
            rightDropZone.BorderBrush = hitRight == true ? pinkBrush : Brushes.Transparent;
            rightDropZone.Background = hitRight == true ? new SolidColorBrush(Color.FromArgb(24, 251, 114, 153)) : Brushes.Transparent;

            if (hitRight is null)
            {
                pendingTargetRightZone = null;
                pendingInsertIndex = -1;
                insertionBar.IsVisible = false;
                return;
            }

            bool isRight = hitRight.Value;
            var stack = isRight ? rightStack : centerStack;
            var list = isRight ? rightItems : centerItems;
            var zoneRect = isRight ? rRect!.Value : cRect!.Value;

            int insertIdx = list.Count;
            double barX = zoneRect.X + zoneRect.Width / 2;
            double barY = zoneRect.Y + (zoneRect.Height - insertionBar.Height) / 2;

            if (list.Count > 0 && stack.Children.Count == list.Count)
            {
                insertIdx = 0;
                double firstLeft = zoneRect.X + 6;
                double lastRight = zoneRect.Right - 6;
                for (int i = 0; i < stack.Children.Count; i++)
                {
                    var child = stack.Children[i];
                    var cPos = child.TranslatePoint(new Point(0, 0), dragOverlayCanvas);
                    if (!cPos.HasValue) continue;
                    double cLeft = cPos.Value.X;
                    double cRight = cLeft + child.Bounds.Width;
                    if (i == 0) firstLeft = cLeft;
                    lastRight = cRight;
                    if (ptInOverlay.X > (cLeft + cRight) / 2)
                    {
                        insertIdx = i + 1;
                    }
                }

                if (insertIdx == 0)
                {
                    barX = firstLeft - 3;
                }
                else if (insertIdx >= stack.Children.Count)
                {
                    barX = lastRight + 2;
                }
                else
                {
                    var prevPos = stack.Children[insertIdx - 1].TranslatePoint(new Point(0, 0), dragOverlayCanvas);
                    var nextPos = stack.Children[insertIdx].TranslatePoint(new Point(0, 0), dragOverlayCanvas);
                    if (prevPos.HasValue && nextPos.HasValue)
                    {
                        double prevRight = prevPos.Value.X + stack.Children[insertIdx - 1].Bounds.Width;
                        barX = (prevRight + nextPos.Value.X) / 2 - 1;
                    }
                }
                // Clamp insertion bar inside the visible zone viewport
                barX = Math.Clamp(barX, zoneRect.X + 2, zoneRect.Right - 4);
            }

            pendingTargetRightZone = isRight;
            pendingInsertIndex = insertIdx;
            Canvas.SetLeft(insertionBar, barX);
            Canvas.SetTop(insertionBar, barY);
            insertionBar.IsVisible = true;
        }

        Action? rebuildRef = null;

        void MoveItem(string id, bool toRightZone, int? targetIndex = null)
        {
            var dest = toRightZone ? rightItems : centerItems;
            int oldIdx = dest.IndexOf(id);
            int idx = targetIndex ?? dest.Count;
            if (oldIdx >= 0 && oldIdx < idx) idx--;
            centerItems.Remove(id);
            rightItems.Remove(id);
            idx = Math.Clamp(idx, 0, dest.Count);
            dest.Insert(idx, id);
            selectedId = id;
            Persist();
            rebuildRef?.Invoke();
        }

        Border MakeInteractiveChip(string id, bool inRightZone)
        {
            var meta = CatalogMap[id];
            bool isSelected = selectedId == id;
            bool showingText = IsShowingChineseText(meta, inRightZone);
            var chip = new Border
            {
                Child = BuildPreviewVisual(meta, inRightZone),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(4, 2),
                Background = isSelected ? new SolidColorBrush(Color.FromArgb(46, 251, 114, 153)) : Brushes.Transparent,
                BorderBrush = isSelected ? pinkBrush : Brushes.Transparent,
                BorderThickness = new Thickness(1.25), // NEVER mutated during drag -> 0px jitter!
                Cursor = new Cursor(StandardCursorType.Hand),
                VerticalAlignment = VerticalAlignment.Center
            };
            // Only show Chinese hover tooltip when Chinese text is NOT displayed beside the icon
            if (!showingText)
                ToolTip.SetTip(chip, meta.Name);

            Point? pressPosInOverlay = null;
            bool dragActive = false;

            chip.PointerPressed += (_, e) =>
            {
                if (draggingId is not null || !e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) return;
                pressPosInOverlay = e.GetPosition(dragOverlayCanvas);
                dragActive = false;
                e.Pointer.Capture(chip);
                e.Handled = true;
            };

            chip.PointerMoved += (_, e) =>
            {
                if (pressPosInOverlay is null) return;
                var cur = e.GetPosition(dragOverlayCanvas);
                if (!dragActive)
                {
                    if (!e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) { pressPosInOverlay = null; return; }
                    var delta = cur - pressPosInOverlay.Value;
                    if (Math.Abs(delta.X) < 5 && Math.Abs(delta.Y) < 5) return;

                    dragActive = true;
                    draggingId = id;
                    draggingSourceChip = chip;
                    chip.Opacity = 0.32;

                    // Floating icon/chip ghost directly under the cursor (zero OS file icon!)
                    ghostChip = new Border
                    {
                        Child = BuildPreviewVisual(meta, inRightZone),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(6, 3),
                        Background = new SolidColorBrush(Color.FromArgb(228, 28, 32, 44)),
                        BorderBrush = pinkBrush,
                        BorderThickness = new Thickness(1.25),
                        IsHitTestVisible = false,
                        Opacity = 0.94,
                        BoxShadow = new BoxShadows(new BoxShadow { Blur = 12, OffsetY = 3, Color = Color.FromArgb(160, 0, 0, 0) })
                    };
                    dragOverlayCanvas.Children.Add(ghostChip);
                    ghostChip.Measure(Size.Infinity);
                    ghostChip.Arrange(new Rect(ghostChip.DesiredSize));
                }
                UpdateDragFeedback(cur);
                e.Handled = true;
            };

            void FinishPointer(IPointer? pointer, bool commit)
            {
                bool wasDrag = dragActive && draggingId is not null;
                bool wasClick = !wasDrag && pressPosInOverlay is not null && commit;
                string? movedId = draggingId;
                bool? destRight = pendingTargetRightZone;
                int destIdx = pendingInsertIndex;

                // Clear state BEFORE releasing pointer capture, because Capture(null) synchronously raises PointerCaptureLost!
                pressPosInOverlay = null;
                dragActive = false;
                if (wasDrag) ClearDragVisuals();
                pointer?.Capture(null);

                if (wasDrag && movedId is not null)
                {
                    if (commit && destRight.HasValue && destIdx >= 0)
                    {
                        MoveItem(movedId, destRight.Value, destIdx);
                    }
                    return;
                }
                if (wasClick)
                {
                    selectedId = id;
                    rebuildRef?.Invoke();
                }
            }

            chip.PointerReleased += (_, e) =>
            {
                FinishPointer(e.Pointer, commit: true);
                e.Handled = true;
            };

            chip.PointerCaptureLost += (_, _) =>
            {
                if (pressPosInOverlay is not null || dragActive)
                    FinishPointer(null, commit: false);
            };

            return chip;
        }

        void Rebuild()
        {
            ClearDragVisuals();

            centerStack.Children.Clear();
            if (centerItems.Count == 0)
            {
                centerStack.Children.Add(new Border
                {
                    BorderBrush = white16,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 4),
                    Child = new TextBlock { Text = "拖入功能到中间区", FontSize = 11, Foreground = white65 }
                });
            }
            else
            {
                foreach (var id in centerItems) centerStack.Children.Add(MakeInteractiveChip(id, false));
            }

            rightStack.Children.Clear();
            if (rightItems.Count == 0)
            {
                rightStack.Children.Add(new Border
                {
                    BorderBrush = white16,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 4),
                    Child = new TextBlock { Text = "拖入右侧", FontSize = 11, Foreground = white65 }
                });
            }
            else
            {
                foreach (var id in rightItems) rightStack.Children.Add(MakeInteractiveChip(id, true));
            }

            countBadge.Text = $"中间 {centerItems.Count} 项（{(showCenterLabels ? "图标+文字" : "纯图标")}） · 右侧 {rightItems.Count} 项";

            bool inCenter = selectedId is not null && centerItems.Contains(selectedId);
            bool inRight = selectedId is not null && rightItems.Contains(selectedId);
            if ((inCenter || inRight) && selectedId is not null && CatalogMap.TryGetValue(selectedId, out var selMeta))
            {
                var list = inRight ? rightItems : centerItems;
                int idx = list.IndexOf(selectedId);
                selectionLabel.Text = $"已选：{selMeta.Name}（{(inRight ? "右侧区" : "中间区")} · 第 {idx + 1} 位）";
                moveLeftBtn.IsEnabled = idx > 0;
                moveRightBtn.IsEnabled = idx >= 0 && idx < list.Count - 1;
                swapZoneBtn.IsEnabled = true;
                swapZoneBtn.Content = inRight ? "移到中间" : "移到右侧";
                hideBtn.IsEnabled = true;
            }
            else
            {
                selectedId = null;
                selectionLabel.Text = "点击预览栏中的任意功能，可用按钮微调或直接拖拽图标排序";
                moveLeftBtn.IsEnabled = false;
                moveRightBtn.IsEnabled = false;
                swapZoneBtn.IsEnabled = false;
                hideBtn.IsEnabled = false;
            }

            togglePool.Children.Clear();
            foreach (var meta in Catalog)
            {
                bool onCenter = centerItems.Contains(meta.Id);
                bool onRight = rightItems.Contains(meta.Id);
                bool enabled = onCenter || onRight;
                string badge = onCenter ? " · 中" : onRight ? " · 右" : "";
                var btn = new Button
                {
                    Content = (enabled ? "✓ " : "+ ") + meta.Name + badge,
                    Padding = new Thickness(11, 5),
                    FontSize = 12,
                    Opacity = enabled ? 1.0 : 0.62
                };
                btn.Classes.Add(enabled ? "accent-btn" : "glass-chip");
                var itemId = meta.Id;
                var defaultRight = meta.DefaultInRight;
                btn.Click += (_, _) =>
                {
                    if (centerItems.Contains(itemId) || rightItems.Contains(itemId))
                    {
                        centerItems.Remove(itemId);
                        rightItems.Remove(itemId);
                        if (selectedId == itemId) selectedId = null;
                    }
                    else
                    {
                        (defaultRight ? rightItems : centerItems).Add(itemId);
                        selectedId = itemId;
                    }
                    Persist();
                    Rebuild();
                };
                togglePool.Children.Add(btn);
            }
        }
        rebuildRef = Rebuild;

        showLabelsToggle.IsCheckedChanged += (_, _) =>
        {
            showCenterLabels = showLabelsToggle.IsChecked == true;
            Persist();
            Rebuild();
        };

        moveLeftBtn.Click += (_, _) =>
        {
            if (selectedId is null) return;
            bool inRight = rightItems.Contains(selectedId);
            var list = inRight ? rightItems : centerItems;
            int idx = list.IndexOf(selectedId);
            if (idx <= 0) return;
            MoveItem(selectedId, inRight, idx - 1);
        };
        moveRightBtn.Click += (_, _) =>
        {
            if (selectedId is null) return;
            bool inRight = rightItems.Contains(selectedId);
            var list = inRight ? rightItems : centerItems;
            int idx = list.IndexOf(selectedId);
            if (idx < 0 || idx >= list.Count - 1) return;
            MoveItem(selectedId, inRight, idx + 2);
        };
        swapZoneBtn.Click += (_, _) =>
        {
            if (selectedId is null) return;
            bool currentlyRight = rightItems.Contains(selectedId);
            MoveItem(selectedId, !currentlyRight, null);
        };
        hideBtn.Click += (_, _) =>
        {
            if (selectedId is null) return;
            centerItems.Remove(selectedId);
            rightItems.Remove(selectedId);
            selectedId = null;
            Persist();
            Rebuild();
        };
        resetBtn.Click += (_, _) =>
        {
            centerItems = new List<string>(PlayerBarDefaults.DefaultCenterItems);
            rightItems = new List<string>(PlayerBarDefaults.DefaultRightItems);
            showCenterLabels = true;
            showLabelsToggle.IsChecked = true;
            selectedId = centerItems.FirstOrDefault();
            Persist();
            Rebuild();
            toast?.Invoke("已恢复默认底部播放栏布局");
        };

        // Fixed left playback cluster in preview
        var leftCluster = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 4, 0)
        };
        leftCluster.Children.Add(new TextBlock { Text = "▶", FontSize = 12, Foreground = white92, VerticalAlignment = VerticalAlignment.Center });
        leftCluster.Children.Add(new TextBlock { Text = "⏭", FontSize = 12, Foreground = white92, VerticalAlignment = VerticalAlignment.Center });
        leftCluster.Children.Add(new TextBlock
        {
            Text = "02:29 / 05:43",
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            Foreground = white92,
            VerticalAlignment = VerticalAlignment.Center
        });
        ToolTip.SetTip(leftCluster, "左侧播放与时间区固定显示");

        var previewRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(10, 4, 10, 8) };
        previewRow.Children.Add(leftCluster);
        Grid.SetColumn(centerDropZone, 1);
        previewRow.Children.Add(centerDropZone);
        Grid.SetColumn(rightDropZone, 2);
        previewRow.Children.Add(rightDropZone);

        var progressTrack = new Grid { Height = 12, Margin = new Thickness(12, 8, 12, 2) };
        progressTrack.Children.Add(new Border { Height = 3, CornerRadius = new CornerRadius(1.5), Background = white16, VerticalAlignment = VerticalAlignment.Center });
        var progressFillGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("34*,14*,52*"), VerticalAlignment = VerticalAlignment.Center };
        var playedBar = new Border { Height = 3, CornerRadius = new CornerRadius(1.5, 0, 0, 1.5), Background = pinkBrush };
        var bufferedBar = new Border { Height = 3, Background = new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)) };
        progressFillGrid.Children.Add(playedBar);
        Grid.SetColumn(bufferedBar, 1);
        progressFillGrid.Children.Add(bufferedBar);
        progressTrack.Children.Add(progressFillGrid);

        var previewHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 8, 12, 0) };
        previewHeader.Children.Add(new TextBlock
        {
            Text = "实时仿真预览（按住图标拖动即可排序或跨区移动 · 中间区超出可横向滚动）",
            FontSize = 11.5,
            Foreground = white65,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(countBadge, 1);
        previewHeader.Children.Add(countBadge);

        var previewBottomOverlay = new Border
        {
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0, 0, 0, 0), 0),
                    new GradientStop(Color.FromArgb(145, 0, 0, 0), 0.45),
                    new GradientStop(Color.FromArgb(228, 0, 0, 0), 1)
                }
            },
            Child = new StackPanel
            {
                Spacing = 2,
                Children = { progressTrack, previewRow }
            }
        };

        var previewStage = new Border
        {
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255)),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#1F2636"), 0),
                    new GradientStop(Color.Parse("#151924"), 0.55),
                    new GradientStop(Color.Parse("#231926"), 1)
                }
            },
            Child = new StackPanel
            {
                Spacing = 12,
                Children = { previewHeader, previewBottomOverlay }
            }
        };

        // Wrap stage + transparent drag overlay Canvas together so ghost icon & insertion bar float cleanly over everything
        var previewHost = new Grid();
        previewHost.Children.Add(previewStage);
        previewHost.Children.Add(dragOverlayCanvas);

        var labelSettingRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 2) };
        var labelDesc = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labelDesc.Children.Add(Label("中间功能显示中文文字", 13.5, true));
        labelDesc.Children.Add(Label("开启后在图标旁显示中文；关闭后切换为紧凑纯图标，且仅在纯图标悬停时显示中文注释", 12));
        labelSettingRow.Children.Add(labelDesc);
        Grid.SetColumn(showLabelsToggle, 1);
        labelSettingRow.Children.Add(showLabelsToggle);

        var actionButtons = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        actionButtons.Children.Add(moveLeftBtn);
        actionButtons.Children.Add(moveRightBtn);
        actionButtons.Children.Add(swapZoneBtn);
        actionButtons.Children.Add(hideBtn);
        actionButtons.Children.Add(resetBtn);
        var actionRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(actionButtons, Dock.Right);
        actionRow.Children.Add(actionButtons);
        selectionLabel.VerticalAlignment = VerticalAlignment.Center;
        selectionLabel.Margin = new Thickness(0, 0, 10, 0);
        actionRow.Children.Add(selectionLabel);

        Rebuild();

        return SectionCard("底部播放栏自定义",
            labelSettingRow,
            previewHost,
            actionRow,
            Label("功能开关（点击可快速显示 / 隐藏）：", 12, true),
            togglePool);
    }

    public static Control CreateClassicCard(SettingsStore s, Action<string>? toast)
    {
        var items = ClassicBarDefaults.Sanitize(s.ClassicBarItems);
        bool showLabels = s.ClassicBarShowLabels;
        string? selectedId = items.FirstOrDefault();

        string? draggingId = null;
        Border? draggingSourceChip = null;
        Border? ghostChip = null;
        int pendingInsertIndex = -1;

        var pinkBrush = new SolidColorBrush(Color.Parse("#FB7299"));
        var pinkSoftBrush = new SolidColorBrush(Color.FromArgb(56, 251, 114, 153));
        var white92 = new SolidColorBrush(Color.FromArgb(235, 255, 255, 255));
        var white65 = new SolidColorBrush(Color.FromArgb(165, 255, 255, 255));
        var white16 = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));

        var countBadge = new TextBlock
        {
            FontSize = 11.5,
            Foreground = white65,
            VerticalAlignment = VerticalAlignment.Center
        };

        var rowStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var rowScrollHost = CreateHorizontalScrollHost(rowStack);
        var capsuleDropZone = new Border
        {
            Child = rowScrollHost,
            CornerRadius = new CornerRadius(15),
            BorderThickness = new Thickness(0.75),
            BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255)),
            Background = new SolidColorBrush(Color.FromArgb(204, 24, 26, 32)),
            Padding = new Thickness(10, 5),
            Margin = new Thickness(12, 4, 12, 12),
            MinHeight = 38,
            VerticalAlignment = VerticalAlignment.Center
        };

        var dragOverlayCanvas = new Canvas
        {
            IsHitTestVisible = false,
            ClipToBounds = false
        };
        var insertionBar = new Border
        {
            Width = 2.5,
            Height = 24,
            CornerRadius = new CornerRadius(1.25),
            Background = pinkBrush,
            IsVisible = false,
            IsHitTestVisible = false,
            BoxShadow = new BoxShadows(new BoxShadow { Blur = 6, Color = Color.FromArgb(180, 251, 114, 153) })
        };
        dragOverlayCanvas.Children.Add(insertionBar);

        var showLabelsToggle = new ToggleSwitch
        {
            IsChecked = showLabels,
            OnContent = "开",
            OffContent = "关",
            VerticalAlignment = VerticalAlignment.Center
        };

        var selectionLabel = Label("点击预览胶囊中的任意功能，可用按钮微调或直接拖拽图标排序", 12);
        var moveLeftBtn = new Button { Content = "← 左移", Padding = new Thickness(10, 4), FontSize = 12 };
        var moveRightBtn = new Button { Content = "右移 →", Padding = new Thickness(10, 4), FontSize = 12 };
        var hideBtn = new Button { Content = "隐藏", Padding = new Thickness(10, 4), FontSize = 12 };
        var resetBtn = new Button { Content = "恢复默认", Padding = new Thickness(10, 4), FontSize = 12 };
        foreach (var b in new[] { moveLeftBtn, moveRightBtn, hideBtn, resetBtn })
            b.Classes.Add("glass-chip");

        var togglePool = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };

        void Persist()
        {
            items = ClassicBarDefaults.Sanitize(items);
            s.ClassicBarItems = new List<string>(items);
            s.ClassicBarShowLabels = showLabels;
            s.SaveDebounced();
        }

        bool IsShowingText(ItemMeta meta) => !meta.HasIconToggle || showLabels;

        Control BuildClassicVisual(ItemMeta meta)
        {
            bool withText = IsShowingText(meta);
            if (meta.Id == "danmaku_toggle")
            {
                return new Border
                {
                    Background = pinkSoftBrush,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(withText ? 7 : 6, 3),
                    Child = new TextBlock
                    {
                        Text = withText ? $"{meta.Icon} {meta.CenterLabel}" : meta.Icon,
                        FontSize = 11.5,
                        FontWeight = FontWeight.Medium,
                        Foreground = pinkBrush
                    }
                };
            }
            if (meta.Id == "danmaku_input")
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new Border
                {
                    Background = white16,
                    BorderBrush = new SolidColorBrush(Color.FromArgb(52, 255, 255, 255)),
                    BorderThickness = new Thickness(0.75),
                    CornerRadius = new CornerRadius(11),
                    Padding = new Thickness(9, 3),
                    Child = new TextBlock { Text = "发条弹幕…", FontSize = 11, Foreground = white65 }
                });
                row.Children.Add(new Border
                {
                    Background = pinkBrush,
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(8, 3),
                    Child = new TextBlock { Text = "发送", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White }
                });
                return row;
            }
            string display = !meta.HasIconToggle
                ? meta.CenterLabel
                : (withText ? $"{meta.Icon} {meta.CenterLabel}" : meta.Icon);
            return new TextBlock
            {
                Text = display,
                FontSize = 11.5,
                FontWeight = FontWeight.Medium,
                Foreground = white92,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 2)
            };
        }

        void ClearDragVisuals()
        {
            if (ghostChip is not null)
            {
                dragOverlayCanvas.Children.Remove(ghostChip);
                ghostChip = null;
            }
            if (draggingSourceChip is not null)
            {
                draggingSourceChip.Opacity = 1.0;
                draggingSourceChip = null;
            }
            insertionBar.IsVisible = false;
            capsuleDropZone.BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255));
            draggingId = null;
            pendingInsertIndex = -1;
        }

        void UpdateDragFeedback(Point ptInOverlay)
        {
            if (ghostChip is not null)
            {
                double gw = ghostChip.Bounds.Width > 0 ? ghostChip.Bounds.Width : 34;
                double gh = ghostChip.Bounds.Height > 0 ? ghostChip.Bounds.Height : 26;
                Canvas.SetLeft(ghostChip, ptInOverlay.X - gw / 2);
                Canvas.SetTop(ghostChip, ptInOverlay.Y - gh / 2);
            }

            var tl = capsuleDropZone.TranslatePoint(new Point(0, 0), dragOverlayCanvas);
            if (!tl.HasValue)
            {
                pendingInsertIndex = -1;
                insertionBar.IsVisible = false;
                return;
            }
            var zoneRect = new Rect(tl.Value, capsuleDropZone.Bounds.Size);
            if (!zoneRect.Inflate(14).Contains(ptInOverlay))
            {
                pendingInsertIndex = -1;
                insertionBar.IsVisible = false;
                capsuleDropZone.BorderBrush = new SolidColorBrush(Color.FromArgb(46, 255, 255, 255));
                return;
            }

            capsuleDropZone.BorderBrush = pinkBrush;
            int insertIdx = items.Count;
            double barX = zoneRect.X + zoneRect.Width / 2;
            double barY = zoneRect.Y + (zoneRect.Height - insertionBar.Height) / 2;

            if (items.Count > 0 && rowStack.Children.Count == items.Count)
            {
                insertIdx = 0;
                double firstLeft = zoneRect.X + 10;
                double lastRight = zoneRect.Right - 10;
                for (int i = 0; i < rowStack.Children.Count; i++)
                {
                    var child = rowStack.Children[i];
                    var cPos = child.TranslatePoint(new Point(0, 0), dragOverlayCanvas);
                    if (!cPos.HasValue) continue;
                    double cLeft = cPos.Value.X;
                    double cRight = cLeft + child.Bounds.Width;
                    if (i == 0) firstLeft = cLeft;
                    lastRight = cRight;
                    if (ptInOverlay.X > (cLeft + cRight) / 2) insertIdx = i + 1;
                }

                if (insertIdx == 0) barX = firstLeft - 3;
                else if (insertIdx >= rowStack.Children.Count) barX = lastRight + 2;
                else
                {
                    var prevPos = rowStack.Children[insertIdx - 1].TranslatePoint(new Point(0, 0), dragOverlayCanvas);
                    var nextPos = rowStack.Children[insertIdx].TranslatePoint(new Point(0, 0), dragOverlayCanvas);
                    if (prevPos.HasValue && nextPos.HasValue)
                    {
                        double prevRight = prevPos.Value.X + rowStack.Children[insertIdx - 1].Bounds.Width;
                        barX = (prevRight + nextPos.Value.X) / 2 - 1;
                    }
                }
                barX = Math.Clamp(barX, zoneRect.X + 4, zoneRect.Right - 6);
            }

            pendingInsertIndex = insertIdx;
            Canvas.SetLeft(insertionBar, barX);
            Canvas.SetTop(insertionBar, barY);
            insertionBar.IsVisible = true;
        }

        Action? rebuildRef = null;

        void MoveItem(string id, int? targetIndex = null)
        {
            int oldIdx = items.IndexOf(id);
            int idx = targetIndex ?? items.Count;
            if (oldIdx >= 0 && oldIdx < idx) idx--;
            items.Remove(id);
            idx = Math.Clamp(idx, 0, items.Count);
            items.Insert(idx, id);
            selectedId = id;
            Persist();
            rebuildRef?.Invoke();
        }

        Border MakeClassicChip(string id)
        {
            var meta = ClassicCatalogMap[id];
            bool isSelected = selectedId == id;
            bool showingText = IsShowingText(meta);
            var chip = new Border
            {
                Child = BuildClassicVisual(meta),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(4, 2),
                Background = isSelected ? new SolidColorBrush(Color.FromArgb(46, 251, 114, 153)) : Brushes.Transparent,
                BorderBrush = isSelected ? pinkBrush : Brushes.Transparent,
                BorderThickness = new Thickness(1.25),
                Cursor = new Cursor(StandardCursorType.Hand),
                VerticalAlignment = VerticalAlignment.Center
            };
            if (!showingText) ToolTip.SetTip(chip, meta.Name);

            Point? pressPosInOverlay = null;
            bool dragActive = false;

            chip.PointerPressed += (_, e) =>
            {
                if (draggingId is not null || !e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) return;
                pressPosInOverlay = e.GetPosition(dragOverlayCanvas);
                dragActive = false;
                e.Pointer.Capture(chip);
                e.Handled = true;
            };

            chip.PointerMoved += (_, e) =>
            {
                if (pressPosInOverlay is null) return;
                var cur = e.GetPosition(dragOverlayCanvas);
                if (!dragActive)
                {
                    if (!e.GetCurrentPoint(chip).Properties.IsLeftButtonPressed) { pressPosInOverlay = null; return; }
                    var delta = cur - pressPosInOverlay.Value;
                    if (Math.Abs(delta.X) < 5 && Math.Abs(delta.Y) < 5) return;

                    dragActive = true;
                    draggingId = id;
                    draggingSourceChip = chip;
                    chip.Opacity = 0.32;

                    ghostChip = new Border
                    {
                        Child = BuildClassicVisual(meta),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(6, 3),
                        Background = new SolidColorBrush(Color.FromArgb(228, 28, 32, 44)),
                        BorderBrush = pinkBrush,
                        BorderThickness = new Thickness(1.25),
                        IsHitTestVisible = false,
                        Opacity = 0.94,
                        BoxShadow = new BoxShadows(new BoxShadow { Blur = 12, OffsetY = 3, Color = Color.FromArgb(160, 0, 0, 0) })
                    };
                    dragOverlayCanvas.Children.Add(ghostChip);
                    ghostChip.Measure(Size.Infinity);
                    ghostChip.Arrange(new Rect(ghostChip.DesiredSize));
                }
                UpdateDragFeedback(cur);
                e.Handled = true;
            };

            void FinishPointer(IPointer? pointer, bool commit)
            {
                bool wasDrag = dragActive && draggingId is not null;
                bool wasClick = !wasDrag && pressPosInOverlay is not null && commit;
                string? movedId = draggingId;
                int destIdx = pendingInsertIndex;

                pressPosInOverlay = null;
                dragActive = false;
                if (wasDrag) ClearDragVisuals();
                pointer?.Capture(null);

                if (wasDrag && movedId is not null)
                {
                    if (commit && destIdx >= 0) MoveItem(movedId, destIdx);
                    return;
                }
                if (wasClick)
                {
                    selectedId = id;
                    rebuildRef?.Invoke();
                }
            }

            chip.PointerReleased += (_, e) => { FinishPointer(e.Pointer, commit: true); e.Handled = true; };
            chip.PointerCaptureLost += (_, _) => { if (pressPosInOverlay is not null || dragActive) FinishPointer(null, commit: false); };
            return chip;
        }

        void Rebuild()
        {
            ClearDragVisuals();
            rowStack.Children.Clear();
            if (items.Count == 0)
            {
                rowStack.Children.Add(new TextBlock { Text = "底部胶囊为空，请点击下方功能开关添加", FontSize = 11.5, Foreground = white65 });
            }
            else
            {
                foreach (var id in items)
                {
                    if (ClassicCatalogMap.ContainsKey(id)) rowStack.Children.Add(MakeClassicChip(id));
                }
            }

            countBadge.Text = $"已启用 {items.Count} 项（{(showLabels ? "图标+文字" : "纯图标")}）";

            if (selectedId is not null && items.Contains(selectedId) && ClassicCatalogMap.TryGetValue(selectedId, out var selMeta))
            {
                int idx = items.IndexOf(selectedId);
                selectionLabel.Text = $"已选：{selMeta.Name}（第 {idx + 1} 位）";
                moveLeftBtn.IsEnabled = idx > 0;
                moveRightBtn.IsEnabled = idx >= 0 && idx < items.Count - 1;
                hideBtn.IsEnabled = true;
            }
            else
            {
                selectedId = null;
                selectionLabel.Text = "点击预览胶囊中的任意功能，可用按钮微调或直接拖拽图标排序";
                moveLeftBtn.IsEnabled = false;
                moveRightBtn.IsEnabled = false;
                hideBtn.IsEnabled = false;
            }

            togglePool.Children.Clear();
            foreach (var meta in ClassicCatalog)
            {
                bool enabled = items.Contains(meta.Id);
                var btn = new Button
                {
                    Content = (enabled ? "✓ " : "+ ") + meta.Name,
                    Padding = new Thickness(11, 5),
                    FontSize = 12,
                    Opacity = enabled ? 1.0 : 0.62
                };
                btn.Classes.Add(enabled ? "accent-btn" : "glass-chip");
                var itemId = meta.Id;
                btn.Click += (_, _) =>
                {
                    if (items.Contains(itemId))
                    {
                        items.Remove(itemId);
                        if (selectedId == itemId) selectedId = null;
                    }
                    else
                    {
                        items.Add(itemId);
                        selectedId = itemId;
                    }
                    Persist();
                    Rebuild();
                };
                togglePool.Children.Add(btn);
            }
        }
        rebuildRef = Rebuild;

        showLabelsToggle.IsCheckedChanged += (_, _) =>
        {
            showLabels = showLabelsToggle.IsChecked == true;
            Persist();
            Rebuild();
        };
        moveLeftBtn.Click += (_, _) =>
        {
            if (selectedId is null) return;
            int idx = items.IndexOf(selectedId);
            if (idx > 0) MoveItem(selectedId, idx - 1);
        };
        moveRightBtn.Click += (_, _) =>
        {
            if (selectedId is null) return;
            int idx = items.IndexOf(selectedId);
            if (idx >= 0 && idx < items.Count - 1) MoveItem(selectedId, idx + 2);
        };
        hideBtn.Click += (_, _) =>
        {
            if (selectedId is null) return;
            items.Remove(selectedId);
            selectedId = null;
            Persist();
            Rebuild();
        };
        resetBtn.Click += (_, _) =>
        {
            items = new List<string>(ClassicBarDefaults.DefaultItems);
            showLabels = true;
            showLabelsToggle.IsChecked = true;
            selectedId = items.FirstOrDefault();
            Persist();
            Rebuild();
            toast?.Invoke("已恢复经典模式默认底部工具栏");
        };

        var previewHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(12, 8, 12, 0) };
        previewHeader.Children.Add(new TextBlock
        {
            Text = "经典底栏实时预览（仅展示底部工具胶囊 · 按住图标拖动即可排序）",
            FontSize = 11.5,
            Foreground = white65,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(countBadge, 1);
        previewHeader.Children.Add(countBadge);

        var previewStage = new Border
        {
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255)),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#1F2636"), 0),
                    new GradientStop(Color.Parse("#151924"), 0.55),
                    new GradientStop(Color.Parse("#231926"), 1)
                }
            },
            Child = new StackPanel
            {
                Spacing = 10,
                Children = { previewHeader, capsuleDropZone }
            }
        };

        var previewHost = new Grid();
        previewHost.Children.Add(previewStage);
        previewHost.Children.Add(dragOverlayCanvas);

        var labelSettingRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 2) };
        var labelDesc = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labelDesc.Children.Add(Label("底部胶囊显示中文文字", 13.5, true));
        labelDesc.Children.Add(Label("开启后在图标旁显示中文；关闭后切换为紧凑纯图标，且仅在纯图标悬停时显示中文注释", 12));
        labelSettingRow.Children.Add(labelDesc);
        Grid.SetColumn(showLabelsToggle, 1);
        labelSettingRow.Children.Add(showLabelsToggle);

        var actionButtons = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        actionButtons.Children.Add(moveLeftBtn);
        actionButtons.Children.Add(moveRightBtn);
        actionButtons.Children.Add(hideBtn);
        actionButtons.Children.Add(resetBtn);
        var actionRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(actionButtons, Dock.Right);
        actionRow.Children.Add(actionButtons);
        selectionLabel.VerticalAlignment = VerticalAlignment.Center;
        selectionLabel.Margin = new Thickness(0, 0, 10, 0);
        actionRow.Children.Add(selectionLabel);

        Rebuild();

        return SectionCard("经典底栏自定义（旧版 UI）",
            labelSettingRow,
            previewHost,
            actionRow,
            Label("功能开关（点击可快速显示 / 隐藏）：", 12, true),
            togglePool);
    }
}
