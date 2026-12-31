using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

public record DownloadStream(int Id, string Label, string Url, long Bandwidth);
public record DownloadOptions(List<DownloadStream> Videos, List<DownloadStream> Audios, bool IsPreview);

/// <summary>
/// 哔哩哔哩 API 客户端: 带浏览器 UA、Cookie、WBI 签名与风控降级逻辑
/// </summary>
public class ApiClient : IDisposable
{
    /// <summary>
    /// 请求头里的 UA。
    ///
    /// **不要**在结尾加上 "Edg/126.0.0.0" 这类浏览器品牌后缀 —— 实测(2026-09-24, 冷启动单请求)
    /// 同一个评论接口: 纯 Chrome UA 返回 20 条, 带 Edg 后缀直接 `-352`(风控)。
    /// 这类后缀会被 B 站的风控当成"非真实浏览器会话", 表现是接口时好时坏、返回被降级的短列表。
    /// 字符串本体收敛在 HttpDefaults 一份, 全项目所有出站请求共用同一份。
    /// </summary>
    private const string Ua = HttpDefaults.UserAgent;

    // bilibili 官方 JS 中的 mixinKey 置换表
    private static readonly int[] MixinKeyEncTab =
    {
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35, 27, 43, 5, 49,
        33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13, 37, 48, 7, 16, 24, 55, 40, 61,
        26, 17, 0, 1, 60, 51, 30, 4, 22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36,
        20, 34, 44, 52
    };

    private readonly HttpClient _http;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(long oid, int type, int mode, int page), string> _commentOffsets = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(long aid, long cid), VideoShotInfo> _videoShotCache = new();
    private sealed record WbiKeyPair(string Img, string Sub);
    private volatile WbiKeyPair? _wbiKeys;
    private string? _buvid3;
    private string? _buvid4;
    private string? _lastNonJsonBody;

    public ApiClient() : this(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(3),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        EnableMultipleHttp2Connections = true
    }) { }

    // Injectable transport keeps search contract tests offline and deterministic.
    public ApiClient(HttpMessageHandler handler)
    {
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", Ua);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        SessionManager.Instance.FingerprintResetRequested += ResetBuvidCache;
    }

    public void Dispose()
    {
        SessionManager.Instance.FingerprintResetRequested -= ResetBuvidCache;
        _http.Dispose();
    }

    // ---------------------------------------------------------------- 基础请求

    private async Task<(int code, string? msg, JsonElement? data)> GetJsonAsync(
        string url, Dictionary<string, string>? ps, bool sign = false, bool allowRetry = true,
        string? referer = null, bool fingerprint = true, string payloadKey = "data",
        int riskRetries = RiskRetryMax, CancellationToken ct = default)
    {
        ps ??= new Dictionary<string, string>();
        WbiKeyPair? usedWbiKeys = null;
        if (sign)
        {
            string? mixin;
            try
            {
                (usedWbiKeys, mixin) = await GetMixinKeyAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (-3, "请求已取消", null);
            }
            if (mixin == null) return (-400, "WBI 密钥获取失败", null);
            SignParams(ps, mixin);
        }

        var fullUrl = url + "?" + string.Join("&",
            ps.Select(kv => $"{kv.Key}={Enc(kv.Value)}"));

        byte[]? rawBytes = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, fullUrl);
            // fingerprint=false 时**故意不带**设备指纹 Cookie(见 GetCommentsAsync 的说明)
            if (fingerprint)
            {
                var anonymousSearch = IncognitoService.Instance.IsActive &&
                    (url.Contains("/search/", StringComparison.Ordinal) || url.EndsWith("/suggest", StringComparison.Ordinal));
                var cookie = AppendFingerprint(anonymousSearch ? "" : SessionManager.Instance.BuildCookieHeader());
                if (cookie.Length > 0) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
            // Referer 逐请求设置: 部分接口(如空间)校验 Referer 域名
            req.Headers.TryAddWithoutValidation("Referer", referer ?? "https://www.bilibili.com/");

            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            rawBytes = await resp.Content.ReadAsByteArrayAsync(reqCts.Token);
            int code;
            string? msg;
            JsonElement? data;
            using (var doc = JsonDocument.Parse(rawBytes))
            {
                var root = doc.RootElement;
                code = root.TryGetProperty("code", out var c) ? c.GetInt32() : -999;
                msg = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() : null;
                // Clone: 脱离 JsonDocument 生命周期, 否则返回的是悬空引用
                //
                // ★ payloadKey: 绝大多数接口把载荷放在根级 "data" 下, 但 **PGC 那套不是** ——
                //   pgc/view/web/season 直接把内容放在根级 "result" 下, 压根没有 "data"。
                //   对它照常取 "data" 会拿到 null, 而接口明明返回 code=0 / message=success,
                //   表现就是"明明调通了却说什么都没拿到", 极难往接口本身头上想。
                //   调用方按接口的形状传 "result" 即可(见 GetBangumiDetailAsync)。
                data = root.TryGetProperty(payloadKey, out var d) &&
                       d.ValueKind != JsonValueKind.Null ? d.Clone() : null;
            }

            // WBI 签名过期(-403)时刷新密钥重试一次
            if (sign && allowRetry && code == -403)
            {
                InvalidateWbiKeys(usedWbiKeys);
                // ★ fingerprint 必须原样透传(以前漏了, 会退回默认 true):
                //   故意不带指纹的调用方只有一个 —— 未登录评论(GetCommentsAsync, 匿名读评论
                //   不该留下设备痕迹)。它一旦撞上 -403, 重试就会突然**带上**指纹, 把"匿名访问"
                //   变成"带设备指纹访问", 正好与该调用点的用意相反。参数原样传下去才不会走样。
                return await GetJsonAsync(url, ps, sign: true, allowRetry: false,
                    referer: referer, fingerprint: fingerprint, payloadKey: payloadKey,
                    riskRetries: riskRetries, ct: ct).ConfigureAwait(false);
            }

            // -412「request was banned」= IP 级限流。
            // 改为短抖动快速重试两次（约 200ms → 700ms），总尝试次数不变，取消 token 立即生效。
            if (riskRetries > 0 && code == RiskRateLimitedCode)
            {
                var attempt = RiskRetryMax - riskRetries;
                var delayMs = RiskBackoffMs + attempt * 450 + Random.Shared.Next(0, 120);
                System.Diagnostics.Debug.WriteLine(
                    $"[Api] {url} 命中 -412(IP 限流), 短退避 {delayMs}ms 后重试");
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                return await GetJsonAsync(url, ps, sign: sign, allowRetry: allowRetry,
                    referer: referer, fingerprint: fingerprint, payloadKey: payloadKey,
                    riskRetries: riskRetries - 1, ct: ct).ConfigureAwait(false);
            }

            // 退避重试之后**仍然是** -412: 说明限流窗口比我们退避的那一下更长。
            // 给一句能看懂的话, 别把 "request was banned" 这种裸英文甩给用户 ——
            // 它看起来像"账号被封了", 而实际只是"这个 IP 暂时请求过密"。
            if (code == RiskRateLimitedCode)
                return (code, "当前网络请求过于频繁(B站限流), 请稍候再试", data);

            return (code, msg, data);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (-3, "请求已取消", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (allowRetry && !ct.IsCancellationRequested)
            {
                try { await Task.Delay(350, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return (-3, "请求已取消", null);
                }
                return await GetJsonAsync(url, ps, sign: sign, allowRetry: false,
                    referer: referer, fingerprint: fingerprint, payloadKey: payloadKey,
                    riskRetries: riskRetries, ct: ct).ConfigureAwait(false);
            }
            return (-1, ex is TaskCanceledException ? "网络请求超时，请稍后重试" : "网络请求失败: " + ex.Message, null);
        }
        catch (JsonException)
        {
            if (rawBytes is { Length: > 0 })
            {
                int keep = Math.Min(rawBytes.Length, 4096);
                _lastNonJsonBody = Encoding.UTF8.GetString(rawBytes, 0, keep);
            }
            else
            {
                _lastNonJsonBody = "";
            }
            return (-2, "响应解析失败", null);
        }
    }

    // ---------------------------------------------------------------- WBI 签名

    private readonly object _wbiGate = new();
    private Task? _wbiRefreshTask;
    private long _wbiEpoch;

    private void InvalidateWbiKeys(WbiKeyPair? expected = null)
    {
        lock (_wbiGate)
        {
            if (expected != null && !ReferenceEquals(_wbiKeys, expected)) return;
            _wbiEpoch++;
            _wbiKeys = null;
            _wbiRefreshTask = null;
        }
    }

    private async Task<(WbiKeyPair? keys, string? mixin)> GetMixinKeyAsync(CancellationToken ct = default)
    {
        var keys = _wbiKeys;
        if (keys == null)
        {
            Task refresh;
            lock (_wbiGate)
            {
                if (_wbiKeys == null && _wbiRefreshTask == null)
                {
                    long epoch = _wbiEpoch;
                    Task? started = null;
                    started = Task.Run(async () =>
                    {
                        try { await RefreshWbiKeysAsync(epoch).ConfigureAwait(false); }
                        finally
                        {
                            lock (_wbiGate)
                            {
                                if (ReferenceEquals(_wbiRefreshTask, started))
                                    _wbiRefreshTask = null;
                            }
                        }
                    });
                    _wbiRefreshTask = started;
                }
                refresh = _wbiRefreshTask ?? Task.CompletedTask;
            }
            await refresh.WaitAsync(ct).ConfigureAwait(false);
            keys = _wbiKeys;
            if (keys == null) return (null, null);
        }

        var mixin = new StringBuilder(32);
        foreach (var i in MixinKeyEncTab.Take(32)) mixin.Append((keys.Img + keys.Sub)[i]);
        return (keys, mixin.ToString());
    }

    private async Task RefreshWbiKeysAsync(long expectedEpoch)
    {
        try
        {
            // 注意: nav 接口未登录时返回 -101, 但 data 里仍带有 wbi 密钥, 不能判 code==0
            var (_, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/nav", null).ConfigureAwait(false);
            if (data == null) return;

            if (data.Value.TryGetProperty("wbi_img", out var wi) &&
                wi.TryGetProperty("img_url", out var iu) &&
                wi.TryGetProperty("sub_url", out var su) &&
                iu.ValueKind == JsonValueKind.String &&
                su.ValueKind == JsonValueKind.String)
            {
                var img = NameOnly(iu.GetString()!);
                var sub = NameOnly(su.GetString()!);
                if (img.Length > 0 && sub.Length > 0)
                {
                    lock (_wbiGate)
                    {
                        if (_wbiEpoch == expectedEpoch)
                            _wbiKeys = new WbiKeyPair(img, sub);
                    }
                }
            }
        }
        catch
        {
            // 忽略
        }
    }

    private static string NameOnly(string url)
    {
        var idx = url.LastIndexOf('/');
        var file = idx >= 0 ? url[(idx + 1)..] : url;
        var dot = file.LastIndexOf('.');
        return dot > 0 ? file[..dot] : file;
    }

    private static void SignParams(Dictionary<string, string> ps, string mixin)
    {
        ps.Remove("w_rid"); // Retries must not include the previous signature in their input.
        ps["wts"] = DateTimeOffset.Now.ToUnixTimeSeconds().ToString();
        var query = string.Join("&",
            ps.OrderBy(kv => kv.Key, StringComparer.Ordinal)
              .Select(kv => $"{kv.Key}={Enc(kv.Value)}"));
        ps["w_rid"] = Hashing.Md5Hex(query + mixin);
    }

    /// <summary>与 bilibili 前端一致的参数编码(等价 urllib.urlencode + 过滤!'()*)</summary>
    private static string Enc(string v)
    {
        var s = Uri.EscapeDataString(v)
            .Replace("%21", "!").Replace("%27", "'").Replace("%28", "(")
            .Replace("%29", ")").Replace("%2A", "*");
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch is '!' or '\'' or '(' or ')' or '*') continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- 设备指纹

    /// <summary>
    /// 获取设备指纹 Cookie(buvid3/buvid4, 降低风控 -352 触发概率的关键)。
    ///
    /// ★★ 这里有一个**直接影响推荐准确度**的要点: 优先复用已有那一对, 别每次都要新的。
    ///
    /// 为什么: 推荐系统靠 (buvid3 + buvid4) 认"这是同一台设备"。而
    /// `x/frontend/finger/spi` **每次调用都发一对全新的** —— 实测把已有的 buvid3/buvid4
    /// 带上再去调它, 它照样回吐两个新的, 完全不做 round-trip。所以每次启动都换一对,
    /// 等于每次开机都变成一台"从未见过的设备": 推荐模型每次从零冷启动,
    /// 用户看到的就是"推的东西东一榔头西一棒槌"。
    ///
    /// 现在的顺序: 内存 → 本地已存(session.json) → 两边都没有才真去请求 spi,
    /// 并把拿到的那一对**落盘**(见 SessionManager.SetBuvid4)。
    /// 于是正常使用下, 一台设备的身份是稳定的。
    /// </summary>
    public async Task EnsureBuvidAsync()
    {
        // 内存里这一对齐全, 直接用
        if (!string.IsNullOrEmpty(_buvid3) && !string.IsNullOrEmpty(_buvid4)) return;

        // 不全就先把本地存的补进来(buvid3 / buvid4 都可能只缺一个)
        var sess = SessionManager.Instance.Current;
        _buvid3 ??= sess.Buvid3;
        _buvid4 ??= sess.Buvid4;

        // 补齐后完整了 —— 不需要再打网络请求
        if (!string.IsNullOrEmpty(_buvid3) && !string.IsNullOrEmpty(_buvid4)) return;

        try
        {
            var (code, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/frontend/finger/spi", null);
            if (sess != SessionManager.Instance.Current) return;
            if (code == 0 && data != null)
            {
                // ★ 只补**缺的那一半**, 已有的绝不覆盖。
                //   spi 一次给两个, 但已有的那个往往比它给的这个更"旧"、更被服务端认过 ——
                //   假如本地只缺 buvid4(老版本升上来的用户就是这样), 无条件把 b_3 也收下,
                //   就会出现"内存用新 buvid3、磁盘留旧 buvid3"的分叉:
                //   下次启动读回来的是旧 buvid3 + 新 buvid4, 等于又换了一次设备身份。
                if (string.IsNullOrEmpty(_buvid3) &&
                    data.Value.TryGetProperty("b_3", out var b3) &&
                    b3.ValueKind == JsonValueKind.String)
                {
                    _buvid3 = b3.GetString();
                    if (!string.IsNullOrEmpty(_buvid3)) SessionManager.Instance.SetBuvid3(_buvid3);
                }
                if (string.IsNullOrEmpty(_buvid4) &&
                    data.Value.TryGetProperty("b_4", out var b4) &&
                    b4.ValueKind == JsonValueKind.String)
                {
                    _buvid4 = b4.GetString();
                    // ★ 必须落盘: 不存的话下次启动又变成一台新设备(见上面那段说明)
                    if (!string.IsNullOrEmpty(_buvid4)) SessionManager.Instance.SetBuvid4(_buvid4);
                }
            }
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>在 Cookie 基础上附加设备指纹(buvid3/buvid4)</summary>
    private string AppendFingerprint(string cookie)
    {
        if (!string.IsNullOrEmpty(_buvid3) && !cookie.Contains("buvid3", StringComparison.Ordinal))
            cookie = cookie.Length > 0 ? cookie + "; buvid3=" + _buvid3 : "buvid3=" + _buvid3;
        if (!string.IsNullOrEmpty(_buvid4) && !cookie.Contains("buvid4", StringComparison.Ordinal))
            cookie = cookie.Length > 0 ? cookie + "; buvid4=" + _buvid4 : "buvid4=" + _buvid4;
        return cookie;
    }

    // ---------------------------------------------------------------- 写操作风控预热

    /// <summary>
    /// 从 Referer 推导 Origin。web 端每个 POST 都带它, 且必须与 Referer 同源。
    /// Referer 是页面地址(带路径), Origin 只要 origin 部分。
    /// </summary>
    private static string OriginFor(string? referer)
    {
        if (string.IsNullOrEmpty(referer)) return "https://www.bilibili.com";
        var i = referer.IndexOf("://", StringComparison.Ordinal);
        if (i < 0) return "https://www.bilibili.com";
        var rest = referer[(i + 3)..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? referer : referer[..(i + 3 + slash)];
    }

    /// <summary>写操作预热是否已经做过(每进程一次, 失败不重试以免拖慢用户点击)</summary>
    private bool _writeReady;

    /// <summary>
    /// B 站的 IP 级限流码: <c>-412 request was banned</c>(2026-10-17 实测钉死)
    ///
    /// ★ 它**不是**账号/设备被封: 实测同一 IP 上"这一秒 -412、下一秒 code=0",
    ///   且**完全不带 cookie** 也照样被拦 ⇒ 与 buvid、登录态、参数都无关。
    ///   表现形式是短时间内请求过密, 退避一下就好(见 GetJsonAsync 里那处重试)。
    /// </summary>
    private const int RiskRateLimitedCode = -412;

    /// <summary>-412 命中后的短抖动基数(毫秒)；配合跳档约 200ms → 700ms，不再白等 4.5s。</summary>
    private const int RiskBackoffMs = 200;

    /// <summary>-412 最多重试几次(见 GetJsonAsync 里那处的实测依据)</summary>
    private const int RiskRetryMax = 2;

    /// <summary>
    /// 清掉内存里的设备指纹缓存(下次 <see cref="EnsureBuvidAsync"/> 会重新领并落盘)。
    ///
    /// ★★ 为什么需要它(2026-10-12 16:33 实测, 用户报"退出登录再登进去风控又出现"):
    ///   <see cref="EnsureBuvidAsync"/> 第一句是"内存里这一对齐全就直接返回" ——
    ///   这是为了"一台设备的身份稳定"(见该方法注释)。但退出登录会删掉 session.json,
    ///   而这个单例的 `_buvid3/_buvid4` **不会**跟着清 ⇒ 重新登录后它直接短路,
    ///   既不重新领也不落盘 ⇒ 磁盘上 buvid 是空的, 写接口报风控。
    ///   由 <see cref="SessionManager.Clear"/> 调用。
    /// </summary>
    public void ResetBuvidCache()
    {
        _buvid3 = null;
        _buvid4 = null;
        _writeReady = false;
        InvalidateWbiKeys();
        lock (_detailCacheGate)
        {
            _detailCacheEpoch++;
            _detailCache.Clear();
        }
        _imgStrCache = _coverImgStrCache = null;
    }

    /// <summary>
    /// 供启动时调用的写操作预热(见 <see cref="EnsureWriteReadyAsync"/>)。
    ///
    /// ★ 为什么要单独暴露: 预热放在"用户第一次点赞"那一刻的话, 那一次点击要多等
    ///   一个网络往返, 体感就是"点了没反应"。启动 1.5 秒后静默做掉, 用户无感。
    /// </summary>
    public Task WarmUpWriteAsync() => EnsureWriteReadyAsync();

    /// <summary>
    /// 当前屏幕分辨率(上报设备指纹用)。取不到就给一个常见的桌面值 ——
    /// 这个字段服务端只校验存在性, 不影响任何判断, 所以失败不需要重试。
    /// </summary>
    public static Func<string>? ScreenResolutionProvider { get; set; }

    private static string ScreenRes() => ScreenResolutionProvider?.Invoke() ?? "1920x1080";

    /// <summary>
    /// 写操作(点赞/投币/收藏/三连)发出前的最后一道风控预热。
    ///
    /// ★★ 为什么需要它(2026-10-12 用户报"冷门视频点赞报 -352 风控现在依然存在"):
    ///   B 站的写接口有**三层**设备身份校验, 缺任何一层都可能 -352:
    ///     1) buvid3/buvid4 —— 光"有"不够, 还必须 POST 一次
    ///        `/x/internal/gaia-gateway/ExClimbWuzhi` 才算"激活";
    ///        未激活的指纹服务端视为无效, 读接口照过、写接口判风控。
    ///     2) b_nut / sid / buvid_fp / b_lsid —— 登录会话特征(2026-11-12 已补到 Cookie 头)。
    ///     3) Origin 头 —— web 端 POST 都带, 缺了会被判成非浏览器客户端。
    ///
    /// ★ 实测基线(探针 bd-probe-like2/3/4/5, 全程未改用户点赞状态):
    ///   · 对本人冷门投稿(播放 7762、赞 0)打 like=1 → **成功**(65006/0),
    ///     说明"当前账号 + 当前 Cookie + 当前代码路径"本身是通的;
    ///   · 补 b_nut/b_lsid/buvid_fp/dm_img/Origin 与不补, 返回码完全一样
    ///     ⇒ 这几项在**探针环境**下不是必要条件;
    ///   · 评论点赞 /x/v2/reply/action 同样全放行(不存在的 rpid 也返 0)。
    ///
    /// ★★ 当时据此推断"根因是冷启动未激活指纹"——**那个推断是错的**, 别沿用。
    ///   真根因(2026-10-12 用户对照实验定位): "退出登录 → 重新扫码登录"这条路上
    ///   `EnsureBuvidAsync` 的内存短路导致 buvid 从未落盘(session.json 里是空的),
    ///   见 <see cref="ResetBuvidCache"/> 与 SessionManager.Clear。
    ///   ⇒ 探针查不出问题**不等于**代码没问题: 探针的 ApiClient 是全新实例(内存为空),
    ///     而用户跑的是长驻进程(退出登录不清内存)。**"探针复现不了"本身就是一条线索** ——
    ///     要找"探针与真实进程的差异", 而不是回头怀疑用户或账号。
    ///   预热本身仍有价值(激活未激活的指纹是已知风控面), 保留。
    ///
    /// ★ 实测(2026-10-12, 探针 bd-probe-wuzhi, 只读):
    ///   这个接口返回 `{"code":130212,"message":"130212","data":null}` —— **不是错误**。
    ///   社区里同样如此(bilibili-api issue #691 有人专门问过这个码),
    ///   它是"已收到但不需要响应"的意思, 之后写接口仍可正常放行。
    ///   所以**不要**因为看到非 0 码就以为激活失败而反复重试。
    ///
    /// ★ 每进程只做一次且不阻塞失败: 预热失败就照常发写请求(退回预热前的行为),
    ///   绝不让"防风控"本身变成"不能点赞"。
    /// </summary>
    private async Task EnsureWriteReadyAsync()
    {
        if (_writeReady) return;
        _writeReady = true;   // 先置位: 失败也不重试(避免每次点赞都多打一次预热请求)

        // 第一层: 设备指纹必须存在(读接口已经在用, 通常已经是现成的)
        await EnsureBuvidAsync();

        // 第二层: 激活 buvid。**光拿到 buvid3/buvid4 不算激活** —— 还必须 POST 一次
        //   `/x/internal/gaia-gateway/ExClimbWuzhi` 把设备指纹上报, 服务端才认这个设备。
        //   未激活的指纹: 读接口照过、写接口判风控(这正是"能看不能赞"的根因之一)。
        //
        // ★ 请求形态按社区实测文档(SocialSisterYi/bilibili-API-collect issue #933):
        //     POST https://api.bilibili.com/x/internal/gaia-gateway/ExClimbWuzhi
        //     Content-Type: application/x-www-form-urlencoded
        //     表单字段 payload = 一串 JSON(里面是 WebGL/分辨率/时间戳等设备特征)
        //     Cookie 需要 buvid3 / buvid4 / b_nut
        //   payload 里的编号字段服务端只校验存在性, 用公开常量即可。
        // ★ 不需要登录态, 失败/无响应都不影响主流程。
        try
        {
            if (string.IsNullOrEmpty(_buvid3)) return;

            var cookie = "buvid3=" + _buvid3;
            if (!string.IsNullOrEmpty(_buvid4)) cookie += "; buvid4=" + _buvid4;
            var bNut = SessionManager.Instance.Current.BNut;
            if (!string.IsNullOrEmpty(bNut)) cookie += "; b_nut=" + bNut;

            // payload: 设备特征。分辨率用真实屏幕, 其余用公开常量(服务端只验存在性)。
            //   ★ 用 WinForms 的 Screen 而不是 WPF 的 SystemParameters: ApiClient 不依赖 WPF,
            //     而这是一个可能在非 UI 线程上跑的 Service(探针/后台任务都直接调它)。
            var res = ScreenRes();
            var payload = "{\"3064\":1,\"5062\":\"" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                + "\",\"03bf\":\"https%3A%2F%2Fwww.bilibili.com%2F\",\"39c8\":\"333.1007.fp.risk\""
                + ",\"34f1\":\"\",\"d402\":\"\",\"654a\":\"\",\"6e7c\":\"" + res
                + "\",\"3c43\":{\"2673\":1,\"5766\":24,\"6527\":0,\"7003\":1,\"807e\":1}}";

            using var req = new HttpRequestMessage(HttpMethod.Post,
                "https://api.bilibili.com/x/internal/gaia-gateway/ExClimbWuzhi");
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["payload"] = payload
            });
            await _http.SendAsync(req);
        }
        catch
        {
            // 预热失败不阻塞: 见方法注释
        }
    }

    // ---------------------------------------------------------------- 业务接口

    /// <summary>热门视频</summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetPopularAsync(int pn)
    {
        return await GetVideoListAsync(
            "https://api.bilibili.com/x/web-interface/popular",
            new Dictionary<string, string> { ["ps"] = "20", ["pn"] = pn.ToString() });
    }

    /// <summary>
    /// 分区内容(**B站现行分区页的数据源**)。原生分区页走这个。
    ///
    /// ★★★ 2026-10-17 整体重做(用户报"分区视频数据有问题, 重新做该功能")。
    ///
    ///   根因: 旧实现走 <c>ranking/v2?rid=旧tid</c>(美食=211)。实测那个组合返回的是
    ///   **约 564 天前**的陈旧榜单 —— 20 个分区里中位年龄普遍 560~580 天, 这就是
    ///   "数据有问题" 的直接来源。而 B站网页版现行分区页(/c/food/)用的是
    ///   <c>region/feed/rcmd</c> + **v2 tid**(美食=1020), 实测中位年龄只有 3~9 天,
    ///   与用户截图里的内容完全一致。
    ///
    ///   接口: <c>GET /x/web-interface/region/feed/rcmd?display_id={n}&amp;request_cnt={20}
    ///   &amp;from_region={v2tid}&amp;device=web&amp;plat=30</c>, 数据在 <c>data.archives[]</c>。
    ///
    ///   实测(2026-10-17, 带 buvid 设备指纹):
    ///     · <c>from_region</c> 只认 **v2 tid**(1001~1031); 传旧 tid(211/1/3…)一律 -400。
    ///     · <c>request_cnt</c> 上限 20: 21 起返回 62013「暂时没有更多内容了」。
    ///     · <c>display_id</c> 是**游标**, 从 1 递增即可持续翻页: 美食 25 页 = 500 条不重复,
    ///       页间重复率随深度上升(第 20 页仍有 2 条新的), 说明服务端在滚动推荐池。
    ///     · 条目字段(aid/bvid/cid/title/cover/duration/pubdate/stat{view,like,danmaku}/author{mid,name})
    ///       与 popular 的**语义**同构, 但**字段名有两处不同**: 封面是 <c>cover</c> 而不是 <c>pic</c>,
    ///       UP 主是 <c>author{}</c> 而不是 <c>owner{}</c>。
    ///       <see cref="ParseVideoItem"/> 两种都认 —— 只认前者的话分区页会"标题正常、封面全灰、
    ///       UP 主名空白"(探针 bd-probe-zone 抓着这个 bug)。
    ///
    ///   ★ 为什么要设备指纹(buvid): 不带 cookie 时, 鬼畜/vlog/小剧场 会返回
    ///     62013「暂时没有更多内容了」(空列表), 带上就正常 —— 又是一处"看起来像接口没数据、
    ///     其实是风控认不出设备"的坑。所以 <see cref="GetJsonAsync"/> 默认就带指纹。
    ///
    ///   ★ 为什么不做"热门+最新混合"了(旧实现的思路): 既然这个接口本身就是
    ///     "按分区 + 按质量 + 近期" 的推荐流, 混入就不需要了 —— 旧的混合是为了绕开
    ///     ranking 全是陈年榜单的问题, 换源之后那个问题的前提不存在了。
    /// </summary>
    /// <param name="tid">**v2 分区 id**(见 <see cref="PartitionCatalog"/>), 不是旧 tid。</param>
    /// <param name="page">游标, 从 1 开始。同一个分区连续翻页时才递增。</param>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetRegionFeedAsync(int tid, int page = 1)
    {
        try
        {
            await EnsureBuvidAsync();
            // ★ 这里**不用** GetVideoListAsync: 它把非 0 码压成一句 message, 拿不到**码**本身,
            //   而本接口恰恰需要区分 62013「暂时没有更多内容了」与真正的失败(见下)。
            //   字符串匹配 message 也能凑合, 但服务端改文案就会悄悄失效 —— 直接看码才可靠。
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/region/feed/rcmd",
                new Dictionary<string, string>
                {
                    // 接口硬上限: request_cnt >20 直接 62013。写死 20, 调用方不必关心。
                    ["display_id"] = Math.Max(1, page).ToString(),
                    ["request_cnt"] = "20",
                    ["from_region"] = tid.ToString(),
                    ["device"] = "web",
                    ["plat"] = "30"
                });

            // ★ 62013 = **正常的翻到底**, 不是错误: 翻译成"成功但空列表", 让页面能区分
            //   "到头了"与"请求失败", 而不是在列表底部弹一句吓人的报错(旧实现就是这么错的,
            //   探针 bd-probe-zone 抓着这个 bug)。
            if (code == 62013) return (true, null, new List<VideoItem>());
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            if (!data.Value.TryGetProperty("archives", out var list) ||
                list.ValueKind != JsonValueKind.Array)
                return (true, null, new List<VideoItem>());

            var items = new List<VideoItem>();
            foreach (var e in list.EnumerateArray())
            {
                var item = ParseVideoItem(e);
                if (item != null) items.Add(item);
            }
            return (true, null, items);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>分区流每页条数(接口硬上限 20, 见 <see cref="GetRegionFeedAsync"/>)。</summary>
    public const int RegionPageSize = 20;

    /// <summary>
    /// 全站排行榜(rid=0 = 全站, 与分区榜同一个接口)。
    /// </summary>
    public Task<(bool ok, string? err, List<VideoItem>? items)> GetRankingAsync() => GetRegionRankAsync(0);

    /// <summary>
    /// 排行榜。ranking/v2 的 rid 参数决定范围: 0 = 全站, 其余是**old tid**。
    ///
    /// ★ 首页「排行榜」tab 用它。注意 rid=0(全站)与分区是两套表现, 别拿分区 rid 来套:
    ///   实测(2026-10-17) 这个接口对**v2 tid**(1005 动画 / 1020 美食 / 1009 资讯) 一律 -400,
    ///   只有全站(0)与**旧 tid**(1/3/4/36/188…) 可用; 而旧 tid 那批返回的是约 564 天前的
    ///   陈年榜单 —— 分区页**不要**再走这里, 用 <see cref="GetRegionFeedAsync"/>。
    /// </summary>
    public Task<(bool ok, string? err, List<VideoItem>? items)> GetRegionRankAsync(int rid)
    {
        return GetVideoListAsync(
            "https://api.bilibili.com/x/web-interface/ranking/v2",
            new Dictionary<string, string> { ["rid"] = rid.ToString(), ["type"] = "all", ["web_location"] = "333.934" },
            jsonProp: "list", sign: true, referer: "https://www.bilibili.com/v/popular/rank/all");
    }

    /// <summary>
    /// 首页个性化推荐(浏览器网页版「为你推荐」, wbi/index/top/feed/rcmd)。
    ///
    /// ★ 为什么只剩网页这一条路(2026-10-03 定):
    ///   以前还有个"B 站官方 App 算法"选项(app.bilibili.com/x/v2/feed/index)。
    ///   实测它对第三方客户端**不提供个性化** —— 即便拿到了有效的 access_key
    ///   (电视端扫码, myinfo 能返回真实昵称), 该接口返回的仍是全站通用热门池:
    ///   100 条里命中用户关注的 UP 只有 1~2 个、不重复 UP 达 90/100、平均播放量 66~103 万;
    ///   而网页 rcmd 的平均播放量只有 17 万、内容明显更垂直。参数层面穷举过 20 多种组合
    ///   (UA / buvid / session_id / recsys_mode / idx 游标接力 / fnval 变体)都无改善 ——
    ///   服务端按"手机端登录身份 + 手机端设备指纹"才给个性化, 第三方拿不到那个身份组合。
    ///   所以那个选项与 access_key 机制已整体删除, 只保留这条真正个性化的网页路。
    ///
    /// 失败时自动重试一次(刷新 WBI 密钥), 仍未成功则降级返回热门, 保证首页不会是空列表。
    /// </summary>
    /// <param name="reset">保留下拉刷新语义(此接口每次请求都返回新一批, 参数不影响)</param>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetRecommendAsync(bool reset = false)
    {
        _ = reset;
        try
        {
            await EnsureBuvidAsync();
            var wbiBefore = _wbiKeys;
            var (ok, err, items) = await GetWebRecommendCoreAsync();
            if (!ok || items == null || items.Count == 0)
            {
                // 重试一次。
                // ★ 这里**故意不**清 _buvid3/_buvid4: 设备指纹是推荐系统认人的凭据,
                //   清掉它们等于"失败一次就换一台新设备重来", 会让推荐模型重新冷启动
                //   —— 与"让推荐更准"正相反。真正需要刷新的是 WBI 密钥(会过期)。
                InvalidateWbiKeys(wbiBefore);
                await EnsureBuvidAsync();
                (ok, err, items) = await GetWebRecommendCoreAsync();
            }
            if (ok && items != null && items.Count > 0) return (true, null, items);
            // 失败 -> 降级热门
            return await GetPopularAsync(1);
        }
        catch
        {
            return await GetPopularAsync(1);
        }
    }

    private async Task<(bool ok, string? err, List<VideoItem>? items)> GetWebRecommendCoreAsync()
    {
        try
        {
            // 现行 web 首页推荐接口(top feed), 需要 WBI 签名
            var ps = new Dictionary<string, string>
            {
                ["fresh_type"] = "4",
                ["ps"] = "30",
                ["fresh_idx"] = "1",
                ["fresh_idx_1h"] = "1",
                ["brush"] = "1",
                ["web_location"] = "1430650"
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/wbi/index/top/feed/rcmd",
                ps, sign: true);
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            var items = new List<VideoItem>();
            if (data.Value.TryGetProperty("item", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    // 过滤直播/边栏等非视频项
                    if (GetStr(e, "goto") != "av") continue;
                    var item = ParseRecommendItem(e);
                    if (item != null) items.Add(item);
                }
            }
            return (true, null, items);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>关注列表(关注的 UP 主)。vmid=自己 mid, pn=页码, ps=每页数量(<=50)</summary>
    public async Task<(bool ok, string? err, List<FollowUser>? list)> GetFollowingsAsync(long vmid, int pn = 1, int ps = 30)
    {
        try
        {
            await EnsureBuvidAsync();
            var ps2 = new Dictionary<string, string>
            {
                ["vmid"] = vmid.ToString(),
                ["pn"] = pn.ToString(),
                ["ps"] = Math.Min(ps, 50).ToString(),
                ["order"] = "desc"
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/relation/followings", ps2);
            if (code != 0 || data == null)
            {
                var errMsg = msg ?? $"请求失败 (code {code})";
                if (code == -101) errMsg = "请先登录";
                return (false, errMsg, null);
            }

            var users = new List<FollowUser>();
            if (data.Value.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    var u = new FollowUser
                    {
                        Mid = GetLong(e, "mid"),
                        Name = GetStr(e, "uname"),
                        Face = UrlUtil.Normalize(GetStr(e, "face")),
                        Sign = GetStr(e, "sign")
                    };
                    if (e.TryGetProperty("official_verify", out var ov) && ov.ValueKind == JsonValueKind.Object)
                    {
                        u.VerifyType = GetInt(ov, "type");
                        u.VerifyDesc = GetStr(ov, "desc");
                    }
                    if (u.Mid > 0 && !string.IsNullOrEmpty(u.Name)) users.Add(u);
                }
            }
            return (true, null, users);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private static VideoItem? ParseRecommendItem(JsonElement e)
    {
        try
        {
            var item = new VideoItem
            {
                Bvid = GetStr(e, "bvid"),
                Title = GetStr(e, "title").StripHtml(),
                Cover = UrlUtil.Normalize(GetStr(e, "pic")),
                Author = e.TryGetProperty("owner", out var o) ? GetStr(o, "name") : "",
                OwnerMid = e.TryGetProperty("owner", out var om) ? GetLong(om, "mid") : 0,
                Duration = VideoItem.FormatSeconds(GetInt(e, "duration")),
                Pubdate = GetLong(e, "pubdate"),
            };
            if (string.IsNullOrEmpty(item.Bvid)) return null;
            if (e.TryGetProperty("stat", out var st))
            {
                if (st.TryGetProperty("view", out var v) && v.ValueKind == JsonValueKind.Number)
                    item.ViewCount = v.GetInt64();
                if (st.TryGetProperty("danmaku", out var d) && d.ValueKind == JsonValueKind.Number)
                    item.DanmakuCount = d.GetInt64();
                if (st.TryGetProperty("like", out var lk) && lk.ValueKind == JsonValueKind.Number)
                    item.LikeCount = lk.GetInt64();
            }
            return item;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(bool ok, string? err, List<VideoItem>? items)> GetVideoListAsync(
        string url, Dictionary<string, string> ps, string jsonProp = "list", bool sign = false, string? referer = null)
    {
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(url, ps, sign: sign, referer: referer);
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            if (!data.Value.TryGetProperty(jsonProp, out var list) ||
                list.ValueKind != JsonValueKind.Array)
                return (true, null, new List<VideoItem>());

            var items = new List<VideoItem>();
            foreach (var e in list.EnumerateArray())
            {
                var item = ParseVideoItem(e);
                if (item != null) items.Add(item);
            }
            return (true, null, items);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private static VideoItem? ParseVideoItem(JsonElement e)
    {
        try
        {
            var item = new VideoItem();
            item.Bvid = GetStr(e, "bvid");
            if (string.IsNullOrEmpty(item.Bvid)) return null;
            item.Title = GetStr(e, "title").StripHtml();
            // ★★ 封面字段名两个接口不一致(2026-10-17 修 "分区页卡片全灰、UP 主名空白"):
            //   popular/ranking/newlist/related 用 `pic` + `owner{mid,name}`,
            //   而 region/feed/rcmd(分区流) 用 `cover` + `author{mid,name}`。
            //   以前只认前者, 于是分区页拿到了标题和时间、封面却是空的 —— 卡片一片灰。
            //   两种都认, 谁在就用谁(实测没有哪个接口两个字段同时给且含义不同)。
            item.Cover = UrlUtil.Normalize(GetStr(e, "pic"));
            if (item.Cover.Length == 0) item.Cover = UrlUtil.Normalize(GetStr(e, "cover"));

            // UP 主名 + mid: 卡片下方的 UP 主名要能点进他的主页。
            // ★ 三种下发写法都要认(实测 2026-10-15):
            //   · 热门/排行/收藏: owner{ name, mid } 嵌一层;
            //   · 分区流(region/feed/rcmd): author{ name, mid } 嵌一层;
            //   · 空间投稿(arc/search 的 vlist): author + mid **平铺**, 没有 owner 这一层 ——
            //     只读 owner 的话这里的 Author 会一直是空串, 卡片上就只剩一个孤零零的"·"。
            // ★ mid 一律走 GetLongLoose: 动态接口实测把 mid 当字符串下发("1255510247"),
            //   这里用 GetLong 会静默读成 0(见 GetLongLoose 的说明)。
            var owner = e.TryGetProperty("owner", out var o) ? o
                      : e.TryGetProperty("author", out var a) ? a
                      : default;
            if (owner.ValueKind == JsonValueKind.Object)
            {
                item.Author = GetStr(owner, "name");
                item.OwnerMid = GetLongLoose(owner, "mid");
            }
            if (string.IsNullOrEmpty(item.Author)) item.Author = GetStr(e, "author");
            if (item.OwnerMid <= 0) item.OwnerMid = GetLongLoose(e, "mid");
            // 风控降级接口(recArchivesByKeywords)用的是 upMid, 两者都认
            if (item.OwnerMid <= 0) item.OwnerMid = GetLongLoose(e, "upMid");

            // 时长: `duration` 的单位是**秒**; 空间投稿给的是 "03:57" 这种成品文本(`length`)。
            // ★ 读不到时**留空串**而不是 FormatSeconds(0) 的 "--:--": 空串由界面隐藏角标,
            //   "--:--" 是一个看起来像数据的假值(空间页每张卡都挂这个)。
            item.Duration = GetInt(e, "duration") > 0
                ? VideoItem.FormatSeconds(GetInt(e, "duration"))
                : GetStr(e, "length");

            if (e.TryGetProperty("stat", out var st))
            {
                if (st.TryGetProperty("view", out var v) && v.ValueKind == JsonValueKind.Number)
                    item.ViewCount = v.GetInt64();
                // 弹幕数/点赞数: 封面左下角的角标与文字区的"N点赞"都靠它们
                if (st.TryGetProperty("danmaku", out var dm) && dm.ValueKind == JsonValueKind.Number)
                    item.DanmakuCount = dm.GetInt64();
                if (st.TryGetProperty("like", out var lk) && lk.ValueKind == JsonValueKind.Number)
                    item.LikeCount = lk.GetInt64();
            }
            // 空间投稿把计数平铺在条目上(play / video_review), 不套 stat 那一层
            if (item.ViewCount <= 0) item.ViewCount = GetLong(e, "play");
            if (item.DanmakuCount <= 0) item.DanmakuCount = GetLong(e, "video_review");

            // 发布时间: 热门/收藏用 pubdate, 空间投稿用 created
            item.Pubdate = GetLong(e, "pubdate");
            if (item.Pubdate <= 0) item.Pubdate = GetLong(e, "created");
            return item;
        }
        catch
        {
            return null;
        }
    }

    public async Task<Account?> GetNavProfileAsync(long mid, string cookieOverride)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.bilibili.com/x/web-interface/nav");
        request.Headers.Add("Cookie", cookieOverride);
        using var response = await _http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if (GetInt(doc.RootElement, "code") != 0 || !doc.RootElement.TryGetProperty("data", out var data)
            || GetLong(data, "mid") != mid || data.GetProperty("isLogin").ValueKind != JsonValueKind.True) return null;
        return new(mid, GetStr(data, "uname"), UrlUtil.Normalize(GetStr(data, "face")));
    }

    private long collectionVersion;
    public long CollectionVersion => Interlocked.Read(ref collectionVersion);

    public async Task<bool?> GetCollectionSubscribedAsync(string bvid)
    {
        if (!SessionManager.Instance.HasLogin) return null;
        var (code, _, data) = await GetJsonAsync("https://api.bilibili.com/x/web-interface/archive/relation",
            new() { ["bvid"] = bvid });
        if (code != 0 || data is not { } obj || !obj.TryGetProperty("season_fav", out var fav)) return null;
        return fav.ToString().ToLowerInvariant() switch { "1" or "true" => true, "0" or "false" => false, _ => null };
    }

    public async Task<(bool ok, string? err)> SetCollectionSubscribedAsync(long seasonId, bool subscribe)
    {
        if (seasonId <= 0 || !SessionManager.Instance.HasLogin) return (false, "请登录并选择合集");
        var result = await PostFormAsync("https://api.bilibili.com/x/v3/fav/season/" + (subscribe ? "fav" : "unfav"),
            new() { ["season_id"] = seasonId.ToString() });
        if (result.ok) Interlocked.Increment(ref collectionVersion);
        return result;
    }

    public async Task<List<SeasonInfo>> GetSubscriptionsAsync(long mid, int page)
    {
        var (code, msg, data) = await GetJsonAsync("https://api.bilibili.com/x/v3/fav/folder/collected/list",
            new() { ["up_mid"] = mid.ToString(), ["pn"] = page.ToString(), ["ps"] = "20", ["platform"] = "web" });
        if (code != 0 || data is null) throw new InvalidOperationException(msg ?? "读取订阅失败");
        var list = new List<SeasonInfo>();
        if (data.Value.TryGetProperty("list", out var items) && items.ValueKind == JsonValueKind.Array)
            foreach (var item in items.EnumerateArray())
                if (GetInt(item,"type") == 21)
                    list.Add(new() { SeasonId = GetLong(item,"id"), Title = GetStr(item,"title"),
                        Mid = item.TryGetProperty("upper", out var up) ? GetLong(up,"mid") : GetLong(item,"mid") });
        return list;
    }

    public async Task<string> FirstCollectionVideoAsync(SeasonInfo season)
    {
        var (_, msg, data) = await GetJsonAsync("https://api.bilibili.com/x/polymer/web-space/seasons_archives_list",
            new() { ["mid"] = season.Mid.ToString(), ["season_id"] = season.SeasonId.ToString(), ["page_num"] = "1", ["page_size"] = "1" });
        if (data is { } obj && obj.TryGetProperty("archives", out var arr) && arr.GetArrayLength() > 0)
            return GetStr(arr[0], "bvid");
        throw new InvalidOperationException(msg ?? "合集为空");
    }

    public async Task<string> ResolveAvAsync(string aid)
    {
        var (_, _, data) = await GetJsonAsync("https://api.bilibili.com/x/web-interface/view", new() { ["aid"] = aid });
        return data is { } obj ? GetStr(obj, "bvid") : "";
    }

    private const long DetailCacheTtlMs = 15_000;
    private const int DetailCacheMaxEntries = 64;
    private sealed record DetailCacheKey(long Mid, string Bvid);
    private sealed record DetailCacheEntry(Task<(bool ok, string? err, VideoDetail? data)> Task, long CompletedAt, bool? Ok);
    private readonly object _detailCacheGate = new();
    private readonly Dictionary<DetailCacheKey, DetailCacheEntry> _detailCache = new();
    private long _detailCacheEpoch;

    /// <summary>
    /// 视频详情。15 秒短缓存 + 严格并发单飞（按登录态 mid + 会话代次隔离 + 深拷贝隔离）：
    /// 悬停预览刚拉过的详情，点击打开播放器或下载窗时直接复用；失败与取消结果绝不入缓存。
    /// </summary>
    public async Task<(bool ok, string? err, VideoDetail? data)> GetVideoAsync(string bvid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bvid))
            return (false, "缺少 bvid", null);

        var mid = SessionManager.Instance.HasLogin ? SessionManager.Instance.CurrentMid : 0L;
        var key = new DetailCacheKey(mid, bvid);
        var now = Environment.TickCount64;
        long requestEpoch;
        Task<(bool ok, string? err, VideoDetail? data)> sharedTask;
        TaskCompletionSource<(bool ok, string? err, VideoDetail? data)>? ownerTcs = null;

        lock (_detailCacheGate)
        {
            requestEpoch = _detailCacheEpoch;
            PruneDetailCacheLocked(now);
            if (_detailCache.TryGetValue(key, out var cached))
            {
                var task = cached.Task;
                var fresh = !task.IsCompleted || (cached.CompletedAt > 0 && now - cached.CompletedAt < DetailCacheTtlMs);
                if (fresh && (cached.Ok ?? true))
                {
                    sharedTask = task;
                }
                else
                {
                    if (task.IsCompleted) _detailCache.Remove(key);
                    ownerTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    sharedTask = ownerTcs.Task;
                    _detailCache[key] = new DetailCacheEntry(sharedTask, 0, null);
                }
            }
            else
            {
                ownerTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                sharedTask = ownerTcs.Task;
                _detailCache[key] = new DetailCacheEntry(sharedTask, 0, null);
            }
        }

        if (ownerTcs != null)
        {
            // 不把单个调用方的 ct 传进共享后台任务，避免一个取消方把同飞的其它等待方一起取消。
            _ = Task.Run(async () =>
            {
                (bool ok, string? err, VideoDetail? data) res;
                try
                {
                    res = await GetVideoCoreAsync(bvid, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    res = (false, ex.Message, null);
                }
                var midAfter = SessionManager.Instance.HasLogin ? SessionManager.Instance.CurrentMid : 0L;
                lock (_detailCacheGate)
                {
                    if (_detailCache.TryGetValue(key, out var cur) && ReferenceEquals(cur.Task, sharedTask))
                    {
                        if (res.ok && res.data != null && _detailCacheEpoch == requestEpoch && midAfter == key.Mid)
                            _detailCache[key] = new DetailCacheEntry(sharedTask, Environment.TickCount64, true);
                        else
                            _detailCache.Remove(key);
                    }
                }
                ownerTcs.TrySetResult(res);
            });
        }

        var result = ct.CanBeCanceled
            ? await sharedTask.WaitAsync(ct).ConfigureAwait(false)
            : await sharedTask.ConfigureAwait(false);
        return result.ok && result.data != null
            ? (true, result.err, CloneVideoDetail(result.data))
            : result;
    }

    private void PruneDetailCacheLocked(long now)
    {
        if (_detailCache.Count == 0) return;
        List<DetailCacheKey>? expired = null;
        foreach (var kv in _detailCache)
        {
            if (kv.Value.Task.IsCompleted && (kv.Value.Ok != true || kv.Value.CompletedAt <= 0 || now - kv.Value.CompletedAt >= DetailCacheTtlMs))
                (expired ??= new()).Add(kv.Key);
        }
        if (expired != null)
            foreach (var k in expired) _detailCache.Remove(k);
        if (_detailCache.Count > DetailCacheMaxEntries)
        {
            var oldest = _detailCache
                .Where(kv => kv.Value.Task.IsCompleted)
                .OrderBy(kv => kv.Value.CompletedAt)
                .Take(_detailCache.Count - DetailCacheMaxEntries)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var k in oldest) _detailCache.Remove(k);
        }
    }

    private static VideoDetail CloneVideoDetail(VideoDetail src)
    {
        var copy = new VideoDetail
        {
            Bvid = src.Bvid,
            Title = src.Title,
            Pic = src.Pic,
            Owner = src.Owner,
            OwnerMid = src.OwnerMid,
            OwnerFace = src.OwnerFace,
            Desc = src.Desc,
            ViewCount = src.ViewCount,
            LikeCount = src.LikeCount,
            DanmakuCount = src.DanmakuCount,
            CoinCount = src.CoinCount,
            FavoriteCount = src.FavoriteCount,
            ShareCount = src.ShareCount,
            Pubdate = src.Pubdate,
            Aid = src.Aid,
            Cid = src.Cid,
            DurationSec = src.DurationSec,
            DescSegments = src.DescSegments.Select(s => new VideoDescSegment
            {
                Text = s.Text,
                Type = s.Type,
                BizId = s.BizId
            }).ToList(),
            Pages = src.Pages.Select(p => new VideoPage
            {
                Page = p.Page,
                Cid = p.Cid,
                Part = p.Part,
                DurationSec = p.DurationSec
            }).ToList()
        };
        if (src.Season != null)
        {
            static SeasonEpisode CloneEp(SeasonEpisode e) => new()
            {
                Aid = e.Aid,
                Bvid = e.Bvid,
                Cid = e.Cid,
                Title = e.Title,
                Cover = e.Cover,
                DurationSec = e.DurationSec,
                ViewCount = e.ViewCount,
                Pubdate = e.Pubdate,
                SectionId = e.SectionId,
                Index = e.Index,
                IsSectionStart = e.IsSectionStart,
                SectionTitle = e.SectionTitle,
                ShowSectionHeader = e.ShowSectionHeader
            };
            copy.Season = new SeasonInfo
            {
                SeasonId = src.Season.SeasonId,
                Title = src.Season.Title,
                Cover = src.Season.Cover,
                Mid = src.Season.Mid,
                Intro = src.Season.Intro,
                EpCount = src.Season.EpCount,
                Sections = src.Season.Sections.Select(sec => new SeasonSection
                {
                    Id = sec.Id,
                    Title = sec.Title,
                    Episodes = sec.Episodes.Select(CloneEp).ToList()
                }).ToList(),
                Episodes = src.Season.Episodes.Select(CloneEp).ToList()
            };
        }
        return copy;
    }

    private async Task<(bool ok, string? err, VideoDetail? data)> GetVideoCoreAsync(string bvid, CancellationToken ct)
    {
        try
        {
            await EnsureBuvidAsync().ConfigureAwait(false);
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/view",
                new Dictionary<string, string> { ["bvid"] = bvid }, ct: ct).ConfigureAwait(false);
            if (code != 0 || data == null)
                return (false, msg ?? $"获取视频信息失败 (code {code})", null);

            var d = data.Value;
            var detail = new VideoDetail
            {
                Bvid = bvid,
                Title = GetStr(d, "title"),
                Pic = UrlUtil.Normalize(GetStr(d, "pic")),
                Desc = GetStr(d, "desc"),
                DurationSec = GetInt(d, "duration")
            };
            if (d.TryGetProperty("desc_v2", out var segments) && segments.ValueKind == JsonValueKind.Array)
            {
                foreach (var segment in segments.EnumerateArray())
                {
                    if (segment.ValueKind != JsonValueKind.Object) continue;
                    detail.DescSegments.Add(new VideoDescSegment
                    {
                        Text = GetStr(segment, "raw_text"),
                        Type = GetIntSafe(segment, "type"),
                        BizId = GetLongSafe(segment, "biz_id")
                    });
                }
            }
            if (d.TryGetProperty("owner", out var o))
            {
                detail.Owner = GetStr(o, "name");
                detail.OwnerMid = GetLong(o, "mid");
                detail.OwnerFace = UrlUtil.Normalize(GetStr(o, "face"));
            }
            if (d.TryGetProperty("stat", out var st))
            {
                detail.ViewCount = GetLong(st, "view");
                detail.LikeCount = GetLong(st, "like");
                detail.DanmakuCount = GetLong(st, "danmaku");
                // 操作栏要显示计数(2026-09-26 改成"图标 + 数量"那套)
                detail.CoinCount = GetLong(st, "coin");
                detail.FavoriteCount = GetLong(st, "favorite");
                detail.ShareCount = GetLong(st, "share");
            }
            // ★★ 这里以前写的是 `GetInt(d, "coin") == 1`, 而 view 接口**没有**这个字段
            //   (data.stat.coin 是全站投币总数, 不是本人的状态) ⇒ 恒为 false,
            //   于是"投过币、重开视频后投币键还是灰的"(2026-10-13)。
            //   真实状态改由 <see cref="GetCoinCountAsync"/> 单独查询, 调用方在拿到 aid 后拉一次。
            detail.Aid = GetLong(d, "aid");
            detail.Pubdate = GetLong(d, "pubdate");

            // 多分P: 全部解析, 不只取第一页。
            //
            // ★ 以前这里只取 pages[0].cid 用于播放, 于是"克拉克森的农场 1-5季"
            //   (BV1JMbw62E72, 单稿件 40 个 P) 只能看第 1 P, 界面上又没有合集入口可点,
            //   用户那边表现为"这个视频无法选集"(2026-10-11)。分P 列表跟合集一样
            //   是 view 接口**顺带**给的, 解析它零额外请求 —— 没有理由不收。
            //
            // ★ duration 的单位是**秒**(实测 P1 = 5395 ≈ 90 分钟正片)。这跟番剧分集的
            //   duration(毫秒)正好相反, 见 ParseBangumiDetail 的对照说明。
            if (d.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array
                && pages.GetArrayLength() > 0)
            {
                foreach (var p in pages.EnumerateArray())
                {
                    var cid = GetLong(p, "cid");
                    if (cid == 0) continue;   // 脏数据跳过, 别造出一个换不过去的空 P
                    detail.Pages.Add(new VideoPage
                    {
                        Cid = cid,
                        // page 字段可能缺失(极少), 这时用数组下标 +1 兜底 —— 序号从 1 起是硬约定
                        Page = GetInt(p, "page") > 0 ? GetInt(p, "page") : detail.Pages.Count + 1,
                        Part = p.TryGetProperty("part", out var pt) && pt.ValueKind == JsonValueKind.String
                            ? pt.GetString() ?? "" : "",
                        DurationSec = GetInt(p, "duration"),
                    });
                }
                detail.Cid = detail.Pages[0].Cid;
            }
            if (detail.Cid == 0) detail.Cid = GetLong(d, "cid");

            // 合集: view 接口顺带就给了 ugc_season, 解析它**零额外请求** ——
            // 播放器要在"简介"旁边常驻一个合集入口, 不能为它再挂一次 network round-trip。
            // ★ 不在合集里的视频**根本没有 ugc_season 这个键**(不是 null), 所以判存在性。
            if (d.TryGetProperty("ugc_season", out var ugc) &&
                ugc.ValueKind == JsonValueKind.Object)
            {
                detail.Season = ParseSeason(ugc);
            }

            return (true, null, detail);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "获取视频信息失败: " + ex.Message, null);
        }
    }

    /// <summary>获取当前视频实时在线观看人数（/x/player/online/total）。</summary>
    public async Task<(bool ok, string? total)> GetOnlineViewersAsync(string bvid, long cid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bvid) || cid <= 0) return (false, null);
        try
        {
            var url = $"https://api.bilibili.com/x/player/online/total?bvid={Uri.EscapeDataString(bvid)}&cid={cid}";
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, null);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (GetInt(root, "code") != 0) return (false, null);
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return (false, null);
            var total = GetStr(data, "total");
            if (string.IsNullOrWhiteSpace(total)) total = GetStr(data, "count");
            if (string.IsNullOrWhiteSpace(total)) return (false, null);
            return (true, total.Trim());
        }
        catch (OperationCanceledException) { return (false, null); }
        catch { return (false, null); }
    }

    // ---------------------------------------------------------------- 视频合集

    /// <summary>
    /// 视频合集(ugc_season)。单独取一次合集信息时用它; 播放器的主路径是直接吃
    /// <see cref="GetVideoAsync"/> 顺带解析出来的 <see cref="VideoDetail.Season"/>, 不走这里。
    ///
    /// ★ 为什么要单独留一个方法: 超大合集可能被 view 接口截断(自报 ep_count 大于实际给的条数),
    ///   这时才需要走 seasons_archives_list 翻页补齐 —— 补页逻辑收在这里, 调用方只感知成败。
    /// </summary>
    public async Task<(bool ok, string? err, SeasonInfo? data)> GetSeasonAsync(string bvid)
    {
        try
        {
            var (detailOk, detailErr, detail) = await GetVideoAsync(bvid);
            if (!detailOk || detail == null) return (false, detailErr, null);
            if (detail.Season == null) return (false, "这个视频不属于任何合集", null);

            var season = detail.Season;
            // 截断才补页: 正常情况下(实测 118 集 / 254 集都是全量)这里不会触发。
            if (season.EpCount > 0 && season.EpCount > season.Episodes.Count)
            {
                await CompleteSeasonFromArchivesAsync(season);
                // 补进来的条目还没有序号/分组标题标记: 整个展平序重编一遍
                // (newly added 的落在尾部, 重编不会打乱已有条目的相对顺序)
                NumberEpisodes(season);
            }

            return (true, null, season);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "获取合集失败: " + ex.Message, null);
        }
    }

    /// <summary>
    /// 把 ugc_season 解析成 <see cref="SeasonInfo"/>。
    ///
    /// ★ 顺序即官方顺序: sections 依次拼接展平后的序列, 与官方网页播放器默认的
    ///   `sort_reverse=false` **逐 aid 完全一致**(2026-10-02 用 118 集合集实测 118/118),
    ///   所以列表直接用这个展平序, 不需要再按发布时间排 —— 它本来也不按时间排。
    /// </summary>
    private static SeasonInfo ParseSeason(JsonElement ugc)
    {
        var season = new SeasonInfo
        {
            SeasonId = GetLong(ugc, "id"),
            Title = GetStr(ugc, "title").StripHtml(),
            // 合集封面本身就是 https, 但也过一道 Normalize —— 下一行 episodes 的 arc.pic
            // 实测是 http://, 统一在这里规范化省得 UI 层再各写一遍。
            Cover = UrlUtil.Normalize(GetStr(ugc, "cover")),
            Mid = GetLong(ugc, "mid"),
            Intro = GetStr(ugc, "intro"),
            EpCount = GetInt(ugc, "ep_count")
        };

        if (!ugc.TryGetProperty("sections", out var sections) ||
            sections.ValueKind != JsonValueKind.Array)
            return season;

        foreach (var sec in sections.EnumerateArray())
        {
            if (sec.ValueKind != JsonValueKind.Object) continue;
            var section = new SeasonSection
            {
                Id = GetLong(sec, "id"),
                Title = GetStr(sec, "title").StripHtml()
            };

            if (sec.TryGetProperty("episodes", out var eps) && eps.ValueKind == JsonValueKind.Array)
            {
                foreach (var ep in eps.EnumerateArray())
                {
                    if (ep.ValueKind != JsonValueKind.Object) continue;
                    var parsed = ParseSeasonEpisode(ep, section.Id, section.Title);
                    if (parsed == null) continue;
                    section.Episodes.Add(parsed);
                    season.Episodes.Add(parsed);
                }
            }

            // 空分组不放进 Sections: 界面上一个只有标题、底下什么都没有的分组是纯噪音
            if (section.Episodes.Count > 0) season.Sections.Add(section);
        }

        NumberEpisodes(season);
        return season;
    }

    private static SeasonEpisode? ParseSeasonEpisode(JsonElement ep, long sectionId, string sectionTitle)
    {
        // episode 自己的 bvid 是权威播放键; 拿不到就整条丢掉(点不动的一行不如不显示)
        var bvid = GetStr(ep, "bvid");
        if (string.IsNullOrEmpty(bvid)) return null;

        var item = new SeasonEpisode
        {
            Bvid = bvid,
            // ★ aid 必须 long: 实测 117367564666453 已远超 int 上限
            Aid = GetLong(ep, "aid"),
            Cid = GetLong(ep, "cid"),
            Title = GetStr(ep, "title").StripHtml(),
            SectionId = sectionId,
            SectionTitle = sectionTitle
        };

        // arc 是"这条稿件"的摘要: 封面/时长/播放量/发布时间全在它里面
        if (ep.TryGetProperty("arc", out var arc) && arc.ValueKind == JsonValueKind.Object)
        {
            // 封面/时长以 arc 为准; title 优先用 episode 自己的(它是合集语境下的标题)
            item.Cover = UrlUtil.Normalize(GetStr(arc, "pic"));
            item.DurationSec = GetInt(arc, "duration");
            item.Pubdate = GetLong(arc, "pubdate");
            if (item.Title.Length == 0) item.Title = GetStr(arc, "title").StripHtml();
            if (item.Aid == 0) item.Aid = GetLong(arc, "aid");
            if (arc.TryGetProperty("stat", out var st) && st.ValueKind == JsonValueKind.Object)
                item.ViewCount = GetLong(st, "view");
        }
        // arc 缺了就从 page 兜底(实测两者 cid/duration 一致, 只是字段可能各自缺)
        if (ep.TryGetProperty("page", out var page) && page.ValueKind == JsonValueKind.Object)
        {
            if (item.Cid == 0) item.Cid = GetLong(page, "cid");
            if (item.DurationSec == 0) item.DurationSec = GetInt(page, "duration");
        }

        return item;
    }

    /// <summary>
    /// 相关视频推荐(播放器信息栏简介下方那一列, 2026-10-12 新增)。
    ///
    /// 接口: <c>/x/web-interface/archive/related</c>(B 站播放器右侧「相关推荐」同源)。
    /// 已由 .probes/bd-probe-related 实测核对过响应形状, 有两点与直觉相反:
    ///
    /// ★ `data` **直接就是数组**, 不是 `{ list: [...] }`。
    ///   照着热门那套去取 `data.list` 会静默拿到"0 条"—— 请求成功、页面却永远空着,
    ///   是一类极难往接口头上想的失败。所以两种形状都认。
    /// ★ 条目字段与 popular **完全同构**(owner{mid,name,face} / stat{view,danmaku,...} /
    ///   top-level bvid/pic/title/duration/pubdate), 因此直接复用
    ///   <see cref="ParseVideoItem"/>, 不必再写一份解析器 —— 写两份必然漂移。
    ///   duration 单位是秒(实测 133 / 134), 与 popular 一致; 番剧 PGC 那套是毫秒, 别混。
    ///
    /// ★★ 2026-10-13 用户报"相关视频只有 8 个, 添加更多视频, 往下滑刷新":
    ///   实测(探针 bd-probe-coin, 逐组 ps/pn 对照):
    ///     · ps=12 / 40 / 50 **返回的条数完全一样, 都是 40** —— 服务端忽略了 ps,
    ///       一次就把 40 条全给;
    ///     · pn=1 与 pn=2 拿到的也是同一批 40 条 ⇒ **翻页没有意义**,
    ///       拉第二页只会得到重复内容(自己跟自己重复, 比不拉更难查)。
    ///   所以"更多"的正解是: 一次拿全 40 条, 由界面**分批展示**(先 8 条,
    ///   滚到附近再补下一批), 而不是"滚到底再请求一次"。
    ///
    /// 需要设备指纹: 与 view 一样, 无 cookie 时会被风控拦下(返回非 0 码)。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetRelatedAsync(string bvid)
    {
        try
        {
            if (string.IsNullOrEmpty(bvid)) return (false, "缺少视频 BV 号", null);
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/archive/related",
                // ps 写 40 只是"表明意图": 实测服务端恒返 40 条, 这个值不影响结果(见上面那段)
                new Dictionary<string, string> { ["bvid"] = bvid, ["pn"] = "1", ["ps"] = "40" });
            if (code != 0 || data == null)
                return (false, msg ?? $"获取相关视频失败 (code {code})", null);

            // data 可能直接是数组, 也可能是 { list: [...] }; 两种都认, 见上面的说明
            JsonElement arr;
            var root = data.Value;
            if (root.ValueKind == JsonValueKind.Array)
            {
                arr = root;
            }
            else if (root.TryGetProperty("list", out var l) && l.ValueKind == JsonValueKind.Array)
            {
                arr = l;
            }
            else
            {
                return (true, null, new List<VideoItem>());   // 形状不认识: 空列表而不是崩
            }

            var items = new List<VideoItem>();
            foreach (var e in arr.EnumerateArray())
            {
                var item = ParseVideoItem(e);
                if (item == null) continue;
                // ★ 自身可能混在结果里(实测会), 点它等于原地重播 —— 先挡一道,
                //   免得列表末尾莫名出现"当前视频"且点了没反应。
                if (item.Bvid == bvid) continue;
                items.Add(item);
            }
            return (true, null, items);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "获取相关视频失败: " + ex.Message, null);
        }
    }

    /// <summary>
    /// 给展平后的每一集补上"第几集"与"是不是分组第一集"。
    /// 单独一步是因为这两件事依赖**跨分组的累计**, 逐条解析时算不出来。
    ///
    /// 按 <see cref="SeasonInfo.Episodes"/> 的展平顺序编号(而不是按 Sections 再遍历一遍):
    /// 兜底补页追加进来的条目只落在展平序列的尾部, 两个序列的顺序在那种情况下并不一致,
    /// 以展平序为准才不会出现"第 119 集排在第 100 集前面"。
    /// </summary>
    private static void NumberEpisodes(SeasonInfo season)
    {
        var started = new HashSet<long>();
        var index = 0;
        // 单分组时不画分组标题(官方在只有"正片"一组时也不显示组名)。
        // 在这里就定下初值: 界面灌数据之前必须先有确定值(条目是普通 POCO, 没有变更通知)。
        var showHeader = season.Sections.Count > 1;
        foreach (var ep in season.Episodes)
        {
            ep.Index = ++index;
            ep.IsSectionStart = started.Add(ep.SectionId);
            ep.ShowSectionHeader = showHeader && ep.IsSectionStart;
        }
    }

    /// <summary>
    /// 超大合集的兜底补齐: 走 <c>polymer/web-space/seasons_archives_list</c> 按页取。
    ///
    /// 只有 view 接口给不全(ep_count > 实际条数)时才会被调用, 正常路径永远不触发。
    /// 补进来的条目**排在原有条目之后**: 原有那批来自 view, 顺序已与官方一致, 不能打乱;
    /// 缺的那些按接口返回的页序追加即可。
    ///
    /// ★★ 终止条件必须是"这一页没有 archives", **不能靠错误码** ——
    ///   实测越界页照样回 code=0 + 空数组, 靠错误码判断会死循环。
    /// ★ mid 会被服务端忽略(给错的 mid 也照样返回全部), 所以只用它做参数, 不做校验。
    /// ★ page_size 上限: 30/50/100 可用, 200 回 -400。这里保守取 30。
    /// </summary>
    private async Task CompleteSeasonFromArchivesAsync(SeasonInfo season)
    {
        // 卫语句: 没有 season_id/mid 就没法翻页; 已经是全量也不用翻
        if (season.SeasonId <= 0 || season.Mid <= 0) return;

        var seen = new HashSet<string>(season.Episodes.Select(e => e.Bvid), StringComparer.Ordinal);
        // Fetch until the API reports an empty page, with repeated-page detection instead of a 900-item cap.
        var pageSignatures = new HashSet<string>(StringComparer.Ordinal);
        const int pageSize = 30;

        for (var pageNum = 1; ; pageNum++)
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/polymer/web-space/seasons_archives_list",
                new Dictionary<string, string>
                {
                    ["mid"] = season.Mid.ToString(),
                    ["season_id"] = season.SeasonId.ToString(),
                    // false = 官方网页播放器的默认顺序(与 view 的展平序一致)
                    ["sort_reverse"] = "false",
                    ["page_num"] = pageNum.ToString(),
                    ["page_size"] = pageSize.ToString()
                },
                referer: "https://space.bilibili.com/" + season.Mid);

            if (code != 0 || data == null)
                throw new InvalidOperationException(
                    $"合集分页补齐失败 (code {code}{(string.IsNullOrEmpty(msg) ? "" : ": " + msg)})");
            if (!data.Value.TryGetProperty("archives", out var archives) ||
                archives.ValueKind != JsonValueKind.Array)
                return;

            // ★ 越界页就是"空数组 + code 0", 靠它收口
            var count = archives.GetArrayLength();
            if (count == 0) return;
            var signature = string.Join("|", archives.EnumerateArray().Select(a => GetStr(a, "bvid")));
            if (!pageSignatures.Add(signature)) throw new InvalidOperationException("合集接口返回重复分页，请稍后重试");
            if (pageNum > 1) await Task.Delay(150);

            foreach (var a in archives.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object) continue;
                var bvid = GetStr(a, "bvid");
                if (string.IsNullOrEmpty(bvid)) continue;
                if (!seen.Add(bvid)) continue;   // 原有条目已经带过, 不重复追加

                var ep = new SeasonEpisode
                {
                    Bvid = bvid,
                    Aid = GetLong(a, "aid"),
                    Title = GetStr(a, "title").StripHtml(),
                    Cover = UrlUtil.Normalize(GetStr(a, "pic")),
                    DurationSec = GetInt(a, "duration"),
                    Pubdate = GetLong(a, "pubdate")
                };
                if (a.TryGetProperty("stat", out var st) && st.ValueKind == JsonValueKind.Object)
                    ep.ViewCount = GetLong(st, "view");

                // 补进来的条目没有分组归属(接口不给): 挂到第一个分组名下, 免得界面上
                // 它们落在所有分组标题之外、看起来像"无家可归"的一堆。
                var host = season.Sections.Count > 0 ? season.Sections[0] : null;
                if (host != null)
                {
                    ep.SectionId = host.Id;
                    ep.SectionTitle = host.Title;
                    host.Episodes.Add(ep);
                }
                season.Episodes.Add(ep);
            }
        }
    }

    /// <summary>
    /// 短视频的"本地合流"时长阈值(毫秒)。3 分钟是 B 站对"短视频"的口径。
    ///
    /// 为什么短视频要特殊处理: B 站的 DASH 把画面和声音分成两个文件, 播放器只能用
    /// LibVLC 的 `input-slave` 把音轨挂上去 —— 那是**两个各自独立的输入**(各自解复用、
    /// 各自时钟、各自 EOF)。实测(2026-09-25, 同一个 76.5 秒视频跳到 60s):
    ///   · 画面恢复要 1383ms(单个本地文件只要 470ms);
    ///   · 音轨先 EOF 会把**整个 input** 提前结束, 结尾固定少 1911ms(没声音 + 进度条提前满格);
    ///   · 而且这与"音轨在本地还是远端"无关(把音轨换成本地文件, 结尾照样少 1911ms),
    ///     是这个机制的固有缺陷。
    /// 短视频体积可控(3 分钟 1080P 约 20MB), 所以给它走"下到本地再合流成一个 mp4"的路:
    /// 单文件源同时解决跳转与结尾两个问题, 且能保留 1080P(见 ShortVideoCache)。
    /// 长视频体积不可控, 只能维持远端双流。
    /// </summary>
    private const long ShortVideoRemuxThresholdMs = 180_000;

    /// <summary>
    /// 关注 UP 的动态时间线(「动态」页的"全部动态")。
    ///
    /// 接口: <c>GET /x/polymer/web-dynamic/v1/feed/nav</c>(需 WBI 签名 + 登录态)。
    /// 动态的种类很多(视频/图文/纯文字/转发/直播开播...), 这个页面只关心**视频投稿**:
    ///   · type = DYNAMIC_TYPE_AV 且 major 里带 archive —— 直接映射成 VideoItem 走通用卡片;
    ///   · 转发(DYNAMIC_TYPE_FORWARD)里嵌的视频(orig)也算 —— 用户想看的是"UP 发了什么视频";
    ///   · 图文/纯文字/投票等没有可播对象, 跳过。
    /// 分页是游标式的: 响应里的 offset 原样带给下一页, has_more=false 就是到底了。
    ///
    /// ★ 实测(2026-10-17, 6 页真实样本):
    ///   · has_more 是 **bool**(true/false), 不是 0/1 数字 —— 按 Number 读会恒得 false;
    ///   · 扁平条目的字段只有 id_str/author/pub_time/type/rid/title/cover/jump_url/visible/fold,
    ///     **没有** stat / play / duration / length / pub_ts ⇒ 卡片上没有计数与时长可显示;
    ///   · author.mid 是**字符串**("1255510247") ⇒ 必须走 GetLongLoose;
    ///   · 6 页共 104 条里 91 条 type=8(视频)、2 条 type=64(专栏, 无可播对象, 跳过是对的),
    ///     其余为图文/转发等。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items, string? nextOffset, bool hasMore)>
        GetDynamicFeedAsync(string? offset = null)
    {
        var items = new List<VideoItem>();
        try
        {
            await EnsureBuvidAsync();
            var ps = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(offset)) ps["offset"] = offset;

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/nav", ps,
                sign: true, referer: "https://t.bilibili.com/");
            if (code != 0 || data == null)
                return (false, code == -101 ? "请先登录后查看动态" : (msg ?? "动态加载失败"), null, null, false);

            var d = data.Value;
            // ★ has_more 实测是 bool; 但早期/其它形态见过 0/1, 两种都认(与消息页/收藏页的
            //   `ValueKind == True` 写法对齐, 那边只认 bool)。
            var hasMore = d.TryGetProperty("has_more", out var hm) &&
                          (hm.ValueKind == JsonValueKind.True ||
                           (hm.ValueKind == JsonValueKind.Number && hm.GetInt32() == 1));
            var next = d.TryGetProperty("offset", out var off) && off.ValueKind == JsonValueKind.String
                ? off.GetString() : null;

            if (d.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in list.EnumerateArray())
                {
                    var item = ParseDynamicVideo(e);
                    if (item != null) items.Add(item);
                }
            }
            return (true, null, items, next, hasMore);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, ex.Message, null, null, false);
        }
    }

    /// <summary>
    /// 获取动态页完整门户信息（关注 UP 列表 + 正在直播的关注 UP）。
    /// </summary>
    public async Task<(bool ok, string? err, List<DynamicUpEntry> ups, List<DynamicLiveUser> lives)>
        GetDynamicPortalAsync()
    {
        var ups = new List<DynamicUpEntry>();
        var lives = new List<DynamicLiveUser>();
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/polymer/web-dynamic/v1/portal",
                new Dictionary<string, string>(),
                sign: true, referer: "https://t.bilibili.com/");
            if (code != 0 || data == null)
                return (false, code == -101 ? "请先登录后查看动态" : (msg ?? "动态门户加载失败"), ups, lives);

            var d = data.Value;
            if (d.TryGetProperty("up_list", out var ul) && ul.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in ul.EnumerateArray())
                {
                    if (u.ValueKind != JsonValueKind.Object) continue;
                    long mid = GetLongLoose(u, "mid");
                    if (mid <= 0) continue;
                    ups.Add(new DynamicUpEntry
                    {
                        Mid = mid,
                        Name = GetStr(u, "uname"),
                        Face = UrlUtil.Normalize(GetStr(u, "face")),
                        HasUpdate = u.TryGetProperty("has_update", out var hu) && hu.ValueKind == JsonValueKind.True
                    });
                }
            }
            if (d.TryGetProperty("live_users", out var lu) && lu.ValueKind == JsonValueKind.Object &&
                lu.TryGetProperty("items", out var li) && li.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in li.EnumerateArray())
                {
                    if (l.ValueKind != JsonValueKind.Object) continue;
                    long roomId = GetLongLoose(l, "room_id");
                    if (roomId <= 0) continue;
                    lives.Add(new DynamicLiveUser
                    {
                        Mid = GetLongLoose(l, "mid"),
                        RoomId = roomId,
                        Name = GetStr(l, "uname"),
                        Face = UrlUtil.Normalize(GetStr(l, "face")),
                        Title = GetStr(l, "title")
                    });
                }
            }
            return (true, null, ups, lives);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, ex.Message, ups, lives);
        }
    }

    /// <summary>
    /// 获取完整网页版动态流（支持视频、图文、专栏、纯文字、转发，以及按 host_mid 筛选单个 UP）。
    /// </summary>
    public async Task<(bool ok, string? err, List<DynamicPost> items, string? nextOffset, bool hasMore)>
        GetDynamicAllFeedAsync(string? offset = null, long? hostMid = null)
    {
        var items = new List<DynamicPost>();
        try
        {
            await EnsureBuvidAsync();
            var ps = new Dictionary<string, string>
            {
                ["type"] = "all",
                ["timezone_offset"] = "-480",
                ["features"] = "itemOpusStyle,listOnlyfans,opusBigCover,onlyfansVote"
            };
            if (!string.IsNullOrEmpty(offset)) ps["offset"] = offset;
            if (hostMid.HasValue && hostMid.Value > 0) ps["host_mid"] = hostMid.Value.ToString();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/all",
                ps, sign: true, referer: "https://t.bilibili.com/");
            if (code != 0 || data == null)
                return (false, code == -101 ? "请先登录后查看动态" : (msg ?? "动态加载失败"), items, null, false);

            var d = data.Value;
            bool hasMore = d.TryGetProperty("has_more", out var hm) &&
                           (hm.ValueKind == JsonValueKind.True || (hm.ValueKind == JsonValueKind.Number && hm.GetInt32() == 1));
            string? next = d.TryGetProperty("offset", out var off) && off.ValueKind == JsonValueKind.String ? off.GetString() : null;

            if (d.TryGetProperty("items", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in list.EnumerateArray())
                {
                    var post = ParseDynamicPost(e);
                    if (post != null) items.Add(post);
                }
            }
            return (true, null, items, next, hasMore);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, ex.Message, items, null, false);
        }
    }

    public async Task<(bool ok, string? err)> ToggleDynamicLikeAsync(string dynamicId, bool like)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dynamicId)) return (false, "动态 ID 缺失");
            var (code, msg) = await PostJsonCodeAsync(
                "https://api.bilibili.com/x/dynamic/feed/dyn/thumb",
                new { dyn_id_str = dynamicId, up = like ? 1 : 2 },
                referer: "https://t.bilibili.com/");
            return code == 0 ? (true, null) : (false, FriendlyRiskMessage(msg ?? $"点赞操作失败 (code {code})"));
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, ex.Message);
        }
    }

    public async Task<(bool ok, string? err)> RepostDynamicAsync(string dynamicId, string? comment = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dynamicId)) return (false, "动态 ID 缺失");
            var safeText = string.IsNullOrWhiteSpace(comment) ? "转发动态" : comment.Trim();
            if (safeText.Length > 1000) safeText = safeText[..1000];
            var payload = new
            {
                dyn_req = new
                {
                    content = new
                    {
                        contents = new[]
                        {
                            new { raw_text = safeText, type = 1, biz_id = "" }
                        }
                    },
                    scene = 4,
                    attach_card = (object?)null
                },
                web_repost_src = new
                {
                    dyn_id_str = dynamicId
                }
            };
            var (code, msg) = await PostJsonCodeAsync(
                "https://api.bilibili.com/x/dynamic/feed/create/dyn",
                payload,
                referer: "https://t.bilibili.com/");
            return code == 0 ? (true, null) : (false, FriendlyRiskMessage(msg ?? $"转发动态失败 (code {code})"));
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, ex.Message);
        }
    }

    private static DynamicPost? ParseDynamicPost(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var post = new DynamicPost
            {
                Id = GetStr(e, "id_str"),
                Type = GetStr(e, "type")
            };
            if (e.TryGetProperty("basic", out var basic) && basic.ValueKind == JsonValueKind.Object)
            {
                post.CommentIdStr = GetStr(basic, "comment_id_str");
                post.CommentType = GetInt(basic, "comment_type");
            }
            if (!e.TryGetProperty("modules", out var mods) || mods.ValueKind != JsonValueKind.Object) return null;

            if (mods.TryGetProperty("module_author", out var au) && au.ValueKind == JsonValueKind.Object)
            {
                post.AuthorMid = GetLongLoose(au, "mid");
                post.AuthorName = GetStr(au, "name");
                post.AuthorFace = UrlUtil.Normalize(GetStr(au, "face"));
                post.PubTime = GetStr(au, "pub_time");
                post.PubAction = GetStr(au, "pub_action");
            }

            if (mods.TryGetProperty("module_dynamic", out var dyn) && dyn.ValueKind == JsonValueKind.Object)
            {
                if (dyn.TryGetProperty("desc", out var desc) && desc.ValueKind == JsonValueKind.Object)
                    post.Text = GetStr(desc, "text");

                if (dyn.TryGetProperty("major", out var major) && major.ValueKind == JsonValueKind.Object)
                {
                    string mtype = GetStr(major, "type");
                    if (mtype == "MAJOR_TYPE_ARCHIVE" && major.TryGetProperty("archive", out var arc) && arc.ValueKind == JsonValueKind.Object)
                    {
                        string bvid = GetStr(arc, "bvid");
                        if (!string.IsNullOrEmpty(bvid))
                        {
                            var v = new VideoItem
                            {
                                Bvid = bvid,
                                Aid = GetLongLoose(arc, "aid"),
                                Title = GetStr(arc, "title"),
                                Cover = UrlUtil.Normalize(GetStr(arc, "cover")),
                                Author = post.AuthorName,
                                OwnerMid = post.AuthorMid,
                                AuthorFace = post.AuthorFace
                            };
                            if (arc.TryGetProperty("stat", out var st) && st.ValueKind == JsonValueKind.Object)
                            {
                                v.ViewCount = ParseChineseCount(GetStr(st, "play"));
                            }
                            string dur = GetStr(arc, "duration_text");
                            if (!string.IsNullOrEmpty(dur))
                            {
                                v.Duration = dur;
                                v.DurationSec = ParseDurationText(dur);
                            }
                            post.Video = v;
                            post.JumpUrl = $"https://www.bilibili.com/video/{bvid}";
                        }
                    }
                    else if (mtype == "MAJOR_TYPE_OPUS" && major.TryGetProperty("opus", out var opus) && opus.ValueKind == JsonValueKind.Object)
                    {
                        post.Title = GetStr(opus, "title");
                        post.JumpUrl = UrlUtil.Normalize(GetStr(opus, "jump_url"));
                        if (string.IsNullOrEmpty(post.Text) && opus.TryGetProperty("summary", out var sum) && sum.ValueKind == JsonValueKind.Object)
                            post.Text = GetStr(sum, "text");
                        if (opus.TryGetProperty("pics", out var pics) && pics.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var p in pics.EnumerateArray())
                            {
                                var url = UrlUtil.Normalize(GetStr(p, "url"));
                                if (url.Length > 0) post.Pictures.Add(url);
                            }
                        }
                    }
                    else if (mtype == "MAJOR_TYPE_DRAW" && major.TryGetProperty("draw", out var draw) && draw.ValueKind == JsonValueKind.Object)
                    {
                        if (draw.TryGetProperty("items", out var ditems) && ditems.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var p in ditems.EnumerateArray())
                            {
                                var url = UrlUtil.Normalize(GetStr(p, "src"));
                                if (url.Length > 0) post.Pictures.Add(url);
                            }
                        }
                    }
                    else if (mtype == "MAJOR_TYPE_ARTICLE" && major.TryGetProperty("article", out var art) && art.ValueKind == JsonValueKind.Object)
                    {
                        post.Title = GetStr(art, "title");
                        if (string.IsNullOrEmpty(post.Text)) post.Text = GetStr(art, "desc");
                        post.JumpUrl = UrlUtil.Normalize(GetStr(art, "jump_url"));
                        if (art.TryGetProperty("covers", out var covs) && covs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in covs.EnumerateArray())
                            {
                                if (c.ValueKind == JsonValueKind.String)
                                {
                                    var url = UrlUtil.Normalize(c.GetString() ?? "");
                                    if (url.Length > 0) post.Pictures.Add(url);
                                }
                            }
                        }
                    }
                    else if (mtype == "MAJOR_TYPE_LIVE_RCMD" && major.TryGetProperty("live_rcmd", out var liveRcmd) && liveRcmd.ValueKind == JsonValueKind.Object)
                    {
                        JsonElement? infoEl = null;
                        JsonDocument? parsedContent = null;
                        try
                        {
                            if (liveRcmd.TryGetProperty("live_play_info", out var directInfo) && directInfo.ValueKind == JsonValueKind.Object)
                            {
                                infoEl = directInfo;
                            }
                            else
                            {
                                var rawContent = GetStr(liveRcmd, "content");
                                if (!string.IsNullOrWhiteSpace(rawContent))
                                {
                                    parsedContent = JsonDocument.Parse(rawContent);
                                    if (parsedContent.RootElement.TryGetProperty("live_play_info", out var nestedInfo) && nestedInfo.ValueKind == JsonValueKind.Object)
                                        infoEl = nestedInfo;
                                    else if (parsedContent.RootElement.ValueKind == JsonValueKind.Object)
                                        infoEl = parsedContent.RootElement;
                                }
                            }
                            if (infoEl is { } li)
                            {
                                long roomId = GetLongLoose(li, "room_id");
                                if (roomId > 0)
                                {
                                    string watched = "";
                                    if (li.TryGetProperty("watched_show", out var ws) && ws.ValueKind == JsonValueKind.Object)
                                        watched = GetStr(ws, "text_large");
                                    if (string.IsNullOrWhiteSpace(watched))
                                    {
                                        long online = GetLongLoose(li, "online");
                                        if (online > 0) watched = VideoItem.FormatCount(online) + "人气";
                                    }
                                    var link = UrlUtil.Normalize(GetStr(li, "link"));
                                    if (string.IsNullOrEmpty(link)) link = $"https://live.bilibili.com/{roomId}";
                                    post.Live = new DynamicLiveCard
                                    {
                                        RoomId = roomId,
                                        Title = GetStr(li, "title"),
                                        Cover = UrlUtil.Normalize(GetStr(li, "cover")),
                                        AreaName = GetStr(li, "area_name"),
                                        WatchedText = watched,
                                        IsLive = GetInt(li, "live_status") == 1,
                                        JumpUrl = link
                                    };
                                    if (string.IsNullOrEmpty(post.JumpUrl)) post.JumpUrl = link;
                                }
                            }
                        }
                        catch { }
                        finally { parsedContent?.Dispose(); }
                    }
                    else if (mtype == "MAJOR_TYPE_LIVE" && major.TryGetProperty("live", out var liveObj) && liveObj.ValueKind == JsonValueKind.Object)
                    {
                        long roomId = GetLongLoose(liveObj, "id");
                        if (roomId <= 0) roomId = GetLongLoose(liveObj, "room_id");
                        if (roomId > 0)
                        {
                            var link = UrlUtil.Normalize(GetStr(liveObj, "jump_url"));
                            if (string.IsNullOrEmpty(link)) link = $"https://live.bilibili.com/{roomId}";
                            post.Live = new DynamicLiveCard
                            {
                                RoomId = roomId,
                                Title = GetStr(liveObj, "title"),
                                Cover = UrlUtil.Normalize(GetStr(liveObj, "cover")),
                                AreaName = GetStr(liveObj, "desc_first"),
                                WatchedText = GetStr(liveObj, "desc_second"),
                                IsLive = GetInt(liveObj, "live_state") == 1,
                                JumpUrl = link
                            };
                            if (string.IsNullOrEmpty(post.JumpUrl)) post.JumpUrl = link;
                        }
                    }
                }
            }

            if (mods.TryGetProperty("module_stat", out var stat) && stat.ValueKind == JsonValueKind.Object)
            {
                if (stat.TryGetProperty("forward", out var fw) && fw.ValueKind == JsonValueKind.Object) post.ForwardCount = GetLongSafe(fw, "count");
                if (stat.TryGetProperty("comment", out var cm) && cm.ValueKind == JsonValueKind.Object) post.CommentCount = GetLongSafe(cm, "count");
                if (stat.TryGetProperty("like", out var lk) && lk.ValueKind == JsonValueKind.Object)
                {
                    post.LikeCount = GetLongSafe(lk, "count");
                    post.Liked = lk.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.True;
                }
            }

            if (e.TryGetProperty("orig", out var orig) && orig.ValueKind == JsonValueKind.Object)
                post.Origin = ParseDynamicPost(orig);

            if (string.IsNullOrEmpty(post.JumpUrl) && !string.IsNullOrEmpty(post.Id))
                post.JumpUrl = $"https://t.bilibili.com/{post.Id}";

            return post;
        }
        catch
        {
            return null;
        }
    }

    private static long ParseChineseCount(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        s = s.Trim();
        if (s.EndsWith("万") && double.TryParse(s[..^1], out var w)) return (long)(w * 10000);
        if (s.EndsWith("亿") && double.TryParse(s[..^1], out var y)) return (long)(y * 100_000_000);
        return long.TryParse(s, out var n) ? n : 0;
    }

    private static int ParseDurationText(string s)
    {
        var parts = s.Split(':');
        int total = 0;
        foreach (var p in parts)
        {
            if (!int.TryParse(p, out var n)) return 0;
            total = total * 60 + n;
        }
        return total;
    }

    /// <summary>
    /// 把一条动态卡映射成 VideoItem(只取"能播的视频"), 不是视频动态就返回 null。
    ///
    /// **实测的返回是扁平结构**(2026-09-25, 带 WBI + 登录态):
    ///   { id_str, type, rid, title, cover, jump_url, pub_time,
    ///     author: { mid, name, face } }
    ///   · type=8 是视频投稿, rid 即 avid, bvid 要从 jump_url 里截出来;
    ///   · type=1 是转发, 内容嵌在 orig 里(递归取);
    ///   · 图文(2)/纯文字(4) 等没有可播对象, 跳过。
    /// 注: 服务端对某些客户端形态会返回 modules 嵌套结构, 这里两种都兼容 ——
    ///     扁平优先, 取不到再走 modules 路径。
    /// </summary>
    private static VideoItem? ParseDynamicVideo(JsonElement e)
    {
        try
        {
            // ---- 扁平结构(实测主路径) ----
            var type = GetStr(e, "type");
            var flatType = 0;
            int.TryParse(type, out flatType);
            if (flatType == 0 && type.Length == 0 &&
                e.TryGetProperty("type", out var tv) && tv.ValueKind == JsonValueKind.Number)
                flatType = tv.GetInt32();

            // 转发: 递归取被转发的原动态
            if (flatType == 1 && e.TryGetProperty("orig", out var orig) &&
                orig.ValueKind == JsonValueKind.Object)
                return ParseDynamicVideo(orig);

            var hasFlatVideo = flatType == 8 || (flatType == 0 &&
                e.TryGetProperty("cover", out var cv) && cv.ValueKind == JsonValueKind.String &&
                e.TryGetProperty("title", out var tt) && tt.ValueKind == JsonValueKind.String);
            if (hasFlatVideo)
            {
                var bvid = ExtractBvidFromJumpUrl(GetStr(e, "jump_url"));
                if (string.IsNullOrEmpty(bvid)) bvid = GetStr(e, "bvid");
                if (string.IsNullOrEmpty(bvid)) return null;

                var item = new VideoItem
                {
                    Bvid = bvid,
                    Title = GetStr(e, "title"),
                    Cover = GetStr(e, "cover"),
                };
                if (long.TryParse(GetStr(e, "rid"), out var rid)) item.Aid = rid;
                if (e.TryGetProperty("author", out var au) && au.ValueKind == JsonValueKind.Object)
                {
                    item.Author = GetStr(au, "name");
                    // ★ mid 是**字符串**("1255510247"), 必须走 Loose 版, 否则恒为 0
                    item.OwnerMid = GetLongLoose(au, "mid");
                    // 头像只有动态流给(动态卡片顶部要摆) —— 见 VideoItem.AuthorFace
                    item.AuthorFace = UrlUtil.Normalize(GetStr(au, "face"));
                }
                // 旧版扁平结构把作者 mid 放在顶层 uid
                if (item.OwnerMid <= 0) item.OwnerMid = GetLongLoose(e, "uid");
                ReadDynamicPubTime(e, item);
                return item;
            }

            // ---- modules 嵌套结构(兼容路径) ----
            var arcJson = FindArchiveJson(e);
            if (arcJson == null) return null;
            using var doc = JsonDocument.Parse(arcJson);
            var a = doc.RootElement;
            var bvid2 = GetStr(a, "bvid");
            if (string.IsNullOrEmpty(bvid2)) return null;
            var item2 = new VideoItem
            {
                Bvid = bvid2,
                Aid = GetLong(a, "aid"),
                Title = GetStr(a, "title"),
                Cover = GetStr(a, "cover"),
                Duration = GetStr(a, "duration_text"),
            };
            if (a.TryGetProperty("stat", out var st) && st.ValueKind == JsonValueKind.Object)
            {
                // ★ 这里的 play/danmaku 是**展示串**("1.4万" / "217"), 不是数字 ——
                //   原来按 Number 取, 字符串一律取不到, 封面上的播放/弹幕角标永远是空的。
                item2.ViewCount = GetLong(st, "view");
                if (item2.ViewCount <= 0) item2.ViewCount = ParseCountText(GetStr(st, "play"));
                item2.DanmakuCount = GetLong(st, "danmaku");
                if (item2.DanmakuCount <= 0) item2.DanmakuCount = ParseCountText(GetStr(st, "danmaku"));
            }
            if (e.TryGetProperty("modules", out var mods) &&
                mods.TryGetProperty("module_author", out var au2))
            {
                item2.Author = GetStr(au2, "name");
                item2.OwnerMid = GetLongLoose(au2, "mid");   // 同扁平路径: mid 可能是字符串
                item2.AuthorFace = UrlUtil.Normalize(GetStr(au2, "face"));
                ReadDynamicPubTime(au2, item2);
            }
            return item2;
        }
        catch
        {
            return null;   // 单条动态结构异常只丢这一条, 不影响整页
        }
    }

    /// <summary>
    /// 动态条目的发布时间。两条解析路径的字段名不一样, 都收敛到这里, 免得各写一份漂移:
    ///   · modules 路径: module_author.pub_ts(时间戳) + pub_time(排好版的文本)
    ///   · 扁平路径:     只有 pub_time
    /// pub_time 多数是"2小时前"这种文本, 但也见过把时间戳当字符串给的形态 ——
    /// 纯数字就按时间戳用, 否则原样当展示文本(见 VideoItem.PubTimeLabel / PubText)。
    /// </summary>
    private static void ReadDynamicPubTime(JsonElement e, VideoItem item)
    {
        item.Pubdate = GetLong(e, "pub_ts");
        var t = GetStr(e, "pub_time");
        if (t.Length == 0) return;
        if (item.Pubdate <= 0)
        {
            // 纯数字 = 接口真给了时间戳(实测见过这种形态) ⇒ 是精确值
            if (long.TryParse(t, out var ts) && ts > 0) item.Pubdate = ts;
            else
            {
                // 从 "2小时前" 反推 ⇒ 近似值, 悬停提示要加"约"
                item.Pubdate = ParseDynamicTime(t);
                item.PubDateApprox = item.Pubdate > 0;
            }
        }
        // ★ 原文**一律留一份**(即使已经算出了时间戳): 卡片上直接显示的就是它
        //   (用户 2026-10-15 定: 直接显示用接口原文, 悬浮才看精确时间 —— 见 VideoItem.PubText);
        //   Pubdate 那份是给悬停提示和"按时间排序"之类用的。
        item.PubTimeLabel = t;
    }

    /// <summary>
    /// 把动态接口的 `pub_time` **文本**换算成大致的时间戳。
    ///
    /// 实测采集到的写法(2026-10-15, 6 页样本):
    ///   "刚刚" / "27分钟前" / "2小时前" / "昨天 18:54" / 更早的会是 "09-20"、"2025-09-20 14:30" 这类。
    ///   —— 接口**只给这个展示文本, 不给时间戳**。
    ///
    /// ★ 前三类是**相对文本**, 只能拿本机当前时间反推: 服务端渲染那一刻算出来的东西,
    ///   与本机时钟差几分钟属于正常范围, 不必为它做时钟校准。
    /// ★ 那为什么还要换算(而不是干脆不要 Pubdate): 卡片上**直接显示**用的确实是原文
    ///   (见 VideoItem.PubText, 用户 2026-10-15 定稿); 换算出来的 Pubdate 只供**悬停提示**
    ///   和"按时间排序"这类需要真正时间轴的地方用。没有它, 悬停就只能把原文再显示一遍。
    /// ★ 认不出来返回 0, 由调用方回落原文。
    /// </summary>
    private static long ParseDynamicTime(string s)
    {
        s = s.Trim();
        if (s.Length == 0) return 0;
        var now = DateTime.Now;
        if (s == "刚刚") return ToEpoch(now);

        if (s.EndsWith("分钟前", StringComparison.Ordinal) &&
            int.TryParse(s[..^3], out var min)) return ToEpoch(now.AddMinutes(-min));
        if (s.EndsWith("小时前", StringComparison.Ordinal) &&
            int.TryParse(s[..^3], out var hr)) return ToEpoch(now.AddHours(-hr));
        if (s.EndsWith("天前", StringComparison.Ordinal) &&
            int.TryParse(s[..^2], out var day)) return ToEpoch(now.AddDays(-day));

        // "昨天 18:54" / "昨天"
        if (s.StartsWith("昨天", StringComparison.Ordinal))
        {
            var rest = s.Length > 2 ? s[2..].Trim() : "";
            var d = now.Date.AddDays(-1);
            if (rest.Length > 0)
            {
                if (!DateTime.TryParseExact(rest, "HH:mm",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var t2)) return 0;
                d = d.AddHours(t2.Hour).AddMinutes(t2.Minute);
            }
            return ToEpoch(d);
        }

        // 绝对日期: "09-20" / "09-20 14:30" / "2025-09-20" / "2025-09-20 14:30"
        string[] patterns = { "MM-dd HH:mm", "MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd" };
        foreach (var p in patterns)
        {
            if (!DateTime.TryParseExact(s, p, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var d)) continue;
            // 没带年份的写法按"今年"算(接口用这种写法时指的就是今年)。
            // ★ 但必须挡住**跨年**: 一月初看到接口给的 "12-31", 按今年算会得到大约
            //   一年后的时间 —— 那不是"更早的动态", 而是个未来时间(悬停提示会显示 12-31 的
            //   明年, 排序也会把它排到最前面)。比"现在"还晚就说明指的是去年。
            if (p.StartsWith("MM"))
            {
                d = new DateTime(now.Year, d.Month, d.Day, d.Hour, d.Minute, 0);
                if (d > now) d = d.AddYears(-1);
            }
            return ToEpoch(d);
        }
        return 0;
    }

    private static long ToEpoch(DateTime local)
        => new DateTimeOffset(local).ToUnixTimeSeconds();

    // ★ 这里原本还有一个 ReadDynamicArchiveStats(在扁平条目里试着捞 duration/stat)。
    //   已删除(2026-10-15): 扁平结构的动态条目**实测没有**这些字段 —— 那条兜底在真实数据上
    //   一次都不会命中, 是纯粹的猜字段; modules 路径的时长/播放量在它自己那段里已经解析过。

    /// <summary>
    /// 把接口给的**展示串**计数还原成数字: "1.4万" → 14000, "12.3亿" → 1230000000, "217" → 217。
    ///
    /// ★ 动态接口的 stat.play / stat.danmaku 就是这种**已缩写**的字符串(不是数字),
    ///   直接 GetInt64 会得 0(ValueKind 不是 Number)。还原成数字后再统一走
    ///   VideoItem.FormatCount 显示 —— 这样"接口给 1.4万"和"接口给 14000"在界面上是同一个样子,
    ///   不会出现第三种写法。
    /// ★ 用 InvariantCulture: 小数点必须是 "." —— 在某些区域设置下 "1.4" 会被当成千分位。
    /// </summary>
    private static long ParseCountText(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        s = s.Trim();
        double mul = 1;
        if (s.EndsWith("万", StringComparison.Ordinal)) { mul = 10_000; s = s[..^1]; }
        else if (s.EndsWith("亿", StringComparison.Ordinal)) { mul = 100_000_000; s = s[..^1]; }
        return double.TryParse(s, System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? (long)(v * mul) : 0;
    }

    /// <summary>jump_url 形如 "//www.bilibili.com/video/BV1VfaT6ZELT" → 截出 bvid</summary>
    private static string ExtractBvidFromJumpUrl(string jumpUrl)
    {
        var i = jumpUrl.IndexOf("/video/", StringComparison.Ordinal);
        if (i < 0) return "";
        var rest = jumpUrl[(i + "/video/".Length)..];
        var end = rest.IndexOf('?');
        return end < 0 ? rest : rest[..end];
    }

    /// <summary>modules 嵌套结构里找 archive(兼容转发), 返回其原文 JSON</summary>
    private static string? FindArchiveJson(JsonElement el)
    {
        if (!el.TryGetProperty("modules", out var mods)) return null;
        if (!mods.TryGetProperty("module_dynamic", out var dyn)) return null;
        if (!dyn.TryGetProperty("major", out var major)) return null;
        var majorType = GetStr(major, "type");
        if (majorType == "MAJOR_TYPE_ARCHIVE" &&
            major.TryGetProperty("archive", out var arc) && arc.ValueKind == JsonValueKind.Object)
            return arc.ToString();
        if (majorType == "MAJOR_TYPE_FORWARD" &&
            major.TryGetProperty("orig", out var orig) && orig.ValueKind == JsonValueKind.Object)
            return FindArchiveJson(orig);
        return null;
    }

    /// <summary>获取视频播放地址。
    /// 优先 DASH 流(最高可用清晰度), 视频/音频分离——播放器用 input-slave 合并音轨;
    /// DASH 完全不可用时回退 durl 单流。
    /// 返回 (ok, err, 主 url、备选 urls、时长、可用清晰度列表、实际返回的清晰度、
    /// 音轨 url(仅 DASH)、以及**短视频的本地合流规格**(非 null 表示播放器可以去下它并
    /// 合成本地文件, 见 ShortVideoCache))。
    ///
    /// ★ 2026-10-01: 前面补上了 `ok`/`err`。以前这个元组里**一个能说明成败的字段都没有**,
    ///   调用方只能靠 `url == null` 猜, 于是播放器在失败时只能弹一句"该清晰度暂时不可用" ——
    ///   而真正的理由(网络失败 / 大会员专属 / 该清晰度无 DASH 也无 durl)在这一层就被丢掉了。
    ///   现在与本类其它方法统一为 `(bool ok, string? err, ...)` 开头, 失败原因能直接透给用户。
    /// </summary>
    public Task<(bool ok, string? err, string? url, List<string> backups, long durationMs,
        List<(int qn, string label)> qualities, int actualQn, string? audioUrl, DashStreams? remux)>
        GetPlayUrlAsync(string bvid, long cid, int qn = 80, bool forDownload = false, Action<JsonElement>? inspectDownload = null, CancellationToken ct = default)
        => Task.Run(() => GetPlayUrlCoreAsync(bvid, cid, qn, forDownload, inspectDownload, ct));

    public async Task<(string? audioUrl, List<string> audioBackupUrls)> GetAudioOnlyUrlAsync(
        string bvid, long cid, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await EnsureBuvidAsync().ConfigureAwait(false);
        var (code, data) = await FetchDashAsync(bvid, cid, 80, ct).ConfigureAwait(false);
        if (code != 0 || data is null || !data.Value.TryGetProperty("dash", out var dash)
            || dash.ValueKind != JsonValueKind.Object) return (null, new());
        var (url, backups, _) = SelectDashAudio(dash);
        return (url, backups);
    }

    private async Task<(int code, JsonElement? data)> FetchDashAsync(string bvid, long cid, int qn, CancellationToken ct)
    {
        // ---- DASH(fnval=4048): 请求完整 DASH + HDR(64) + 4K(128) + 杜比(256/512) + 8K(1024) ----
        var ps = new Dictionary<string, string>
        {
            ["bvid"] = bvid,
            ["cid"] = cid.ToString(),
            ["qn"] = qn.ToString(),
            ["fnval"] = "4048",
            ["fnver"] = "0",
            ["fourk"] = "1"
        };
        ApplyTryLook(ps);
        var (code, _, data) = await GetJsonAsync(
            "https://api.bilibili.com/x/player/wbi/playurl", ps, sign: true, ct: ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        // PGC / 番剧 / 纪录片（特别是大会员专享如《生命奇观》）在 UGC playurl 会失败、无 dash 或仅返回试看片段；
        // 自动走官方 PGC 播放接口 /pgc/player/web/playurl（载荷位于 result 下）获取完整大会员流。
        bool needPgc = code != 0 || data == null
            || !data.Value.TryGetProperty("dash", out var dashCheck) || dashCheck.ValueKind != JsonValueKind.Object
            || IsPreview(data.Value);
        if (needPgc)
        {
            var pgcPs = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(),
                ["qn"] = qn.ToString(),
                ["fnval"] = "4048",
                ["fnver"] = "0",
                ["fourk"] = "1"
            };
            var (pgcCode, _, pgcData) = await GetJsonAsync(
                "https://api.bilibili.com/pgc/player/web/playurl",
                pgcPs,
                sign: false,
                referer: "https://www.bilibili.com/bangumi/play/",
                payloadKey: "result",
                ct: ct).ConfigureAwait(false);
            if (pgcCode == 0 && pgcData != null &&
                pgcData.Value.TryGetProperty("dash", out var pgcDash) && pgcDash.ValueKind == JsonValueKind.Object)
            {
                code = pgcCode;
                data = pgcData;
            }
        }
        ct.ThrowIfCancellationRequested();
        return (code, data);
    }

    private static (string? url, List<string> backups, JsonElement? track) SelectDashAudio(JsonElement dash)
    {
        if (!dash.TryGetProperty("audio", out var audio) || audio.ValueKind != JsonValueKind.Array)
            return (null, new(), null);

        // 选择有地址的最高码率音轨，复用视频测速结果，不单独测速。
        foreach (var track in audio.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.Object)
                     .OrderByDescending(a => GetLong(a, "bandwidth")))
        {
            var candidates = new List<string>();
            void Add(string? url)
            {
                if (!string.IsNullOrWhiteSpace(url) && !candidates.Contains(url, StringComparer.Ordinal))
                    candidates.Add(url);
            }
            Add(GetStr(track, "baseUrl"));
            Add(GetStr(track, "base_url"));
            foreach (var key in new[] { "backupUrl", "backup_url" })
                if (track.TryGetProperty(key, out var urls) && urls.ValueKind == JsonValueKind.Array)
                    foreach (var url in urls.EnumerateArray())
                        if (url.ValueKind == JsonValueKind.String) Add(url.GetString());
            if (candidates.Count == 0) continue;
            var primary = CdnService.Instance.SelectSecondaryUrl(candidates[0], candidates);
            return (primary, candidates.Where(u => u != primary).OrderBy(CdnService.CandidateRank).ToList(), track);
        }
        return (null, new(), null);
    }

    private async Task<(bool ok, string? err, string? url, List<string> backups, long durationMs,
        List<(int qn, string label)> qualities, int actualQn, string? audioUrl, DashStreams? remux)>
        GetPlayUrlCoreAsync(string bvid, long cid, int qn, bool forDownload, Action<JsonElement>? inspectDownload, CancellationToken ct)
    {
        var qualities = new List<(int qn, string label)>();
        try
        {
            await EnsureBuvidAsync().ConfigureAwait(false);

            // ★★★ 2026-10-17 播放器手术第 1 步: durl 合流单流**按需**优先(仅 ≤720P)。
            //
            //   背景(全部实测, 探针 bd-probe-muxed / muxed2 / muxed5):
            //   DASH 双流要用 `:input-slave` 把音轨挂到视频流上, 而 libvlc 3.0.20 在
            //   **带 input-slave 的组合**下, 对 frag-MP4 的远距离 seek 会**内部失败**
            //   (cannot seek ⇒ 位置掉回开头), 这就是"拖过去又跳回去、画面卡死"的根因。
            //   durl(fnval=1) 是**音视频已合流的单个 MP4**, 不需要 input-slave; 配
            //   `:demux=avformat` 后实测来回 7 跳全部准确(偏差 0.9~2.2s)且画面持续推进。
            //
            //   ★ 代价: durl **封顶 720P**(实测带不带 ApplyTryLook 都一样, bd-probe-muxed3),
            //     而 DASH 能到 1080P ⇒ 只有用户真的要 ≤720P 时才值得走 durl。
            //
            // ★★★ 两个必须避开的坑(都实测踩过, 用户报"几乎所有视频都是 720p"):
            //   ① **"无条件先试 durl"是错的**: 默认档 1080P 时 durl 只返回 [64,16],
            //      `actualQn` 变 64, 而播放器用 actualQn 覆盖 `_currentQn`
            //      (见 FillQualityMenu) ⇒ 之后每条视频都被钉死在 720P;
            //      画质菜单也被换成 durl 的列表 ⇒ **1080P 那档直接消失**, 用户再也选不回去。
            //   ② **AutoQn(=0) 不是最低画质, 而是"自动(最高可用)"**(见 QualityPreference,
            //      内部换算成 127)。所以判"是否 ≤720P"必须**先排除它** ——
            //      直接写 `qn <= 64` 会把 0 也吃进去, 于是用户默认就落进 durl 那条路。
            var isAuto = qn == QualityPreference.AutoQn;
            if (!forDownload && !isAuto && qn <= 64)
            {
                var (mUrl, mBackups, mQn, mQualities, durMux) = await FetchMuxedAsync(bvid, cid, qn, ct: ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(mUrl))
                {
                    if (mQualities.Count > 0) qualities = mQualities;
                    return (true, null, mUrl, mBackups, durMux, qualities, mQn, null, null);
                }
                // durl 取不到(多段切片/大会员/该档无源) → 落到下面的 DASH, 行为与手术前一致
            }

            var (code, data) = await FetchDashAsync(bvid, cid, qn, ct).ConfigureAwait(false);
            if (forDownload && code == 0 && data.HasValue) inspectDownload?.Invoke(data.Value);
            if (forDownload && data is { } downloadData && IsPreview(downloadData))
                return (false, "当前仅有试看片段，没有可下载的完整视频。", null, new(), 0, qualities, 0, null, null);
            if (code == 0 && data != null &&
                data.Value.TryGetProperty("dash", out var dash) && dash.ValueKind == JsonValueKind.Object)
            {
                long dur = data.Value.TryGetProperty("timelength", out var tl) && tl.ValueKind == JsonValueKind.Number
                    ? tl.GetInt64() : 0;

                string? videoUrl = null;
                var backups = new List<string>();
                int chosenQn = 0;
                // 短视频做本地合流要用到这几项(码率用于估算体积, 其余写进容器)
                JsonElement? chosen = null;

                if (dash.TryGetProperty("video", out var videos) && videos.ValueKind == JsonValueKind.Array)
                {
                    // 收集可用清晰度(按 id 去重, 从高到低)
                    var seen = new HashSet<int>();
                    foreach (var v in videos.EnumerateArray())
                    {
                        var id = GetInt(v, "id");
                        if (id > 0 && CodecRank(GetStr(v, "codecs")) > 0 && (!forDownload || HasDashAddress(v)) && seen.Add(id))
                            qualities.Add((id, QnToLabel(id)));
                    }
                    qualities.Sort((a, b) => b.qn.CompareTo(a.qn));

                    // AVKit 兼容选流：只考虑 AVC / hvc1，不沿用 Windows VLC 的 HEVC 偏好。
                    // 同档优先 AVC；过滤 hev1/AV1，避免音轨播放但画面不解码。
                    JsonElement best = default; int bestId = 0; int bestRank = -1;
                    foreach (var v in videos.EnumerateArray())
                    {
                        var id = GetInt(v, "id");
                        var codec = GetStr(v, "codecs");
                        if (id <= 0 || id > qn || (forDownload && !HasDashAddress(v))) continue;
                        var rank = CodecRank(codec);
                        if (rank == 0) continue; // AVKit: exclude unsupported hev1/AV1 representations.
                        if (bestId == 0 || id > bestId || (id == bestId && rank > bestRank))
                        {
                            best = v; bestId = id; bestRank = rank;
                        }
                    }
                    // 请求的 qn 不可用时取最高档(同档仍按上面的编码优先级挑)
                    if (bestId == 0 && videos.GetArrayLength() > 0)
                    {
                        foreach (var v in videos.EnumerateArray())
                        {
                            var id = GetInt(v, "id");
                            var rank = CodecRank(GetStr(v, "codecs"));
                            if (rank == 0 || (forDownload && !HasDashAddress(v))) continue;
                            if (id > bestId || (id == bestId && rank > bestRank))
                            {
                                best = v; bestId = id; bestRank = rank;
                            }
                        }
                    }
                    if (bestId > 0)
                    {
                        // ★ 线路选择交给 CdnService(2026-10-03 新增, 设置页可配)。
                        //   它负责三件事: 按用户策略(自动测速/手动指定/跟随服务端)选线路、
                        //   剔除 PCDN、全部失败时回退。详细依据见 Services/CdnService.cs。
                        //
                        //   以前这里只有一条静态规则"优先非 mcdn", 问题是:
                        //     · 无法利用"各家 CDN 同一时刻吞吐差 4 倍"这件事(实测 2.5~11MB/s);
                        //     · 认不出**伪装域名** —— 实测 B 站给过
                        //       `mv0bz14m.edge.mountaintoys.cn`(query 里 os=mcdn), 域名看不出
                        //       PCDN 特征, 旧规则会把它当成正常线路用。
                        var cands = new List<string>();
                        var baseUrl = GetStr(best, "baseUrl");
                        if (baseUrl.Length > 0) cands.Add(baseUrl);
                        if (best.TryGetProperty("backupUrl", out var bu) && bu.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var u in bu.EnumerateArray())
                            {
                                var s = u.GetString();
                                if (!string.IsNullOrEmpty(s)) cands.Add(s);
                            }
                        }
                        if (cands.Count > 0)
                        {
                            var picked = await CdnService.Instance.SelectUrlAsync(cands[0], cands).ConfigureAwait(false);
                            videoUrl = picked;
                            // 备用线路 = 其余候选(去重、不包含已选中的那条, 且按边缘节点优于 mcdn 对等节点稳定排序)
                            foreach (var c in cands.OrderBy(CdnService.CandidateRank))
                                if (!string.Equals(c, picked, StringComparison.Ordinal) && !backups.Contains(c))
                                    backups.Add(c);
                            chosenQn = bestId;
                            chosen = best;
                        }
                    }
                }

                var (audioUrl, audioBackups, chosenAudio) = SelectDashAudio(dash);

                if (!string.IsNullOrEmpty(videoUrl))
                {
                    // 始终填充 remux 元数据（哪怕超过短视频阈值，本机 HLS 代理也需要 VideoCodecs / AudioCodecs 写进 master.m3u8 的 CODECS 属性，
                    // 否则 macOS AVFoundation 会默认按 H.264 解析而拒绝 HEVC/HDR fMP4！）
                    DashStreams? remux = null;
                    if (!string.IsNullOrEmpty(audioUrl) && chosen != null && chosenAudio != null)
                    {
                        var v = chosen.Value;
                        var au = chosenAudio.Value;
                        remux = new DashStreams
                        {
                            VideoUrl = videoUrl!,
                            AudioUrl = audioUrl!,
                            DurationMs = dur,
                            VideoBandwidth = GetLong(v, "bandwidth"),
                            VideoCodecs = GetStr(v, "codecs"),
                            VideoWidth = GetInt(v, "width"),
                            VideoHeight = GetInt(v, "height"),
                            AudioBandwidth = GetLong(au, "bandwidth"),
                            AudioCodecs = GetStr(au, "codecs"),
                            AudioBackupUrls = audioBackups
                        };
                    }
                    return (true, null, videoUrl, backups, dur, qualities, chosenQn, audioUrl, remux);
                }
            }

            // ---- 2. 回退 durl 单流 ----
            // 手术前 durl 只在这条"兜底"路径上被用到; 现在它同时也是 ≤720P 的**主路**。
            // 这里仍然保留兜底: DASH 取不到(付费/大会员/该档无源)时, 单流往往还能救回来。
            var (mUrl2, mBackups2, mQn2, mQualities2, dur2) = await FetchMuxedAsync(bvid, cid, qn, forDownload, ct).ConfigureAwait(false);
            if (mUrl2 == null)
                return (false, "DASH 与 durl 都没能取到可播放的地址(可能是大会员/付费专属, 或该清晰度无源)",
                    null, new List<string>(), 0, qualities, 0, null, null);
            if (mQualities2.Count > 0) qualities = mQualities2;
            return (true, null, mUrl2, mBackups2, dur2, qualities, mQn2, null, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (false, "请求已取消", null, new(), 0, qualities, 0, null, null);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "获取播放地址失败: " + ex.Message,
                null, new List<string>(), 0, qualities, 0, null, null);
        }
    }

    public async Task<DownloadOptions> GetDownloadOptionsAsync(string bvid, long cid, int qn = QualityPreference.HighestQn, CancellationToken ct = default)
    {
        DownloadOptions options = new([], [], false);
        var r = await GetPlayUrlAsync(bvid, cid, QualityPreference.RequestQn(qn), true, data => options = ParseDownloadOptions(data), ct);
        if (options.Videos.Count == 0 && !options.IsPreview && r.ok && r.url != null && r.audioUrl == null)
            return new([new(r.actualQn, "内封音频", r.url, 0)], [], false);
        return options;
    }

    public static DownloadOptions ParseDownloadOptions(JsonElement data)
    {
        DownloadOptions result = new([], [], IsPreview(data));
        if (!data.TryGetProperty("dash", out var dash) || dash.ValueKind != JsonValueKind.Object) return result;
        void Add(JsonElement track, bool video)
        {
            if (track.ValueKind != JsonValueKind.Object) return;
            int id = GetInt(track,"id");
            var candidates = new List<string>();
            void PushUrl(string u) { if (!string.IsNullOrEmpty(u) && !candidates.Contains(u, StringComparer.Ordinal)) candidates.Add(u); }
            PushUrl(GetStr(track,"baseUrl"));
            PushUrl(GetStr(track,"base_url"));
            foreach (var key in new[] { "backupUrl", "backup_url" })
                if (track.TryGetProperty(key, out var urls) && urls.ValueKind == JsonValueKind.Array)
                    foreach (var x in urls.EnumerateArray())
                        PushUrl(x.GetString() ?? "");
            if (id <= 0 || candidates.Count == 0) return;
            var filtered = SettingsStore.Instance.BlockPcdn
                ? candidates.Where(u => !CdnService.IsPcdn(u)).ToList()
                : candidates;
            if (filtered.Count == 0) filtered = candidates;
            var url = filtered.OrderBy(CdnService.CandidateRank).First();
            long bw = GetLong(track,"bandwidth");
            var codec = GetStr(track,"codecs").ToLowerInvariant();
            var label = video ? codec switch {
                var c when c.StartsWith("av01") => "AV1",
                var c when c.StartsWith("hev") || c.StartsWith("hvc") => "HEVC",
                var c when c.StartsWith("avc") => "AVC",
                _ => GetInt(track,"codecid") switch { 13 => "AV1", 12 => "HEVC", 7 => "AVC", _ => "" }
            } : id switch { 30280 => "192K", 30232 => "132K", 30216 => "64K", 30251 => "Hi-Res", 30250 => "杜比", _ => $"{bw / 1000}K ({id})" };
            if (label.Length > 0) (video ? result.Videos : result.Audios).Add(new(id,label,url,bw));
        }
        void Read(JsonElement node,string name,bool video = false)
        {
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name,out var list)) return;
            if (list.ValueKind == JsonValueKind.Array) foreach (var item in list.EnumerateArray()) Add(item,video);
            else Add(list,video);
        }
        Read(dash,"video",true);
        Read(dash,"audio");
        foreach (var key in new[] { "dolby", "flac" })
            if (dash.TryGetProperty(key,out var extra)) Read(extra,"audio");
        return new(result.Videos.OrderByDescending(x => x.Id).ThenByDescending(x => x.Label == "AVC").DistinctBy(x => (x.Id,x.Label)).ToList(),
            result.Audios.OrderByDescending(x => x.Id == 30280).ThenByDescending(x => x.Bandwidth).DistinctBy(x => x.Id).ToList(),result.IsPreview);
    }

    private static bool HasDashAddress(JsonElement track) => GetStr(track, "baseUrl").Length > 0 ||
        track.TryGetProperty("backupUrl", out var urls) && urls.ValueKind == JsonValueKind.Array &&
        urls.EnumerateArray().Any(u => u.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(u.GetString()));

    private static bool IsPreview(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty("is_preview", out var preview) &&
        (preview.ValueKind == JsonValueKind.True || preview.ValueKind == JsonValueKind.Number && preview.TryGetInt32(out var value) && value == 1);

    /// <summary>
    /// 请求 durl(单流)并挑出可直接播放的那一条, 返回 (url, 备用线路, 实际清晰度, 清晰度列表, 时长)。
    ///
    /// 两个必须注意的地方:
    ///   1. **不要带 `platform=html5`**。带上它现在一律返回 `-404 啥都木有`(实测),
    ///      回退分支以前就是因为这个参数常年跑不通。去掉之后 qn=80 在 pc 平台能正常拿到 durl。
    ///   2. durl 可能是**多段**(长视频被切片, 每段带 order)。播放器只会播第一条,
    ///      所以这里要求"必须只有一段"才算可用 —— 宁可让上面回退到 DASH, 也不要给用户
    ///      一条"播到一半就没了"的地址。
    /// </summary>
    private async Task<(string? url, List<string> backups, int qn,
        List<(int qn, string label)> qualities, long durationMs)>
        FetchMuxedAsync(string bvid, long cid, int qn, bool forDownload = false, CancellationToken ct = default)
    {
        var qualities = new List<(int qn, string label)>();
        var backups = new List<string>();
        try
        {
            var ps = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(),
                ["qn"] = qn.ToString(),
                ["fnval"] = "1",
                ["fnver"] = "0",
                ["fourk"] = "1"
            };
            var (code, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/wbi/playurl", ps, sign: true, ct: ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return (null, backups, 0, qualities, 0);
            if (code != 0 || data == null || (forDownload && IsPreview(data.Value))) return (null, backups, 0, qualities, 0);

            long dur = data.Value.TryGetProperty("timelength", out var tl) && tl.ValueKind == JsonValueKind.Number
                ? tl.GetInt64() : 0;

            var segs = new List<string>();
            if (data.Value.TryGetProperty("durl", out var durl) && durl.ValueKind == JsonValueKind.Array)
            {
                foreach (var seg in durl.EnumerateArray())
                {
                    var u = GetStr(seg, "url");
                    if (!string.IsNullOrEmpty(u)) segs.Add(u);
                }
            }
            // 多段没法播(播放器不会自动续下一段), 当作拿不到
            if (segs.Count != 1) return (null, backups, 0, qualities, dur);

            var actualQn = GetInt(data.Value, "quality");
            if (data.Value.TryGetProperty("accept_quality", out var aq) && aq.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in aq.EnumerateArray())
                    if (q.ValueKind == JsonValueKind.Number)
                        qualities.Add((q.GetInt32(), QnToLabel(q.GetInt32())));
            }
            if (qualities.Count == 0 && actualQn > 0)
                qualities.Add((actualQn, QnToLabel(actualQn)));
            qualities.Sort((a, b) => b.qn.CompareTo(a.qn));

            return (segs[0], backups, actualQn, qualities, dur);
        }
        catch
        {
            // 解析失败按"没有可用地址"处理, 交给调用方走降级(报错/回落 durl) ——
            // 这里刻意不 ReportError: 拿到了 200 但结构不认识属于内容问题, 不该弹窗打扰用户。
            return (null, backups, 0, qualities, 0);
        }
    }

    /// <summary>
    /// 未登录时补上"免登录 1080P"参数(仿 PiliPlus 的做法)。
    ///
    /// ★★ 这里有一个**只加 try_look 会完全无效**的坑, 实测结论(2026-10-03, 见 .probes/bd-probe-trylook):
    ///
    ///   必要性矩阵(未登录, 同一视频, 每格重复 2 轮结果一致):
    ///     都不加                       -> dash.video id = [16,32]           只有 360P/480P
    ///     **只加 try_look=1**          -> dash.video id = [16,32]           依然只有 360P/480P  ← 无效!
    ///     **只加 dm_img_* 四个**        -> dash.video id = [16,32]           依然只有 360P/480P  ← 无效!
    ///     try_look=1 + dm_img_* 四个   -> dash.video id = [16,32,64,80]     ★ 720P + 1080P 解锁
    ///
    ///   也就是说这是**两要素同时成立**才放行: try_look 触发"试看"通道, 四个 dm_img_*
    ///   是被校验的设备指纹。少任何一个都退回 360P/480P —— 而且**四个一个都不能少**
    ///   (单独抽掉 dm_img_inter 就会立刻退回 [16,32])。
    ///
    ///   为什么别的项目里"只发 try_look"也能看到 1080P 的说法靠不住:
    ///   PiliPlus 是 2026-05-08 才补上 dm_img_* 的(此前只发 try_look), 那次补丁正是为了修
    ///   它自己 issue #2020「免登录1080p看不了」。照抄它的旧版参数就会复现那个 bug。
    ///
    /// 顺带实测确认**不需要**的东西(避免以后有人"顺手加上去"):
    ///   · 不需要 Cookie(完全无 session 也能解锁)
    ///   · 不需要改 UA / Referer / Origin / env / app-key / x-bili-aurora-zone
    ///   · 不需要把 fnval 从 16 改成 4048, 也不需要动 fourk / fnver
    ///   · qn 不决定返回哪些流(qn=16 照样返回 [16,32,64,80]), 它只决定哪一条带可播放地址
    ///
    /// 能力上限: 只到 1080P(id=80)。1080P+(112) / 60帧(116) / 4K(120) / HDR 匿名拿不到,
    /// 那是账号等级限制, 不是参数问题。番剧(PGC)也不适用 —— 那条接口匿名返回空 dash。
    ///
    /// ⚠️ data.quality 在 qn=80 时会返回 64(看起来像只给了 720P), 但 dash.video 里
    ///    **确实有** id=80 的 1920x1080 流。判断清晰度必须看 dash.video[].id, 不能看它。
    ///
    /// ⚠️ 这是一套设备指纹启发式校验, B 站随时可能改判据(历史上已失效过两次)。
    ///    所以失败要能静默回退 —— 这里只是"多加几个参数", 最坏情况就是退回现在的 360P/480P,
    ///    不会让播放本身出错。
    /// </summary>
    private static void ApplyTryLook(Dictionary<string, string> ps)
    {
        // 只在"未登录 + 用户开着该开关"时发。
        // 已登录时 B 站按账号等级给流, 发这个参数没有意义(还可能干扰), 所以直接不发。
        if (SessionManager.Instance.HasLogin) return;
        if (!SettingsStore.Instance.NoLogin1080P) return;

        ps["try_look"] = "1";
        // 四个设备指纹参数必须**成组**出现, 缺一不可(见上方必要性矩阵)。
        // ★★ 2026-10-17 修「退出登录后无法播放」: 必须是**进程内固定的一组**, 不能每次随机。
        //   上一版用 RandomBase64 每次请求都生成新值 —— 这正是"长驻进程才出问题、
        //   探针复现不了"的原因: 探针只发一两次请求, 而产品每看一个视频、每切一次清晰度
        //   都打一次 playurl ⇒ **同一个 buvid 却每次带着一组全新的设备指纹**,
        //   服务端眼里就是"一台设备在不断更换自己的硬件特征" ⇒ 判为爬虫 ⇒ -412。
        //   (重新登录后正常, 因为 SESSDATA 给设备特征不一致背了书。)
        //   取值本身几乎不被校验(形状像指纹即可), 所以固定下来的成本为零。
        ps["dm_img_list"] = "[]";
        ps["dm_img_str"] = StableDeviceFingerprint(16, 64);
        ps["dm_cover_img_str"] = StableDeviceFingerprint(32, 128);
        ps["dm_img_inter"] = "{\"ds\":[],\"wh\":[0,0,0],\"of\":[0,0,0]}";
    }

    /// <summary>dm_img_str 的进程内缓存(一台设备一套, 见 StableDeviceFingerprint)</summary>
    private static string? _imgStrCache;

    /// <summary>dm_cover_img_str 的进程内缓存(与上面那份相互独立)</summary>
    private static string? _coverImgStrCache;

    /// <summary>
    /// 进程内固定的"设备指纹"随机串: 同一字段每次调用返回**同一个值**。
    ///
    /// ★ 为什么不能每次都随机(2026-10-17 实测教训, 见 ApplyTryLook):
    ///   同一 buvid 每次请求都换一组硬件特征, 在服务端看来就是"设备特征不稳定的爬虫",
    ///   于是稳定 -412。而**探针复现不了**这个 bug —— 它只发一两次请求,
    ///   只有长驻进程连续取流才会暴露。这与 MEMORY 里
    ///   "探针的 ApiClient 是全新实例, 用户跑的是长驻进程"那条教训是同一个模式。
    /// </summary>
    private static string StableDeviceFingerprint(int minLen, int maxLen)
    {
        // 用 maxLen 区分两个字段, 各缓存一份(彼此独立, 但各自稳定)
        if (maxLen <= 64)
            return _imgStrCache ??= RandomBase64(minLen, maxLen);
        return _coverImgStrCache ??= RandomBase64(minLen, maxLen);
    }

    /// <summary>生成指定长度范围内的随机 base64 串(用于 dm_img_str / dm_cover_img_str)</summary>
    private static string RandomBase64(int minLen, int maxLen)
    {
        var n = Random.Shared.Next(minLen, maxLen + 1);
        var bytes = new byte[n];
        Random.Shared.NextBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// 取一组"带签名的真实媒体 URL", 专门给 CDN 测速当样本用(设置页「重新测速」)。
    ///
    /// 为什么单独一个方法、而不是复用 GetPlayUrlAsync:
    ///   GetPlayUrlAsync 返回的是**已经按用户策略选好线路**的那一条, 拿它测速等于
    ///   "只测了当前用的这条", 测不出别的线路更快。测速需要的是**原始候选集**
    ///   (baseUrl + 所有 backupUrl), 所以这里返回全部候选。
    ///
    /// 返回空列表 = 没有可用样本(取流失败/付费视频), 调用方据此提示用户。
    /// </summary>
    public async Task<List<string>> GetCdnSampleUrlsAsync(string bvid, long cid, int qn = 80)
    {
        var urls = new List<string>();
        try
        {
            await EnsureBuvidAsync();
            var ps = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(),
                ["qn"] = qn.ToString(),
                ["fnval"] = "16",
                ["fnver"] = "0",
                ["fourk"] = "1"
            };
            ApplyTryLook(ps);
            var (code, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/wbi/playurl", ps, sign: true);
            if (code != 0 || data == null) return urls;

            if (!data.Value.TryGetProperty("dash", out var dash) ||
                dash.ValueKind != JsonValueKind.Object ||
                !dash.TryGetProperty("video", out var videos) ||
                videos.ValueKind != JsonValueKind.Array ||
                videos.GetArrayLength() == 0)
                return urls;

            // 用最高那段视频当样本(它最吃带宽, 测出来的差距最有代表性)
            JsonElement best = default;
            var bestId = 0;
            foreach (var v in videos.EnumerateArray())
            {
                var id = GetInt(v, "id");
                if (id > bestId) { bestId = id; best = v; }
            }
            if (bestId <= 0) return urls;

            var baseUrl = GetStr(best, "baseUrl");
            if (baseUrl.Length > 0) urls.Add(baseUrl);
            if (best.TryGetProperty("backupUrl", out var bu) && bu.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in bu.EnumerateArray())
                {
                    var s = u.GetString();
                    if (!string.IsNullOrEmpty(s) && !urls.Contains(s)) urls.Add(s);
                }
            }
        }
        catch (Exception ex)
        {
            // 测速样本拿不到不该弹错(那是设置页的一个辅助功能), 但要在日志里留痕
            CoreDiagnostics.ReportError(ex);
        }
        return urls;
    }

    /// <summary>清晰度 id 转显示名</summary>
    public static string QnToLabel(int qn) => qn switch
    {
        127 => "8K 超高清",
        126 => "杜比视界",
        125 => "HDR 真彩",
        120 => "4K",
        116 => "1080P60",
        112 => "1080P+",
        100 => "智能修复",
        80 => "1080P",
        74 => "720P60",
        64 => "720P",
        32 => "480P",
        16 => "360P",
        _ => qn + "P"
    };

    /// <summary>获取 UP 主空间信息。
    /// 固定三路并行拉取并合并:
    ///   1. WBI 签名的 /x/space/wbi/acc/info (昵称/头像/签名/等级)
    ///   2. 公开的 /x/web-interface/card (投稿数 archive_count / 粉丝数 / 关注数 card.attention / 等级兜底)
    ///   3. 公开的 /x/relation/stat (权威的粉丝数 follower 与关注数 following)
    /// 资料主体按 acc/info → card → 旧版 /x/space/acc/info 降级，全部失败才返回 ok=false。</summary>
    public async Task<(bool ok, string? err, SpaceInfo? data)> GetSpaceInfoAsync(long mid)
    {
        try
        {
            await EnsureBuvidAsync();
            var referer = $"https://space.bilibili.com/{mid}/";
            var midParam = new Dictionary<string, string> { ["mid"] = mid.ToString() };

            // 三路并行: 任一失败都不影响其余信息
            var infoTask = GetJsonAsync(
                "https://api.bilibili.com/x/space/wbi/acc/info", midParam,
                sign: true, referer: referer);
            var cardTask = GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/card", midParam,
                referer: referer);
            var statTask = GetJsonAsync(
                "https://api.bilibili.com/x/relation/stat",
                new Dictionary<string, string> { ["vmid"] = mid.ToString() },
                referer: referer);

            var (infoRes, cardRes, statRes) = (await infoTask, await cardTask, await statTask);

            // ---------- 名片: 粉丝数 / 关注数兜底 / 投稿数 / 等级兜底 ----------
            long follower = 0, followingCount = 0, videoCount = 0;
            JsonElement? cardEl = null;
            var cardOk = false;
            if (cardRes.code == 0 && cardRes.data != null)
            {
                var d = cardRes.data.Value;
                if (d.TryGetProperty("card", out var card) && card.ValueKind == JsonValueKind.Object)
                {
                    cardEl = card.Clone();
                    cardOk = true;
                    // card.attention 为关注数 (顶层 data.following 是布尔值, 不能当数量)
                    followingCount = GetLongLoose(card, "attention");
                }
                follower = GetLongLoose(d, "follower");
                videoCount = GetLongLoose(d, "archive_count");
            }

            // ---------- relation/stat: 关注数 / 粉丝数 (权威值, 覆盖名片) ----------
            if (statRes.code == 0 && statRes.data != null)
            {
                follower = GetLongLoose(statRes.data.Value, "follower");
                followingCount = GetLongLoose(statRes.data.Value, "following");
            }

            // ---------- 资料主体: wbi/acc/info → card → 旧版 acc/info ----------
            var cardLevel = 0;
            if (cardEl is JsonElement levelCard && levelCard.TryGetProperty("level_info", out var cardLevelEl))
                cardLevel = (int)GetLongLoose(cardLevelEl, "current_level");

            SpaceInfo? info = null;
            if (infoRes.code == 0 && infoRes.data != null)
            {
                var d = infoRes.data.Value;
                info = new SpaceInfo
                {
                    Name = GetStr(d, "name"),
                    Face = UrlUtil.Normalize(GetStr(d, "face")),
                    Sign = GetStr(d, "sign"),
                    Mid = mid,
                    Level = (int)GetLongLoose(d, "level")
                };
            }

            if (info == null && cardOk && cardEl is JsonElement cardData)
            {
                info = new SpaceInfo
                {
                    Name = GetStr(cardData, "name"),
                    Face = UrlUtil.Normalize(GetStr(cardData, "face")),
                    Sign = GetStr(cardData, "sign"),
                    Mid = mid,
                    Level = cardLevel
                };
            }

            if (info == null)
            {
                var (code, _, data) = await GetJsonAsync(
                    "https://api.bilibili.com/x/space/acc/info", midParam,
                    referer: referer);
                if (code == 0 && data != null)
                {
                    var d = data.Value;
                    info = new SpaceInfo
                    {
                        Name = GetStr(d, "name"),
                        Face = UrlUtil.Normalize(GetStr(d, "face")),
                        Sign = GetStr(d, "sign"),
                        Mid = mid,
                        Level = (int)GetLongLoose(d, "level")
                    };
                }
            }

            if (info == null)
                return (false, "三个空间接口都取不到该 UP 主的信息(可能是 mid 不存在或被风控)", null);

            if (info.Level <= 0 && cardLevel > 0) info.Level = cardLevel;
            info.Follower = follower;
            info.Following = followingCount;
            info.VideoCount = videoCount;
            return (true, null, info);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "获取 UP 主信息失败: " + ex.Message, null);
        }
    }

    /// <summary>获取 UP 主空间视频列表。
    /// 优先 arc/search(WBI 签名); 被风控(-403/-352)时降级到公开的 recArchivesByKeywords</summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)>
        GetSpaceVideosAsync(long mid, int pn = 1, int ps = 30)
    {
        try
        {
            await EnsureBuvidAsync();
            var ps2 = new Dictionary<string, string>
            {
                ["mid"] = mid.ToString(),
                ["pn"] = pn.ToString(),
                ["ps"] = Math.Min(ps, 50).ToString(),
                ["order"] = "pubdate",
                ["platform"] = "web",
                ["web_location"] = "1550101"
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/space/wbi/arc/search", ps2, sign: true,
                referer: $"https://space.bilibili.com/{mid}/video");
            if (code != 0 || data == null)
            {
                // 风控降级: 公开的合集推荐接口, 不需要签名, 返回完整 archive 对象
                return await GetSpaceVideosFallbackAsync(mid, pn, ps);
            }

            var items = new List<VideoItem>();
            if (data.Value.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Object
                && arr.TryGetProperty("vlist", out var vl) && vl.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in vl.EnumerateArray())
                {
                    var item = ParseVideoItem(e);
                    if (item != null) items.Add(item);
                }
            }
            if (items.Count == 0) return await GetSpaceVideosFallbackAsync(mid, pn, ps);
            return (true, null, items);
        }
        catch (Exception ex) { return (false, ex.Message, null); }
    }

    /// <summary>空间视频列表降级接口(series/recArchivesByKeywords, 公开无签名)。
    /// 返回 data.archives 数组, 字段与 arc/search 的 vlist 略有不同</summary>
    private async Task<(bool ok, string? err, List<VideoItem>? items)>
        GetSpaceVideosFallbackAsync(long mid, int pn, int ps)
    {
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/series/recArchivesByKeywords",
                new Dictionary<string, string>
                {
                    ["mid"] = mid.ToString(),
                    ["keywords"] = "",
                    ["pn"] = pn.ToString(),
                    ["ps"] = Math.Min(ps, 50).ToString()
                },
                referer: $"https://space.bilibili.com/{mid}/video");
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            var items = new List<VideoItem>();
            if (data.Value.TryGetProperty("archives", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    // ★ 走通用解析器(2026-10-15): 这里原先是手抄的一份, 只认 owner/pubdate,
                    //   而这个接口的 archives 给的是 **upMid + pubdate + duration(秒)** ——
                    //   手抄版把 OwnerMid 读成 0、头像/名字全丢。通用解析器两种写法都认, 不必两份。
                    var item = ParseVideoItem(e);
                    if (item == null) continue;
                    // 空间投稿: 没给 mid 时就用当前空间主(这条列表本来就是他的)
                    if (item.OwnerMid <= 0) item.OwnerMid = mid;
                    items.Add(item);
                }
            }
            return (true, null, items);
        }
        catch (Exception ex) { return (false, ex.Message, null); }
    }

    /// <summary>
    /// 获取视频弹幕(protobuf 段接口)。
    ///
    /// 为什么换成这个接口: 旧实现走的 /x/v1/dm/list.so 早已被 B 站废弃,
    /// 多数视频返回 404 或空 XML, 属于"代码在跑但永远没数据"。
    /// 现行方案是 /x/v2/dm/web/seg.so —— 弹幕按 6 分钟一段(segment)存储,
    /// 每段独立返回一份 protobuf 二进制, 需要按段号依次拉取再合并。
    ///
    /// 拉取策略:
    ///   - 已知视频总时长时只拉需要的前 N 段(6 分钟一段), 避免长视频白拉几十个请求;
    ///   - 各段并发请求(默认 4 并发), 明显快于串行;
    ///   - 单段失败不影响其它段, 尽力而为。
    /// </summary>
    /// <param name="cid">视频 cid</param>
    /// <param name="durationSec">视频总时长(秒), &lt;=0 时按最多 20 段拉</param>
    /// <param name="max">条数上限</param>
    /// <returns>按时间排序的弹幕(时间秒 / 文本 / 模式 / 颜色)</returns>
    public async Task<List<RawDanmaku>>
        GetDanmakuAsync(long cid, int durationSec = 0, int max = 6000, CancellationToken ct = default)
    {
        var result = new List<RawDanmaku>();

        // 启动硬超时 + 外部取消联动(换片/关闭播放器立刻停掉全部在途段请求)。
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, ct);

        try
        {
            const int segLen = 360; // B 站弹幕固定 6 分钟一段
            var segCount = durationSec > 0
                ? Math.Max(1, (int)Math.Ceiling(durationSec / (double)segLen))
                : 20;
            segCount = Math.Min(segCount, 120); // 上限保护(12 小时)

            var segments = new List<RawDanmaku>[segCount];
            var sem = new SemaphoreSlim(4); // 并发闸门: 同时最多 4 个段请求

            var tasks = new List<Task>(segCount);
            for (var i = 0; i < segCount; i++)
            {
                var index = i; // 闭包捕获
                tasks.Add(Task.Run(async () =>
                {
                    await sem.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        segments[index] = await FetchDanmakuSegmentAsync(cid, index + 1, cts.Token)
                            .ConfigureAwait(false) ?? new List<RawDanmaku>();
                    }
                    catch
                    {
                        segments[index] = new List<RawDanmaku>();
                    }
                    finally
                    {
                        sem.Release();
                    }
                }, cts.Token));
            }

            try { await Task.WhenAll(tasks).ConfigureAwait(false); }
            catch { /* 个别段失败无所谓 */ }

            // 合并所有段并按时间排序
            var merged = new List<RawDanmaku>();
            foreach (var seg in segments)
                if (seg is { Count: > 0 }) merged.AddRange(seg);

            if (merged.Count == 0) return result;
            merged.Sort((a, b) => a.Time.CompareTo(b.Time));

            foreach (var d in merged)
            {
                if (result.Count >= max) break;
                if (string.IsNullOrWhiteSpace(d.Text)) continue;
                result.Add(d);
            }
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
        }
        return result;
    }

    /// <summary>拉取单个弹幕段并解析为 RawDanmaku 列表(失败返回 null)</summary>
    private async Task<List<RawDanmaku>?> FetchDanmakuSegmentAsync(
        long cid, int segmentIndex, CancellationToken ct)
    {
        try
        {
            var url = "https://api.bilibili.com/x/v2/dm/web/seg.so" +
                      $"?type=1&oid={cid}&segment_index={segmentIndex}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var cookie = AppendFingerprint(SessionManager.Instance.BuildCookieHeader());
            if (cookie.Length > 0) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.TryAddWithoutValidation("User-Agent", Ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);

            // 该时间段没有弹幕时, B 站返回 HTTP 304 + 头 "Bili-Status-Code: -304"
            // (不是 200 带空 body)。这属于正常情况, 返回空列表而不是当失败处理。
            if ((int)resp.StatusCode == 304) return new List<RawDanmaku>();
            if (resp.Headers.TryGetValues("Bili-Status-Code", out var codes) &&
                codes.Any(c => c.Contains("-304")))
                return new List<RawDanmaku>();
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0) return new List<RawDanmaku>();

            return DanmakuParser.ParseSegReply(bytes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 登录用户信息(nav)。
    ///
    /// ★ 2026-10-01 由裸 <c>Task&lt;UserState?&gt;</c> 改为 (ok, err, data):
    ///   原来"未登录"和"请求失败"都塌成同一个 null, 而这个方法有 5 个调用点,
    ///   其中 MainViewModel.RefreshUserAsync 靠它判断登录态 —— 分不清两者时,
    ///   网络抖一下也会被当成"登录过期", 界面上直接显示"登录状态已过期"。
    /// </summary>
    public async Task<(bool ok, string? err, UserState? data)> GetUserStateAsync()
    {
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/nav", null);
            if (code != 0 || data == null) return (false, msg ?? $"nav 请求失败 (code {code})", null);

            var d = data.Value;
            // 注意: 未登录时 nav 仍返回 code=0, 只是 isLogin=false —— 这是**正常状态**不是错误,
            // 所以 ok=true(查询本身成功), 由调用方看 data.IsLogin 决定怎么显示。
            if (!d.TryGetProperty("isLogin", out var l) || !l.GetBoolean())
                return (true, null, new UserState { IsLogin = false });

            var u = new UserState
            {
                IsLogin = true,
                Name = GetStr(d, "uname"),
                Face = UrlUtil.Normalize(GetStr(d, "face")),
                Mid = GetLong(d, "mid"),
                Level = d.TryGetProperty("level_info", out var li) ? GetInt(li, "current_level") : 0,
                Coins = d.TryGetProperty("money", out var mo) && mo.ValueKind == JsonValueKind.Number
                    ? mo.GetDouble() : 0
            };
            // 经验值(「我的」页显示"经验 x/y"): level_info.current_exp / next_exp
            if (d.TryGetProperty("level_info", out var lev))
            {
                u.ExperienceCurrent = GetLong(lev, "current_exp");
                u.ExperienceNext = GetLong(lev, "next_exp");
            }
            return (true, null, u);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "获取登录信息失败: " + ex.Message, null);
        }
    }

    /// <summary>
    /// 用户关系数(关注/粉丝)。接口 /x/relation/stat, 匿名即可用(2026-09-26 实测, 与登录态无关)。
    ///
    /// ★ 2026-10-01 去掉 (-1,-1) 哨兵, 改为 (ok, err, following, follower):
    ///   哨兵值的坏处是"真的 0 个粉丝"和"取不到"都是 -1, 调用方必须再自己判一次,
    ///   而且失败原因(B 站风控? 未登录? 网络?)一点都传不出来。现在 ok=false 时 err 说明原因,
    ///   界面再决定显示 "--"。
    /// </summary>
    public async Task<(bool ok, string? err, long following, long follower)> GetRelationStatAsync(long mid)
    {
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/relation/stat",
                new Dictionary<string, string> { ["vmid"] = mid.ToString() },
                referer: $"https://space.bilibili.com/{mid}/");
            if (code != 0 || data == null) return (false, msg ?? $"relation/stat 请求失败 (code {code})", 0, 0);
            return (true, null, GetLong(data.Value, "following"), GetLong(data.Value, "follower"));
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "获取关注/粉丝数失败: " + ex.Message, 0, 0);
        }
    }

    /// <summary>
    /// 当前登录用户的计数三件套: 关注 / 粉丝 / 动态数。
    /// 接口: /x/web-interface/nav/stat(需要登录 Cookie, api.bilibili.com 域)。
    ///
    /// ★ 为什么不再用 api.vc.bilibili.com 的 dynamic_svr/num: 实测(2026-09-26)匿名请求
    /// 被风控页拦(返 HTML), 应用内带 Cookie 也拿不到 → 界面显示 "--"。
    /// nav/stat 一次给齐三个数, 动态数字段是 dynamic_count。
    /// ★ 2026-10-01 去掉 (-1,-1,-1) 哨兵, 改为 (ok, err, ...) —— 同 GetRelationStatAsync。
    /// </summary>
    public async Task<(bool ok, string? err, long following, long follower, long dynamicCount)> GetUserNavStatAsync()
    {
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/nav/stat", null);
            if (code != 0 || data == null) return (false, msg ?? $"nav/stat 请求失败 (code {code})", 0, 0, 0);
            return (true, null,
                GetLong(data.Value, "following"),
                GetLong(data.Value, "follower"),
                GetLong(data.Value, "dynamic_count"));
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "获取用户计数失败: " + ex.Message, 0, 0, 0);
        }
    }

    private static FavFolder ParseFavFolder(JsonElement f)
    {
        var attr = GetLongSafe(f, "attr");
        var title = GetStr(f, "title");
        return new FavFolder
        {
            Id = GetLongSafe(f, "id"),
            Title = title,
            MediaCount = GetIntSafe(f, "media_count"),
            Cover = UrlUtil.Normalize(GetStr(f, "cover")),
            Privacy = FavFolder.PrivacyFromAttr(attr),
            IsDefault = (attr & 2) == 0 || title == "默认收藏夹",
            HasVideo = GetIntSafe(f, "fav_state") == 1
        };
    }

    /// <summary>
    /// 当前登录用户的收藏夹列表(**带封面/隐私字段**, 「我的」页的文件夹卡片用)。
    /// 接口: /x/v3/fav/folder/created/list(分页接口, pn=1/ps=50 一次拿够)。
    /// 与 GetFavFoldersAsync 共用 attr 解析逻辑；此接口还提供封面。
    /// </summary>
    public async Task<(bool ok, string? err, List<FavFolder>? folders)> GetFavFoldersFullAsync()
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "云端收藏需要登录", null);
            var mid = SessionManager.Instance.Current.DedeUserID;
            if (string.IsNullOrEmpty(mid)) return (false, "无法获取用户 mid", null);

            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/v3/fav/folder/created/list",
                new Dictionary<string, string>
                {
                    ["up_mid"] = mid,
                    ["pn"] = "1",
                    ["ps"] = "50",
                    ["web_location"] = "333.1387"
                },
                sign: true,
                referer: $"https://space.bilibili.com/{mid}/favlist");
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            var list = new List<FavFolder>();
            if (data.Value.ValueKind == JsonValueKind.Object &&
                data.Value.TryGetProperty("list", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in arr.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    list.Add(ParseFavFolder(f));
                }
            }
            return (true, null, list);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// 搜索(带风控 voucher 降级)。
    ///
    /// ★ 2026-10-03 起支持两类内容: <paramref name="kind"/> 决定 `search_type` 与解析方式。
    ///   · <see cref="ContentKind.Video"/>    → `search_type=video`, 走 <see cref="ParseSearchItem"/>
    ///   · <see cref="ContentKind.Live"/>     → `search_type=live_room`, 走 <see cref="ParseLiveSearchItem"/>
    ///   两者的**分页字段都是同一套**(numResults / pagesize=40), 但直播每页给 40 条而视频给 20 条,
    ///   所以"还有没有下一页"的页大小必须跟着 kind 走(见下面 SearchPageSize)。
    /// </summary>
    public async Task<SearchData> SearchAsync(string keyword, int page, ContentKind kind = ContentKind.Video, SearchVideoOrder order = SearchVideoOrder.Comprehensive)
    {
        var result = new SearchData();
        var isBangumi = kind == ContentKind.Bangumi;
        var searchType = kind switch
        {
            ContentKind.Live => "live_room",
            ContentKind.Bangumi => "media_bangumi",
            _ => "video"
        };
        var pageSize = kind == ContentKind.Live ? 40 : 20;
        try
        {
            await EnsureBuvidAsync();

            var ps = new Dictionary<string, string>
            {
                ["search_type"] = searchType,
                ["keyword"] = keyword,
                ["page"] = page.ToString()
            };
            var apiOrder = SearchVideoSort.ToApiOrder(kind, order);
            if (!string.IsNullOrEmpty(apiOrder)) ps["order"] = apiOrder;

            var (code, msg, data) = await GetJsonAsync(
                isBangumi
                    ? "https://api.bilibili.com/x/web-interface/search/type"
                    : "https://api.bilibili.com/x/web-interface/wbi/search/type",
                ps, sign: !isBangumi,
                referer: "https://search.bilibili.com/all?keyword=" + Uri.EscapeDataString(keyword));

            if (code == 0)
            {
                if (data != null && data.Value.TryGetProperty("result", out var list)
                    && list.ValueKind == JsonValueKind.Array)
                {
                    AppendSearchItems(result, list, kind);
                    var numResults = data.Value.TryGetProperty("numResults", out var nr) &&
                                     nr.ValueKind == JsonValueKind.Number ? nr.GetInt32() : 0;
                    if (isBangumi) await MergeFtResultsAsync(result, ps);
                    var got = kind == ContentKind.Bangumi
                        ? result.BangumiItems.Count
                        : result.Items.Count;
                    result.HasMore = got > 0 &&
                                     (numResults <= 0 ? got >= pageSize
                                                      : page * pageSize < numResults);
                    if (page == 1 && numResults > 0)
                        result.TotalPages = Math.Max(1, (numResults + pageSize - 1) / pageSize);
                    if (got == 0)
                        result.Error = kind switch
                        {
                            ContentKind.Live => "没有找到相关直播间",
                            ContentKind.Bangumi => "没有找到相关番剧",
                            _ => "没有找到相关视频"
                        };
                    result.Ok = true;
                    return result;
                }

                // Verification required: show an actionable recovery path without replaying voucher tokens.
                if (data != null && data.Value.TryGetProperty("v_voucher", out var vv) &&
                    vv.ValueKind == JsonValueKind.String)
                {
                    result.Blocked = true;
                    result.Error = "B 站要求完成搜索验证。请打开官方搜索页完成验证后重试；登录过期时请重新登录。";
                    return result;
                }

                if (isBangumi) await MergeFtResultsAsync(result, ps);
                result.Ok = true;
                var gotFallback = kind == ContentKind.Bangumi
                    ? result.BangumiItems.Count
                    : result.Items.Count;
                result.HasMore = gotFallback > 0 && gotFallback >= pageSize;
                result.Error = gotFallback == 0 ? (kind switch
                {
                    ContentKind.Live => "没有找到相关直播间",
                    ContentKind.Bangumi => "没有找到相关番剧",
                    _ => "没有找到相关视频"
                }) : "";
                return result;
            }

            if (code == -2 && IsHtmlRiskPage()) code = -352;

            if (code is -352 or -403)
            {
                var psBare = new Dictionary<string, string>(ps);
                psBare.Remove("wts");
                psBare.Remove("w_rid");
                var (fbCode, _, fbData) = await SearchRiskFallbackAsync(ps, psBare, sign: !isBangumi, keyword: keyword);
                if (fbCode == 0 && fbData != null &&
                    fbData.Value.TryGetProperty("result", out var fbList) &&
                    fbList.ValueKind == JsonValueKind.Array)
                {
                    AppendSearchItems(result, fbList, kind);
                    if (isBangumi) await MergeFtResultsAsync(result, psBare);
                    var fgot = kind == ContentKind.Bangumi ? result.BangumiItems.Count : result.Items.Count;
                    result.Ok = true;
                    result.HasMore = fgot > 0 && fgot >= pageSize;
                    if (fgot == 0)
                        result.Error = kind switch
                        {
                            ContentKind.Live => "没有找到相关直播间",
                            ContentKind.Bangumi => "没有找到相关番剧",
                            _ => "没有找到相关视频"
                        };
                    return result;
                }
                result.Blocked = true;
                result.Error = $"B 站要求验证搜索请求（{code}）。请在官方搜索页完成验证；登录过期时请重新登录。";
            }
            else if (code == -412)
            {
                result.Blocked = true;
                result.Error = "B 站暂时限制了当前网络的搜索请求，请稍后重试（-412）。";
            }
            else
            {
                result.Error = msg ?? $"请求失败 (code {code})";
            }
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
        }
        return result;
    }

    private bool IsHtmlRiskPage()
    {
        var head = _lastNonJsonBody?.TrimStart();
        return head != null &&
               (head.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) ||
                head.StartsWith("<html", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(int code, string? msg, JsonElement? data)> SearchRiskFallbackAsync(
        Dictionary<string, string> ps, Dictionary<string, string> psBare, bool sign, string keyword)
    {
        var referer = "https://search.bilibili.com/all?keyword=" + Uri.EscapeDataString(keyword);
        var (code, msg, data) = await GetJsonAsync(
            "https://api.bilibili.com/x/web-interface/search/type",
            new Dictionary<string, string>(psBare),
            referer: referer,
            riskRetries: 0);
        if (code == 0) return (code, msg, data);
        if (code is not (-352 or -412 or -403)) return (code, msg, data);

        await RotateBuvidAsync();
        var psRetry = new Dictionary<string, string>(psBare);
        return await GetJsonAsync(
            "https://api.bilibili.com/x/web-interface/wbi/search/type",
            psRetry, sign: sign, referer: referer, riskRetries: 0);
    }

    private async Task RotateBuvidAsync()
    {
        try
        {
            var (code, _, data) = await GetJsonAsync("https://api.bilibili.com/x/frontend/finger/spi", null);
            if (code != 0 || data == null) return;
            var b3 = data.Value.TryGetProperty("b_3", out var b3v) && b3v.ValueKind == JsonValueKind.String ? b3v.GetString() : null;
            var b4 = data.Value.TryGetProperty("b_4", out var b4v) && b4v.ValueKind == JsonValueKind.String ? b4v.GetString() : null;
            if (!string.IsNullOrEmpty(b3)) { _buvid3 = b3; SessionManager.Instance.ForceSetBuvid3(b3); }
            if (!string.IsNullOrEmpty(b4)) { _buvid4 = b4; SessionManager.Instance.ForceSetBuvid4(b4); }
        }
        catch { /* Keep existing buvid on rotation failure. */ }
    }
    /// <summary>
    /// 把 **media_ft(影视)** 的搜索结果合并进番剧结果集。
    ///
    /// ★★★ 为什么需要它(2026-11-12 用户报"纪录片搜不出来"):
    ///   纪录片在 B 站**不在** media_bangumi 里。实测裸端点:
    ///     · "人生一串"   media_bangumi=0 条, media_ft=5 条
    ///     · "航拍中国"   media_bangumi=0 条, media_ft=4 条
    ///     · "地球脉动"   media_bangumi=0 条, media_ft=6 条
    ///     · "蓝色星球"   media_bangumi=0 条, media_ft=8 条
    ///   更关键的是 media_bangumi 在关键词无结果时返回的是 **`data: null`**(连 result 键都没有),
    ///   于是主流程直接判"没找到"返回 —— 早年的实现在主结果分支**内部**补这一次请求,
    ///   那个分支压根进不去, media_ft 永远没机会跑。
    ///   ⇒ 它现在是一个独立方法, 由 <see cref="SearchAsync"/> 在**每一个** code==0 的出口前调用。
    ///
    /// ★ 两个端点的条目字段完全同构(season_id/cover/season_type/badge/index_show/ep_size 全有),
    ///   所以直接复用 ParseBangumiItem; 按 season_id 去重(番剧电影可能两边都出现)。
    /// ★ 失败必须静默: 它只是补充, 主端点已经给了结果时不该被它拖垮。
    /// </summary>
    private async Task MergeFtResultsAsync(SearchData result, Dictionary<string, string> ps)
    {
        try
        {
            var psFt = new Dictionary<string, string>(ps)
            {
                ["search_type"] = "media_ft"
            };
            var (cFt, _, dFt) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/search/type",
                psFt, referer: "https://search.bilibili.com/all?keyword=" + Uri.EscapeDataString(ps["keyword"]));
            if (cFt != 0 || dFt == null) return;
            if (!dFt.Value.TryGetProperty("result", out var listFt) ||
                listFt.ValueKind != JsonValueKind.Array) return;

            foreach (var e in listFt.EnumerateArray())
            {
                var b = ParseBangumiItem(e);
                if (b == null) continue;
                if (result.BangumiItems.Any(x => x.SeasonId == b.SeasonId)) continue;
                result.BangumiItems.Add(b);
            }
        }
        catch { /* media_ft 只是补充, 失败静默 */ }
    }

    /// <summary>把一段 result 数组按 kind 解析进结果集(视频/直播/番剧三套字段)</summary>
    private static void AppendSearchItems(SearchData result, JsonElement list, ContentKind kind)
    {
        foreach (var e in list.EnumerateArray())
        {
            if (kind == ContentKind.Bangumi)
            {
                // ★ 番剧走**另一个集合**: 它的条目是 BangumiItem(season_id + 竖版海报),
                //   点开进选集页而不是播放 —— 混进 Items 会让点击走错路。详见 ContentKind.Bangumi。
                var b = ParseBangumiItem(e);
                if (b != null) result.BangumiItems.Add(b);
                continue;
            }
            var item = kind == ContentKind.Live ? ParseLiveSearchItem(e) : ParseSearchItem(e);
            if (item != null) result.Items.Add(item);
        }
    }

    /// <summary>
    /// 搜索结果里的一条**直播间**。
    ///
    /// 与视频那条(ParseSearchItem)的差别是整片字段都不同, 实测(search_type=live_room):
    ///   roomid(直播间号) / uid(主播 mid) / uname(主播名) / title / cover / online(人气) / live_status。
    /// ★ 三个易错点:
    ///   ① 房间号字段是 **roomid**(没有下划线), 不是 room_id —— 后者是另一个接口(live 列表)的叫法;
    ///   ② 主播 mid 是 **uid**, 不是 mid(视频那条才是 mid) —— 抄错会让卡片下面的 UP 主名点不开;
    ///   ③ cover 可能带 `//` 前缀(实测就是), 必须过 UrlUtil.Normalize 补 https。
    /// </summary>
    private static VideoItem? ParseLiveSearchItem(JsonElement e)
    {
        var roomId = GetLong(e, "roomid");
        if (roomId <= 0) roomId = GetLong(e, "room_id");
        if (roomId <= 0) return null;   // 没有房间号就不是直播间, 直接丢掉(卡片也播不了)

        return new VideoItem
        {
            RoomId = roomId,
            Title = GetStr(e, "title").StripHtml(),
            Cover = UrlUtil.Normalize(GetStr(e, "cover")),
            Author = GetStr(e, "uname"),
            OwnerMid = GetLong(e, "uid"),
            // 直播间没有时长, 复用卡片那个时长位显示"直播中"(与首页直播 tab 同一约定)
            Duration = "直播中",
            ViewCount = Math.Max(0, GetLong(e, "online")),
        };
    }

    /// <summary>
    /// 搜索结果里的一条视频。
    ///
    /// ★★ 搜索接口**没有 owner 对象**: UP 主的 mid 是**顶层字段 mid**(昵称是顶层 author),
    ///   稿件 id 是顶层 aid。别的接口(热门/排行/推荐/历史)走的是 owner.mid, 所以这里要是照抄
    ///   那一套就会漏掉 OwnerMid —— 后果是卡片下面的 UP 主名点不开, 只弹"没拿到 UP 主的 UID"
    ///   (2026-10-01 用户报的"搜索页 up 主点不开")。改字段名之前先看一眼真实响应。
    /// </summary>
    private static VideoItem ParseSearchItem(JsonElement e)
    {
        var item = new VideoItem
        {
            Bvid = GetStr(e, "bvid"),
            Aid = GetLong(e, "aid"),
            Title = GetStr(e, "title").StripHtml(),
            Cover = UrlUtil.Normalize(GetStr(e, "pic")),
            Author = GetStr(e, "author"),
            OwnerMid = GetLong(e, "mid"),
            Duration = GetStr(e, "duration"),
            ViewCount = GetLong(e, "play"),
            DanmakuCount = GetLong(e, "video_review"),
            Pubdate = GetLong(e, "pubdate")
        };
        // 兜底: 少数情况下 mid 缺失/为 0, 别再让"点 UP 主名"落空
        if (item.OwnerMid <= 0) item.OwnerMid = GetLong(e, "uid");
        return item;
    }

    /// <summary>
    /// 热搜榜(首页右上角搜索卡展开后的「热搜」区块)。
    ///
    /// 接口: GET /x/web-interface/search/square —— 就是 B 站搜索框点开时用的那一个,
    /// 数据在 data.trending.list[]。三个字段各有分工:
    ///   · `keyword`   —— 真正的搜索词(可能很短, 例如 "KC XLG");
    ///   · `show_name` —— 给人看的完整说法("KC战胜XLG VCT冠军赛"), 网页端显示的就是它;
    ///   · `icon`      —— 徽章**图片地址**(不是文字), 见 BadgeOfIcon。
    /// 实测匿名(不带 Cookie)也能拿到 10 条, 无需 WBI 签名。
    /// </summary>
    public async Task<(bool ok, string? err, List<HotSearchItem>? items)> GetHotSearchAsync(int limit = 10)
    {
        try
        {
            var ps = new Dictionary<string, string>
            {
                ["limit"] = limit.ToString(),
                ["platform"] = "web"
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/search/square", ps);
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            var list = new List<HotSearchItem>();
            if (data.Value.TryGetProperty("trending", out var trending) &&
                trending.ValueKind == JsonValueKind.Object &&
                trending.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    var kw = GetStr(e, "keyword");
                    if (string.IsNullOrWhiteSpace(kw)) continue;
                    var show = GetStr(e, "show_name");
                    list.Add(new HotSearchItem
                    {
                        Rank = list.Count + 1,
                        Keyword = kw,
                        ShowName = string.IsNullOrWhiteSpace(show) ? kw : show,
                        Badge = BadgeOfIcon(GetStr(e, "icon"))
                    });
                }
            }
            return (true, null, list);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// 把热搜项 `icon` 的图片地址翻成徽章文字。
    ///
    /// 为什么查表而不是直接显示那张图: 这几枚徽章是 activity-plat 下的**固定静态图**
    /// (新 = UF7B1wVKT2.png / 热 = lrx9rnKo24.png / 独家 = OBQYPHMTcv.png), 按文件名就能判定。
    /// 画成文字胶囊的好处是随主题走、任意 DPI 都不糊、不占位图缓存, 也省掉 10 次图片请求;
    /// 代价是 B 站换了新徽章我们不显示 —— 徽章纯装饰, 认不出来留空比认错强。
    /// (要补映射: 直接打开上面那个接口, 看 icon 的 URL 文件名。)
    /// </summary>
    private static string BadgeOfIcon(string iconUrl)
    {
        if (string.IsNullOrEmpty(iconUrl)) return "";
        var slash = iconUrl.LastIndexOf('/');
        var name = slash >= 0 ? iconUrl[(slash + 1)..] : iconUrl;
        return name switch
        {
            "UF7B1wVKT2.png" => "新",
            "lrx9rnKo24.png" => "热",
            "OBQYPHMTcv.png" => "独家",
            _ => ""
        };
    }

    /// <summary>POST 表单 + 自动加 CSRF / Cookie / Referer / 错误码解析</summary>
    private async Task<(bool ok, string? err)> PostFormAsync(string url, Dictionary<string, string> ps, string? referer = null)
    {
        var (code, msg) = await PostFormCodeAsync(url, ps, referer);
        return code == 0 ? (true, null) : (false, msg);
    }

    /// <summary>
    /// 与 PostFormAsync 相同, 但把业务码原样返回。
    /// 少数接口需要区分具体错误码才能判断"算不算成功" —— 例如收藏的
    /// 11201(已经收藏过了) / 11202(已经取消收藏了)。
    /// </summary>
    private async Task<(int code, string? msg)> PostFormCodeAsync(
        string url, Dictionary<string, string> ps, string? referer = null,
        Action<JsonElement>? onSuccess = null)
    {
        var account = SessionManager.Instance.Current;
        var csrf = account.BiliJct;
        if (string.IsNullOrEmpty(csrf)) return (-101, "未登录");
        ps["csrf"] = csrf;
        try
        {
            // ★ 写操作(点赞/投币/收藏/三连)的风控门比读接口严, 实测要点见下面 EnsureWriteReadyAsync。
            //   在真正发写请求前把设备身份预热一次, 不做的话新登录用户第一次点赞极易撞 -352。
            await EnsureWriteReadyAsync();
            if (account != SessionManager.Instance.Current) return (-101, "账号已切换，请重新操作");

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.TryAddWithoutValidation("Cookie",
                AppendFingerprint(SessionManager.Instance.BuildCookieHeader()));
            if (!string.IsNullOrEmpty(referer))
                req.Headers.TryAddWithoutValidation("Referer", referer);
            // ★ Origin 必须与 Referer 同源: B 站 web 端所有 POST 都带这个头, 缺了
            //   读接口照样过, 写接口却会被当成"非浏览器客户端"直接判风控。
            req.Headers.TryAddWithoutValidation("Origin", OriginFor(referer));
            req.Content = new FormUrlEncodedContent(ps);
            using var resp = await _http.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -999;
            if (code != 0)
            {
                var errMsg = "code " + code;
                if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    errMsg = m.GetString() ?? errMsg;
                return (code, errMsg);
            }
            onSuccess?.Invoke(doc.RootElement);
            return (0, null);
        }
        catch (Exception ex) { return (-999, ex.Message); }
    }

    /// <summary>POST JSON + URL query 自动加 csrf / Cookie / Referer / Origin / 错误码解析</summary>
    private async Task<(int code, string? msg)> PostJsonCodeAsync(
        string url, object payload, string? referer = null)
    {
        var csrf = SessionManager.Instance.Current.BiliJct;
        if (string.IsNullOrEmpty(csrf)) return (-101, "请先登录");
        try
        {
            await EnsureWriteReadyAsync();
            var sep = url.Contains('?') ? "&" : "?";
            var fullUrl = $"{url}{sep}csrf={Enc(csrf)}";
            using var req = new HttpRequestMessage(HttpMethod.Post, fullUrl);
            req.Headers.TryAddWithoutValidation("Cookie",
                AppendFingerprint(SessionManager.Instance.BuildCookieHeader()));
            if (!string.IsNullOrEmpty(referer))
                req.Headers.TryAddWithoutValidation("Referer", referer);
            req.Headers.TryAddWithoutValidation("Origin", OriginFor(referer));
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            var code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -999;
            if (code != 0)
            {
                var errMsg = "code " + code;
                if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    errMsg = m.GetString() ?? errMsg;
                return (code, errMsg);
            }
            return (0, null);
        }
        catch (Exception ex) { return (-999, ex.Message); }
    }

    /// <summary>
    /// 对**评论**点赞 / 取消点赞。
    ///
    /// 接口: `POST /x/v2/reply/action` —— `oid` 是视频 aid、`type=1`(稿件)、`rpid` 是评论 id、
    /// `action` 1 = 赞 / 0 = 取消赞。要带 csrf(bili_jct), 所以必须登录。
    /// 注意它和视频点赞是**两套接口**, 别混: 视频走 `/x/web-interface/archive/like`(like=1/2)。
    ///
    /// ★ **点踩是另一个接口**(`/x/v2/reply/hate`), 见 <see cref="CommentDislikeAsync"/>。
    ///   2026-09-27 修: 之前把踩也当成 action=2 发给这个接口, 服务端直接回
    ///   `12011 不合法的赞或踩`, 表现就是"点踩点了报错"。
    /// </summary>
    public Task<(bool ok, string? err)> CommentLikeAsync(long aid, long rpid, bool like, int type = 1)
        => CommentReactionAsync("https://api.bilibili.com/x/v2/reply/action", aid, rpid, like, type);

    /// <summary>
    /// 对**评论**点踩 / 取消点踩。
    ///
    /// 接口: `POST /x/v2/reply/hate`, 参数与点赞完全一样, 只是 `action` 的含义变成
    /// 1 = 踩 / 0 = 取消踩。同样要带 csrf, 同样必须登录。
    ///
    /// 赞与踩的服务端行为是**互相覆盖**: 点赞成功会自动消掉踩、点踩成功会自动消掉赞
    /// (这是接口文档写明的副作用, 不是我们本地凑出来的规矩) —— 所以界面上的两个按钮状态
    /// 也必须互斥, 否则会出现"两个都高亮但服务端只认后一个"的假象。
    /// 另外踩**没有计数**: 接口不下发 dislike 总数, 所以踩只有状态、没有数字。
    /// </summary>
    public Task<(bool ok, string? err)> CommentDislikeAsync(long aid, long rpid, bool dislike, int type = 1)
        => CommentReactionAsync("https://api.bilibili.com/x/v2/reply/hate", aid, rpid, dislike, type);

    /// <summary>赞与踩的公共实现(两个接口的参数、返回值、错误码完全一致, 只有地址不同)</summary>
    private async Task<(bool ok, string? err)> CommentReactionAsync(
        string url, long aid, long rpid, bool on, int type = 1)
    {
        if (aid <= 0 || rpid <= 0) return (false, "参数不完整");
        var (code, msg) = await PostFormCodeAsync(
            url,
            new Dictionary<string, string>
            {
                ["oid"] = aid.ToString(),
                ["type"] = type.ToString(),
                ["rpid"] = rpid.ToString(),
                ["action"] = on ? "1" : "0"
            },
            referer: type == 1 ? "https://www.bilibili.com/" : "https://t.bilibili.com/");
        if (code == 0) return (true, null);

        // 这串错误码里有一半是"用户能看懂并且知道该怎么办"的, 直接说人话;
        // 剩下的原样透出服务端 message(带上 code 更好排查)。
        var friendly = code switch
        {
            -101 => "请先登录后再操作",
            -111 => "登录状态已失效, 请重新登录",
            -400 => "评论可能已被删除",
            -404 => "评论不存在或已被删除",
            -509 => "操作太频繁, 稍后再试",
            12002 => "该视频的评论区已关闭",
            12004 => "该评论禁止赞或踩(可能被折叠或已被删除)",
            12006 => "评论不存在或已被删除",
            12009 => "评论区类型不合法(这是客户端 bug, 请反馈)",
            12011 => "服务端不认这个操作(这是客户端 bug, 请反馈)",
            _ => msg
        };
        return (false, friendly);
    }

    public sealed record UploadedCommentImage(string Url, int Width, int Height, double SizeKb);

    /// <summary>
    /// 上传评论图片到 B 站 BFS（POST /x/dynamic/feed/draw/upload_bfs）。
    /// 返回的 image_url / width / height / img_size 可直接拼入 /x/v2/reply/add 的 pictures 参数。
    /// </summary>
    public async Task<(bool ok, string? err, UploadedCommentImage? image)> UploadCommentImageAsync(
        byte[] bytes, string fileName, string contentType)
    {
        if (bytes is null || bytes.Length == 0) return (false, "图片内容为空", null);
        if (bytes.Length > 20 * 1024 * 1024) return (false, "单张图片不能超过 20 MB", null);
        var csrf = SessionManager.Instance.Current.BiliJct;
        if (string.IsNullOrEmpty(csrf)) return (false, "请先登录后再发送图片评论", null);

        try
        {
            await EnsureWriteReadyAsync();
            var safeFileName = string.IsNullOrWhiteSpace(fileName) ? "image.jpg" : Path.GetFileName(fileName);
            var safeMime = string.IsNullOrWhiteSpace(contentType) ? "image/jpeg" : contentType.Split(';')[0].Trim();
            if (!safeMime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) safeMime = "image/jpeg";

            using var multipart = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(bytes);
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(safeMime);
            multipart.Add(fileContent, "file_up", safeFileName);
            multipart.Add(new StringContent("daily"), "category");
            multipart.Add(new StringContent("new_dyn"), "biz");
            multipart.Add(new StringContent(csrf), "csrf");

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.bilibili.com/x/dynamic/feed/draw/upload_bfs");
            req.Headers.TryAddWithoutValidation("Cookie", AppendFingerprint(SessionManager.Instance.BuildCookieHeader()));
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            req.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");
            req.Content = multipart;

            using var resp = await _http.SendAsync(req);
            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            int code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : -999;
            if (code != 0)
            {
                var msg = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : $"code {code}";
                var friendly = code switch
                {
                    -101 => "请先登录后再上传图片",
                    -111 => "登录状态已失效，请重新登录",
                    -412 or -509 => "操作太频繁，请稍后再试",
                    _ => string.IsNullOrWhiteSpace(msg) ? $"图片上传失败 ({code})" : msg
                };
                return (false, friendly, null);
            }
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return (false, "图片上传响应缺少数据", null);

            string imageUrl = GetStr(data, "image_url");
            if (string.IsNullOrWhiteSpace(imageUrl)) return (false, "未返回图片地址", null);
            int width = GetInt(data, "image_width");
            int height = GetInt(data, "image_height");
            double sizeKb = Math.Round(bytes.Length / 1024.0, 2);
            if (data.TryGetProperty("img_size", out var szEl) && szEl.ValueKind == JsonValueKind.Number && szEl.TryGetDouble(out var parsedSz) && parsedSz > 0)
                sizeKb = parsedSz;

            return (true, null, new UploadedCommentImage(imageUrl, width, height, sizeKb));
        }
        catch (Exception ex)
        {
            return (false, "图片上传失败：" + ex.Message, null);
        }
    }

    /// <summary>
    /// 发表评论, 或**回复楼中楼**（支持附带最多 9 张已上传图片）。
    ///
    /// 接口: `POST /x/v2/reply/add` —— `oid` 是**视频 aid**(不是 bvid)、`type=1`(稿件)、
    /// `message` 是正文(带换行也行, 表单编码会处理)。要带 csrf(bili_jct), 所以必须登录。
    /// `plat=1` 声明"来自 web 端", 少了它评论会以"未知来源"落库(网页版看不到来源标识)。
    ///
    /// 回复楼中楼时必须**同时**带 `root`(顶层评论 id) 与 `parent`(被回复的那条 id) ——
    /// 实测(2026-09-25 抓包): 只回复楼主时两者相等; 回复楼中楼里的某个人时 root 仍是顶层、
    /// parent 指向那个人。少了 root 会被服务端当成普通评论挂到根上(表现是"回错位置")。
    /// </summary>
    /// <param name="rootRpid">要回复的**顶层评论** id; 0 = 发普通评论(挂在新楼层上)</param>
    /// <param name="parentRpid">被回复的那条 id; 传 0 表示"回复楼主"(自动用 rootRpid)</param>
    /// <param name="pictures">已上传的评论图片列表（最多 9 张）</param>
    public async Task<(bool ok, string? err)> PostCommentAsync(
        long aid, string message, long rootRpid = 0, long parentRpid = 0, List<UploadedCommentImage>? pictures = null, int type = 1,
        string bvid = "", string sourceTitle = "", string replyToUser = "", string targetUrl = "")
    {
        if (aid <= 0) return (false, "没拿到评论区 oid, 暂时不能评论");
        bool hasPics = pictures is { Count: > 0 };
        var safeMessage = (message ?? "").Trim();
        if (string.IsNullOrWhiteSpace(safeMessage))
        {
            if (!hasPics) return (false, "评论内容不能为空");
            safeMessage = "[图片]";
        }
        // B 站单条评论上限 1000 字。界面里也卡了 MaxLength, 这里再兜一次 ——
        // 超长会被服务端整条拒掉, 用户辛辛苦苦写的字就白费了。
        if (safeMessage.Length > 1000) safeMessage = safeMessage[..1000];

        var form = new Dictionary<string, string>
        {
            ["oid"] = aid.ToString(),
            ["type"] = type.ToString(),
            ["message"] = safeMessage,
            ["plat"] = "1",
            ["ordering"] = "heat"
        };
        if (rootRpid > 0)
        {
            form["root"] = rootRpid.ToString();
            form["parent"] = (parentRpid > 0 ? parentRpid : rootRpid).ToString();
        }
        if (hasPics)
        {
            var payload = pictures!.Take(9).Select(p => new
            {
                img_src = p.Url,
                img_width = p.Width,
                img_height = p.Height,
                img_size = p.SizeKb
            }).ToArray();
            form["pictures"] = JsonSerializer.Serialize(payload);
            form["gaia_source"] = "main_web";
        }

        long rpid = 0;
        var (code, msg) = await PostFormCodeAsync(
            "https://api.bilibili.com/x/v2/reply/add", form,
            referer: type == 1 ? "https://www.bilibili.com/" : "https://t.bilibili.com/",
            onSuccess: response =>
            {
                if (!response.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return;
                rpid = GetLongSafe(data, "rpid");
                if (rpid == 0 && data.TryGetProperty("reply", out var reply) && reply.ValueKind == JsonValueKind.Object)
                    rpid = GetLongSafe(reply, "rpid");
            });
        if (code == 0)
        {
            if (SettingsStore.Instance.RecordComments)
            {
                if (targetUrl.Length == 0)
                    targetUrl = type == 1 ? "https://www.bilibili.com/video/" + (bvid.Length > 0 ? bvid : $"av{aid}")
                        : type is 11 or 17 ? $"https://t.bilibili.com/{aid}" : "";
                CommentRecordService.Instance.Add(new CommentRecord
                {
                    Oid = aid, Type = type, Rpid = rpid, RootRpid = rootRpid, Content = safeMessage,
                    Bvid = bvid, SourceTitle = sourceTitle, ReplyToUser = replyToUser, TargetUrl = targetUrl
                });
            }
            return (true, null);
        }

        // 这几个码给用户看得懂的话, 其余原样透出服务端的 message
        var friendly = code switch
        {
            -101 => "请先登录后再发表评论",
            -111 => "登录状态已失效, 请重新登录",
            -400 => "评论内容不合规, 已拒绝发布",
            -403 => "当前账号没有评论权限",
            -412 => "操作太频繁, 请稍后再试",
            -509 => "操作太频繁, 请稍后再试",
            // 实测(空正文探针): 服务端用 12066 表示"内容为空" ——
            // 客户端已经 Trim 过, 正常不会走到这里, 留着是为了不把裸数字抛给用户
            12066 => "评论内容不能为空",
            _ => msg
        };
        return (false, friendly);
    }

    /// <summary>
    /// 查询当前用户是否已点赞该视频(aid)。
    ///
    /// ★ 2026-10-01 从 <c>Task&lt;bool?&gt;</c> 改为 (ok, err, value):
    ///   原来的三态约定是"null = 查询失败", 但**失败原因被丢掉了**, 调用方只能默默
    ///   保持原状, 用户看到的就是"点了没反应"。现在 ok=false 时 err 会说明原因。
    ///   value 仍然只在 ok=true 时有意义。
    /// </summary>
    public async Task<(bool ok, string? err, bool value)> HasLikedAsync(long aid)
    {
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/archive/has/like",
                new Dictionary<string, string> { ["aid"] = aid.ToString() });
            if (code != 0 || data == null) return (false, msg ?? $"查询点赞状态失败 (code {code})", false);
            // data: 1 已赞 / 0 未赞
            return (true, null, data.Value.ValueKind == JsonValueKind.Number && data.Value.GetInt32() == 1);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "查询点赞状态失败: " + ex.Message, false);
        }
    }

    /// <summary>
    /// 查询当前用户对该视频**已投了几枚币**(0 = 没投过)。
    ///
    /// ★★ 2026-10-13 用户报"投过币、关掉重开, 投币键还是灰的"——真根因是
    ///   <c>GetVideoAsync</c> 里那句 <c>GetInt(d, "coin") == 1</c> 读的字段**根本不存在**。
    ///   实测(探针 bd-probe-coin, 带真实登录 Cookie):
    ///     · <c>/x/web-interface/view</c> 的 data 里**没有** coin / req_user 这类用户态字段,
    ///       只有 <c>data.stat.coin</c> —— 那是**全站投币总数**(实测 128 万), 与本账号无关;
    ///     · 真正管用的是 <c>/x/web-interface/archive/coins</c>, 返回
    ///       <c>{"code":0,"data":{"multiply":N}}</c>, N 就是本人投的枚数(0/1/2)。
    ///   决定性验证: 真投 1 枚后, 同一个 aid 的 multiply 由 0 变成 1(探针已跑通)。
    ///   ⇒ 判断"曾经投过币"必须走这里, 不能靠详情接口。
    ///
    /// ★ 返回**枚数**而不是 bool: 单稿件上限 2 枚, 界面上"已投 1 枚还想再投 1 枚"
    ///   是有意义的场景, bool 会把这个信息丢掉。
    /// </summary>
    public async Task<(bool ok, string? err, int coins)> GetCoinCountAsync(long aid)
    {
        try
        {
            if (aid <= 0) return (false, "缺少视频 aid", 0);
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/archive/coins",
                new Dictionary<string, string> { ["aid"] = aid.ToString() });
            if (code != 0 || data == null) return (false, msg ?? $"查询投币状态失败 (code {code})", 0);
            // data.multiply: 本人已投枚数(实测 0/1)
            if (data.Value.ValueKind == JsonValueKind.Object &&
                data.Value.TryGetProperty("multiply", out var m) && m.ValueKind == JsonValueKind.Number)
                return (true, null, m.GetInt32());
            // 字段缺失时按"没投过"处理, 不能让按钮卡在"已投"上 —— 那会让用户再也投不了
            return (true, null, 0);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "查询投币状态失败: " + ex.Message, 0);
        }
    }

    /// <summary>
    /// 把服务端的风控文案翻译成**用户能照着做**的提示。
    ///
    /// ★ 为什么需要它(2026-10-06 用户报"点赞投币依然报错"):
    ///   账号被风控时服务端回的是 `-403 账号异常,操作失败` / `-401 非法访问` ——
    ///   这两句对用户毫无信息量, 他只会反复点、然后以为程序坏了。
    ///   实测把完整响应打出来后, 真因写在 data.ga_data 里:
    ///       decisions = ["verify_captcha_level2"]   ← 要求二级人机验证
    ///   这是 B 站的**风控门**, 客户端绕不过(实测: 换 Referer/Origin/参数/端点/稿件,
    ///   以及补 b_nut/_uuid/bili_ticket 全部无效)。所以只能把话说清楚, 指引用户去官方
    ///   渠道完成一次验证 —— 而不是把服务端原文丢给用户。
    ///
    /// ★ 只替换**明确是风控**的这几种文案, 其它错误原样透出 —— 不吃掉真实报错。
    /// </summary>
    internal static string FriendlyRiskMessage(string? raw)
    {
        var msg = raw ?? "";
        // 这三句是同一道人机验证门的不同说法(见 v_voucher 文档的 -352 与实测的 -401/-403)
        if (msg.Contains("账号异常", StringComparison.Ordinal) ||
            msg.Contains("非法访问", StringComparison.Ordinal) ||
            msg.Contains("风控", StringComparison.Ordinal))
        {
            return "B 站风控拦截: 请在手机 App 或网页版用同一账号完成一次验证后重试";
        }
        return string.IsNullOrEmpty(msg) ? "未知错误" : msg;
    }

    /// <summary>点赞/取消点赞视频(现行 web 接口)。like=1 点赞, like=2 取消</summary>
    public async Task<(bool ok, string? err)> LikeVideoAsync(string bvid, bool liked)
    {
        var (ok, err) = await PostFormAsync(
            "https://api.bilibili.com/x/web-interface/archive/like",
            new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["like"] = liked ? "1" : "2"
            },
            referer: "https://www.bilibili.com/video/" + bvid);
        return (ok, ok ? err : FriendlyRiskMessage(err));
    }

    /// <summary>
    /// 投币(现行 web 接口, 需要 aid)。count=1 或 2。
    /// alsoLike=true 时带 select_like=1 —— 服务端会在同一次请求里把赞也点上
    /// (对应投币弹窗里的"同时点赞内容"; 拆成两次请求的话, 赞失败就该不该退币说不清了)。
    /// </summary>
    public async Task<(bool ok, string? err)> CoinVideoAsync(long aid, int count, string bvid, bool alsoLike = false)
    {
        var (ok, err) = await PostFormAsync(
            "https://api.bilibili.com/x/web-interface/coin/add",
            new Dictionary<string, string>
            {
                ["aid"] = aid.ToString(),
                ["multiply"] = count.ToString(),
                ["select_like"] = alsoLike ? "1" : "0"
            },
            referer: "https://www.bilibili.com/video/" + bvid);
        return (ok, ok ? err : FriendlyRiskMessage(err));
    }

    /// <summary>
    /// 查询与指定用户的关系(是否已关注)。同 <see cref="HasLikedAsync"/>: 2026-10-01 由
    /// <c>Task&lt;bool?&gt;</c> 改为 (ok, err, value), 失败时给出原因而不是静默返回 null。
    /// </summary>
    public async Task<(bool ok, string? err, bool value)> GetRelationAsync(long mid)
    {
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/relation",
                new Dictionary<string, string> { ["fid"] = mid.ToString() },
                referer: "https://space.bilibili.com/" + mid);
            if (code != 0 || data == null) return (false, msg ?? $"查询关注状态失败 (code {code})", false);
            // data.attribute: 0 未关注, 2 已关注, 3 互关, 6 悄悄关注
            return (true, null,
                data.Value.TryGetProperty("attribute", out var a)
                && a.ValueKind == JsonValueKind.Number && a.GetInt32() > 0);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "查询关注状态失败: " + ex.Message, false);
        }
    }

    /// <summary>关注/取消关注 UP 主。act=1 关注, act=2 取消关注</summary>
    public Task<(bool ok, string? err)> FollowUpAsync(long mid, bool follow)
    {
        return PostFormAsync(
            "https://api.bilibili.com/x/relation/modify",
            new Dictionary<string, string>
            {
                ["fid"] = mid.ToString(),
                ["act"] = follow ? "1" : "2",
                ["re_src"] = "11"
            },
            referer: "https://space.bilibili.com/" + mid);
    }

    /// <summary>
    /// 视频评论(返回前 N 条评论, 并带上每条的内联前几条回复)。
    ///
    /// ★ 2026-10-01 由裸 <c>Task&lt;List&lt;CommentItem&gt;&gt;</c> 改为 (ok, err, items):
    ///   原来"接口报错"与"这个视频一条评论都没有"都返回**空列表**, 调用方无法区分,
    ///   于是评论区会显示成"还没有人评论" —— 网络失败被伪装成了正常状态。
    ///
    /// ★ 2026-10-06 增加 <paramref name="mode"/>(评论区「热门 / 时间」切换)与返回的
    ///   <c>total</c>(根评论总数)。两个都来自同一个接口, 不需要额外请求:
    ///     · <c>mode=3</c> 热门 / <c>mode=2</c> 时间 —— 与 B 站网页版同一组参数;
    ///     · 总数在 <c>data.cursor.all_count</c>。
    ///   ★ 为什么要把 total 透出来: 以前调用方拿 <c>list.Count</c> 当总数显示"共 N 条评论",
    ///     而一页只拉 30 条 —— 视频有几千条评论时那句话是**错的**。排序入口就挂在这行文字右边,
    ///     数字不对会让整个入口看着像坏的。
    /// </summary>
    public async Task<(bool ok, string? err, List<CommentItem> items, long total)> GetCommentsAsync(
        long aid, int count = 20, int mode = 3, int page = 1, int type = 1, Action<bool>? onHasMore = null)
    {
        var result = new List<CommentItem>();
        var total = 0L;
        try
        {
            var ps = new Dictionary<string, string>
            {
                ["oid"] = aid.ToString(),
                ["type"] = type.ToString(),
                ["mode"] = mode.ToString(),
                ["ps"] = Math.Clamp(count, 1, 30).ToString(),
                ["pn"] = Math.Max(1, page).ToString(),
                ["next"] = Math.Max(0, page - 1).ToString(),
                ["web_location"] = "1315875",
                ["plat"] = "1",
                ["pagination_str"] = JsonSerializer.Serialize(new { offset = page > 1 && _commentOffsets.TryGetValue((aid, type, mode, page), out var offset) ? offset : "" })
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/v2/reply/wbi/main", ps, sign: true,
                fingerprint: SessionManager.Instance.HasLogin,
                referer: type == 1 ? $"https://www.bilibili.com/video/av{aid}" : "https://t.bilibili.com/");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取评论失败 (code {code})", result, 0);

            if (data.Value.TryGetProperty("cursor", out var cursor) &&
                cursor.ValueKind == JsonValueKind.Object)
            {
                total = GetLongSafe(cursor, "all_count");
                if (cursor.TryGetProperty("is_end", out var end) && end.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    onHasMore?.Invoke(!end.GetBoolean());
                if (cursor.TryGetProperty("pagination_reply",out var pagination) && pagination.ValueKind == JsonValueKind.Object) {
                    var nextOffset = GetStr(pagination,"next_offset"); if (nextOffset.Length > 0) _commentOffsets[(aid,type,mode,Math.Max(1,page)+1)] = nextOffset;
                }
            }

            var upperMid = data.Value.TryGetProperty("upper", out var up) &&
                           up.ValueKind == JsonValueKind.Object
                ? GetLongSafe(up, "mid") : 0L;

            if (data.Value.TryGetProperty("top", out var top) && top.ValueKind == JsonValueKind.Object)
            {
                var topEl = TryObject(top, "upper") ?? TryObject(top, "admin");
                if (topEl != null)
                {
                    var pinned = ParseComment(topEl.Value, withReplies: true, upperMid: upperMid);
                    pinned.IsPinned = true;
                    result.Add(pinned);
                }
            }

            int normalCount = 0;
            if (data.Value.TryGetProperty("replies", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    result.Add(ParseComment(e, withReplies: true, upperMid: upperMid));
                    normalCount++;
                }
            }

            // 热门排序只剩置顶评论且 total > 1 时自动回退到时间排序
            if (mode == 3 && page == 1 && normalCount == 0 && total > result.Count)
            {
                return await GetCommentsAsync(aid, count, mode: 2, page: 1, type: type, onHasMore: onHasMore);
            }
        }
        catch (Exception ex)
        {
            // 不能真的"静默": 解析里任何一处异常都会让后面的评论**整批丢掉**,
            // 表现是"评论只出来前几条", 而排查时一点线索都没有。记到日志里。
            CoreDiagnostics.ReportError(ex);
            return (false, "解析评论失败: " + ex.Message, result, 0);
        }
        return (true, null, result, total);
    }

    /// <summary>取对象里的某个子对象; 不存在或是 null 时返回 null(置顶评论可能只有 upper 或只有 admin)</summary>
    private static JsonElement? TryObject(JsonElement parent, string name)
        => parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    /// <summary>
    /// 取某条评论下的**全部**回复(楼中楼)。
    /// 接口: /x/v2/reply/reply —— root 传顶层评论的 rpid, oid 是视频 aid, type=1。
    /// 首页接口 /x/v2/reply/main 只内联前 3 条回复, 要看全就只能走这个接口,
    /// 否则用户会觉得"别人回复的内容看不到"。
    /// </summary>
    public async Task<(bool ok, string? err, List<CommentItem> items)> GetReplyRepliesAsync(long aid, long rootRpid, int pn = 1, int ps = 20, int type = 1)
    {
        var result = new List<CommentItem>();
        try
        {
            if (aid <= 0 || rootRpid <= 0) return (false, "参数不完整", result);
            var ps2 = new Dictionary<string, string>
            {
                ["oid"] = aid.ToString(),
                ["type"] = type.ToString(),
                ["root"] = rootRpid.ToString(),
                ["ps"] = ps.ToString(),
                ["pn"] = pn.ToString()
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/v2/reply/reply", ps2,
                referer: type == 1 ? $"https://www.bilibili.com/video/av{aid}" : "https://t.bilibili.com/");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取楼中楼失败 (code {code})", result);

            // 楼中楼里 UP 主自己的回复同样要打 [UP] 标 —— reply/reply 的 data 里也带 upper
            var upperMid = data.Value.TryGetProperty("upper", out var up) &&
                           up.ValueKind == JsonValueKind.Object
                ? GetLong(up, "mid") : 0L;

            if (data.Value.TryGetProperty("replies", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    result.Add(ParseComment(e, withReplies: false, upperMid: upperMid));
                }
            }
        }
        catch (Exception ex)
        {
            // 不能真的"静默": 解析里任何一处异常都会让后面的评论**整批丢掉**,
            // 表现是"评论只出来前几条", 而排查时一点线索都没有。记到日志里。
            CoreDiagnostics.ReportError(ex);
            return (false, "解析评论失败: " + ex.Message, result);
        }
        return (true, null, result);
    }

    /// <summary>
    /// 解析一条评论 JSON。顶层评论与楼中楼回复的字段结构完全一致, 所以共用同一份解析,
    /// 免得两边各写一遍之后字段理解跑偏。
    /// </summary>
    /// <param name="withReplies">是否解析 rcount 与内联的 replies(只有顶层评论才有)</param>
    /// <param name="upperMid">本稿件 UP 主的 mid; 评论者 mid 与它相同就打 [UP] 标。
    /// 0 = 调用方拿不到(或不是从"稿件维度"取的), 此时谁都不打标。</param>
    public async Task<(bool ok, string? err)> DeleteCommentAsync(long aid, long rpid, int type = 1, string? referer = null)
    {
        if (aid <= 0 || rpid <= 0) return (false, "参数不完整");
        if (!SessionManager.Instance.HasLogin) return (false, "请先登录后再删除");
        var (code, msg) = await PostFormCodeAsync(
            "https://api.bilibili.com/x/v2/reply/del",
            new Dictionary<string, string>
            {
                ["oid"] = aid.ToString(),
                ["type"] = type.ToString(),
                ["rpid"] = rpid.ToString()
            },
            referer: referer ?? (type is 11 or 17 ? "https://t.bilibili.com/" : $"https://www.bilibili.com/video/av{aid}"));
        if (code is 0 or 12022 || msg?.Contains("12022", StringComparison.Ordinal) == true)
        {
            CommentRecordService.Instance.RemoveByRpid(rpid);
            return (true, null);
        }
        return (false, msg ?? "删除评论失败");
    }

    private static CommentItem ParseComment(JsonElement e, bool withReplies, long upperMid = 0)
    {
        var myAction = GetIntSafe(e, "action");
        long.TryParse(SessionManager.Instance.Current.DedeUserID, out var myMid);

        var item = new CommentItem
        {
            Rpid = GetLongSafe(e, "rpid"),
            Mid = GetLongLoose(e, "mid"),
            ParentRpid = GetLongLoose(e, "parent"),
            LikeCount = GetIntSafe(e, "like"),
            IsLiked = myAction == 1,
            IsDisliked = myAction == 2
        };

        if (e.TryGetProperty("member", out var m))
        {
            item.UserName = GetStr(m, "uname");
            item.UserFace = UrlUtil.Normalize(GetStr(m, "avatar"));
            if (item.Mid <= 0) item.Mid = GetLongLoose(m, "mid");
            if (m.TryGetProperty("level_info", out var lv) && lv.ValueKind == JsonValueKind.Object)
                item.Level = GetIntSafe(lv, "current_level");
        }

        item.IsUp = upperMid > 0 && item.Mid == upperMid;
        item.CanDelete = myMid > 0 && ((item.Mid > 0 && item.Mid == myMid) || (upperMid > 0 && upperMid == myMid));

        if (e.TryGetProperty("reply_control", out var rc) && rc.ValueKind == JsonValueKind.Object)
            item.Location = GetStr(rc, "location").Trim();

        item.Content = e.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Object
            ? GetStr(c, "message")
            : "";

        if (c.ValueKind == JsonValueKind.Object &&
            c.TryGetProperty("emote", out var emote) && emote.ValueKind == JsonValueKind.Object)
        {
            foreach (var kv in emote.EnumerateObject())
            {
                if (kv.Value.ValueKind != JsonValueKind.Object) continue;
                if (!item.Content.Contains(kv.Name, StringComparison.Ordinal)) continue;
                var url = UrlUtil.Normalize(GetStr(kv.Value, "url"));
                if (url.Length == 0) url = UrlUtil.Normalize(GetStr(kv.Value, "webp_url"));
                if (url.Length == 0) continue;
                var size = 1;
                if (kv.Value.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                {
                    var s = GetIntSafe(meta, "size");
                    if (s > 1) size = s;
                }
                item.Emotes[kv.Name] = new CommentEmote { Url = url, Size = size };
            }
        }

        if (c.ValueKind == JsonValueKind.Object &&
            c.TryGetProperty("pictures", out var pics) && pics.ValueKind == JsonValueKind.Array)
        {
            foreach (var pic in pics.EnumerateArray())
            {
                if (pic.ValueKind != JsonValueKind.Object) continue;
                var src = UrlUtil.Normalize(GetStr(pic, "img_src"));
                if (src.Length > 0) item.Pictures.Add(src);
            }
        }

        if (c.ValueKind == JsonValueKind.Object)
        {
            if (c.TryGetProperty("at_name_to_mid", out var atMap) && atMap.ValueKind == JsonValueKind.Object)
            {
                foreach (var kv in atMap.EnumerateObject())
                {
                    var mid = kv.Value.ValueKind == JsonValueKind.Number
                        ? (kv.Value.TryGetInt64(out var mv) ? mv : 0)
                        : (long.TryParse(kv.Value.GetString(), out var mp) ? mp : 0);
                    if (!string.IsNullOrWhiteSpace(kv.Name) && mid > 0)
                        item.AtNameToMid[kv.Name] = mid;
                }
            }
            if (c.TryGetProperty("members", out var members) && members.ValueKind == JsonValueKind.Array)
            {
                foreach (var mem in members.EnumerateArray())
                {
                    if (mem.ValueKind != JsonValueKind.Object) continue;
                    var uname = GetStr(mem, "uname");
                    var mid = GetLongLoose(mem, "mid");
                    if (!string.IsNullOrWhiteSpace(uname) && mid > 0 && !item.AtNameToMid.ContainsKey(uname))
                        item.AtNameToMid[uname] = mid;
                }
            }
        }

        item.Ctime = GetLongSafe(e, "ctime");
        item.RcTime = item.Ctime > 0
            ? DateTimeOffset.FromUnixTimeSeconds(item.Ctime).LocalDateTime.ToString("yyyy-MM-dd HH:mm")
            : "";

        if (withReplies)
        {
            item.ReplyCount = GetIntSafe(e, "rcount");
            if (e.TryGetProperty("replies", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in arr.EnumerateArray())
                {
                    if (r.ValueKind != JsonValueKind.Object) continue;
                    item.Replies.Add(ParseComment(r, withReplies: false, upperMid: upperMid));
                }
            }
            if (item.ReplyCount < item.Replies.Count) item.ReplyCount = item.Replies.Count;
        }

        return item;
    }
    // ---------------------------------------------------------------- 直播

    /// <summary>
    /// 首页「直播」tab 依次尝试的父分区。
    ///
    /// 0 = 全部(按人气排全站), 先问它; 拿不到再退回娱乐(1) 与游戏(2) 这两个大户。
    /// 只多一两次请求, 比"某个分区被风控/临时为空就整页空白"稳得多。
    /// </summary>
    private static readonly int[] LiveParentAreas = { 0, 1, 2 };

    /// <summary>
    /// 取直播列表(按人气排序)。
    ///
    /// 用 `room/v1/Area/getRoomList`。**不要**换成 `xlive/web-interface/v1/second/getList` ——
    /// 后者现在必返回 `-352`(风控), 同参数用 curl 直打也是 -352, 加 buvid3、加
    /// Origin/Referer、加 web_location 都一样, 属于接口本身不再对第三方开放;
    /// 这个老接口反而一直可用(实测 page_size=20 稳定给满 20 条, 且 online 严格降序)。
    ///
    /// 它的 `data` 是**裸数组**(不是 second/getList 那种 { list: [...] }), 所以解析走两条路。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetLiveListAsync(int page = 1)
    {
        try
        {
            await EnsureBuvidAsync();
            string? lastErr = null;

            foreach (var parentArea in LiveParentAreas)
            {
                var (code, msg, data) = await GetJsonAsync(
                    "https://api.live.bilibili.com/room/v1/Area/getRoomList",
                    new Dictionary<string, string>
                    {
                        ["platform"] = "web",
                        ["parent_area_id"] = parentArea.ToString(),
                        ["cate_id"] = "0",
                        ["area_id"] = "0",
                        ["sort_type"] = "online",
                        ["page"] = page.ToString(),
                        ["page_size"] = "20"
                    },
                    referer: "https://live.bilibili.com/");
                if (code != 0 || data == null)
                {
                    // 错误原文透出去(比吞掉有用): -352 是风控, -412 是被拦, 文字能说明情况
                    lastErr = msg ?? $"请求失败 (code {code})";
                    continue;
                }

                var items = new List<VideoItem>();
                foreach (var e in LiveItemsOf(data.Value))
                {
                    var roomId = GetLong(e, "roomid");
                    if (roomId <= 0) roomId = GetLong(e, "room_id");
                    if (roomId <= 0) continue;

                    // 封面字段各版本不一: cover / system_cover / user_cover / show_cover 都见过
                    var cover = GetStr(e, "cover");
                    if (cover.Length == 0) cover = GetStr(e, "system_cover");
                    if (cover.Length == 0) cover = GetStr(e, "user_cover");
                    if (cover.Length == 0) cover = GetStr(e, "show_cover");
                    if (cover.Length == 0) cover = GetStr(e, "keyframe");

                    var item = new VideoItem
                    {
                        RoomId = roomId,
                        Title = GetStr(e, "title").StripHtml(),
                        Author = GetStr(e, "uname"),
                        // 主播 mid(直播接口里叫 uid): 卡片下方点 UP 主名也能进他的主页
                        OwnerMid = GetLong(e, "uid"),
                        Cover = UrlUtil.Normalize(cover),
                        // 直播间没有时长, 这里放"直播中"当角标, 复用卡片上那个时长位
                        Duration = "直播中",
                        ViewCount = Math.Max(0, GetLong(e, "online"))
                    };
                    items.Add(item);
                }

                if (items.Count > 0) return (true, null, items);
                lastErr = "这个分区现在没有直播";
            }

            return (false, lastErr ?? "没有取到直播列表", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// 直播列表的条目枚举。兼容两种响应形态:
    ///   - 裸数组           (room/v1/Area/getRoomList)
    ///   - { list: [...] }  (xlive/.../second/getList 那一族)
    /// </summary>
    private static IEnumerable<JsonElement> LiveItemsOf(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in data.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object) yield return e;
            yield break;
        }
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object) yield return e;
        }
    }

    /// <summary>
    /// 取某个直播间的播放地址(单条可直接喂给 LibVLC 的 URL)。
    ///
    /// 接口: /xlive/web-room/v2/index/getRoomPlayInfo —— 返回的是一棵树:
    ///   data.playurl_info.playurl.stream[]  (按协议分: http_stream / http_hls)
    ///     └ format[]  (按封装分: flv / ts / fmp4)
    ///         └ codec[]  (AVC / HEVC)
    ///             └ url_info[]  → host + base_url 拼出完整地址
    /// 优先选 http_stream + flv: 延迟最低, LibVLC 也最稳; 拿不到再退回列表里第一个。
    /// </summary>
    public sealed record ReplyEmoteItem(string text, string url, int size);
    public sealed record ReplyEmotePackage(int id, string name, string coverUrl, List<ReplyEmoteItem> items);

    private string _replyEmoteCacheUid = "";
    private List<ReplyEmotePackage>? _replyEmoteCache;

    /// <summary>获取评论区可用表情包列表（小黄脸、颜文字、已解锁表情包等）。</summary>
    public async Task<(bool ok, string? err, List<ReplyEmotePackage> packages)> GetReplyEmotesAsync(bool forceRefresh = false)
    {
        var curUid = SessionManager.Instance.Current.BiliJct ?? "";
        if (!forceRefresh && _replyEmoteCache is not null && _replyEmoteCacheUid == curUid)
            return (true, null, _replyEmoteCache);
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/emote/user/panel/web",
                new Dictionary<string, string> { ["business"] = "reply" },
                referer: "https://www.bilibili.com/");
            if (code != 0 || data is null)
                return (false, msg ?? $"获取表情失败 (code {code})", new List<ReplyEmotePackage>());

            var packages = new List<ReplyEmotePackage>();
            if (data.Value.TryGetProperty("packages", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var pkg in arr.EnumerateArray())
                {
                    if (pkg.ValueKind != JsonValueKind.Object) continue;
                    int pkgId = GetInt(pkg, "id");
                    string pkgName = GetStr(pkg, "text");
                    string coverUrl = UrlUtil.Normalize(GetStr(pkg, "url"));
                    var items = new List<ReplyEmoteItem>();
                    if (pkg.TryGetProperty("emote", out var ems) && ems.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var em in ems.EnumerateArray())
                        {
                            if (em.ValueKind != JsonValueKind.Object) continue;
                            string text = GetStr(em, "text");
                            if (string.IsNullOrWhiteSpace(text)) continue;
                            string url = UrlUtil.Normalize(GetStr(em, "url"));
                            int size = 1;
                            if (em.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
                                size = Math.Max(1, GetInt(meta, "size"));
                            items.Add(new ReplyEmoteItem(text, url, size));
                        }
                    }
                    if (items.Count > 0)
                    {
                        if (string.IsNullOrWhiteSpace(pkgName)) pkgName = $"表情 {packages.Count + 1}";
                        packages.Add(new ReplyEmotePackage(pkgId, pkgName, coverUrl, items));
                    }
                }
            }
            _replyEmoteCacheUid = curUid;
            _replyEmoteCache = packages;
            return (true, null, packages);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, ex.Message, new List<ReplyEmotePackage>());
        }
    }

    public sealed record LivePlayInfo(
        string Url,
        int ActualQn,
        List<(int qn, string label)> Qualities,
        List<string> Lines);

    public async Task<(bool ok, string? err, string? url)> GetLivePlayUrlAsync(long roomId)
    {
        var r = await GetLivePlayInfoAsync(roomId, 0);
        return (r.ok, r.err, r.info?.Url);
    }

    /// <summary>
    /// 获取直播间播放信息：主/备用线路列表 + 可用画质档位 + 当前实际画质。
    /// </summary>
    public async Task<(bool ok, string? err, LivePlayInfo? info)> GetLivePlayInfoAsync(long roomId, int qn = 0)
    {
        try
        {
            if (roomId <= 0) return (false, "缺少直播间号", null);
            await EnsureBuvidAsync();

            // qn=0(自动)显式请求原画 10000: 登录态下服务端对 qn=0 默认只给 400(蓝光)。
            var requestQn = Helpers.LiveQualityPreference.RequestQn(qn);
            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v2/index/getRoomPlayInfo",
                new Dictionary<string, string>
                {
                    ["room_id"] = roomId.ToString(),
                    ["no_playurl"] = "0",
                    ["mask"] = "1",
                    ["qn"] = requestQn.ToString(),
                    ["platform"] = "web",
                    ["protocol"] = "0,1",
                    ["format"] = "0,1,2",
                    ["codec"] = "0,1",
                    ["dolby"] = "5",
                    ["panorama"] = "1"
                },
                referer: $"https://live.bilibili.com/{roomId}");
            if (code != 0 || data == null) return (false, msg ?? $"请求失败 (code {code})", null);

            if (data.Value.TryGetProperty("live_status", out var ls) &&
                ls.ValueKind == JsonValueKind.Number && ls.GetInt32() == 0)
                return (false, "主播还没有开播", null);

            var info = PickLivePlayInfo(data.Value);
            return info == null ? (false, "没有取到可用的直播流地址", null) : (true, null, info);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>从 getRoomPlayInfo 的响应里提取 HLS 播放线路（主/备用）与可选画质</summary>
    private static LivePlayInfo? PickLivePlayInfo(JsonElement data)
    {
        if (!data.TryGetProperty("playurl_info", out var pi) || pi.ValueKind != JsonValueKind.Object)
            return null;
        if (!pi.TryGetProperty("playurl", out var pu) || pu.ValueKind != JsonValueKind.Object)
            return null;
        if (!pu.TryGetProperty("stream", out var streams) || streams.ValueKind != JsonValueKind.Array)
            return null;

        var qnDesc = new Dictionary<int, string>();
        if (pu.TryGetProperty("g_qn_desc", out var qnArr) && qnArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in qnArr.EnumerateArray())
            {
                if (q.ValueKind != JsonValueKind.Object) continue;
                int id = GetInt(q, "qn");
                string desc = GetStr(q, "desc");
                if (id > 0 && !string.IsNullOrWhiteSpace(desc)) qnDesc[id] = desc;
            }
        }

        List<string>? bestLines = null;
        int bestRank = -1;
        int actualQn = 0;
        var acceptQns = new List<int>();

        foreach (var st in streams.EnumerateArray())
        {
            var protocol = GetStr(st, "protocol_name");
            if (!st.TryGetProperty("format", out var formats) || formats.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var f in formats.EnumerateArray())
            {
                var format = GetStr(f, "format_name");
                if (!f.TryGetProperty("codec", out var codecs) || codecs.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var cd in codecs.EnumerateArray())
                {
                    if (!cd.TryGetProperty("url_info", out var infos) ||
                        infos.ValueKind != JsonValueKind.Array || infos.GetArrayLength() == 0)
                        continue;

                    var path = GetStr(cd, "base_url");
                    var q = path.IndexOf('?');
                    if (q >= 0) path = path[..q];
                    if (path.Length == 0) continue;

                    // macOS AVKit consumes HLS, not the upstream VLC-preferred FLV stream.
                    if (protocol != "http_hls" && !path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) continue;

                    var lines = new List<string>();
                    foreach (var info in infos.EnumerateArray())
                    {
                        var host = GetStr(info, "host");
                        if (host.Length == 0) continue;
                        var extra = GetStr(info, "extra");
                        if (extra.Length > 0 && !extra.StartsWith('?')) extra = "?" + extra;
                        var full = host + path + extra;
                        if (!lines.Contains(full, StringComparer.Ordinal)) lines.Add(full);
                    }
                    if (lines.Count == 0) continue;

                    var codecName = GetStr(cd, "codec_name");
                    int rank = (codecName == "avc" ? 4 : 1) + (format == "ts" ? 1 : 0);
                    if (rank > bestRank)
                    {
                        bestRank = rank;
                        bestLines = lines;
                        actualQn = GetInt(cd, "current_qn");
                        acceptQns.Clear();
                        if (cd.TryGetProperty("accept_qn", out var acc) && acc.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var a in acc.EnumerateArray())
                                if (a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var qv) && qv > 0)
                                    acceptQns.Add(qv);
                        }
                    }
                }
            }
        }

        if (bestLines is null || bestLines.Count == 0) return null;

        static string DefaultLiveQnLabel(int qv) => qv switch
        {
            25000 => "杜比",
            20000 => "4K",
            10000 => "原画",
            400 => "蓝光",
            250 => "超清",
            150 => "高清",
            80 => "流畅",
            _ => $"画质 {qv}"
        };

        var qualities = new List<(int qn, string label)>();
        foreach (var qv in acceptQns.Distinct().OrderByDescending(x => x))
            qualities.Add((qv, qnDesc.TryGetValue(qv, out var d) ? d : DefaultLiveQnLabel(qv)));
        if (qualities.Count == 0 && actualQn > 0)
            qualities.Add((actualQn, qnDesc.TryGetValue(actualQn, out var d) ? d : DefaultLiveQnLabel(actualQn)));

        return new LivePlayInfo(bestLines[0], actualQn, qualities, bestLines);
    }

    public sealed record LiveDanmuHost(string Host, int WssPort, int WsPort);
    public sealed record LiveDanmuInfo(long RealRoomId, string Token, List<LiveDanmuHost> Hosts);
    public sealed record LiveRoomMeta(long RoomId, string AnchorName, string AnchorFace, string AreaName, string RoomTitle, long LiveStartTime, string WatchedText);
    public sealed record LiveEmoticonItem(string emoji, string unique, string url, int width, int height, bool isSticker, bool unlocked, string unlockHint);
    public sealed record LiveEmoticonPackage(int id, string name, int type, string coverUrl, List<LiveEmoticonItem> items);

    private static string NormalizeLiveHttpsUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        if (s.StartsWith("//", StringComparison.Ordinal)) return "https:" + s;
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + s[7..];
        return s;
    }

    /// <summary>获取直播间可用表情与表情包列表（需登录态，用于侧栏表情选择器及弹幕表情兜底解析）。</summary>
    public async Task<(bool ok, string? err, List<LiveEmoticonPackage>? packages)> GetLiveEmoticonsAsync(long roomId)
    {
        try
        {
            if (roomId <= 0) return (false, "缺少直播间号", null);
            if (!SessionManager.Instance.HasLogin) return (false, "请先登录后使用直播表情", null);
            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-ucenter/v2/emoticon/GetEmoticons",
                new Dictionary<string, string>
                {
                    ["platform"] = "pc",
                    ["room_id"] = roomId.ToString()
                },
                referer: $"https://live.bilibili.com/{roomId}");
            if (code != 0 || data is null) return (false, string.IsNullOrWhiteSpace(msg) ? $"获取表情失败 ({code})" : msg, null);

            var root = data.Value;
            JsonElement pkgArray = default;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Array)
                pkgArray = inner;
            else if (root.ValueKind == JsonValueKind.Array)
                pkgArray = root;
            else
                return (true, null, new List<LiveEmoticonPackage>());

            var packages = new List<LiveEmoticonPackage>();
            foreach (var pkg in pkgArray.EnumerateArray())
            {
                if (pkg.ValueKind != JsonValueKind.Object) continue;
                int pkgId = GetInt(pkg, "pkg_id");
                string pkgName = GetStr(pkg, "pkg_name");
                int pkgType = GetInt(pkg, "pkg_type");
                string coverUrl = NormalizeLiveHttpsUrl(GetStr(pkg, "current_cover"));
                var items = new List<LiveEmoticonItem>();
                if (pkg.TryGetProperty("emoticons", out var ems) && ems.ValueKind == JsonValueKind.Array)
                {
                    foreach (var em in ems.EnumerateArray())
                    {
                        if (em.ValueKind != JsonValueKind.Object) continue;
                        var emoji = GetStr(em, "emoji");
                        var unique = GetStr(em, "emoticon_unique");
                        var url = NormalizeLiveHttpsUrl(GetStr(em, "url"));
                        if (string.IsNullOrWhiteSpace(url)) continue;
                        int w = GetInt(em, "width");
                        int h = GetInt(em, "height");
                        int bulge = GetInt(em, "bulge_display");
                        int perm = em.TryGetProperty("perm", out var permEl) && permEl.ValueKind == JsonValueKind.Number ? permEl.GetInt32() : 1;
                        var unlockHint = GetStr(em, "unlock_show_text");
                        bool isInline = string.IsNullOrWhiteSpace(unique)
                            || unique.StartsWith("emoji_", StringComparison.OrdinalIgnoreCase)
                            || (pkgType == 3 && bulge == 0);
                        items.Add(new LiveEmoticonItem(
                            emoji,
                            unique,
                            url,
                            w,
                            h,
                            isSticker: !isInline,
                            unlocked: perm != 0,
                            unlockHint: unlockHint));
                    }
                }
                if (items.Count > 0)
                {
                    if (string.IsNullOrWhiteSpace(pkgName)) pkgName = $"表情包 {packages.Count + 1}";
                    packages.Add(new LiveEmoticonPackage(pkgId, pkgName, pkgType, coverUrl, items));
                }
            }
            return (true, null, packages);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>获取直播间主播资料、分区、开播时间与观看人数（用于实时弹幕侧栏顶部）。</summary>
    public async Task<(bool ok, LiveRoomMeta? info)> GetLiveRoomInfoAsync(long roomId)
    {
        try
        {
            if (roomId <= 0) return (false, null);
            var (code, _, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v1/index/getInfoByRoom",
                new Dictionary<string, string> { ["room_id"] = roomId.ToString() },
                referer: $"https://live.bilibili.com/{roomId}");
            if (code != 0 || data is null) return (false, null);
            var root = data.Value;
            string roomTitle = "", areaName = "", anchorName = "", anchorFace = "", watchedText = "";
            long resolvedId = roomId, liveStart = 0, online = 0;

            if (root.TryGetProperty("room_info", out var ri) && ri.ValueKind == JsonValueKind.Object)
            {
                var rid = GetLong(ri, "room_id");
                if (rid > 0) resolvedId = rid;
                roomTitle = GetStr(ri, "title");
                areaName = GetStr(ri, "area_name");
                if (string.IsNullOrWhiteSpace(areaName)) areaName = GetStr(ri, "parent_area_name");
                liveStart = GetLong(ri, "live_start_time");
                online = GetLong(ri, "online");
            }
            if (root.TryGetProperty("anchor_info", out var ai) && ai.ValueKind == JsonValueKind.Object &&
                ai.TryGetProperty("base_info", out var bi) && bi.ValueKind == JsonValueKind.Object)
            {
                anchorName = GetStr(bi, "uname");
                anchorFace = GetStr(bi, "face");
            }
            if (root.TryGetProperty("watched_show", out var ws) && ws.ValueKind == JsonValueKind.Object)
            {
                watchedText = GetStr(ws, "text_large");
                if (string.IsNullOrWhiteSpace(watchedText)) watchedText = GetStr(ws, "text_small");
            }
            if (string.IsNullOrWhiteSpace(watchedText) && online > 0)
            {
                watchedText = online >= 10000
                    ? $"{online / 10000.0:0.0}万人气"
                    : $"{online}人气";
            }
            return (true, new LiveRoomMeta(resolvedId, anchorName, anchorFace, areaName, roomTitle, liveStart, watchedText));
        }
        catch
        {
            return (false, null);
        }
    }

    /// <summary>获取直播弹幕 WebSocket 节点列表与认证 token（自动解析短号为真实房间号）</summary>
    public async Task<(bool ok, string? err, LiveDanmuInfo? info)> GetLiveDanmuInfoAsync(long roomId)
    {
        try
        {
            if (roomId <= 0) return (false, "缺少直播间号", null);
            await EnsureBuvidAsync();

            long realRoomId = roomId;
            try
            {
                var (initCode, _, initData) = await GetJsonAsync(
                    "https://api.live.bilibili.com/room/v1/Room/room_init",
                    new Dictionary<string, string> { ["id"] = roomId.ToString() },
                    referer: $"https://live.bilibili.com/{roomId}");
                if (initCode == 0 && initData.HasValue)
                {
                    var resolved = GetLong(initData.Value, "room_id");
                    if (resolved > 0) realRoomId = resolved;
                }
            }
            catch { /* 短号解析失败时退回原 roomId */ }

            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-room/v1/index/getDanmuInfo",
                new Dictionary<string, string>
                {
                    ["id"] = realRoomId.ToString(),
                    ["type"] = "0"
                },
                sign: true,
                referer: $"https://live.bilibili.com/{realRoomId}");
            if (code != 0 || data == null) return (false, msg ?? $"获取弹幕服务器失败 (code {code})", null);

            var token = GetStr(data.Value, "token");
            var hosts = new List<LiveDanmuHost>();
            if (data.Value.TryGetProperty("host_list", out var hl) && hl.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hl.EnumerateArray())
                {
                    var host = GetStr(h, "host");
                    if (string.IsNullOrWhiteSpace(host)) continue;
                    int wssPort = (int)GetLong(h, "wss_port");
                    int wsPort = (int)GetLong(h, "ws_port");
                    hosts.Add(new LiveDanmuHost(host, wssPort > 0 ? wssPort : 443, wsPort > 0 ? wsPort : 2244));
                }
            }
            if (hosts.Count == 0)
                hosts.Add(new LiveDanmuHost("broadcastlv.chat.bilibili.com", 443, 2244));
            return (true, null, new LiveDanmuInfo(realRoomId, token, hosts));
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>获取直播间当前生效中的醒目留言（Super Chat / SC）列表。</summary>
    public async Task<(bool ok, List<LiveSuperChatItem> items)> GetLiveSuperChatsAsync(long roomId)
    {
        var result = new List<LiveSuperChatItem>();
        try
        {
            if (roomId <= 0) return (false, result);
            await EnsureBuvidAsync();
            var (code, _, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/av/v1/SuperChat/getMessageList",
                new Dictionary<string, string> { ["room_id"] = roomId.ToString() },
                referer: $"https://live.bilibili.com/{roomId}");
            if (code != 0 || data is null || data.Value.ValueKind != JsonValueKind.Object)
                return (false, result);
            if (!data.Value.TryGetProperty("list", out var listEl) || listEl.ValueKind != JsonValueKind.Array)
                return (true, result);

            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var sc in listEl.EnumerateArray())
            {
                if (sc.ValueKind != JsonValueKind.Object) continue;
                var parsed = LiveDanmakuBridge.ParseSuperChatElement(sc, nowUnix);
                if (parsed is not null && parsed.endTime > nowUnix)
                    result.Add(parsed);
            }
            return (true, result);
        }
        catch
        {
            return (false, result);
        }
    }

    /// <summary>获取关注主播中正在直播的列表（官方 GetWebList 接口）。</summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetFollowingLiveAsync()
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "请先登录后查看关注直播", null);
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.live.bilibili.com/xlive/web-ucenter/v1/xfetter/GetWebList",
                new Dictionary<string, string> { ["hit_ab"] = "true" },
                referer: "https://live.bilibili.com/");
            if (code != 0 || data == null) return (false, msg ?? $"获取关注直播失败 (code {code})", null);

            var items = new List<VideoItem>();
            JsonElement rooms = default;
            bool hasRooms = data.Value.ValueKind == JsonValueKind.Object &&
                            ((data.Value.TryGetProperty("rooms", out rooms) && rooms.ValueKind == JsonValueKind.Array) ||
                             (data.Value.TryGetProperty("list", out rooms) && rooms.ValueKind == JsonValueKind.Array));
            if (hasRooms)
            {
                foreach (var r in rooms.EnumerateArray())
                {
                    if (r.ValueKind != JsonValueKind.Object) continue;
                    if (GetIntSafe(r, "live_status") != 1) continue;
                    var roomId = GetLongSafe(r, "room_id");
                    if (roomId <= 0) continue;
                    items.Add(new VideoItem
                    {
                        RoomId = roomId,
                        Title = GetStr(r, "title").StripHtml(),
                        Author = GetStr(r, "uname"),
                        OwnerMid = GetLongSafe(r, "uid"),
                        AuthorFace = UrlUtil.Normalize(GetStr(r, "face")),
                        Cover = UrlUtil.Normalize(GetStr(r, "cover_from_user").Length > 0 ? GetStr(r, "cover_from_user") : GetStr(r, "face")),
                        Duration = "直播中",
                        ViewCount = GetLongSafe(r, "online")
                    });
                }
            }
            return (true, null, items);
        }
        catch (Exception ex) { return (false, ex.Message, null); }
    }

    /// <summary>发送直播弹幕（需要登录态；dmType=1 时发送直播表情包，message 为 emoticon_unique）</summary>
    public async Task<(bool ok, string? err)> SendLiveDanmakuAsync(long roomId, string message, int mode = 1, uint color = 0xFFFFFF, int dmType = 0)
    {
        var text = (message ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (roomId <= 0) return (false, "缺少直播间号");
        if (!SessionManager.Instance.HasLogin) return (false, "请先登录后再发送弹幕");
        if (text.Length == 0) return (false, "弹幕内容不能为空");
        bool isSticker = dmType == 1;
        if (!isSticker && text.Length > 20) return (false, "直播弹幕最多 20 字");
        await EnsureBuvidAsync();
        var safeMode = mode is 4 or 5 ? mode : 1;
        var form = new Dictionary<string, string>
        {
            ["bubble"] = "0",
            ["msg"] = text,
            ["color"] = (color & 0xFFFFFFu).ToString(),
            ["mode"] = safeMode.ToString(),
            ["fontsize"] = "25",
            ["rnd"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
            ["roomid"] = roomId.ToString(),
            ["reply_mid"] = "0",
            ["csrf_token"] = SessionManager.Instance.Current.BiliJct ?? ""
        };
        if (isSticker) form["dm_type"] = "1";
        return await PostFormAsync(
            "https://api.live.bilibili.com/msg/send",
            form,
            referer: $"https://live.bilibili.com/{roomId}");
    }

    /// <summary>发送视频点播弹幕（需要登录态）</summary>
    public async Task<(bool ok, string? err)> SendVideoDanmakuAsync(string bvid, long cid, string message, long progressMs, int mode = 1, uint color = 0xFFFFFF)
    {
        var text = message?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(bvid) || cid <= 0) return (false, "缺少视频信息");
        if (text.Length == 0) return (false, "弹幕内容不能为空");
        if (text.Length > 100) return (false, "视频弹幕最多 100 字");
        await EnsureBuvidAsync();
        return await PostFormAsync(
            "https://api.bilibili.com/x/v2/dm/post",
            new Dictionary<string, string>
            {
                ["type"] = "1",
                ["oid"] = cid.ToString(),
                ["msg"] = text,
                ["bvid"] = bvid,
                ["progress"] = Math.Max(0, progressMs).ToString(),
                ["color"] = (color & 0xFFFFFFu).ToString(),
                ["fontsize"] = "25",
                ["pool"] = "0",
                ["mode"] = mode.ToString(),
                ["rnd"] = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000).ToString(),
                ["plat"] = "1"
            },
            referer: $"https://www.bilibili.com/video/{bvid}/");
    }

    public async Task<(bool ok, string? err)> ThumbUpDanmakuAsync(long cid, long dmid, int op)
    {
        if (cid <= 0 || dmid <= 0 || op is not (1 or 2)) return (false, "弹幕点赞参数无效");
        return await PostFormAsync("https://api.bilibili.com/x/v2/dm/thumbup/add", new()
        {
            ["oid"] = cid.ToString(), ["dmid"] = dmid.ToString(),
            ["op"] = op.ToString(), ["platform"] = "web_player"
        }, referer: "https://www.bilibili.com/");
    }

    public async Task<(bool ok, string? err)> ReportDanmakuAsync(long cid, long dmid, int reason, string content)
    {
        if (cid <= 0 || dmid <= 0 || reason is < 1 or > 12) return (false, "弹幕举报参数无效");
        return await PostFormAsync("https://api.bilibili.com/x/dm/report/add", new()
        {
            ["cid"] = cid.ToString(), ["dmid"] = dmid.ToString(),
            ["reason"] = reason.ToString(), ["content"] = content
        }, referer: "https://www.bilibili.com/");
    }

    /// <summary>在云端观看历史中按关键词检索（扫描最近若干页，按标题 / UP 主 / BV 号匹配）</summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> SearchCloudHistoryAsync(string keyword, int maxPages = 5)
    {
        var kw = keyword?.Trim() ?? "";
        if (kw.Length == 0) return (true, null, new List<VideoItem>());
        var matched = new List<VideoItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int pn = 1; pn <= maxPages; pn++)
        {
            var (ok, err, list) = await GetCloudHistoryAsync(pn);
            if (!ok) return pn == 1 ? (false, err, null) : (true, null, matched);
            if (list is null || list.Count == 0) break;
            foreach (var item in list)
            {
                var key = !string.IsNullOrEmpty(item.Bvid) ? item.Bvid : $"live:{item.RoomId}:{item.Title}";
                if (!seen.Add(key)) continue;
                if ((item.Title?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (item.Author?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (item.Bvid?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    matched.Add(item);
                }
            }
            if (list.Count < 20) break;
        }
        return (true, null, matched);
    }

    // ---------------------------------------------------------------- 评论


    /// <summary>
    /// 私信接口统一的来源页。
    /// 这几个接口在 message.bilibili.com 域名下被调用, 不带对应 Referer 很容易吃 -403,
    /// 所以每处都显式传它。
    /// </summary>
    private const string MsgReferer = "https://message.bilibili.com/";

    private static long ParseMid()
        => long.TryParse(SessionManager.Instance.Current.DedeUserID, out var v) ? v : 0;

    /// <summary>获取私信会话列表(含昵称/头像, 一次请求批量补齐)</summary>
    public async Task<(bool ok, string? err, List<MsgSession>? sessions)> GetMsgSessionsAsync(
        int sessionType = 1, int size = 50)
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "私信需要登录后查看", null);
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.vc.bilibili.com/session_svr/v1/session_svr/get_sessions",
                new Dictionary<string, string>
                {
                    ["session_type"] = sessionType.ToString(), // 1 = 私聊 + 系统消息
                    ["sort_rule"] = "2",                       // 按活跃时间倒序
                    ["size"] = size.ToString(),
                    ["build"] = "0",
                    ["mobi_app"] = "web"
                },
                referer: MsgReferer);
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            var list = new List<MsgSession>();
            if (data.Value.ValueKind == JsonValueKind.Object &&
                data.Value.TryGetProperty("session_list", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in arr.EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    var talker = GetLong(s, "talker_id");
                    if (talker <= 0) continue; // 系统会话可能没有 talker_id, 跳过

                    var atTime = GetLong(s, "at_time");
                    list.Add(new MsgSession
                    {
                        TalkerId = talker,
                        UnreadCount = GetInt(s, "unread_count"),
                        AckSeqno = GetLong(s, "ack_seqno"),
                        MaxSeqno = GetLong(s, "max_seqno"),
                        TimeText = atTime > 0
                            ? DateTimeOffset.FromUnixTimeSeconds(atTime).LocalDateTime
                                .ToString("MM-dd HH:mm")
                            : "",
                        Preview = s.TryGetProperty("last_msg", out var lm) ? PreviewOf(lm) : ""
                    });
                }
            }

            await FillSessionProfilesAsync(list);
            return (true, null, list);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// 批量补会话的昵称与头像。
    /// 会话列表接口本身不返回用户资料, 得用 /account/v1/user/cards 单独查, 一次最多 50 个 UID。
    /// 失败只是没有名字(会退化成 "UID xxxx"), 不影响会话列表本身可用。
    /// </summary>
    private async Task FillSessionProfilesAsync(List<MsgSession> sessions)
    {
        var ids = sessions.Select(s => s.TalkerId).Distinct().ToList();
        for (var i = 0; i < ids.Count; i += 50)
        {
            var batch = ids.Skip(i).Take(50).ToList();
            try
            {
                var (code, _, data) = await GetJsonAsync(
                    "https://api.vc.bilibili.com/account/v1/user/cards",
                    new Dictionary<string, string> { ["uids"] = string.Join(",", batch) },
                    referer: MsgReferer);
                if (code != 0 || data == null) continue;
                if (data.Value.ValueKind != JsonValueKind.Array) continue;

                var cards = new Dictionary<long, (string name, string face)>();
                foreach (var c in data.Value.EnumerateArray())
                {
                    var mid = GetLong(c, "mid");
                    if (mid > 0)
                        cards[mid] = (GetStr(c, "name"), UrlUtil.Normalize(GetStr(c, "face")));
                }

                foreach (var s in sessions)
                    if (cards.TryGetValue(s.TalkerId, out var v))
                    {
                        s.Name = v.name;
                        s.Face = v.face;
                    }
            }
            catch { /* 单批失败不影响其它批次 */ }
        }
    }

    /// <summary>
    /// 拉取与某个会话的私信记录。
    /// 接口: /svr_sync/v1/svr_sync/fetch_session_msgs (GET, Cookie 认证)。
    /// 返回结果按 msg_seqno 升序排好(旧 → 新), 直接可以正序渲染。
    /// </summary>
    public async Task<(bool ok, string? err, List<MsgItem>? items, bool hasMore)> GetMsgHistoryAsync(
        long talkerId, int size = 30, long endSeqno = 0)
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "私信需要登录后查看", null, false);
            if (talkerId <= 0) return (false, "会话无效", null, false);
            var me = ParseMid();
            await EnsureBuvidAsync();

            var ps = new Dictionary<string, string>
            {
                ["sender_device_id"] = "1",
                ["talker_id"] = talkerId.ToString(),
                ["session_type"] = "1",
                ["size"] = size.ToString(),
                ["build"] = "0",
                ["mobi_app"] = "web"
            };
            if (endSeqno > 0) ps["end_seqno"] = endSeqno.ToString();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.vc.bilibili.com/svr_sync/v1/svr_sync/fetch_session_msgs",
                ps,
                referer: MsgReferer);
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null, false);

            var list = new List<MsgItem>();
            var hasMore = false;
            if (data.Value.ValueKind == JsonValueKind.Object)
            {
                hasMore = data.Value.TryGetProperty("has_more", out var hm) &&
                          hm.ValueKind == JsonValueKind.True;

                if (data.Value.TryGetProperty("messages", out var arr) &&
                    arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object) continue;
                        var uid = GetLong(m, "sender_uid");
                        var msgType = GetIntSafe(m, "msg_type");
                        var ts = GetLong(m, "timestamp");
                        var content = MessageContent(m);

                        var item = new MsgItem
                        {
                            SenderUid = uid,
                            IsMine = uid == me,
                            Seqno = GetLong(m, "msg_seqno"),
                            TimeText = ts > 0
                                ? DateTimeOffset.FromUnixTimeSeconds(ts).LocalDateTime
                                    .ToString("MM-dd HH:mm")
                                : ""
                        };

                        if (msgType == 2)
                        {
                            item.ImageUrl = ExtractImageUrl(content);
                            if (item.ImageUrl.Length == 0) item.Text = "[图片]";
                        }
                        else if (msgType == 18 || TryDecodeSystemTip(content, out var sysTip))
                        {
                            item.IsSystemTip = true;
                            item.IsMine = false;
                            item.Text = TryDecodeSystemTip(content, out var t) ? t : DecodeMsgContent(content);
                            if (item.Text.Length == 0) item.Text = "[系统提示]";
                        }
                        else if (!MsgNotifyParser.TryParse(msgType, content, item))
                        {
                            item.Text = DecodeMsgContent(content);
                            if (item.Text.Length == 0) item.Text = "[暂不支持的消息类型]";
                        }
                        list.Add(item);
                    }
                }
            }

            // 按序号升序(旧 → 新)。不依赖接口返回顺序 —— 那个在新旧方向上没有稳定保证。
            // 序号缺失(0)的消息保持原有相对次序。
            list.Sort((a, b) => a.Seqno.CompareTo(b.Seqno));
            return (true, null, list, hasMore);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null, false);
        }
    }

    /// <summary>发送文字私信</summary>
    public async Task<(bool ok, string? err)> SendMsgAsync(long receiverId, string text)
    {
        if (receiverId <= 0) return (false, "缺少接收者");
        if (string.IsNullOrWhiteSpace(text)) return (false, "消息不能为空");
        if (!SessionManager.Instance.HasLogin) return (false, "私信需要登录");

        var me = ParseMid();
        if (me <= 0) return (false, "无法获取自己的 UID");

        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        return await PostFormAsync(
            "https://api.vc.bilibili.com/web_im/v1/web_im/send_msg",
            new Dictionary<string, string>
            {
                ["msg[sender_uid]"] = me.ToString(),
                ["msg[receiver_id]"] = receiverId.ToString(),
                ["msg[receiver_type]"] = "1",   // 1 = 用户
                ["msg[msg_type]"] = "1",        // 1 = 文字
                ["msg[msg_status]"] = "0",
                ["msg[content]"] = JsonSerializer.Serialize(new { content = text }),
                ["msg[timestamp]"] = ts,
                ["msg[dev_id]"] = Guid.NewGuid().ToString("N").ToUpperInvariant(),
                // 官方文档写的是 csrf_token, 但别的实现里也用 csrf; 两个都带上最稳
                ["csrf_token"] = SessionManager.Instance.Current.BiliJct ?? "",
                ["build"] = "0",
                ["mobi_app"] = "web"
            },
            referer: MsgReferer);
    }

    /// <summary>把某个会话标记为已读(失败无所谓, 只是未读数不准)</summary>
    public async Task MarkMsgReadAsync(long talkerId, long ackSeqno)
    {
        if (talkerId <= 0 || ackSeqno <= 0) return;
        try
        {
            await PostFormAsync(
                "https://api.vc.bilibili.com/session_svr/v1/session_svr/update_ack",
                new Dictionary<string, string>
                {
                    ["talker_id"] = talkerId.ToString(),
                    ["session_type"] = "1",
                    ["ack_seqno"] = ackSeqno.ToString(),
                    ["build"] = "0",
                    ["mobi_app"] = "web"
                },
                referer: MsgReferer);
        }
        catch { /* 已读回执失败不影响功能 */ }
    }

    private static string MessageContent(JsonElement message) =>
        message.TryGetProperty("content", out var content) ? content.ToString() : "";

    /// <summary>会话列表里的 last_msg: 可能是对象, 也可能是被序列化成字符串的 JSON</summary>
    private static string PreviewOf(JsonElement lastMsg)
    {
        if (lastMsg.ValueKind == JsonValueKind.String)
        {
            var raw = lastMsg.GetString() ?? "";
            try
            {
                using var doc = JsonDocument.Parse(raw);
                return PreviewOf(doc.RootElement);
            }
            catch { return ""; }
        }
        if (lastMsg.ValueKind != JsonValueKind.Object) return "";
        var content = MessageContent(lastMsg);
        var item = new MsgItem();
        if (MsgNotifyParser.TryParse(GetIntSafe(lastMsg, "msg_type"), content, item)) return item.Text;
        var text = DecodeMsgContent(content);
        if (text.Length > 0) return text;
        return GetInt(lastMsg, "msg_type") == 2 ? "[图片]" : "";
    }

    /// <summary>
    /// 私信的 content 字段是一段 **JSON 字符串**(不是对象), 需要按消息类型再解一层。
    /// 文字是 {"content":"..."}; 分享卡片有 title/text; 图片是 url。
    /// 解不出来时原样返回, 至少不让消息凭空消失。
    /// </summary>
    private static bool TryDecodeSystemTip(string contentJson, out string text)
    {
        text = "";
        if (string.IsNullOrWhiteSpace(contentJson)) return false;
        var trimmed = contentJson.Trim();
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                return TryExtractTextArray(root, out text);
            }
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("content", out var inner))
                {
                    if (inner.ValueKind == JsonValueKind.Array && TryExtractTextArray(inner, out text))
                        return true;
                    if (inner.ValueKind == JsonValueKind.String)
                    {
                        var innerStr = inner.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(innerStr) && innerStr.StartsWith('[') && TryDecodeSystemTip(innerStr, out text))
                            return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static bool TryExtractTextArray(JsonElement arr, out string text)
    {
        text = "";
        if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0) return false;
        var sb = new System.Text.StringBuilder();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind == JsonValueKind.Object &&
                el.TryGetProperty("text", out var tp) &&
                tp.ValueKind == JsonValueKind.String)
            {
                sb.Append(tp.GetString());
            }
        }
        var joined = sb.ToString().Trim();
        if (joined.Length == 0) return false;
        text = joined;
        return true;
    }

    private static string DecodeMsgContent(string contentJson)
    {
        if (string.IsNullOrEmpty(contentJson)) return "";
        if (TryDecodeSystemTip(contentJson, out var sysTip)) return sysTip;
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return contentJson;
            foreach (var key in new[] { "content", "title", "text" })
                if (root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                {
                    var s = v.GetString();
                    if (!string.IsNullOrEmpty(s))
                    {
                        if (TryDecodeSystemTip(s!, out var innerTip)) return innerTip;
                        return s!;
                    }
                }
            if (root.TryGetProperty("url", out _)) return "[图片]";
            return "";
        }
        catch { return contentJson; }
    }

    private static string ExtractImageUrl(string contentJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(contentJson);
            if (doc.RootElement.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                return UrlUtil.Normalize(u.GetString());
        }
        catch { /* 解析失败当普通文本处理 */ }
        return "";
    }

    // ---------------------------------------------------------------- 工具

    /// <summary>
    /// 同一档清晰度下, 各编码的优先级(数字越大越优先)。
    ///
    /// macOS AVKit 优先 AVC，其次 hvc1，最后允许 hev1（本机 HLS 代理会自动把初始化段里的 hev1 标签无损改写为 hvc1，
    /// 使 Apple Silicon 能够原生硬件解码 10-bit HEVC HDR / 4K / 8K）；AV1 仍排除。
    /// </summary>
    private static int CodecRank(string codec)
    {
        if (codec.StartsWith("avc1", StringComparison.OrdinalIgnoreCase)) return 3;
        if (codec.StartsWith("hvc1", StringComparison.OrdinalIgnoreCase)) return 2;
        if (codec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    /// <summary>
    /// 线路选择已迁到 <see cref="CdnService"/>(2026-10-03)。
    ///
    /// 以前这里是两个静态方法(IsPcdnHost / PickFastestHost): 只按"域名里有没有 mcdn"
    /// 换一下顺序。现在换成 CdnService, 因为它要额外负责:
    ///   · 自动测速挑最快(各家 CDN 实测吞吐能差 4 倍)、手动指定、跟随服务端三种策略;
    ///   · 认出**伪装域名**的 PCDN(实测 `mv0bz14m.edge.mountaintoys.cn` 带 os=mcdn,
    ///     只看域名会漏 —— 旧规则的漏洞);
    ///   · 失败回退与测速缓存。
    /// 逻辑集中在一处, 设置页改设置 -> 下次取流生效, 不需要动这里。
    /// </summary>

    private static string GetStr(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) &&
           (v.ValueKind == JsonValueKind.String || v.ValueKind == JsonValueKind.Number)
            ? v.ToString() : "";

    private static int GetInt(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt32() : 0;

    private static int GetIntSafe(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt32(out var n)) return n;
            if (v.TryGetDouble(out var d) && double.IsFinite(d)) return (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue);
        }
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return 0;
    }

    private static long GetLong(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetInt64() : 0;

    private static long GetLongSafe(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt64(out var n)) return n;
            if (v.TryGetDouble(out var d) && double.IsFinite(d)) return (long)Math.Round(d);
        }
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
        return 0;
    }

    private static long GetLongLoose(JsonElement e, string name) => GetLongSafe(e, name);

    /// <summary>
    /// 获取登录用户的**直播**观看历史。
    ///
    /// ★★★ 接口选型(2026-10-03 实测定的, 别换回 /x/v2/history):
    ///   旧的那条 `/x/v2/history` **只给视频稿件**, 直播条目它根本不返回; 而且 `type=live`
    ///   作为参数传过去会直接 -400(实测)。
    ///   真正管用的是**新游标接口** `/x/web-interface/history/cursor`, 它自带一个 `tab` 数组:
    ///       [{type:"archive",name:"视频"}, {type:"live",name:"直播"}, {type:"article",name:"专栏"}]
    ///   —— 这正是官方历史页那三个标签, 说明官方自己就是靠 `type` 分流的。传 `type=live`
    ///   返回的就是真实直播记录(实测拿到 kid=22603245 / uri=https://live.bilibili.com/22603245)。
    ///   ★ 参数名必须是 **type**。`business=live` / `tab=live` / `business_type=live` 都会被忽略、
    ///     静默返回视频记录(实测), 那种"看起来成功但内容不对"的错最难查。
    ///
    /// 分页: 游标式 —— 用上一页返回的 `cursor.view_at` 与 `cursor.max` 当下一页的
    /// `view_at` / `max`。这里对外仍保持"页码"形状(pn), 内部用保存下来的游标推进,
    /// 免得把游标状态泄漏给页面/VM。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetLiveHistoryAsync(int pn = 1)
    {
        (long ViewAt, long Max)? cursor = pn > 1 && _liveCursorViewAt > 0
            ? (_liveCursorViewAt, _liveCursorMax)
            : null;
        var (ok, err, items, nextCursor) = await GetLiveHistoryPageAsync(cursor).ConfigureAwait(false);
        if (ok)
        {
            _liveCursorViewAt = nextCursor.ViewAt;
            _liveCursorMax = nextCursor.Max;
        }
        return (ok, err, items);
    }

    /// <summary>
    /// 显式游标版的直播历史拉取：不修改共享的 _liveCursorViewAt/_liveCursorMax，
    /// 避免后台静默探针刷新第 1 页时把已翻页浏览的游标倒退回第 2 页。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items, (long ViewAt, long Max) nextCursor)>
        GetLiveHistoryPageAsync((long ViewAt, long Max)? cursor, CancellationToken ct = default)
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "直播历史需要登录", null, (0, 0));
            await EnsureBuvidAsync().ConfigureAwait(false);

            var ps = new Dictionary<string, string>
            {
                ["type"] = "live",
                ["ps"] = "20"
            };
            if (cursor is { ViewAt: > 0 } c)
            {
                ps["view_at"] = c.ViewAt.ToString();
                ps["max"] = c.Max.ToString();
            }

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/history/cursor", ps,
                referer: "https://www.bilibili.com/account/history", ct: ct).ConfigureAwait(false);
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null, (0, 0));

            var items = new List<VideoItem>();
            if (data.Value.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in list.EnumerateArray())
                {
                    if (h.ValueKind != JsonValueKind.Object) continue;

                    // 直播记录的"房间号"有两个来源, 都试一遍:
                    //   · 顶层 kid —— 实测就是房间号(22603245);
                    //   · history.oid —— 同为房间号, 顶层缺失时兜底。
                    var roomId = GetLong(h, "kid");
                    if (roomId <= 0 && h.TryGetProperty("history", out var hist))
                        roomId = GetLong(hist, "oid");
                    if (roomId <= 0) continue;

                    var cover = GetStr(h, "cover");
                    if (cover.Length == 0 && h.TryGetProperty("covers", out var covers) &&
                        covers.ValueKind == JsonValueKind.Array && covers.GetArrayLength() > 0)
                        cover = covers[0].GetString() ?? "";

                    // 主播名 / mid: 顶层 author_name / author_mid(与视频那条同一组字段名)
                    var author = GetStr(h, "author_name");
                    var ownerMid = GetLong(h, "author_mid");
                    if (h.TryGetProperty("owner", out var owner))
                    {
                        if (author.Length == 0) author = GetStr(owner, "name");
                        if (ownerMid <= 0) ownerMid = GetLong(owner, "mid");
                    }

                    var liveViewAt = GetLongSafe(h, "view_at");
                    items.Add(new VideoItem
                    {
                        RoomId = roomId,
                        Title = GetStr(h, "title").StripHtml(),
                        Cover = UrlUtil.Normalize(cover),
                        Author = author,
                        OwnerMid = ownerMid,
                        // 时长位显示开播状态: live_status 1=直播中, 0=未开播(接口还给 badge 文案)
                        Duration = GetIntSafe(h, "live_status") == 1 ? "直播中" : "未开播",
                        ViewCount = 0,   // 历史接口不给人气, 留 0 让卡片隐藏那个胶囊
                        Pubdate = liveViewAt,
                        ViewTimeText = VideoItem.FormatViewTime(liveViewAt),
                    });
                }
            }

            (long ViewAt, long Max) nextCursor = (0, 0);
            if (data.Value.TryGetProperty("cursor", out var cur))
                nextCursor = (GetLong(cur, "view_at"), GetLong(cur, "max"));

            return (true, null, items, nextCursor);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null, (0, 0));
        }
    }

    /// <summary>直播历史的游标(接口是游标式, 不是页码式)。由 <see cref="GetLiveHistoryAsync"/> 维护。</summary>
    private long _liveCursorViewAt;
    private long _liveCursorMax;

    /// <summary>重置直播历史游标(重新从头拉之前调, 否则第 2 页会接着上次的位置)</summary>
    public void ResetLiveHistoryCursor()
    {
        _liveCursorViewAt = 0;
        _liveCursorMax = 0;
    }

    /// <summary>获取登录用户的云端观看历史(x/v2/history, 分页)。
    /// 返回 (ok, err, items): items 为 VideoItem 列表, IsSelected 可复用</summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items)> GetCloudHistoryAsync(int pn = 1, int ps = 30)
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "云端历史需要登录", null);
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/v2/history",
                new Dictionary<string, string>
                {
                    ["pn"] = pn.ToString(),
                    ["ps"] = ps.ToString(),
                    ["platform"] = "web"
                },
                sign: true,
                referer: "https://www.bilibili.com/account/history");
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            var items = new List<VideoItem>();
            if (data.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in data.Value.EnumerateArray())
                {
                    if (h.ValueKind != JsonValueKind.Object) continue;
                    var bvid = GetStr(h, "bvid");
                    if (string.IsNullOrEmpty(bvid)) continue;
                    // 新旧版字段兼容: pic/cover, author_name/owner.name
                    var cover = GetStr(h, "pic");
                    if (cover.Length == 0 && h.TryGetProperty("covers", out var covers) &&
                        covers.ValueKind == JsonValueKind.Array && covers.GetArrayLength() > 0)
                        cover = covers[0].GetString() ?? "";
                    string author = GetStr(h, "author_name");
                    // 历史接口的 UP 主 mid 在顶层 author_mid; 老版结构在 owner.mid
                    long ownerMid = GetLong(h, "author_mid");
                    if (h.TryGetProperty("owner", out var owner))
                    {
                        if (author.Length == 0) author = GetStr(owner, "name");
                        if (ownerMid <= 0) ownerMid = GetLong(owner, "mid");
                    }
                    var durationSec = GetIntSafe(h, "duration");
                    var viewAt = GetLongSafe(h, "view_at");
                    items.Add(new VideoItem
                    {
                        Bvid = bvid,
                        Aid = GetLongSafe(h, "aid"),
                        Title = GetStr(h, "title").StripHtml(),
                        Cover = UrlUtil.Normalize(cover),
                        Author = author,
                        OwnerMid = ownerMid,
                        Duration = VideoItem.FormatSeconds(durationSec),
                        DurationSec = durationSec,
                        ProgressSec = GetIntSafe(h, "progress"),
                        ViewCount = Math.Max(0, GetNestedLong(h, "stat", "view")),
                        DanmakuCount = Math.Max(0, GetNestedLong(h, "stat", "danmaku")),
                        LikeCount = Math.Max(0, GetNestedLong(h, "stat", "like")),
                        Pubdate = viewAt,
                        ViewTimeText = VideoItem.FormatViewTime(viewAt)
                    });
                }
            }
            return (true, null, items);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    // ---------------------------------------------------------------- 删除 / 清空

    /// <summary>
    /// 删除**单条**云端观看历史。
    /// 接口: /x/v2/history/delete (POST)。
    ///
    /// 参数 `kid` 不是裸 id, 而是 `{业务类型}_{目标id}`:
    ///   · 视频 → `archive_{avid}`(稿件 avid, 不是 bvid)
    ///   · 直播 → `live_{房间号}`
    /// ★ 前缀写错不会报错, 而是**静默不生效**(接口对未知 kid 也回 code=0, 实测),
    ///   所以视频和直播必须各传对(2026-10-03 加直播历史时踩到这条)。
    /// </summary>
    public async Task<(bool ok, string? err)> DeleteHistoryAsync(long aid, ContentKind kind = ContentKind.Video)
    {
        var prefix = kind == ContentKind.Live ? "live" : "archive";
        if (aid <= 0) return (false, kind == ContentKind.Live ? "缺少直播间号" : "缺少视频 avid");
        if (!SessionManager.Instance.HasLogin) return (false, "云端历史需要登录");

        return await PostFormAsync(
            "https://api.bilibili.com/x/v2/history/delete",
            new Dictionary<string, string> { ["kid"] = $"{prefix}_{aid}" },
            referer: "https://www.bilibili.com/account/history");
    }

    /// <summary>清空**全部**云端观看历史。接口: /x/v2/history/clear (POST), 只需要 csrf。</summary>
    public async Task<(bool ok, string? err)> ClearHistoryAsync()
    {
        if (!SessionManager.Instance.HasLogin) return (false, "云端历史需要登录");

        return await PostFormAsync(
            "https://api.bilibili.com/x/v2/history/clear",
            new Dictionary<string, string>(),
            referer: "https://www.bilibili.com/account/history");
    }

    /// <summary>
    /// 批量把视频从**指定收藏夹**里移出。
    /// 接口: /x/v3/fav/resource/batch-del (POST, 注意是连字符不是斜杠)。
    ///
    /// `resources` 的格式是 `{内容id}:{内容类型}`, 成员之间用逗号分隔 ——
    /// 内容 id 是**稿件 avid**(不是 bvid, 也不需要 cid), 视频的 type 固定为 2。
    /// 一次请求可以塞多个, 所以"批量移出"不需要挨个调 deal 接口。
    /// </summary>
    public async Task<(bool ok, string? err)> BatchDelFavResourcesAsync(long mediaId, IEnumerable<long> aids)
    {
        if (mediaId <= 0) return (false, "缺少收藏夹 id");
        if (!SessionManager.Instance.HasLogin) return (false, "收藏需要登录");

        var res = string.Join(",", aids.Where(x => x > 0).Select(x => $"{x}:2"));
        if (res.Length == 0) return (false, "没有可移出的内容");

        var mid = SessionManager.Instance.Current.DedeUserID;
        return await PostFormAsync(
            "https://api.bilibili.com/x/v3/fav/resource/batch-del",
            new Dictionary<string, string>
            {
                ["resources"] = res,
                ["media_id"] = mediaId.ToString(),
                ["platform"] = "web"
            },
            referer: $"https://space.bilibili.com/{mid}/favlist?fid={mediaId}");
    }

    // ---------------------------------------------------------------- 云端收藏夹

    /// <summary>
    /// 获取当前登录用户的云端收藏夹列表。
    /// 接口: /x/v3/fav/folder/created/list-all —— 一次拿全(不分页), 返回 (ok, err, folders)
    /// </summary>
    public async Task<(bool ok, string? err, List<FavFolder>? folders)> GetFavFoldersAsync()
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "云端收藏需要登录", null);
            var mid = SessionManager.Instance.Current.DedeUserID;
            if (string.IsNullOrEmpty(mid)) return (false, "无法获取用户 mid", null);

            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/v3/fav/folder/created/list-all",
                new Dictionary<string, string>
                {
                    ["up_mid"] = mid,
                    ["web_location"] = "333.1387"
                },
                sign: true,
                referer: $"https://space.bilibili.com/{mid}/favlist");
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            var list = new List<FavFolder>();
            // data.list 是收藏夹数组; 部分账号返回 null 表示没有自建收藏夹
            if (data.Value.ValueKind == JsonValueKind.Object &&
                data.Value.TryGetProperty("list", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in arr.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    list.Add(ParseFavFolder(f));
                }
            }
            return (true, null, list);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// 获取某个云端收藏夹内的视频(分页)。
    /// 接口: /x/v3/fav/resource/list —— 需要 wbi 签名, 未登录时会被风控。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items, bool hasMore)>
        GetFavResourcesAsync(long mediaId, int pn = 1, int ps = 20)
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "云端收藏需要登录", null, false);
            await EnsureBuvidAsync();
            var mid = SessionManager.Instance.Current.DedeUserID;

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/v3/fav/resource/list",
                new Dictionary<string, string>
                {
                    ["media_id"] = mediaId.ToString(),
                    ["pn"] = pn.ToString(),
                    ["ps"] = ps.ToString(),
                    ["keyword"] = "",
                    ["order"] = "mtime",   // 按收藏时间倒序
                    ["type"] = "0",
                    ["tid"] = "0",
                    ["platform"] = "web",
                    ["web_location"] = "333.1387"
                },
                sign: true,
                referer: $"https://space.bilibili.com/{mid}/favlist?fid={mediaId}");
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null, false);

            var items = new List<VideoItem>();
            var hasMore = false;
            if (data.Value.ValueKind == JsonValueKind.Object)
            {
                hasMore = data.Value.TryGetProperty("has_more", out var hm) &&
                          hm.ValueKind == JsonValueKind.True;
                if (data.Value.TryGetProperty("medias", out var arr) &&
                    arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        if (m.ValueKind != JsonValueKind.Object) continue;
                        // 失效视频可能是 bvid 为空、attr != 0（如 9）或标题为“已失效视频” —— 跳过以免连播失败
                        var bvid = GetStr(m, "bvid");
                        var rawTitle = GetStr(m, "title").StripHtml();
                        var attr = GetIntSafe(m, "attr");
                        if (string.IsNullOrEmpty(bvid) || attr != 0 || rawTitle == "已失效视频") continue;
                        // 播放量藏在 cnt_info.play 里(upper 也可能为空, 用 upper.name 兜底)
                        var author = GetStr(m, "upper");
                        if (author.Length == 0) author = GetUpperName(m);
                        items.Add(new VideoItem
                        {
                            Bvid = bvid,
                            // 收藏夹条目里 aid 字段名是 "id"
                            Aid = GetLong(m, "id"),
                            Title = GetStr(m, "title").StripHtml(),
                            Cover = UrlUtil.Normalize(GetStr(m, "cover")),
                            Author = author,
                            // upper 是对象时拿它的 mid(upper 为纯字符串的老格式则取不到, 保持 0)
                            OwnerMid = GetNestedLong(m, "upper", "mid"),
                            Duration = VideoItem.FormatSeconds(GetInt(m, "duration")),
                            ViewCount = GetNestedLong(m, "cnt_info", "play"),
                            DanmakuCount = GetNestedLong(m, "cnt_info", "danmaku"),
                            Pubdate = GetLong(m, "pubtime")
                        });
                    }
                }
            }
            return (true, null, items, hasMore);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null, false);
        }
    }

    /// <summary>
    /// 查询"这个视频被收藏进了哪些收藏夹"。
    ///
    /// 接口必须用 **/x/v3/fav/folder/created/list-all**。
    /// 之前写成 /x/v3/fav/folder/created/list(没有 -all), 那个接口**不接受 rid 参数**,
    /// 带上它只会得到 -400「请求错误」—— 这就是"收藏状态获取失败: 请求错误"的根因。
    /// list-all 加上 rid 后, 每个收藏夹会多一个 fav_state 字段表示该视频是否在里面,
    /// 于是"是否已收藏"和"该往哪个夹放"一次拿到。
    /// </summary>
    public async Task<(bool ok, string? err, List<FavFolder>? folders)> GetVideoFavFoldersAsync(long aid)
    {
        try
        {
            if (aid <= 0) return (false, "缺少视频 aid", null);
            if (!SessionManager.Instance.HasLogin) return (false, "收藏需要登录", null);
            var mid = SessionManager.Instance.Current.DedeUserID;
            if (string.IsNullOrEmpty(mid)) return (false, "无法获取用户 mid", null);

            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/v3/fav/folder/created/list-all",
                new Dictionary<string, string>
                {
                    ["up_mid"] = mid,
                    ["type"] = "2",        // 2 = 视频稿件
                    ["rid"] = aid.ToString(),
                    ["web_location"] = "333.1387"
                },
                sign: true,
                referer: $"https://www.bilibili.com/video/");
            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null);

            var list = new List<FavFolder>();
            if (data.Value.ValueKind == JsonValueKind.Object &&
                data.Value.TryGetProperty("list", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in arr.EnumerateArray())
                {
                    if (f.ValueKind != JsonValueKind.Object) continue;
                    list.Add(ParseFavFolder(f));
                }
            }
            return (true, null, list);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    /// <summary>
    /// 收藏 / 取消收藏(现行 Web 端接口, 双端通用)。
    /// 接口: /x/v3/fav/resource/deal
    ///   rid          稿件 avid (**不是 bvid**)
    ///   type         固定 2(视频稿件)
    ///   add_media_ids 要加入的收藏夹 mlid, 多个用逗号分隔
    ///   del_media_ids 要移出的收藏夹 mlid, 多个用逗号分隔
    /// 已知业务码: 11201 已经收藏过了 / 11202 已经取消收藏了 —— 这两种对用户来说都是"目标已达成",
    /// 所以在上层当成成功处理, 不要弹红字报错。
    /// </summary>
    public async Task<(bool ok, string? err)> DealFavoriteAsync(
        long aid, IEnumerable<long>? addIds = null, IEnumerable<long>? delIds = null)
    {
        if (aid <= 0) return (false, "缺少视频 aid");
        if (!SessionManager.Instance.HasLogin) return (false, "收藏需要登录");

        var add = addIds == null ? "" : string.Join(",", addIds.Where(x => x > 0));
        var del = delIds == null ? "" : string.Join(",", delIds.Where(x => x > 0));
        if (add.Length == 0 && del.Length == 0) return (false, "未指定收藏夹");

        var mid = SessionManager.Instance.Current.DedeUserID;
        var ps = new Dictionary<string, string>
        {
            ["rid"] = aid.ToString(),
            ["type"] = "2",
            ["platform"] = "web"
        };
        if (add.Length > 0) ps["add_media_ids"] = add;
        if (del.Length > 0) ps["del_media_ids"] = del;

        var (code, msg) = await PostFormCodeAsync(
            "https://api.bilibili.com/x/v3/fav/resource/deal",
            ps,
            referer: $"https://space.bilibili.com/{mid}/favlist");

        // 11201/11202: "已经收藏过了 / 已经取消收藏了" —— 用户想要的状态本来就成立,
        // 属于幂等成功, 不该弹报错(重复点击时非常容易撞上这两个码)
        if (code is 0 or 11201 or 11202) return (true, null);
        return (false, msg);
    }

    private static string GetUpperName(JsonElement m)
        => m.TryGetProperty("upper", out var u) && u.ValueKind == JsonValueKind.Object
            ? GetStr(u, "name") : "";

    private static long GetNestedLong(JsonElement e, string objName, string propName)
        => e.TryGetProperty(objName, out var o) && o.ValueKind == JsonValueKind.Object
            ? GetLong(o, propName) : 0;

    // ---------------------------------------------------------------- 稍后再看

    /// <summary>
    /// 获取「稍后再看」列表。
    /// 接口: GET /x/v2/history/toview(需要登录 Cookie, 不需要 WBI 签名)。
    ///
    /// 返回形状实测有两种(服务端改过版): `data` 既可能是 `{count, list:[...]}`, 也可能是裸数组 ——
    /// 两种都接住, 免得某次灰度之后这里静默变成"空列表"。
    /// </summary>
    public async Task<(bool ok, string? err, List<VideoItem>? items, int count)> GetWatchLaterAsync()
    {
        try
        {
            if (!SessionManager.Instance.HasLogin) return (false, "稍后再看需要登录", null, 0);
            await EnsureBuvidAsync();

            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/v2/history/toview",
                null,
                sign: false,
                referer: "https://www.bilibili.com/watchlater/list");

            if (code != 0 || data == null)
                return (false, msg ?? $"请求失败 (code {code})", null, 0);

            var count = 0;
            JsonElement arr;
            if (data.Value.ValueKind == JsonValueKind.Array)
            {
                arr = data.Value;
                count = arr.GetArrayLength();
            }
            else if (data.Value.TryGetProperty("list", out var lst) && lst.ValueKind == JsonValueKind.Array)
            {
                arr = lst;
                count = GetInt(data.Value, "count");
                if (count <= 0) count = arr.GetArrayLength();
            }
            else
            {
                return (false, "接口返回结构不认识", null, 0);
            }

            var items = new List<VideoItem>();
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var bvid = GetStr(e, "bvid");
                if (string.IsNullOrEmpty(bvid)) continue;

                var cover = GetStr(e, "pic");
                string author = "";
                long ownerMid = 0;
                if (e.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.Object)
                {
                    author = GetStr(owner, "name");
                    ownerMid = GetLong(owner, "mid");
                }
                items.Add(new VideoItem
                {
                    Bvid = bvid,
                    Aid = GetLong(e, "aid"),
                    Title = GetStr(e, "title").StripHtml(),
                    Cover = UrlUtil.Normalize(cover),
                    Author = author,
                    OwnerMid = ownerMid,
                    Duration = VideoItem.FormatSeconds(GetInt(e, "duration")),
                    ViewCount = Math.Max(0, GetNestedLong(e, "stat", "view")),
                    DanmakuCount = Math.Max(0, GetNestedLong(e, "stat", "danmaku")),
                    Pubdate = GetLong(e, "add_at")
                });
            }
            return (true, null, items, count > 0 ? count : items.Count);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null, 0);
        }
    }

    /// <summary>
    /// 某条视频是否已在「稍后再看」里。
    ///
    /// 服务端没有"单条查询"的接口, 只能拉整个列表再找 —— 而列表可能有两百多条
    /// (实测某个账号 249 条), 每开一个视频都拉一遍太浪费。所以这里缓存一份 aid 集合,
    /// 60 秒内直接复用; 我们自己增删之后会立刻让缓存失效(见 InvalidateWatchLaterCache)。
    ///
    /// 返回 <c>ok=false</c> = **没查到**(未登录 / 请求失败) —— 调用方不要把 value 当成
    /// "不在列表里", 否则界面会显示一个错误的状态。2026-10-01 由 <c>Task&lt;bool?&gt;</c>
    /// 改为 (ok, err, value), 未登录/查询失败时 err 会说明是哪一种。
    /// </summary>
    public async Task<(bool ok, string? err, bool value)> IsInWatchLaterAsync(long aid)
    {
        if (aid <= 0) return (false, "参数不完整", false);
        if (!SessionManager.Instance.HasLogin) return (false, "未登录", false);

        var set = await GetWatchLaterAidSetAsync();
        if (set == null) return (false, "查询稍后再看失败", false);
        return (true, null, set.Contains(aid));
    }

    private HashSet<long>? _watchLaterAids;
    private DateTime _watchLaterFetchedAt = DateTime.MinValue;
    private readonly object _watchLaterGate = new();

    /// <summary>aid 集合的缓存有效期。列表本身刷新很慢(实测服务端写入后约 2s 才可见), 60 秒足够新。</summary>
    private static readonly TimeSpan WatchLaterCacheTtl = TimeSpan.FromSeconds(60);

    private async Task<HashSet<long>?> GetWatchLaterAidSetAsync()
    {
        lock (_watchLaterGate)
        {
            if (_watchLaterAids != null && DateTime.UtcNow - _watchLaterFetchedAt < WatchLaterCacheTtl)
                return _watchLaterAids;
        }

        var (ok, _, items, _) = await GetWatchLaterAsync();
        if (!ok || items == null) return null;   // 失败不缓存, 也不谎报状态

        var set = new HashSet<long>(items.Where(x => x.Aid > 0).Select(x => x.Aid));
        lock (_watchLaterGate)
        {
            _watchLaterAids = set;
            _watchLaterFetchedAt = DateTime.UtcNow;
        }
        return set;
    }

    /// <summary>本机刚改过稍后再看 —— 让 aid 缓存立刻失效, 否则按钮状态会停在旧值上。</summary>
    private void InvalidateWatchLaterCache()
    {
        lock (_watchLaterGate)
        {
            _watchLaterAids = null;
            _watchLaterFetchedAt = DateTime.MinValue;
        }
    }

    /// <summary>
    /// 加入「稍后再看」。
    /// 接口: POST /x/v2/history/toview/add, 参数只有 `aid`(稿件 avid)+ csrf。
    ///
    /// 幂等: 已经在列表里再调一次仍然返回 code 0(服务端不报错也不重复加),
    /// 所以调用方不需要先查一遍列表。
    /// </summary>
    public async Task<(bool ok, string? err)> AddWatchLaterAsync(long aid)
    {
        if (aid <= 0) return (false, "缺少视频 avid");
        if (!SessionManager.Instance.HasLogin) return (false, "稍后再看需要登录");

        var r = await PostFormAsync(
            "https://api.bilibili.com/x/v2/history/toview/add",
            new Dictionary<string, string> { ["aid"] = aid.ToString() },
            referer: "https://www.bilibili.com/");
        if (r.ok) InvalidateWatchLaterCache();
        return r;
    }

    /// <summary>
    /// 从「稍后再看」移除一条。
    /// 接口: POST /x/v2/history/toview/del, 参数 `aid` —— 注意同名的 `viewed=1` 是另一种语义
    /// ("清掉已经看完的"), 这里只做单条移除, 所以永远带 aid。
    /// </summary>
    public async Task<(bool ok, string? err)> RemoveWatchLaterAsync(long aid)
    {
        if (aid <= 0) return (false, "缺少视频 avid");
        if (!SessionManager.Instance.HasLogin) return (false, "稍后再看需要登录");

        var r = await PostFormAsync(
            "https://api.bilibili.com/x/v2/history/toview/del",
            new Dictionary<string, string> { ["aid"] = aid.ToString() },
            referer: "https://www.bilibili.com/watchlater/list");
        if (r.ok) InvalidateWatchLaterCache();
        return r;
    }

    /// <summary>
    /// 清空「稍后再看」。接口: POST /x/v2/history/toview/clear(只需要 csrf)。
    /// 服务端不可撤销, 调用方必须先确认。
    /// </summary>
    public async Task<(bool ok, string? err)> ClearWatchLaterAsync()
    {
        if (!SessionManager.Instance.HasLogin) return (false, "稍后再看需要登录");

        var r = await PostFormAsync(
            "https://api.bilibili.com/x/v2/history/toview/clear",
            new Dictionary<string, string>(),
            referer: "https://www.bilibili.com/watchlater/list");
        if (r.ok) InvalidateWatchLaterCache();
        return r;
    }

    // ---------------------------------------------------------------- 视频下载

    /// <summary>
    /// 取"可直接保存为单个 MP4 文件"的播放地址(durl 单流)。
    ///
    /// 为什么下载不用播放那套 DASH 地址:
    /// DASH 是音视频**分离**的两条流, 直接存下来会是"有画面没声音"的残缺文件,
    /// 要合并必须依赖 ffmpeg 做 remux —— 本项目不带 ffmpeg, 引入它会让安装包暴涨几十兆。
    /// durl 单流本身就是一个完整 MP4(音视频已封装在一起), 保存下来就能直接播,
    /// 代价是清晰度上限 720P。对"下载到本地看"这个场景, 能播 >> 高清晰度。
    /// </summary>
    public async Task<(bool ok, string? err, string? url, string? audioUrl)> GetDownloadUrlAsync(
        string bvid, long cid, int qn = 64)
    {
        try
        {
            if (string.IsNullOrEmpty(bvid) || cid <= 0) return (false, "参数不完整", null, null);
            await EnsureBuvidAsync();

            var ps = new Dictionary<string, string>
            {
                ["bvid"] = bvid,
                ["cid"] = cid.ToString(),
                ["qn"] = qn.ToString(),
                ["fnval"] = "1",      // 1 = durl 单流(音视频合一的 MP4)
                ["fnver"] = "0",
                ["fourk"] = "1",
                // ★ 不要带 platform=html5。FetchMuxedAsync 的实测结论(同接口、同 fnval=1):
                //   带上它一律返回 -404"啥都木有"。这里以前偏偏带了, 于是下载走的是一条
                //   已知跑不通的参数组合 —— 表现是"该视频没有可下载的单流地址"或 code -404,
                //   很容易被误判成"付费/大会员专属"。改接口参数前先看上面 FetchMuxedAsync 的说明。
                ["high_quality"] = "1"
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/wbi/playurl", ps, sign: true);
            if (code != 0 || data == null)
                return (false, msg ?? $"获取下载地址失败 (code {code})", null, null);

            if (data.Value.TryGetProperty("durl", out var durl) &&
                durl.ValueKind == JsonValueKind.Array && durl.GetArrayLength() > 0)
            {
                var url = GetStr(durl[0], "url");
                if (!string.IsNullOrEmpty(url)) return (true, null, url, null);
            }
            return (false, "该视频没有可下载的单流地址(可能是付费/大会员专属)", null, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null, null);
        }
    }

    // ---------------------------------------------------------------- 观看进度上报

    /// <summary>
    /// 上报观看进度到 B 站云端历史。
    ///
    /// 接口: /x/v2/history/report (POST 表单, 需 csrf)
    /// 参数: aid / cid / progress(秒) / type=3(投稿视频)
    ///
    /// 调用时机由播放器控制: 起播后节流上报 + 暂停/关闭时补报一次,
    /// 这样"用 BiliDesk 看过的视频"会出现在 App 与网页端的观看记录里。
    /// 未登录直接返回 ok=false, 不产生任何网络请求。
    ///
    /// ★ 2026-10-01 由 <c>Task&lt;bool&gt;</c> 改为 (ok, err): 上报是 fire-and-forget,
    ///   失败**绝不能影响播放**, 但原因仍要带出来 —— 以前"没登录"和"网络失败"都是同一个
    ///   false, 排查"我的视频没进观看记录"时无从下手。
    /// </summary>
    public async Task<(bool ok, string? err)> ReportHistoryAsync(long aid, long cid, long progressSeconds)
    {
        if (IncognitoService.Instance.IsActive) return (true, null);
        if (!SessionManager.Instance.HasLogin) return (false, "未登录");
        if (aid <= 0 || cid <= 0) return (false, "参数不完整");

        try
        {
            await EnsureBuvidAsync();
            var (ok, err) = await PostFormAsync(
                "https://api.bilibili.com/x/v2/history/report",
                new Dictionary<string, string>
                {
                    ["aid"] = aid.ToString(),
                    ["cid"] = cid.ToString(),
                    ["progress"] = Math.Max(0, progressSeconds).ToString(),
                    ["type"] = "3",
                    ["csrf"] = SessionManager.Instance.Current.BiliJct ?? ""
                },
                referer: "https://www.bilibili.com/");
            return (ok, err);
        }
        catch (Exception ex)
        {
            // 上报失败绝不能影响播放, 但记一笔便于排查
            CoreDiagnostics.ReportError(ex);
            return (false, "上报失败: " + ex.Message);
        }
    }

    // ---------------------------------------------------------------- 番剧 / 追番(PGC)
    //
    // ★ 这三个接口与项目里其余接口有一处关键差别: **必须是 www.bilibili.com 的 Referer**。
    //   PGC 是网页版播放器的后端, 对来源校验比 UGC 那套严; Referer 给成别的域会被拒。
    //   (GetJsonAsync 的默认 Referer 正好就是 www.bilibili.com, 但这里显式写出来 ——
    //    免得以后有人改全局默认值时顺手把这一处带崩。)

    /// <summary>
    /// 某个用户关注的番剧("我的追番")。
    ///
    /// 接口: /x/space/bangumi/follow/list —— type: 1 追番 / 2 追剧(电视剧、纪录片)。
    ///
    /// ★ 为什么不是网上常见的 /x/v2/follow/seasons 或 /pgc/season/follow/list:
    ///   那两条 2026-10-11 实测**已经 404**(带登录 Cookie 也一样), 这个才是活的。
    ///   候选是逐个探测出来的, 别再改回去。
    ///
    /// ★ 需要登录: 匿名访问私有设置的用户会拿到 53013。调用方应先判 <c>SessionManager.HasLogin</c>。
    /// </summary>
    public async Task<(bool ok, string? err, List<BangumiItem>? items)>
        GetMyBangumiAsync(long vmid, int pn = 1, int ps = 30)
    {
        if (vmid <= 0) return (false, "用户 ID 无效", null);
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/space/bangumi/follow/list",
                new Dictionary<string, string>
                {
                    ["vmid"] = vmid.ToString(),
                    ["pn"] = Math.Max(1, pn).ToString(),
                    ["ps"] = Math.Clamp(ps, 1, 100).ToString(),
                    ["type"] = "1" // 只要番剧; 追剧(影视)不在追番页里
                },
                referer: "https://www.bilibili.com/");

            if (code != 0 || data == null) return (false, msg ?? $"加载追番失败({code})", null);
            if (!data.Value.TryGetProperty("list", out var list) ||
                list.ValueKind != JsonValueKind.Array)
                return (true, null, new List<BangumiItem>());

            var items = new List<BangumiItem>();
            foreach (var el in list.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var item = ParseBangumiItem(el);
                if (item != null) items.Add(item);
            }
            return (true, null, items);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "加载追番失败: " + ex.Message, null);
        }
    }

    /// <summary>
    /// 番剧推荐 / 国创推荐(首页追番页那两栏)。
    ///
    /// 接口: /pgc/season/index/result —— 返回热门番剧列表, 不需要登录。
    ///
    /// ★★ 接口的 <c>season_type</c> 参数**实测不生效**: season_type=1 与 =4 返回的是同一批
    ///   (2026-10-11 实测两边 list 完全一致)。真正的分类在**返回项自己的 season_type 字段**里。
    ///   所以这里只请求一次, 由调用方按 <see cref="BangumiItem.SeasonType"/> 分栏 ——
    ///   分两次请求不但没效果, 还会让两栏内容重复。
    /// </summary>
    public async Task<(bool ok, string? err, List<BangumiItem>? items, bool hasNext)>
        GetBangumiRecommendAsync(int pn = 1, int ps = 25)
    {
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/pgc/season/index/result",
                new Dictionary<string, string>
                {
                    ["season_type"] = "1",
                    ["type"] = "0", // 0 = 综合热门(按 type 细分的那套分类不要)
                    ["page"] = Math.Max(1, pn).ToString(),
                    ["ps"] = Math.Clamp(ps, 1, 50).ToString()
                },
                referer: "https://www.bilibili.com/");

            if (code != 0 || data == null) return (false, msg ?? $"加载番剧推荐失败({code})", null, false);
            if (!data.Value.TryGetProperty("list", out var list) ||
                list.ValueKind != JsonValueKind.Array)
                return (true, null, new List<BangumiItem>(), false);

            var items = new List<BangumiItem>();
            foreach (var el in list.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var item = ParseBangumiItem(el);
                if (item != null) items.Add(item);
            }

            // has_next 缺省时按"这一页是不是读满了"兜底 —— 两个信号都拿不到就只能认为到底了,
            // 那只会少翻一页, 比无限翻下去安全。
            var hasNext = data.Value.TryGetProperty("has_next", out var hn)
                && hn.ValueKind == JsonValueKind.Number
                ? hn.GetInt32() == 1
                : items.Count >= Math.Clamp(ps, 1, 50);

            return (true, null, items, hasNext);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "加载番剧推荐失败: " + ex.Message, null, false);
        }
    }

    /// <summary>
    /// 番剧详情 + **选集列表**。
    ///
    /// 接口: /pgc/view/web/season —— 不需要登录(能拿到番剧的基本信息与分集表)。
    ///
    /// ★ 选集取的是**顶层 episodes**, 不是 section[].episodes:
    ///   顶层是"正片"列表, 顺序就是官方播放顺序; 而 section[] 里混着预告 / 特别花絮 / UP 杂谈,
    ///   凡人修仙传实测顶层 307 集、section 各项加起来却是 1130 集 ——
    ///   把它们串起来当"选集"会让用户从第 307 话一路翻到花絮区去。
    /// </summary>
    public async Task<(bool ok, string? err, BangumiDetail? data)>
        GetBangumiDetailAsync(long seasonId, bool episode = false)
    {
        if (seasonId <= 0) return (false, "番剧 ID 无效", null);
        try
        {
            // ★ payloadKey: "result" —— 这个接口把内容放在根级 result 下, 没有 data。
            //   照常取 data 会拿到 null, 而 code 是 0、message 是 success(接口完全正常)。
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/pgc/view/web/season",
                new Dictionary<string, string> { [episode ? "ep_id" : "season_id"] = seasonId.ToString() },
                referer: "https://www.bilibili.com/",
                payloadKey: "result");

            if (code != 0 || data == null) return (false, msg ?? $"加载番剧详情失败({code})", null);

            var res = data.Value;

            var detail = new BangumiDetail
            {
                SeasonId = seasonId,
                Title = GetStr(res, "title").StripHtml(),
                Cover = UrlUtil.Normalize(GetStr(res, "cover")),
                Subtitle = GetStr(res, "subtitle").StripHtml(),
                Evaluate = GetStr(res, "evaluate").StripHtml(),
                Renewal = GetStr(res, "renewal_time")
            };

            // 分类名在 show_season_type / type 上, 优先取能拿到名字的那个
            detail.SeasonTypeName = GetStr(res, "season_type_name").StripHtml();
            if (string.IsNullOrEmpty(detail.SeasonTypeName))
            {
                var st = TryObject(res, "show_season_type");
                detail.SeasonTypeName = st is { } s ? GetStr(s, "name").StripHtml() : "";
            }

            if (TryObject(res, "rating") is { } rating)
            {
                detail.Score = GetStr(rating, "score");
                detail.ScoreCount = GetLong(rating, "count");
            }
            if (TryObject(res, "stat") is { } stat)
                detail.FollowCount = GetLong(stat, "follow");

            if (res.TryGetProperty("areas", out var areas) && areas.ValueKind == JsonValueKind.Array)
            {
                var names = areas.EnumerateArray()
                    .Where(a => a.ValueKind == JsonValueKind.Object)
                    .Select(a => GetStr(a, "name"))
                    .Where(n => !string.IsNullOrEmpty(n))
                    .ToList();
                detail.Area = string.Join(" / ", names);
            }

            if (res.TryGetProperty("styles", out var styles) && styles.ValueKind == JsonValueKind.Array)
            {
                var names = styles.EnumerateArray()
                    .Where(a => a.ValueKind == JsonValueKind.Object)
                    .Select(a => GetStr(a, "name"))
                    .Where(n => !string.IsNullOrEmpty(n))
                    .ToList();
                detail.Styles = string.Join(" / ", names);
            }

            if (TryObject(res, "publish") is { } pub)
                detail.PublishDate = GetStr(pub, "pub_time_show");

            if (res.TryGetProperty("episodes", out var eps) && eps.ValueKind == JsonValueKind.Array)
            {
                foreach (var ep in eps.EnumerateArray())
                {
                    if (ep.ValueKind != JsonValueKind.Object) continue;
                    var parsed = ParseBangumiEpisode(ep);
                    // 没有 bvid 的条目播不了(预告条目常见), 直接丢掉而不是留一个点不动的行
                    if (parsed == null || string.IsNullOrEmpty(parsed.Bvid)) continue;
                    detail.Episodes.Add(parsed);
                }
            }

            return (true, null, detail);
        }
        catch (Exception ex)
        {
            CoreDiagnostics.ReportError(ex);
            return (false, "加载番剧详情失败: " + ex.Message, null);
        }
    }

    /// <summary>
    /// 解析一个番剧条目。
    ///
    /// 两个接口(追番 / 推荐)字段基本同名但**都不完整**, 各缺一块, 所以逐个兜底:
    ///   追番接口有 progress / subtitle / season_type_name, 但没有 score、index_show 藏在 new_ep;
    ///   推荐接口有 score / index_show, 但没有 progress。
    /// </summary>
    private static BangumiItem? ParseBangumiItem(JsonElement el)
    {
        var seasonId = GetLong(el, "season_id");
        if (seasonId <= 0) return null;

        var item = new BangumiItem
        {
            SeasonId = seasonId,
            MediaId = GetLong(el, "media_id"),
            Title = GetStr(el, "title").StripHtml(),
            Cover = UrlUtil.Normalize(GetStr(el, "cover")),
            Subtitle = GetStr(el, "subtitle").StripHtml(),
            SeasonType = GetInt(el, "season_type"),
            SeasonTypeName = GetStr(el, "season_type_name").StripHtml(),
            Badge = GetStr(el, "badge").StripHtml(),
            IsFinish = GetInt(el, "is_finish") == 1,
            Progress = GetStr(el, "progress").StripHtml(),
            Url = GetStr(el, "url")
        };

        // total_count 缺失时退回 new_ep 的集号(番外/剧场版给的是 0)
        item.TotalCount = GetInt(el, "total_count");
        if (item.TotalCount <= 0) item.TotalCount = GetInt(el, "formal_ep_count");
        // ★ 搜索接口(media_bangumi)把总集数叫 ep_size, 三个名字轮着来, 都试一遍
        if (item.TotalCount <= 0) item.TotalCount = GetInt(el, "ep_size");

        // 更新进度: 推荐接口直接给 index_show; 追番接口把它放在 new_ep 里
        item.IndexShow = GetStr(el, "index_show").StripHtml();
        if (string.IsNullOrEmpty(item.IndexShow) && TryObject(el, "new_ep") is { } nep)
            item.IndexShow = GetStr(nep, "index_show").StripHtml();

        if (string.IsNullOrEmpty(item.IndexShow) && item.TotalCount > 0)
            item.IndexShow = "全" + item.TotalCount + "话";

        // 角标底色: badge_info.bg_color(追番)/ badge_info.bg_color_night
        if (TryObject(el, "badge_info") is { } bi)
        {
            item.BadgeColor = GetStr(bi, "bg_color");
            if (string.IsNullOrEmpty(item.BadgeColor))
                item.BadgeColor = GetStr(bi, "bg_color_night");
            // 有些条目 badge 为空但 badge_info 里带着文字
            if (string.IsNullOrEmpty(item.Badge))
                item.Badge = GetStr(bi, "text").StripHtml();
        }

        if (TryObject(el, "stat") is { } st)
            item.FollowCount = GetLong(st, "follow");

        if (string.IsNullOrEmpty(item.Url))
            item.Url = $"https://www.bilibili.com/bangumi/play/ss{seasonId}";

        return item;
    }

    /// <summary>解析一集。注意 duration 是**毫秒**, 与 UGC 那边(秒)不一样。</summary>
    private static BangumiEpisode? ParseBangumiEpisode(JsonElement ep)
    {
        var epId = GetLong(ep, "ep_id");
        if (epId <= 0) epId = GetLong(ep, "id");
        if (epId <= 0) return null;

        var durationMs = GetLong(ep, "duration");
        return new BangumiEpisode
        {
            EpId = epId,
            Aid = GetLong(ep, "aid"),
            Cid = GetLong(ep, "cid"),
            Bvid = GetStr(ep, "bvid"),
            Title = GetStr(ep, "title"),
            LongTitle = GetStr(ep, "long_title").StripHtml(),
            Cover = UrlUtil.Normalize(GetStr(ep, "cover")),
            // 毫秒 → 秒, 四舍五入到整秒(播放器与卡片都按整秒显示)
            DurationSec = (int)Math.Round(durationMs / 1000.0),
            PubTime = GetLong(ep, "pub_time"),
            // status: 2/13 = 已播; 0 = 预告未播
            IsAired = GetInt(ep, "status") is 2 or 13
        };
    }

    // ---------------------------------------------------------------- CC / AI 字幕

    /// <summary>
    /// 读取视频的 CC / AI 字幕轨列表。
    /// 优先走 WBI 签名版 x/player/wbi/v2，失败时回退 x/player/v2。
    /// </summary>
    public async Task<List<SubtitleTrackInfo>> GetSubtitlesAsync(string bvid, long cid, CancellationToken ct = default)
    {
        var result = new List<SubtitleTrackInfo>();
        if (string.IsNullOrWhiteSpace(bvid) || cid <= 0) return result;

        var ps = new Dictionary<string, string>
        {
            ["bvid"] = bvid,
            ["cid"] = cid.ToString()
        };

        var (code, _, data) = await GetJsonAsync(
            "https://api.bilibili.com/x/player/wbi/v2",
            new Dictionary<string, string>(ps),
            sign: true,
            referer: $"https://www.bilibili.com/video/{bvid}/").ConfigureAwait(false);

        if (code != 0 || data is null)
        {
            (code, _, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/v2",
                ps,
                sign: false,
                referer: $"https://www.bilibili.com/video/{bvid}/").ConfigureAwait(false);
        }

        if (code != 0 || data is null) return result;
        if (TryObject(data.Value, "subtitle") is not { } subObj) return result;
        if (!subObj.TryGetProperty("subtitles", out var arr) || arr.ValueKind != JsonValueKind.Array) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var lan = GetStr(el, "lan").Trim();
            var label = GetStr(el, "lan_doc").Trim();
            var url = UrlUtil.Normalize(GetStr(el, "subtitle_url").Trim());
            if (string.IsNullOrEmpty(lan) || string.IsNullOrEmpty(url)) continue;
            if (!seen.Add(lan)) continue;
            var aiType = GetInt(el, "ai_type");
            bool isAi = aiType > 0 || lan.StartsWith("ai-", StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(label)) label = lan;
            result.Add(new SubtitleTrackInfo(lan, label, isAi, url));
        }
        return result;
    }

    /// <summary>获取视频分段章节（来自 /x/player/wbi/v2 的 view_points，不走旧版 /x/player/v2 防止串扰）。</summary>
    public async Task<List<VideoChapter>> GetChaptersAsync(string bvid, long cid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bvid) || cid <= 0) return new();
        var (code, _, data) = await GetJsonAsync(
            "https://api.bilibili.com/x/player/wbi/v2",
            new Dictionary<string, string> { ["bvid"] = bvid, ["cid"] = cid.ToString() },
            sign: true,
            referer: $"https://www.bilibili.com/video/{bvid}/").ConfigureAwait(false);
        if (code != 0 || data is null) return new();
        return ChapterParser.Parse(data.Value);
    }

    /// <summary>获取视频进度条悬停预览雪碧图（/x/player/videoshot?aid=&amp;cid=&amp;index=1）。</summary>
    public async Task<(bool ok, string? err, VideoShotInfo? info)> GetVideoShotAsync(long aid, long cid)
    {
        if (aid <= 0) return (false, "缺少视频 aid", null);
        var key = (aid, cid);
        if (_videoShotCache.TryGetValue(key, out var cached)) return (true, null, cached);
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/videoshot",
                new Dictionary<string, string>
                {
                    ["aid"] = aid.ToString(),
                    ["cid"] = cid.ToString(),
                    ["index"] = "1"
                });
            if (code != 0 || data is null) return (false, msg ?? "无视频快照", null);
            var d = data.Value;
            var urls = new List<string>();
            if (d.TryGetProperty("image", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in imgs.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.String) continue;
                    var u = VideoThumbnailMap.NormalizeSpriteUrl(it.GetString());
                    if (u.Length > 0) urls.Add(u);
                }
            }
            var rawIdx = new List<int>();
            if (d.TryGetProperty("index", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                    rawIdx.Add(it.ValueKind == JsonValueKind.Number && it.TryGetInt32(out var v) ? v : 0);
            }
            var info = new VideoShotInfo
            {
                ImageUrls = urls,
                IndexSeconds = VideoThumbnailMap.FrameTimestamps(rawIdx),
                XLen = GetIntSafe(d, "img_x_len"),
                YLen = GetIntSafe(d, "img_y_len"),
                XSize = GetIntSafe(d, "img_x_size"),
                YSize = GetIntSafe(d, "img_y_size")
            };
            if (!info.IsUsable) return (false, "无视频快照", null);
            if (_videoShotCache.Count >= 64) _videoShotCache.Clear();
            _videoShotCache[key] = info;
            return (true, null, info);
        }
        catch { return (false, "获取视频快照失败", null); }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, VideoShotInfo> _bvidShotCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按 BV 号获取视频卡片悬停预览雪碧图（静音帧预览，不打断当前播放声音）。</summary>
    public async Task<(bool ok, string? err, VideoShotInfo? info)> GetVideoShotByBvidAsync(string bvid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bvid)) return (false, "缺少 BV 号", null);
        if (_bvidShotCache.TryGetValue(bvid, out var cached)) return (true, null, cached);
        try
        {
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/player/videoshot",
                new Dictionary<string, string>
                {
                    ["bvid"] = bvid,
                    ["index"] = "1"
                }, ct: ct);
            if (code != 0 || data is null) return (false, msg ?? "无视频快照", null);
            var d = data.Value;
            var urls = new List<string>();
            if (d.TryGetProperty("image", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in imgs.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.String) continue;
                    var u = VideoThumbnailMap.NormalizeSpriteUrl(it.GetString());
                    if (u.Length > 0) urls.Add(u);
                }
            }
            var rawIdx = new List<int>();
            if (d.TryGetProperty("index", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                    rawIdx.Add(it.ValueKind == JsonValueKind.Number && it.TryGetInt32(out var v) ? v : 0);
            }
            var info = new VideoShotInfo
            {
                ImageUrls = urls,
                IndexSeconds = VideoThumbnailMap.FrameTimestamps(rawIdx),
                XLen = GetIntSafe(d, "img_x_len"),
                YLen = GetIntSafe(d, "img_y_len"),
                XSize = GetIntSafe(d, "img_x_size"),
                YSize = GetIntSafe(d, "img_y_size")
            };
            if (!info.IsUsable) return (false, "无视频快照", null);
            if (_bvidShotCache.Count >= 96) _bvidShotCache.Clear();
            _bvidShotCache[bvid] = info;
            return (true, null, info);
        }
        catch { return (false, "获取视频快照失败", null); }
    }

    /// <summary>下载并解析 B 站 BCC 字幕 JSON。</summary>
    public async Task<List<SubtitleCue>> DownloadSubtitleCuesAsync(string subtitleUrl, CancellationToken ct = default)
    {
        var cues = new List<SubtitleCue>();
        var url = UrlUtil.Normalize(subtitleUrl);
        if (string.IsNullOrWhiteSpace(url)) return cues;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return cues;

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        byte[] bytes;
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException { StatusCode: null } or AuthenticationException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException("字幕服务器（aisubtitle.hdslb.com）TLS 连接被重置，请检查网络或代理分流规则（建议将该域名走代理）", ex);
        }
        using var doc = JsonDocument.Parse(bytes);
        if (!doc.RootElement.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Array) return cues;

        foreach (var item in body.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            double from = item.TryGetProperty("from", out var f) && f.TryGetDouble(out var fv) ? fv : -1;
            double to = item.TryGetProperty("to", out var t) && t.TryGetDouble(out var tv) ? tv : -1;
            var content = GetStr(item, "content").Trim();
            if (from < 0 || to <= from || string.IsNullOrEmpty(content)) continue;
            cues.Add(new SubtitleCue(from, to, content));
        }
        cues.Sort((a, b) => a.from.CompareTo(b.from));
        return cues;
    }

    // ---------------------------------------------------------------- 搜索联想词

    public async Task<(bool ok, string? err, List<string>? items)> GetSearchSuggestionsAsync(string term, CancellationToken ct = default)
    {
        var q = (term ?? "").Trim();
        if (string.IsNullOrEmpty(q) || q.Length > 60) return (true, null, new List<string>());
        try
        {
            await EnsureBuvidAsync();
            var ps = new Dictionary<string, string>
            {
                ["term"] = q,
                ["highlight"] = "0",
                ["spmid"] = "333.1365",
                ["web_location"] = "333.1365"
            };
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/suggest", ps,
                sign: true, referer: "https://search.bilibili.com/", ct: ct);

            if (ct.IsCancellationRequested) return (false, "已取消", null);
            if (code != 0 || data == null)
            {
                var psBare = new Dictionary<string, string>
                {
                    ["term"] = q,
                    ["highlight"] = "0",
                    ["spmid"] = "333.1365",
                    ["web_location"] = "333.1365"
                };
                (code, msg, data) = await GetJsonAsync(
                    "https://api.bilibili.com/x/web-interface/suggest", psBare,
                    referer: "https://search.bilibili.com/", ct: ct);
                if (code != 0 || data == null)
                    return (false, msg ?? "获取联想词失败", null);
            }

            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (data.Value.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("tag", out var tags) && tags.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tags.EnumerateArray())
                {
                    if (tag.ValueKind != JsonValueKind.Object) continue;
                    var raw = GetStr(tag, "term");
                    if (string.IsNullOrWhiteSpace(raw)) raw = GetStr(tag, "value");
                    var clean = raw.StripHtml().Trim();
                    if (clean.Length > 0 && seen.Add(clean))
                    {
                        list.Add(clean);
                        if (list.Count >= 10) break;
                    }
                }
            }
            return (true, null, list);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    // ---------------------------------------------------------------- UP 主卡片统计（粉丝/获赞）

    public async Task<(bool ok, string? err, long follower, long likes)> GetUpCardStatsAsync(long mid)
    {
        if (mid <= 0) return (false, "mid 无效", 0, 0);
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/web-interface/card",
                new Dictionary<string, string> { ["mid"] = mid.ToString() },
                referer: $"https://space.bilibili.com/{mid}/");
            if (code != 0 || data == null)
                return (false, msg ?? "获取 UP 主统计失败", 0, 0);

            var d = data.Value;
            return (true, null, GetLong(d, "follower"), GetLong(d, "like_num"));
        }
        catch (Exception ex)
        {
            return (false, ex.Message, 0, 0);
        }
    }

    // ---------------------------------------------------------------- 专栏阅读 / 合集 / 空间专栏列表

    private readonly Dictionary<string, ArticleDocument> _articleDocCache = new();
    private readonly object _articleDocCacheLock = new();
    private const int ArticleDocCacheMax = 20;

    public async Task<(bool ok, string? err, ArticleDocument? article)> GetArticleAsync(string articleId)
    {
        if (string.IsNullOrWhiteSpace(articleId)) return (false, "缺少专栏 id", null);
        articleId = articleId.Trim();
        if (articleId.StartsWith("cv", StringComparison.OrdinalIgnoreCase)) articleId = articleId[2..];

        lock (_articleDocCacheLock)
        {
            if (_articleDocCache.TryGetValue(articleId, out var cached))
                return (true, null, cached);
        }

        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/article/view",
                new Dictionary<string, string> { ["id"] = articleId },
                sign: false, allowRetry: false,
                referer: $"https://www.bilibili.com/read/cv{articleId}/");

            if (code is -352 or -509)
            {
                await Task.Delay(1200);
                (code, msg, data) = await GetJsonAsync(
                    "https://api.bilibili.com/x/article/view",
                    new Dictionary<string, string> { ["id"] = articleId },
                    sign: true, allowRetry: false,
                    referer: $"https://www.bilibili.com/read/cv{articleId}/");
            }

            if (code != 0 || data == null)
            {
                var detail = code switch
                {
                    -352 => "专栏请求过于频繁(B站限流)，请稍后再试",
                    -509 => "专栏正文加载过于频繁，请稍后再试",
                    -404 => "专栏不存在或已被删除",
                    _ => msg ?? $"获取专栏失败 (code {code})",
                };
                return (false, detail, null);
            }

            var article = ArticleParser.ParseDocument(data.Value);
            if (article == null) return (false, "专栏正文结构异常", null);

            lock (_articleDocCacheLock)
            {
                if (_articleDocCache.Count >= ArticleDocCacheMax) _articleDocCache.Clear();
                _articleDocCache[articleId] = article;
            }
            return (true, null, article);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    public async Task<(bool ok, string? err, ArticleStats? stats)> GetArticleStatsAsync(string cvId)
    {
        if (string.IsNullOrWhiteSpace(cvId)) return (false, "缺少专栏 id", null);
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/article/viewinfo",
                new Dictionary<string, string>
                {
                    ["id"] = cvId,
                    ["mobi_app"] = "pc",
                    ["from"] = "web",
                    ["gaia_source"] = "main_web"
                },
                referer: $"https://www.bilibili.com/read/cv{cvId}/");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取专栏统计失败 (code {code})", null);
            return (true, null, ArticleParser.ParseStats(data.Value));
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    public async Task<(bool ok, string? err)> SetArticleFavoriteAsync(string cvId, bool favorite)
    {
        if (string.IsNullOrWhiteSpace(cvId)) return (false, "缺少专栏 id");
        return await PostFormAsync(
            favorite
                ? "https://api.bilibili.com/x/article/favorites/add"
                : "https://api.bilibili.com/x/article/favorites/del",
            new Dictionary<string, string> { ["id"] = cvId },
            referer: $"https://www.bilibili.com/read/cv{cvId}/");
    }

    public async Task<(bool ok, string? err)> ReportArticleHistoryAsync(string cvId)
    {
        if (IncognitoService.Instance.IsActive) return (true, null);
        if (!SessionManager.Instance.HasLogin || string.IsNullOrWhiteSpace(cvId)) return (false, "未登录");
        try
        {
            await EnsureBuvidAsync();
            return await PostFormAsync(
                "https://api.bilibili.com/x/v2/history/report",
                new Dictionary<string, string>
                {
                    ["aid"] = cvId,
                    ["type"] = "5",
                    ["csrf"] = SessionManager.Instance.Current.BiliJct ?? ""
                },
                referer: "https://www.bilibili.com/");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<(bool ok, string? err, ArticleCollection? collection)> GetArticleCollectionAsync(long collectionId)
    {
        if (collectionId <= 0) return (false, "缺少文集 id", null);
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/article/list/web/articles",
                new Dictionary<string, string>
                {
                    ["id"] = collectionId.ToString(),
                    ["web_location"] = "333.1400"
                },
                referer: "https://www.bilibili.com/read/");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取文集失败 (code {code})", null);
            var collection = ArticleParser.ParseCollection(data.Value, collectionId);
            return collection == null ? (false, "文集结构异常", null) : (true, null, collection);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    public async Task<(bool ok, string? err, List<ArticleCollectionEntry>? items, int total)> GetSpaceArticlesAsync(long mid, int pn = 1, int ps = 30)
    {
        if (mid <= 0) return (false, "UP 主 ID 无效", null, 0);
        try
        {
            await EnsureBuvidAsync();
            var (code, msg, data) = await GetJsonAsync(
                "https://api.bilibili.com/x/space/article",
                new Dictionary<string, string>
                {
                    ["mid"] = mid.ToString(),
                    ["pn"] = Math.Max(1, pn).ToString(),
                    ["ps"] = Math.Clamp(ps, 1, 30).ToString()
                },
                referer: $"https://space.bilibili.com/{mid}/article");
            if (code != 0 || data == null)
                return (false, msg ?? $"获取专栏列表失败 (code {code})", null, 0);

            var items = new List<ArticleCollectionEntry>();
            int total = data.Value.TryGetProperty("count", out var cnt) && cnt.TryGetInt32(out var cv) ? cv : 0;
            if (data.Value.TryGetProperty("articles", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    string id = e.TryGetProperty("id", out var idEl)
                        ? (idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64().ToString() : (idEl.GetString() ?? ""))
                        : "";
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    string cover = UrlUtil.Normalize(GetStr(e, "banner_url"));
                    if (string.IsNullOrEmpty(cover) && e.TryGetProperty("image_urls", out var imgs) &&
                        imgs.ValueKind == JsonValueKind.Array && imgs.GetArrayLength() > 0)
                        cover = UrlUtil.Normalize(imgs[0].GetString() ?? "");
                    long views = 0;
                    if (e.TryGetProperty("stats", out var st) && st.ValueKind == JsonValueKind.Object)
                        views = GetLong(st, "view");
                    items.Add(new ArticleCollectionEntry
                    {
                        ArticleId = id,
                        Title = WebUtility.HtmlDecode(GetStr(e, "title")).Trim(),
                        Summary = WebUtility.HtmlDecode(GetStr(e, "summary")).Trim(),
                        Cover = cover,
                        Views = views,
                        Pubdate = GetLong(e, "publish_time"),
                    });
                }
            }
            return (true, null, items, total);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null, 0);
        }
    }
}

/// <summary>字符串工具扩展</summary>
public static class StringExtensions
{
    /// <summary>去除搜索标题里的高亮标签</summary>
    public static string StripHtml(this string s)
        => string.IsNullOrEmpty(s)
            ? s
            : s.Replace("<em class=\"keyword\">", "").Replace("</em>", "");
}
