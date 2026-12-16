using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace BiliDesk.Services;

public sealed record SubtitleCue(double from, double to, string content);
public sealed record SubtitleTrackInfo(string lan, string label, bool isAi, string url);
public sealed record SubtitleTrackSummary(string lan, string label, bool isAi);
public sealed record SubtitleListPayload(string bvid, long cid, bool hasLogin, List<SubtitleTrackSummary> tracks);
public sealed record SubtitleCuePayload(string lan, string label, List<SubtitleCue> cues);

public static class SubtitleService
{
    private static readonly ConcurrentDictionary<(string bvid, long cid), List<SubtitleTrackInfo>> trackCache = new();
    private static readonly ConcurrentDictionary<string, List<SubtitleCue>> cueCache = new(StringComparer.Ordinal);

    public static async Task<List<SubtitleTrackInfo>> GetTracksAsync(ApiClient api, string bvid, long cid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bvid) || cid <= 0) return new();
        var key = (bvid, cid);
        if (trackCache.TryGetValue(key, out var cached) && cached.Count > 0) return cached;
        var tracks = await api.GetSubtitlesAsync(bvid, cid, ct).ConfigureAwait(false);
        if (trackCache.Count >= 64) trackCache.Clear();
        if (tracks.Count > 0) trackCache[key] = tracks;
        return tracks;
    }

    public static async Task<List<SubtitleCue>> GetCuesByUrlAsync(ApiClient api, string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return new();
        if (cueCache.TryGetValue(url, out var cached)) return cached;
        var cues = await api.DownloadSubtitleCuesAsync(url, ct).ConfigureAwait(false);
        cues = cues.Where(IsDisplayable).ToList();
        if (cueCache.Count >= 64) cueCache.Clear();
        if (cues.Count > 0) cueCache[url] = cues;
        return cues;
    }

    public static async Task<SubtitleListPayload> LoadListAsync(ApiClient api, string bvid, long cid, CancellationToken ct = default)
    {
        var tracks = await GetTracksAsync(api, bvid, cid, ct).ConfigureAwait(false);
        return new(bvid, cid, SessionManager.Instance.HasLogin,
            tracks.Select(t => new SubtitleTrackSummary(t.lan, t.label, t.isAi)).ToList());
    }

    public static async Task<SubtitleCuePayload> LoadTrackAsync(ApiClient api, string bvid, long cid, string lan, CancellationToken ct = default)
    {
        var tracks = await GetTracksAsync(api, bvid, cid, ct).ConfigureAwait(false);
        var track = tracks.FirstOrDefault(t => string.Equals(t.lan, lan, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("未找到指定字幕轨道");
        var cues = await GetCuesByUrlAsync(api, track.url, ct).ConfigureAwait(false);
        return new(track.lan, track.label, cues);
    }

    public static string HlsLanguageCode(string lan)
    {
        var norm = (lan ?? "").Trim().ToLowerInvariant();
        if (norm.StartsWith("ai-")) norm = norm[3..];
        if (norm is "zh-cn" or "zh-hans" or "zh") return "zh-Hans";
        if (norm is "zh-hk" or "zh-tw" or "zh-hant") return "zh-Hant";
        if (norm.StartsWith("en")) return "en";
        if (norm.StartsWith("ja") || norm.StartsWith("jp")) return "ja";
        if (norm.StartsWith("ko") || norm.StartsWith("kr")) return "ko";
        return string.IsNullOrEmpty(norm) ? "und" : norm;
    }

    private static bool IsDisplayable(SubtitleCue cue) =>
        double.IsFinite(cue.from) && double.IsFinite(cue.to) && cue.from >= 0 && cue.to > cue.from
        && !string.IsNullOrWhiteSpace(cue.content);

    public static List<SubtitleCue> ParseSrt(string text)
    {
        var cues = new List<SubtitleCue>();
        foreach (var block in System.Text.RegularExpressions.Regex.Split(text.TrimStart('\uFEFF').ReplaceLineEndings("\n"), @"\n[ \t]*\n"))
        {
            var lines = block.Trim().Split('\n');
            int pos = int.TryParse(lines[0],out _) ? 1 : 0;
            if (lines.Length <= pos + 1) continue;
            var times = lines[pos].Replace(',', '.').Split(" --> ",StringSplitOptions.TrimEntries);
            if (times.Length != 2 || !TimeSpan.TryParse(times[0],CultureInfo.InvariantCulture,out var start)
                || !TimeSpan.TryParse(times[1].Split(' ')[0],CultureInfo.InvariantCulture,out var end)) continue;
            var cue = new SubtitleCue(start.TotalSeconds,end.TotalSeconds,string.Join("\n",lines.Skip(pos+1)));
            if (IsDisplayable(cue)) cues.Add(cue);
        }
        return cues.OrderBy(x => x.from).ToList();
    }

    public static string ToSrt(IEnumerable<SubtitleCue> cues)
    {
        static string Stamp(double t) => FormatVttTime(t).Replace('.',',');
        return string.Concat(cues.Where(IsDisplayable).Select((c,i) =>
            $"{i+1}\n{Stamp(c.from)} --> {Stamp(c.to)}\n{c.content.Trim()}\n\n"));
    }

    public static string ToWebVtt(IReadOnlyList<SubtitleCue> cues)
    {
        var sb = new StringBuilder("WEBVTT\n\n");
        foreach (var cue in cues)
        {
            if (!IsDisplayable(cue)) continue;
            var text = cue.content.Trim();
            text = text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
            sb.Append(FormatVttTime(cue.from))
              .Append(" --> ")
              .Append(FormatVttTime(cue.to))
              .Append('\n')
              .Append(text)
              .Append("\n\n");
        }
        return sb.ToString();
    }

    private static string FormatVttTime(double seconds)
    {
        var ms = (long)Math.Round(Math.Max(0, seconds) * 1000.0);
        var hours = ms / 3_600_000;
        var minutes = (ms % 3_600_000) / 60_000;
        var secs = (ms % 60_000) / 1000;
        var rem = ms % 1000;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:D2}:{minutes:D2}:{secs:D2}.{rem:D3}");
    }
}
