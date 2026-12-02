using System.Text.Json;

namespace BiliDesk.Services;

public static class PlaybackProgressStore
{
    private static readonly object Gate = new();
    private static string? loaded;
    private static Dictionary<string,long> positions = new();
    private static string PathName => Path.Combine(AppPaths.DataDir,"playback-progress.json");
    private static void Load()
    {
        if (loaded == PathName) return; loaded = PathName;
        try { positions = File.Exists(PathName) ? JsonSerializer.Deserialize<Dictionary<string,long>>(File.ReadAllText(PathName)) ?? new() : new(); } catch { positions = new(); }
    }
    public static long Get(string bvid,long cid) { lock (Gate) { Load(); return positions.GetValueOrDefault(bvid + "|" + cid); } }
    public static void Save(string bvid,long cid,long seconds)
    {
        if (cid <= 0 || seconds < 0 || seconds > 86400) return;
        lock (Gate) { Load(); string key = bvid + "|" + cid; positions.Remove(key); positions[key] = seconds; while (positions.Count > 500) positions.Remove(positions.Keys.First()); PrivateFile.WriteAllText(PathName,JsonSerializer.Serialize(positions)); }
    }
}
