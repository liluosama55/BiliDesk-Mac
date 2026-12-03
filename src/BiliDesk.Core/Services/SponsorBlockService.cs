using System.Collections.Concurrent;
using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

public sealed record SponsorCategoryInfo(string Id, string Label, string Description, string ColorHex);

public static class SponsorCategories
{
    public static readonly SponsorCategoryInfo[] All =
    {
        new("sponsor", "赞助广告", "口播推广、商业赞助与恰饭片段", "#00D400"),
        new("selfpromo", "自我推广", "无偿推广自己的频道、商品或群", "#FFFF00"),
        new("intro", "开场动画", "片头曲、过场动画与长时间静音开头", "#00FFFF"),
        new("outro", "结尾动画", "片尾曲、致谢名单与结束画面", "#0202ED"),
        new("preview", "预告回顾", "下集预告或上集回顾片段", "#008FD6"),
        new("interaction", "三连提醒", "提醒点赞、投币、关注、一键三连", "#CC00FF"),
        new("poi_highlight", "高能时刻", "视频核心亮点标记", "#FF1684"),
        new("music_offtopic", "非音乐部分", "音乐视频中的非音乐片段", "#FF9900"),
        new("filler", "无关填充", "离题闲聊与无实质内容片段", "#7300FF"),
    };

    private static readonly Dictionary<string, SponsorCategoryInfo> ById =
        All.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

    public static string LabelOf(string? id)
        => !string.IsNullOrEmpty(id) && ById.TryGetValue(id, out var info) ? info.Label : (id ?? "赞助片段");

    public static string ColorOf(string? id)
        => !string.IsNullOrEmpty(id) && ById.TryGetValue(id, out var info) ? info.ColorHex : "#00D400";

    public static string Sanitize(string? csv)
    {
        var valid = (csv ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(x => ById.ContainsKey(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return valid.Length > 0 ? string.Join(",", valid) : "sponsor";
    }
}

/// <summary>Opt-in third-party segment lookup. Closed by default; failure never blocks playback.</summary>
public sealed class SponsorBlockService
{
    public static SponsorBlockService Instance { get; } = new();
    private readonly HttpClient http;
    private readonly object gate = new();
    private readonly Dictionary<string, IReadOnlyList<SponsorSegment>> cache = new();
    private readonly ConcurrentDictionary<string, Task<IReadOnlyList<SponsorSegment>>> inFlight = new();

    public SponsorBlockService(HttpClient? http = null)
    {
        this.http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    }

    public async Task<IReadOnlyList<SponsorSegment>> GetSegmentsAsync(string bvid, long cid, CancellationToken token = default)
    {
        var settings = SettingsStore.Instance;
        if (!settings.SponsorBlockEnabled || cid <= 0 || !System.Text.RegularExpressions.Regex.IsMatch(bvid, "^BV[0-9A-Za-z]{10}$"))
            return Array.Empty<SponsorSegment>();

        string key = bvid + "|" + cid;
        IReadOnlyList<SponsorSegment>? raw;
        lock (gate) cache.TryGetValue(key, out raw);
        try
        {
            if (raw is null)
            {
                var task = inFlight.GetOrAdd(key, _ => FetchRawAsync(bvid, key));
                try { raw = await task.WaitAsync(token); }
                finally { inFlight.TryRemove(key, out _); }
            }
            if (!settings.SponsorBlockEnabled) return Array.Empty<SponsorSegment>();
            return Select(raw, cid, settings.SponsorBlockCategories);
        }
        catch { return Array.Empty<SponsorSegment>(); }
    }

    private async Task<IReadOnlyList<SponsorSegment>> FetchRawAsync(string bvid, string key)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.bsbsb.top/api/skipSegments?videoID=" + Uri.EscapeDataString(bvid));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode) return Array.Empty<SponsorSegment>();
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            using var data = new MemoryStream();
            byte[] buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, limit.Token)) > 0)
            {
                if (data.Length + count > 2_000_000) return Array.Empty<SponsorSegment>();
                data.Write(buffer, 0, count);
            }
            using var json = JsonDocument.Parse(data.ToArray());
            if (json.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<SponsorSegment>();
            var list = new List<SponsorSegment>();
            foreach (var e in json.RootElement.EnumerateArray())
            {
                if (!e.TryGetProperty("segment", out var span) || span.ValueKind != JsonValueKind.Array || span.GetArrayLength() != 2 || !span[0].TryGetDouble(out double start) || !span[1].TryGetDouble(out double end)) continue;
                string Str(string name) => e.TryGetProperty(name, out var value) ? value.ToString() : "";
                long.TryParse(Str("cid"), out long segmentCid);
                int.TryParse(Str("votes"), out int votes);
                list.Add(new SponsorSegment { Cid = segmentCid, StartSec = start, EndSec = end, Category = Str("category"), ActionType = Str("actionType"), Votes = votes, Uuid = Str("UUID") });
            }
            lock (gate) { if (cache.Count >= 64) cache.Remove(cache.Keys.First()); cache[key] = list; }
            return list;
        }
        catch { return Array.Empty<SponsorSegment>(); }
    }

    public static IReadOnlyList<SponsorSegment> Select(IReadOnlyList<SponsorSegment> raw, long cid, string? csv)
    {
        var categories = SplitCsv(csv);
        return raw.Where(s => s.Cid == cid && s.ActionType == "skip" && s.Votes >= 0 && categories.Contains(s.Category)
            && double.IsFinite(s.StartSec) && double.IsFinite(s.EndSec) && s.StartSec >= 0 && s.EndSec > s.StartSec && s.EndSec <= 86400)
            .OrderBy(s => s.StartSec).ToList();
    }

    public static HashSet<string> SplitCsv(string? csv) => (csv ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
}
