using System.Collections.ObjectModel;
using System.Text.Json;

namespace BiliDesk.Services;

/// <summary>Portable adaptation of upstream SearchHistoryService, with per-scope history and private atomic persistence.</summary>
public sealed class SearchHistoryService
{
    public static SearchHistoryService Instance { get; } = new();
    private static string LegacyFilePath => Path.Combine(AppPaths.DataDir, "search_history.json");
    private static string ScopedFilePath => Path.Combine(AppPaths.DataDir, "search_history_scopes.json");
    public static readonly string[] Scopes = { "video", "live", "bangumi", "history" };

    private readonly Dictionary<string, List<string>> scoped = new(StringComparer.OrdinalIgnoreCase)
    {
        ["video"] = new(),
        ["live"] = new(),
        ["bangumi"] = new(),
        ["history"] = new()
    };

    public ObservableCollection<string> Items { get; } = new();
    public event Action? Changed;

    private static string NormalizeScope(string? scope) =>
        scope is not null && Scopes.Contains(scope, StringComparer.OrdinalIgnoreCase) ? scope.ToLowerInvariant() : "video";

    public void Load()
    {
        foreach (var k in Scopes) scoped[k] = new();
        try
        {
            if (File.Exists(ScopedFilePath))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(ScopedFilePath));
                if (data is not null)
                {
                    foreach (var k in Scopes)
                    {
                        if (data.TryGetValue(k, out var arr) && arr is not null)
                            scoped[k] = arr.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
                    }
                }
            }
            else if (File.Exists(LegacyFilePath))
            {
                var legacy = JsonSerializer.Deserialize<string[]>(File.ReadAllText(LegacyFilePath)) ?? Array.Empty<string>();
                scoped["video"] = legacy.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
            }
        }
        catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
        SyncDefaultObservable();
    }

    public IReadOnlyList<string> GetItems(string scope) => scoped[NormalizeScope(scope)].ToArray();

    public void Add(string? value, string scope = "video")
    {
        var text = value?.Trim(); if (string.IsNullOrEmpty(text)) return;
        var key = NormalizeScope(scope);
        var list = scoped[key];
        list.RemoveAll(x => x.Equals(text, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, text);
        while (list.Count > 20) list.RemoveAt(list.Count - 1);
        SyncDefaultObservable();
        Save();
    }

    public void Remove(string value, string scope = "video")
    {
        var key = NormalizeScope(scope);
        if (scoped[key].RemoveAll(x => x.Equals(value, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            SyncDefaultObservable();
            Save();
        }
    }

    public void Clear(string scope = "video")
    {
        scoped[NormalizeScope(scope)].Clear();
        SyncDefaultObservable();
        Save();
    }

    private void SyncDefaultObservable()
    {
        Items.Clear();
        foreach (var item in scoped["video"]) Items.Add(item);
    }

    private void Save()
    {
        try
        {
            PrivateFile.WriteAllText(ScopedFilePath, JsonSerializer.Serialize(scoped));
            PrivateFile.WriteAllText(LegacyFilePath, JsonSerializer.Serialize(scoped["video"].ToArray()));
            Changed?.Invoke();
        }
        catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
    }
}
