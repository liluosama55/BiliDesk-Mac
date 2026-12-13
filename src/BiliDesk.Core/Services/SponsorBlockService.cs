using System.Globalization;
using System.Net;
using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>
/// SponsorBlock 社区片段服务（基于 BiliFlashDrop 兼容协议双节点）。
/// 任何失败均静默降级为空列表，不阻塞起播或影响播放。
/// </summary>
public sealed class SponsorBlockService
{
    private static readonly string[] ApiBases =
    {
        "https://bsb.prts.cc",
        "https://bsb.mugendaimewtype.com"
    };

    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(4);
    private const int CacheCap = 64;

    public static SponsorBlockService Instance { get; } = new();

    private readonly HttpClient _http;
    private int _preferredBase;
    private readonly Dictionary<string, IReadOnlyList<SponsorSegment>> _cache = new();
    private readonly Queue<string> _order = new();
    private readonly Dictionary<string, Task<IReadOnlyList<SponsorSegment>?>> _inflight = new();
    private readonly object _gate = new();

    private SponsorBlockService()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true
        })
        {
            Timeout = QueryTimeout
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "BiliDesk/SponsorBlock");
    }

    public async Task<IReadOnlyList<SponsorSegment>> GetRawAsync(
        string bvid, long cid, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(bvid) || cid <= 0) return Array.Empty<SponsorSegment>();

        var key = bvid + "|" + cid;
        Task<IReadOnlyList<SponsorSegment>?> task;
        var owner = false;

        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
            if (_inflight.TryGetValue(key, out var running))
            {
                task = running;
            }
            else
            {
                task = QueryAsync(bvid, cid, ct);
                _inflight[key] = task;
                owner = true;
            }
        }

        IReadOnlyList<SponsorSegment>? list;
        try
        {
            list = await task.ConfigureAwait(false);
        }
        catch
        {
            list = null;
        }

        if (owner)
        {
            lock (_gate) _inflight.Remove(key);
        }

        if (list == null) return Array.Empty<SponsorSegment>();

        lock (_gate)
        {
            if (!_cache.ContainsKey(key))
            {
                _cache[key] = list;
                _order.Enqueue(key);
                while (_order.Count > CacheCap) _cache.Remove(_order.Dequeue());
            }
        }
        return list;
    }

    private async Task<IReadOnlyList<SponsorSegment>?> QueryAsync(string bvid, long cid, CancellationToken ct)
    {
        var start = Volatile.Read(ref _preferredBase);
        for (var i = 0; i < ApiBases.Length; i++)
        {
            if (ct.IsCancellationRequested) return null;
            var index = (start + i) % ApiBases.Length;
            var (ok, list) = await TryQueryNodeAsync(ApiBases[index], bvid, cid, ct).ConfigureAwait(false);
            if (!ok) continue;

            if (index != Volatile.Read(ref _preferredBase))
                Volatile.Write(ref _preferredBase, index);
            return list;
        }
        return null;
    }

    private async Task<(bool ok, IReadOnlyList<SponsorSegment> list)> TryQueryNodeAsync(
        string apiBase, string bvid, long cid, CancellationToken ct)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(QueryTimeout);

            var url = apiBase + "/api/skipSegments?videoID=" + Uri.EscapeDataString(bvid) +
                      "&cid=" + cid.ToString(CultureInfo.InvariantCulture);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, Array.Empty<SponsorSegment>());

            var bytes = await resp.Content.ReadAsByteArrayAsync(linked.Token).ConfigureAwait(false);
            var parsed = Parse(bytes);
            return parsed == null ? (false, Array.Empty<SponsorSegment>()) : (true, parsed);
        }
        catch
        {
            return (false, Array.Empty<SponsorSegment>());
        }
    }

    public static IReadOnlyList<SponsorSegment>? Parse(ReadOnlyMemory<byte> utf8Json)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            var result = new List<SponsorSegment>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                if (!e.TryGetProperty("segment", out var seg) || seg.ValueKind != JsonValueKind.Array) continue;
                var parts = seg.EnumerateArray().ToArray();
                if (parts.Length < 2) continue;
                if (!parts[0].TryGetDouble(out var start) || !parts[1].TryGetDouble(out var end)) continue;

                long.TryParse(Str(e, "cid"), out var cid);
                result.Add(new SponsorSegment
                {
                    Cid = cid,
                    Category = Str(e, "category"),
                    ActionType = Str(e, "actionType"),
                    StartSec = start,
                    EndSec = end,
                    Uuid = Str(e, "UUID"),
                    Votes = Int(e, "votes")
                });
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) &&
           (v.ValueKind == JsonValueKind.String || v.ValueKind == JsonValueKind.Number)
            ? v.ToString() : "";

    private static int Int(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number &&
           v.TryGetInt32(out var n)
            ? n : 0;

    public static IReadOnlyList<SponsorSegment> Select(
        IReadOnlyList<SponsorSegment> raw, long cid, string? categoriesCsv)
    {
        if (raw.Count == 0) return Array.Empty<SponsorSegment>();

        var wanted = SplitCsv(categoriesCsv);
        if (wanted.Count == 0) return Array.Empty<SponsorSegment>();

        var list = new List<SponsorSegment>();
        foreach (var s in raw)
        {
            if (s.Cid > 0 && s.Cid != cid) continue;
            if (!string.Equals(s.ActionType, "skip", StringComparison.OrdinalIgnoreCase)) continue;
            if (s.Votes < 0) continue;
            if (!wanted.Contains(s.Category)) continue;
            if (s.EndMs <= s.StartMs) continue;
            list.Add(s);
        }
        list.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return list;
    }

    public static HashSet<string> SplitCsv(string? csv)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(csv)) return set;
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = part.Trim();
            if (t.Length > 0) set.Add(t);
        }
        return set;
    }
}
