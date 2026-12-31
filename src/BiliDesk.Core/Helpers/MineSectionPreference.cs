namespace BiliDesk.Helpers;

public static class MineSectionPreference
{
    public const string Folders = "folders";
    public const string History = "history";
    public const string WatchLater = "watchlater";
    public const string Default = Folders;

    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        History => History,
        WatchLater => WatchLater,
        _ => Default // 包括旧版 overview
    };

    public static string LabelOf(string? value) => Normalize(value) switch
    {
        History => "观看记录",
        WatchLater => "稍后再看",
        _ => "我的收藏"
    };
}
