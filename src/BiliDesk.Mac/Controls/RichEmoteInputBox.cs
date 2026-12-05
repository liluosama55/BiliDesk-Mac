using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>
/// 支持在输入框内直接显示 B 站表情图片的富文本输入框（基于真实内联 TextBox + 表情图片 Token，
/// 完整保留 macOS 中文输入法、方向键跨表情移动、退格键一键删表情与短代码序列化）。
/// </summary>
public sealed class RichEmoteInputBox : Border
{
    private sealed class EmoteToken
    {
        public string Code { get; init; } = "";
        public string Url { get; init; } = "";
        public Control View { get; init; } = null!;
    }

    private readonly WrapPanel _wrap = new()
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _placeholderBlock = new()
    {
        IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxLines = 1,
        Margin = new Thickness(2, 0, 0, 0),
        Opacity = 0.55
    };
    private readonly List<object> _segments = new(); // TextBox or EmoteToken
    private readonly ApiClient? _api;
    private readonly CancellationToken _token;
    private Dictionary<string, ApiClient.ReplyEmoteItem>? _emoteMap;
    private bool _fetchingEmotes;
    private bool _mutating;
    private TextBox? _lastFocusedBox;
    private string _watermark = "";
    private double _fontSize = 13;
    private bool _acceptsReturn;

    public string Watermark
    {
        get => _watermark;
        set { _watermark = value ?? ""; UpdateWatermark(); }
    }

    public double FontSize
    {
        get => _fontSize;
        set
        {
            _fontSize = value;
            _placeholderBlock.FontSize = value;
            foreach (var tb in _segments.OfType<TextBox>()) tb.FontSize = value;
        }
    }

    public bool AcceptsReturn
    {
        get => _acceptsReturn;
        set
        {
            _acceptsReturn = value;
            foreach (var tb in _segments.OfType<TextBox>()) tb.AcceptsReturn = value;
        }
    }

    public int MaxLength { get; set; } = 1000;

    public RichEmoteInputBox(ApiClient? api = null, CancellationToken token = default)
    {
        _api = api;
        _token = token;

        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(10, 6);
        MinHeight = 36;
        Cursor = new Cursor(StandardCursorType.Ibeam);
        this[!BackgroundProperty] = new DynamicResourceExtension("InputBackground");
        this[!BorderBrushProperty] = new DynamicResourceExtension("SubtleBorderBrush");
        _placeholderBlock[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        _placeholderBlock.FontSize = _fontSize;

        var scroll = new ScrollViewer
        {
            Content = _wrap,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        var host = new Grid();
        host.Children.Add(_placeholderBlock);
        host.Children.Add(scroll);
        Child = host;

        var initial = CreateInlineTextBox();
        _segments.Add(initial);
        _wrap.Children.Add(initial);
        _lastFocusedBox = initial;

        PointerPressed += (_, e) =>
        {
            if (e.Handled) return;
            var target = _segments.OfType<TextBox>().LastOrDefault();
            if (target is not null)
            {
                e.Handled = true;
                target.Focus();
                target.CaretIndex = (target.Text ?? "").Length;
            }
        };
    }

    public string GetSerializedText()
    {
        var sb = new StringBuilder();
        foreach (var seg in _segments)
        {
            if (seg is TextBox tb) sb.Append(tb.Text ?? "");
            else if (seg is EmoteToken tok) sb.Append(tok.Code);
        }
        return sb.ToString();
    }

    public void Clear()
    {
        _mutating = true;
        try
        {
            _segments.Clear();
            _wrap.Children.Clear();
            var tb = CreateInlineTextBox();
            _segments.Add(tb);
            _wrap.Children.Add(tb);
            _lastFocusedBox = tb;
            UpdateWatermark();
        }
        finally { _mutating = false; }
    }

    public void FocusInput()
    {
        var target = _lastFocusedBox is not null && _segments.Contains(_lastFocusedBox)
            ? _lastFocusedBox
            : _segments.OfType<TextBox>().LastOrDefault();
        target?.Focus();
    }

    public void InsertEmote(string code, string? url)
    {
        if (string.IsNullOrEmpty(code)) return;
        if (GetSerializedText().Length + code.Length > MaxLength) return;

        var active = _lastFocusedBox is not null && _segments.Contains(_lastFocusedBox)
            ? _lastFocusedBox
            : _segments.OfType<TextBox>().LastOrDefault();
        if (active is null)
        {
            active = CreateInlineTextBox();
            _segments.Add(active);
            _wrap.Children.Add(active);
        }

        // Kaomoji / text-only emote: insert directly as text
        if (string.IsNullOrWhiteSpace(url))
        {
            _mutating = true;
            try
            {
                var cur = active.Text ?? "";
                int caret = Math.Clamp(active.CaretIndex, 0, cur.Length);
                active.Text = cur.Insert(caret, code);
                active.CaretIndex = caret + code.Length;
                active.Focus();
            }
            finally { _mutating = false; }
            UpdateWatermark();
            return;
        }

        int segIdx = _segments.IndexOf(active);
        if (segIdx < 0) return;

        _mutating = true;
        try
        {
            var cur = active.Text ?? "";
            int caret = Math.Clamp(active.CaretIndex, 0, cur.Length);
            var left = cur[..caret];
            var right = cur[caret..];

            active.Text = left;

            var token = CreateEmoteToken(code, url);
            var nextBox = CreateInlineTextBox(right);

            _segments.Insert(segIdx + 1, token);
            _segments.Insert(segIdx + 2, nextBox);
            _wrap.Children.Insert(segIdx + 1, token.View);
            _wrap.Children.Insert(segIdx + 2, nextBox);

            _lastFocusedBox = nextBox;
            UpdateWatermark();

            nextBox.Focus();
            nextBox.CaretIndex = 0;
        }
        finally { _mutating = false; }
    }

    private EmoteToken CreateEmoteToken(string code, string url)
    {
        double dim = Math.Max(20, _fontSize * 1.55);
        var img = new Image
        {
            Width = dim,
            Height = dim,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };
        _ = CoverLoader.LoadAsync(url, img, decodeWidth: (int)(dim * 2), token: _token);

        var holder = new Border
        {
            Padding = new Thickness(1, 0),
            Margin = new Thickness(1, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = img
        };
        ToolTip.SetTip(holder, code);

        var tok = new EmoteToken { Code = code, Url = url, View = holder };
        holder.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            int idx = _segments.IndexOf(tok);
            if (idx < 0) return;
            bool leftHalf = e.GetPosition(holder).X < holder.Bounds.Width * 0.5;
            if (leftHalf && idx - 1 >= 0 && _segments[idx - 1] is TextBox beforeBox)
            {
                beforeBox.Focus();
                beforeBox.CaretIndex = (beforeBox.Text ?? "").Length;
            }
            else if (idx + 1 < _segments.Count && _segments[idx + 1] is TextBox afterBox)
            {
                afterBox.Focus();
                afterBox.CaretIndex = 0;
            }
        };
        return tok;
    }

    private TextBox CreateInlineTextBox(string initialText = "")
    {
        var tb = new TextBox
        {
            Text = initialText,
            FontSize = _fontSize,
            LineHeight = Math.Max(20, _fontSize + 7),
            AcceptsReturn = _acceptsReturn,
            TextWrapping = TextWrapping.NoWrap,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(2, 3, 4, 3),
            Margin = new Thickness(0),
            MinWidth = 14,
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        tb.Classes.Add("rich-inline-tb");

        tb.GotFocus += (_, _) =>
        {
            _lastFocusedBox = tb;
            this[!BorderBrushProperty] = new DynamicResourceExtension("AccentBrush");
        };
        tb.LostFocus += (_, _) =>
        {
            if (!_segments.OfType<TextBox>().Any(x => x.IsFocused))
                this[!BorderBrushProperty] = new DynamicResourceExtension("SubtleBorderBrush");
        };
        tb.TextChanged += (_, _) =>
        {
            if (_mutating) return;
            UpdateWatermark();
            var txt = tb.Text ?? "";
            if (_api is not null && txt.Contains('[') && txt.Contains(']'))
                _ = TryConvertTypedEmotesAsync(tb);
        };
        tb.AddHandler(KeyDownEvent, OnInlineKeyDown, RoutingStrategies.Tunnel);
        return tb;
    }

    private void OnInlineKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb) return;
        int idx = _segments.IndexOf(tb);
        if (idx < 0) return;

        bool hasSelection = tb.SelectionStart != tb.SelectionEnd;
        var text = tb.Text ?? "";

        if (e.Key == Key.Back && !hasSelection && tb.CaretIndex == 0 && idx >= 2 && _segments[idx - 1] is EmoteToken && _segments[idx - 2] is TextBox prevBox)
        {
            e.Handled = true;
            _mutating = true;
            try
            {
                string prevText = prevBox.Text ?? "";
                int mergeCaret = prevText.Length;
                prevBox.Text = prevText + text;

                _segments.RemoveAt(idx);
                _segments.RemoveAt(idx - 1);
                _wrap.Children.RemoveAt(idx);
                _wrap.Children.RemoveAt(idx - 1);

                _lastFocusedBox = prevBox;
                UpdateWatermark();
                prevBox.Focus();
                prevBox.CaretIndex = mergeCaret;
            }
            finally { _mutating = false; }
        }
        else if (e.Key == Key.Delete && !hasSelection && tb.CaretIndex >= text.Length && idx + 2 < _segments.Count && _segments[idx + 1] is EmoteToken && _segments[idx + 2] is TextBox nextBox)
        {
            e.Handled = true;
            _mutating = true;
            try
            {
                int keepCaret = text.Length;
                tb.Text = text + (nextBox.Text ?? "");

                _segments.RemoveAt(idx + 2);
                _segments.RemoveAt(idx + 1);
                _wrap.Children.RemoveAt(idx + 2);
                _wrap.Children.RemoveAt(idx + 1);

                UpdateWatermark();
                tb.CaretIndex = keepCaret;
            }
            finally { _mutating = false; }
        }
        else if (e.Key == Key.Left && !hasSelection && tb.CaretIndex == 0 && idx >= 2 && _segments[idx - 2] is TextBox leftBox)
        {
            e.Handled = true;
            leftBox.Focus();
            leftBox.CaretIndex = (leftBox.Text ?? "").Length;
        }
        else if (e.Key == Key.Right && !hasSelection && tb.CaretIndex >= text.Length && idx + 2 < _segments.Count && _segments[idx + 2] is TextBox rightBox)
        {
            e.Handled = true;
            rightBox.Focus();
            rightBox.CaretIndex = 0;
        }
    }

    private async Task TryConvertTypedEmotesAsync(TextBox tb)
    {
        if (_api is null) return;
        if (_emoteMap is null && !_fetchingEmotes)
        {
            _fetchingEmotes = true;
            try
            {
                var res = await _api.GetReplyEmotesAsync();
                if (res.ok && res.packages.Count > 0)
                {
                    var map = new Dictionary<string, ApiClient.ReplyEmoteItem>(StringComparer.Ordinal);
                    foreach (var pkg in res.packages)
                        foreach (var em in pkg.items)
                            if (!string.IsNullOrWhiteSpace(em.url))
                                map.TryAdd(em.text, em);
                    _emoteMap = map;
                }
            }
            finally { _fetchingEmotes = false; }
        }
        if (_emoteMap is null || _emoteMap.Count == 0) return;
        if (!_segments.Contains(tb)) return;

        var cur = tb.Text ?? "";
        var match = Regex.Match(cur, @"\[[^\[\]\r\n]{1,24}\]");
        while (match.Success)
        {
            if (_emoteMap.TryGetValue(match.Value, out var em))
            {
                int idx = _segments.IndexOf(tb);
                if (idx < 0) return;
                _mutating = true;
                try
                {
                    var left = cur[..match.Index];
                    var right = cur[(match.Index + match.Length)..];
                    tb.Text = left;
                    var tok = CreateEmoteToken(em.text, em.url);
                    var nextBox = CreateInlineTextBox(right);
                    _segments.Insert(idx + 1, tok);
                    _segments.Insert(idx + 2, nextBox);
                    _wrap.Children.Insert(idx + 1, tok.View);
                    _wrap.Children.Insert(idx + 2, nextBox);
                    _lastFocusedBox = nextBox;
                    UpdateWatermark();
                    nextBox.Focus();
                    nextBox.CaretIndex = 0;
                }
                finally { _mutating = false; }
                return;
            }
            match = match.NextMatch();
        }
    }

    private void UpdateWatermark()
    {
        bool empty = _segments.Count == 1 && _segments[0] is TextBox t0 && string.IsNullOrEmpty(t0.Text);
        _placeholderBlock.Text = _watermark;
        _placeholderBlock.IsVisible = empty && !string.IsNullOrEmpty(_watermark);
    }
}
