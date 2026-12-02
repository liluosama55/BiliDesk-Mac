using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace BiliDesk.Models;

/// <summary>视频搜索排序方式。</summary>
public enum SearchVideoOrder
{
    Comprehensive = 0,
    Latest = 1,
}

public static class SearchVideoSort
{
    public static readonly SearchVideoOrder[] All =
    {
        SearchVideoOrder.Comprehensive,
        SearchVideoOrder.Latest,
    };

    public static string? ToApiOrder(SearchVideoOrder order)
        => order == SearchVideoOrder.Latest ? "pubdate" : null;

    public static string? ToApiOrder(ContentKind kind, SearchVideoOrder order)
        => kind == ContentKind.Video ? ToApiOrder(order) : null;

    public static string Label(SearchVideoOrder order)
        => order == SearchVideoOrder.Latest ? "最新发布" : "综合排序";

    public static SearchVideoOrder Normalize(int value)
        => value == (int)SearchVideoOrder.Latest ? SearchVideoOrder.Latest : SearchVideoOrder.Comprehensive;
}

/// <summary>视频分段章节（来自 /x/player/wbi/v2 的 view_points）。</summary>
public sealed class VideoChapter
{
    public string Content { get; set; } = "";
    public long FromMs { get; set; }
    public long ToMs { get; set; }
    public string ImageUrl { get; set; } = "";
    public string TimeText => ChapterParser.FormatOffset(FromMs);
    public long DurationMs => Math.Max(0, ToMs - FromMs);
}

public static class ChapterParser
{
    public static List<VideoChapter> Parse(JsonElement data)
    {
        var list = new List<VideoChapter>();
        if (!data.TryGetProperty("view_points", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var e in arr.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            var fromMs = (long)Math.Round(Math.Max(0, GetDouble(e, "from")) * 1000);
            var toMs = (long)Math.Round(GetDouble(e, "to") * 1000);
            if (toMs <= fromMs) continue;
            list.Add(new VideoChapter
            {
                Content = GetStr(e, "content").Trim(),
                FromMs = fromMs,
                ToMs = toMs,
                ImageUrl = NormalizeUrl(GetStr(e, "imgUrl"))
            });
        }

        var ordered = list.OrderBy(c => c.FromMs).ToList();
        var deduped = new List<VideoChapter>(ordered.Count);
        foreach (var c in ordered)
        {
            if (deduped.Count > 0 && deduped[^1].FromMs == c.FromMs) continue;
            deduped.Add(c);
        }
        for (int i = 0; i < deduped.Count; i++)
        {
            if (string.IsNullOrEmpty(deduped[i].Content))
                deduped[i].Content = $"第 {i + 1} 章";
        }
        return deduped;
    }

    public static string FormatOffset(long ms)
    {
        var sec = Math.Max(0, ms / 1000);
        var h = sec / 3600;
        var m = (sec % 3600) / 60;
        var s = sec % 60;
        return h > 0 ? $"{h:D2}:{m:D2}:{s:D2}" : $"{m:D2}:{s:D2}";
    }

    private static double GetDouble(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var ds)) return ds;
        return 0;
    }

    private static string GetStr(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";

    private static string NormalizeUrl(string url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) return "";
        if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + url[7..];
        return url;
    }
}

/// <summary>视频进度条悬停预览雪碧图信息（来自 /x/player/videoshot）。</summary>
public sealed class VideoShotInfo
{
    public IReadOnlyList<string> ImageUrls { get; init; } = Array.Empty<string>();
    public IReadOnlyList<int> IndexSeconds { get; init; } = Array.Empty<int>();
    public int XLen { get; init; }
    public int YLen { get; init; }
    public int XSize { get; init; }
    public int YSize { get; init; }
    public bool IsUsable => ImageUrls.Count > 0 && IndexSeconds.Count > 0 && XLen > 0 && YLen > 0 && XSize > 0 && YSize > 0;
}

public static class VideoThumbnailMap
{
    public static string NormalizeSpriteUrl(string? url)
    {
        var u = (url ?? "").Trim();
        if (u.Length == 0) return "";
        if (u.StartsWith("//", StringComparison.Ordinal)) return "https:" + u;
        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + u[7..];
        return u;
    }

    public static int[] FrameTimestamps(IReadOnlyList<int> rawIndex)
    {
        if (rawIndex is null || rawIndex.Count <= 1) return Array.Empty<int>();
        // index[0] is a 0 sentinel; frames start at index[1].
        var result = new int[rawIndex.Count - 1];
        for (int i = 1; i < rawIndex.Count; i++) result[i - 1] = Math.Max(0, rawIndex[i]);
        return result;
    }
}
