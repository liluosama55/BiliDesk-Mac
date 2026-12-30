using System.Text.RegularExpressions;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;
public sealed record DanmakuEntry(double time,string text,int mode,uint color,string? dmid = null);
public sealed record DanmakuOptions(int areaPercent,int opacityPercent,int fontScalePercent,int speedLevel,bool colorful, string textEffect = "heavy_ink", bool pillBackground = false);
public sealed record DanmakuPayload(long cid,List<DanmakuEntry> items,DanmakuOptions options);

public static class DanmakuService
{
    public static List<DanmakuEntry> Filter(IEnumerable<RawDanmaku> source,AppSettings settings)
    {
        var plain = new List<string>(); var patterns = new List<Regex>();
        foreach (var value in settings.DanmakuBlockKeywords.Split(new[] { '\n','\r',',','，',';','；' },StringSplitOptions.RemoveEmptyEntries)) {
            var rule = value.Trim(); if (rule.StartsWith("re:",StringComparison.OrdinalIgnoreCase)) {
                try { patterns.Add(new Regex(rule[3..],RegexOptions.IgnoreCase | RegexOptions.Compiled,TimeSpan.FromMilliseconds(50))); } catch (ArgumentException) { }
            } else if (rule.Length > 0) plain.Add(rule);
        }
        var seen = new Dictionary<string,int>(StringComparer.Ordinal); var result = new List<DanmakuEntry>();
        foreach (var item in source.OrderBy(x => x.Time)) {
            if (!double.IsFinite(item.Time) || item.Time < 0 || string.IsNullOrWhiteSpace(item.Text)) continue;
            if (item.Mode is not (1 or 2 or 3 or 4 or 5 or 6)) continue; // Advanced BAS/code rendering is not interpreted as executable content.
            if (item.Mode is 1 or 2 or 3 or 6 && !settings.DanmakuFilterScroll) continue;
            if (item.Mode is 4 or 5 && !settings.DanmakuFilterFixed) continue;
            if (item.Color != 0xFFFFFF && !settings.DanmakuFilterColorful) continue;
            if (plain.Any(p => item.Text.Contains(p,StringComparison.OrdinalIgnoreCase))) continue;
            bool blocked = false;
            for (int i = patterns.Count - 1; i >= 0; i--) {
                try { if (patterns[i].IsMatch(item.Text)) { blocked = true; break; } }
                catch (RegexMatchTimeoutException) { patterns.RemoveAt(i); }
            }
            if (blocked) continue;
            if (settings.DanmakuSmartFilter) {
                if (item.Text.Length > 30 || !item.Text.Any(char.IsLetterOrDigit)) continue;
                seen.TryGetValue(item.Text,out int count); if (count >= 4) continue; seen[item.Text] = count + 1;
            }
            if (item.Text.Length > 300) continue;
            result.Add(new(item.Time,item.Text,item.Mode,settings.DanmakuColorful ? item.Color : 0xFFFFFF,
                item.Dmid > 0 ? item.Dmid.ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
            if (result.Count >= 6000) break;
        }
        return result;
    }
    public static async Task<DanmakuPayload> LoadAsync(ApiClient api, PlaybackSession session, CancellationToken ct = default)
    {
        var context = await session.DanmakuContextAsync();
        var settings = SettingsStore.Instance;
        var items = await api.GetDanmakuAsync(context.cid, context.duration, 10000, ct).ConfigureAwait(false);
        var filtered = await Task.Run(() => Filter(items, settings), ct).ConfigureAwait(false);
        return new(context.cid, filtered, new(Math.Clamp(settings.DanmakuAreaPercent, 25, 100), Math.Clamp(settings.DanmakuOpacityPercent, 20, 100), Math.Clamp(settings.DanmakuFontScalePercent, 50, 300), Math.Clamp(settings.DanmakuSpeedLevel, 0, 4), settings.DanmakuColorful, settings.DanmakuTextEffect, settings.DanmakuPillBackground));
    }
}
