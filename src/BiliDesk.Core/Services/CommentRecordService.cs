using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

public sealed class CommentRecordService
{
    public static CommentRecordService Instance { get; } = new();
    private const int Limit = 500;
    private static string FilePath => Path.Combine(AppPaths.DataDir, "comment_records.json");
    private readonly object _gate = new();
    private List<CommentRecord>? _records;
    private CommentRecordService() { }
    public event Action? Changed;

    private List<CommentRecord> Records => _records ??= File.Exists(FilePath)
        ? (JsonSerializer.Deserialize<List<CommentRecord>>(File.ReadAllText(FilePath)) ?? [])
            .Where(r => r != null).Take(Limit).ToList()
        : [];

    public List<CommentRecord> GetAll()
    {
        lock (_gate)
        {
            try { return [.. Records]; }
            catch (Exception ex) { CoreDiagnostics.ReportError(ex); return []; }
        }
    }

    public void Add(CommentRecord record) => Update(list =>
    {
        list.RemoveAll(r => r.Id == record.Id || (record.Rpid > 0 && r.Rpid == record.Rpid));
        list.Insert(0, record);
        if (list.Count > Limit) list.RemoveAt(Limit);
        return true;
    });

    public void RemoveByRpid(long rpid) => Update(list => rpid > 0 && list.RemoveAll(r => r.Rpid == rpid) > 0);
    public void RemoveById(string id) => Update(list => list.RemoveAll(r => r.Id == id) > 0);
    public void Clear() => Update(list => true, clear: true);

    // A local storage failure must not turn a successful remote post into a retry.
    private void Update(Func<List<CommentRecord>, bool> change, bool clear = false)
    {
        try
        {
            lock (_gate)
            {
                List<CommentRecord> next = clear ? [] : [.. Records];
                if (!change(next)) return;
                PrivateFile.WriteAllText(FilePath, JsonSerializer.Serialize(next));
                _records = next;
            }
            Changed?.Invoke();
        }
        catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
    }
}
