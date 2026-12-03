using BiliDesk.Models;

namespace BiliDesk.Services;

/// <summary>Global non-destructive content filter (title and UP author keyword shielding).</summary>
public sealed class FilterService
{
    public static FilterService Instance { get; } = new();

    private static readonly char[] Separators = { ' ', ',', '，', '、', ';', '；', '\t', '\n', '\r' };

    private string _titleKeyword = "";
    private string _upKeyword = "";
    private string[] _titleTerms = Array.Empty<string>();
    private string[] _upTerms = Array.Empty<string>();

    public event Action? Changed;

    public string TitleKeyword
    {
        get => _titleKeyword;
        set
        {
            var next = value ?? "";
            if (_titleKeyword == next) return;
            _titleKeyword = next;
            _titleTerms = ParseTerms(next);
            Changed?.Invoke();
        }
    }

    public string UpKeyword
    {
        get => _upKeyword;
        set
        {
            var next = value ?? "";
            if (_upKeyword == next) return;
            _upKeyword = next;
            _upTerms = ParseTerms(next);
            Changed?.Invoke();
        }
    }

    public bool HasFilter => _titleTerms.Length > 0 || _upTerms.Length > 0;

    public string Description
    {
        get
        {
            if (!HasFilter) return "未设置屏蔽规则";
            var parts = new List<string>(2);
            if (_titleTerms.Length > 0) parts.Add($"标题含 {string.Join(" / ", _titleTerms)}");
            if (_upTerms.Length > 0) parts.Add($"UP 主含 {string.Join(" / ", _upTerms)}");
            return "已屏蔽：" + string.Join(" · ", parts);
        }
    }

    public void Set(string? titleKeyword, string? upKeyword)
    {
        var nt = titleKeyword ?? "";
        var nu = upKeyword ?? "";
        if (_titleKeyword == nt && _upKeyword == nu) return;
        _titleKeyword = nt;
        _upKeyword = nu;
        _titleTerms = ParseTerms(nt);
        _upTerms = ParseTerms(nu);
        Changed?.Invoke();
    }

    public void Clear()
    {
        if (!HasFilter && _titleKeyword.Length == 0 && _upKeyword.Length == 0) return;
        _titleKeyword = "";
        _upKeyword = "";
        _titleTerms = Array.Empty<string>();
        _upTerms = Array.Empty<string>();
        Changed?.Invoke();
    }

    /// <summary>Returns true if the item is allowed (NOT shielded).</summary>
    public bool Allows(VideoItem item)
    {
        if (!HasFilter) return true;
        if (_titleTerms.Length > 0 && !string.IsNullOrEmpty(item.Title))
        {
            foreach (var term in _titleTerms)
                if (item.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return false;
        }
        if (_upTerms.Length > 0 && !string.IsNullOrEmpty(item.Author))
        {
            foreach (var term in _upTerms)
                if (item.Author.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return false;
        }
        return true;
    }

    public List<VideoItem> Filter(IEnumerable<VideoItem> items)
        => HasFilter ? items.Where(Allows).ToList() : items.ToList();

    private static string[] ParseTerms(string raw)
        => string.IsNullOrWhiteSpace(raw)
            ? Array.Empty<string>()
            : raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
