using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>Opt-in third-party segment lookup. Closed by default; failure never blocks playback.</summary>
public sealed class SponsorBlockService
{
    public static SponsorBlockService Instance { get; } = new();
    private readonly HttpClient http;
    private readonly object gate = new();
    private readonly Dictionary<string,IReadOnlyList<SponsorSegment>> cache = new();
    public SponsorBlockService(HttpClient? http = null) { this.http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(3) }; }
    public async Task<IReadOnlyList<SponsorSegment>> GetSegmentsAsync(string bvid,long cid,CancellationToken token = default)
    {
        var settings = SettingsStore.Instance;
        if (!settings.SponsorBlockEnabled || cid <= 0 || !System.Text.RegularExpressions.Regex.IsMatch(bvid,"^BV[0-9A-Za-z]{10}$")) return Array.Empty<SponsorSegment>();
        string key = bvid + "|" + cid; IReadOnlyList<SponsorSegment>? raw; lock (gate) cache.TryGetValue(key,out raw);
        try {
            if (raw is null) {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token); limit.CancelAfter(TimeSpan.FromSeconds(3));
                using var request = new HttpRequestMessage(HttpMethod.Get,"https://www.bsbsb.top/api/skipSegments?videoID=" + Uri.EscapeDataString(bvid));
                using var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,limit.Token); if (!response.IsSuccessStatusCode) return Array.Empty<SponsorSegment>();
                await using var stream = await response.Content.ReadAsStreamAsync(limit.Token); using var data = new MemoryStream(); byte[] buffer = new byte[8192]; int count;
                while ((count = await stream.ReadAsync(buffer,limit.Token)) > 0) { if (data.Length + count > 2_000_000) return Array.Empty<SponsorSegment>(); data.Write(buffer,0,count); }
                using var json = JsonDocument.Parse(data.ToArray()); if (json.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<SponsorSegment>();
                var list = new List<SponsorSegment>(); foreach (var e in json.RootElement.EnumerateArray()) {
                    if (!e.TryGetProperty("segment",out var span) || span.ValueKind != JsonValueKind.Array || span.GetArrayLength() != 2 || !span[0].TryGetDouble(out double start) || !span[1].TryGetDouble(out double end)) continue;
                    string Str(string name) => e.TryGetProperty(name,out var value) ? value.ToString() : "";
                    long.TryParse(Str("cid"),out long segmentCid); int.TryParse(Str("votes"),out int votes);
                    list.Add(new SponsorSegment { Cid = segmentCid, StartSec = start, EndSec = end, Category = Str("category"), ActionType = Str("actionType"), Votes = votes, Uuid = Str("UUID") });
                }
                raw = list; lock (gate) { if (cache.Count >= 64) cache.Remove(cache.Keys.First()); cache[key] = raw; }
            }
            if (!settings.SponsorBlockEnabled) return Array.Empty<SponsorSegment>();
            return Select(raw,cid,settings.SponsorBlockCategories);
        } catch { return Array.Empty<SponsorSegment>(); }
    }
    public static IReadOnlyList<SponsorSegment> Select(IReadOnlyList<SponsorSegment> raw,long cid,string? csv)
    {
        var categories = SplitCsv(csv);
        return raw.Where(s => s.Cid == cid && s.ActionType == "skip" && s.Votes >= 0 && categories.Contains(s.Category)
            && double.IsFinite(s.StartSec) && double.IsFinite(s.EndSec) && s.StartSec >= 0 && s.EndSec > s.StartSec && s.EndSec <= 86400)
            .OrderBy(s => s.StartSec).ToList();
    }
    public static HashSet<string> SplitCsv(string? csv) => (csv ?? "").Split(',',StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
}
