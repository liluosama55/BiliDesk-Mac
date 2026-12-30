namespace BiliDesk.Helpers;

/// <summary>
/// 直播间清晰度请求的默认档。
/// 实测登录态下把 qn=0 交给服务端默认，返回的是 400（蓝光），而不是 10000（原画）；
/// 原画必须显式请求。自动档直接换算为 10000（原画），手动指定档位则原样请求。
/// </summary>
public static class LiveQualityPreference
{
    public const int AutoQn = 0;
    public const int OriginalQn = 10000;

    public static int RequestQn(int qn) => qn <= 0 ? OriginalQn : qn;
}
