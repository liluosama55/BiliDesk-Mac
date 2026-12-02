using System.Text.Json;
namespace BiliDesk.Services;

/// <summary>Local per-account/per-UP baseline. Browsing the aggregate feed does not mark new posts read.</summary>
public static class DynamicSeenStore
{
    private static readonly object Gate = new();
    private static Dictionary<string,string>? values;
    private static string FilePath => Path.Combine(AppPaths.DataDir,"dynamic-seen.json");
    private static Dictionary<string,string> Values { get { if (values is not null) return values; try { values = JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(FilePath)); } catch { } return values ??= new(); } }
    public static bool Observe(long account,long up,string bvid) {
        if (account <= 0 || up <= 0 || string.IsNullOrWhiteSpace(bvid)) return false;
        lock (Gate) { string key = account + ":" + up; if (Values.TryGetValue(key,out var previous)) return previous != bvid; Values[key] = bvid; return false; }
    }
    public static void MarkSeen(long account,long up,string bvid) { if (account <= 0 || up <= 0 || string.IsNullOrWhiteSpace(bvid)) return; lock (Gate) { Values[account + ":" + up] = bvid; Flush(); } }
    public static void Flush() { lock (Gate) { if (Values.Count > 4000) values = Values.Skip(Values.Count - 4000).ToDictionary(p => p.Key,p => p.Value); try { PrivateFile.WriteAllText(FilePath,JsonSerializer.Serialize(Values)); } catch (Exception ex) { CoreDiagnostics.ReportError(ex); } } }
}
