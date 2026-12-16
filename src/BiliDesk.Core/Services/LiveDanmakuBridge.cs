using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BiliDesk.Helpers;
using BiliDesk.Models;

namespace BiliDesk.Services;

public sealed record LiveEmoteInfo(
    string key,
    string url,
    int width = 0,
    int height = 0,
    bool isSticker = false);

public sealed record LiveSuperChatItem(
    long id,
    string userName,
    string userFace,
    string message,
    int price,
    long startTime,
    long endTime,
    int duration,
    string bgColor,
    string bgBottomColor,
    string? medalName = null,
    int medalLevel = 0,
    uint medalColor = 0);

public sealed record LiveDanmakuItem(
    long id,
    string text,
    int mode,
    uint color,
    string? userName = null,
    string? medalName = null,
    int medalLevel = 0,
    uint medalColor = 0,
    bool isSuperChat = false,
    int superChatPrice = 0,
    string? stickerUrl = null,
    int stickerWidth = 0,
    int stickerHeight = 0,
    Dictionary<string, LiveEmoteInfo>? emotes = null,
    string? userFace = null,
    string? scBgColor = null,
    string? scBgBottomColor = null);

public sealed record LiveRoomSnapshot(
    long roomId,
    string anchorName,
    string anchorFace,
    string areaName,
    string roomTitle,
    long liveStartTime,
    string watchedText);

public sealed record LiveDanmakuBatch(
    long nextSeq,
    bool connected,
    string status,
    List<LiveDanmakuItem> items,
    DanmakuOptions options,
    LiveRoomSnapshot? room = null,
    List<LiveSuperChatItem>? superChats = null);

/// <summary>
/// Connects to Bilibili's live danmaku WebSocket (protover 3 / Brotli + Zlib)
/// and serves filtered real-time captions to BiliDeskPlayer over loopback HTTP long-poll.
/// </summary>
public sealed class LiveDanmakuBridge : IDisposable
{
    private readonly ApiClient api;
    private readonly long roomId;
    private long realRoomId;
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource cancel = new();
    private readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly object gate = new();
    private readonly Queue<LiveDanmakuItem> buffer = new();
    private TaskCompletionSource<bool> signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long seq;
    private volatile bool connected;
    private volatile string statusMessage = "正在连接直播弹幕…";
    private LiveRoomSnapshot? roomSnapshot;
    private readonly List<LiveSuperChatItem> activeSuperChats = new();
    private List<ApiClient.LiveEmoticonPackage>? cachedEmoticonPackages;
    private Dictionary<string, LiveEmoteInfo> fallbackInlineEmotes = new(StringComparer.Ordinal);
    private Dictionary<string, LiveEmoteInfo> fallbackStickersByUnique = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, LiveEmoteInfo> fallbackStickersByText = new(StringComparer.Ordinal);
    private bool disposed;

    public string Url { get; }
    public string Token => token;

    public LiveDanmakuBridge(ApiClient api, long roomId)
    {
        this.api = api;
        this.roomId = roomId;
        this.realRoomId = roomId;
        for (int attempt = 0; ; attempt++)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Clear();
            listener.Prefixes.Add(Url);
            try { listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 5) { }
        }
        _ = Task.Run(AcceptLoopAsync);
        _ = Task.Run(WebSocketLoopAsync);
    }

    public PlaybackDescriptor Attach(PlaybackDescriptor descriptor) =>
        descriptor with
        {
            danmakuAvailable = true,
            danmakuEnabled = SettingsStore.Instance.DanmakuEnabled,
            liveDanmakuUrl = Url,
            liveDanmakuToken = token
        };

    private async Task AcceptLoopAsync()
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                var getCtx = listener.GetContextAsync();
                _ = getCtx.ContinueWith(_ => { }, TaskContinuationOptions.OnlyOnFaulted);
                var context = await getCtx.WaitAsync(cancel.Token);
                _ = Task.Run(() => HandleHttpAsync(context));
            }
            catch { break; }
        }
    }

    private async Task HandleHttpAsync(HttpListenerContext context)
    {
        var req = context.Request;
        var res = context.Response;
        try
        {
            if (req.Headers["Authorization"] != "Bearer " + token)
            {
                res.StatusCode = 403;
                await WriteJsonAsync(res, new { error = "未授权的本地请求" });
                return;
            }
            if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/live-danmaku")
            {
                long after = 0;
                var rawAfter = req.QueryString["after"];
                if (!string.IsNullOrEmpty(rawAfter)) long.TryParse(rawAfter, out after);

                var (items, nextSeq, waitTask) = DequeueSince(after);
                if (items.Count == 0 && !cancel.IsCancellationRequested)
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token, timeout.Token);
                        await waitTask.WaitAsync(linked.Token);
                    }
                    catch { /* timeout or cancelled */ }
                    (items, nextSeq, _) = DequeueSince(after);
                }

                LiveRoomSnapshot? snap;
                List<LiveSuperChatItem> scSnapshot;
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                lock (gate)
                {
                    snap = roomSnapshot;
                    activeSuperChats.RemoveAll(sc => sc.endTime <= nowUnix);
                    scSnapshot = activeSuperChats.ToList();
                }
                await WriteJsonAsync(res, new LiveDanmakuBatch(nextSeq, connected, statusMessage, items, CurrentOptions(), snap, scSnapshot));
                return;
            }
            if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/live-danmaku/emoticons")
            {
                List<ApiClient.LiveEmoticonPackage>? pkgs;
                lock (gate) { pkgs = cachedEmoticonPackages; }
                if (pkgs is null)
                {
                    var targetRoom = Volatile.Read(ref realRoomId);
                    var (ok, err, fetched) = await api.GetLiveEmoticonsAsync(targetRoom);
                    if (!ok || fetched is null)
                    {
                        await WriteJsonAsync(res, new { ok = false, error = err ?? "获取直播表情失败", packages = Array.Empty<object>() });
                        return;
                    }
                    CacheEmoticonPackages(fetched);
                    pkgs = fetched;
                }
                await WriteJsonAsync(res, new { ok = true, packages = pkgs });
                return;
            }
            if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/live-danmaku/playinfo")
            {
                int qn = 0;
                var rawQn = req.QueryString["qn"];
                if (!string.IsNullOrEmpty(rawQn)) int.TryParse(rawQn, out qn);
                var targetRoom = Volatile.Read(ref realRoomId);
                var (ok, err, info) = await api.GetLivePlayInfoAsync(targetRoom, qn);
                if (!ok || info is null)
                {
                    await WriteJsonAsync(res, new { ok = false, error = err ?? "获取直播画质/线路失败" });
                    return;
                }
                await WriteJsonAsync(res, new
                {
                    ok = true,
                    url = info.Url,
                    actualQn = info.ActualQn,
                    qualities = info.Qualities.Select(q => new { qn = q.qn, label = q.label }).ToArray(),
                    lines = info.Lines.ToArray()
                });
                return;
            }
            if (req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/live-danmaku/settings")
            {
                if (req.ContentLength64 > 4096)
                {
                    res.StatusCode = 400;
                    await WriteJsonAsync(res, new { ok = false, error = "弹幕设置请求长度错误" });
                    return;
                }
                using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
                var rawBody = await reader.ReadToEndAsync(cancel.Token);
                using var doc = JsonDocument.Parse(rawBody);
                var root = doc.RootElement;
                var s = SettingsStore.Instance;
                if (root.TryGetProperty("enabled", out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False) s.DanmakuEnabled = el.GetBoolean();
                if (root.TryGetProperty("areaPercent", out var ap) && ap.TryGetInt32(out var apv)) s.DanmakuAreaPercent = Math.Clamp(apv, 25, 100);
                if (root.TryGetProperty("opacityPercent", out var op) && op.TryGetInt32(out var opv)) s.DanmakuOpacityPercent = Math.Clamp(opv, 20, 100);
                if (root.TryGetProperty("fontScalePercent", out var fs) && fs.TryGetInt32(out var fsv)) s.DanmakuFontScalePercent = Math.Clamp(fsv, 50, 300);
                if (root.TryGetProperty("speedLevel", out var sp) && sp.TryGetInt32(out var spv)) s.DanmakuSpeedLevel = Math.Clamp(spv, 0, 4);
                if (root.TryGetProperty("textEffect", out var effect) && effect.ValueKind == JsonValueKind.String &&
                    effect.GetString() is string keyEffect && keyEffect is "heavy_ink" or "outline" or "shadow" or "none")
                    s.DanmakuTextEffect = keyEffect;
                if (root.TryGetProperty("pillBackground", out var pill) && pill.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    s.DanmakuPillBackground = pill.GetBoolean();
                if (root.TryGetProperty("colorful", out var cl) && cl.ValueKind is JsonValueKind.True or JsonValueKind.False) s.DanmakuColorful = cl.GetBoolean();
                s.SaveDebounced();
                s.NotifyDanmakuChanged();
                await WriteJsonAsync(res, new { ok = true, options = CurrentOptions() });
                return;
            }
            if (req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/live-danmaku/send")
            {
                using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
                var rawBody = await reader.ReadToEndAsync(cancel.Token);
                using var doc = JsonDocument.Parse(rawBody);
                var root = doc.RootElement;
                var text = root.TryGetProperty("text", out var tEl) ? tEl.GetString() ?? "" : "";
                int mode = root.TryGetProperty("mode", out var mEl) && mEl.ValueKind == JsonValueKind.Number ? mEl.GetInt32() : 1;
                uint color = root.TryGetProperty("color", out var cEl) && cEl.ValueKind == JsonValueKind.Number ? cEl.GetUInt32() : 0xFFFFFFu;
                int dmType = root.TryGetProperty("dmType", out var dtEl) && dtEl.ValueKind == JsonValueKind.Number ? dtEl.GetInt32() : 0;
                var targetRoom = Volatile.Read(ref realRoomId);
                var (ok, err) = await api.SendLiveDanmakuAsync(targetRoom, text, mode, color, dmType);
                if (!ok)
                {
                    res.StatusCode = 400;
                    await WriteJsonAsync(res, new { ok = false, error = err ?? "发送失败" });
                    return;
                }
                await WriteJsonAsync(res, new { ok = true });
                return;
            }
            res.StatusCode = 404;
            await WriteJsonAsync(res, new { error = "未知接口" });
        }
        catch (Exception ex)
        {
            try { res.StatusCode = 500; await WriteJsonAsync(res, new { error = ex.Message }); }
            catch { }
        }
    }

    private (List<LiveDanmakuItem> items, long nextSeq, Task<bool> waitTask) DequeueSince(long after)
    {
        lock (gate)
        {
            var list = new List<LiveDanmakuItem>();
            foreach (var item in buffer)
            {
                if (item.id > after) list.Add(item);
            }
            return (list, seq, signal.Task);
        }
    }

    private static DanmakuOptions CurrentOptions()
    {
        var s = SettingsStore.Instance;
        return new(
            Math.Clamp(s.DanmakuAreaPercent, 25, 100),
            Math.Clamp(s.DanmakuOpacityPercent, 20, 100),
            Math.Clamp(s.DanmakuFontScalePercent, 50, 300),
            Math.Clamp(s.DanmakuSpeedLevel, 0, 4),
            s.DanmakuColorful, s.DanmakuTextEffect, s.DanmakuPillBackground);
    }

    private void Enqueue(
        string text,
        int mode,
        uint color,
        string? userName = null,
        string? medalName = null,
        int medalLevel = 0,
        uint medalColor = 0,
        bool isSuperChat = false,
        int superChatPrice = 0,
        string? stickerUrl = null,
        int stickerWidth = 0,
        int stickerHeight = 0,
        Dictionary<string, LiveEmoteInfo>? emotes = null,
        string? userFace = null,
        string? scBgColor = null,
        string? scBgBottomColor = null)
    {
        bool hasSticker = !string.IsNullOrWhiteSpace(stickerUrl);
        if (!hasSticker && string.IsNullOrWhiteSpace(text)) return;
        var safeText = string.IsNullOrWhiteSpace(text) ? "[表情]" : text;
        if (safeText.Length > 300) return;
        var s = SettingsStore.Instance;
        if (mode is not (1 or 2 or 3 or 4 or 5 or 6)) mode = 1;
        if (!isSuperChat)
        {
            if (mode is 1 or 2 or 3 or 6 && !s.DanmakuFilterScroll) return;
            if (mode is 4 or 5 && !s.DanmakuFilterFixed) return;
            if (color != 0xFFFFFF && !s.DanmakuFilterColorful) return;
            if (!hasSticker && IsBlocked(safeText, s)) return;
        }
        uint finalColor = (isSuperChat || s.DanmakuColorful) ? (color & 0xFFFFFFu) : 0xFFFFFFu;

        lock (gate)
        {
            var item = new LiveDanmakuItem(
                ++seq,
                safeText,
                mode,
                finalColor,
                userName,
                medalName,
                medalLevel,
                medalColor & 0xFFFFFFu,
                isSuperChat,
                superChatPrice,
                hasSticker ? stickerUrl : null,
                stickerWidth,
                stickerHeight,
                emotes is { Count: > 0 } ? emotes : null,
                string.IsNullOrWhiteSpace(userFace) ? null : userFace,
                string.IsNullOrWhiteSpace(scBgColor) ? null : scBgColor,
                string.IsNullOrWhiteSpace(scBgBottomColor) ? null : scBgBottomColor);
            buffer.Enqueue(item);
            while (buffer.Count > 300) buffer.Dequeue();
            var prev = signal;
            signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult(true);
        }
    }

    private void CacheEmoticonPackages(List<ApiClient.LiveEmoticonPackage> packages)
    {
        var inlineMap = new Dictionary<string, LiveEmoteInfo>(StringComparer.Ordinal);
        var stickerByUnique = new Dictionary<string, LiveEmoteInfo>(StringComparer.OrdinalIgnoreCase);
        var stickerByText = new Dictionary<string, LiveEmoteInfo>(StringComparer.Ordinal);
        foreach (var pkg in packages)
        {
            foreach (var item in pkg.items)
            {
                if (string.IsNullOrWhiteSpace(item.url)) continue;
                var info = new LiveEmoteInfo(item.emoji, item.url, item.width, item.height, item.isSticker);
                if (item.isSticker)
                {
                    if (!string.IsNullOrWhiteSpace(item.unique))
                        stickerByUnique[item.unique] = info;
                    if (!string.IsNullOrWhiteSpace(item.emoji))
                        stickerByText[item.emoji] = info;
                }
                else if (!string.IsNullOrWhiteSpace(item.emoji))
                {
                    inlineMap[item.emoji] = info;
                }
            }
        }
        lock (gate)
        {
            cachedEmoticonPackages = packages;
            fallbackInlineEmotes = inlineMap;
            fallbackStickersByUnique = stickerByUnique;
            fallbackStickersByText = stickerByText;
        }
    }

    private async Task PreloadEmoticonsAsync(long targetRoomId)
    {
        try
        {
            var (ok, _, pkgs) = await api.GetLiveEmoticonsAsync(targetRoomId);
            if (ok && pkgs is not null) CacheEmoticonPackages(pkgs);
        }
        catch { }
    }

    private async Task LoadInitialSuperChatsAsync(long targetRoomId)
    {
        try
        {
            var (ok, list) = await api.GetLiveSuperChatsAsync(targetRoomId);
            if (!ok || list.Count == 0) return;
            long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            lock (gate)
            {
                foreach (var sc in list)
                {
                    if (sc.endTime <= nowUnix) continue;
                    activeSuperChats.RemoveAll(existing => existing.id == sc.id);
                    activeSuperChats.Add(sc);
                }
                activeSuperChats.Sort((a, b) => b.startTime.CompareTo(a.startTime));
                while (activeSuperChats.Count > 50) activeSuperChats.RemoveAt(activeSuperChats.Count - 1);
            }
            NotifyStateChanged();
        }
        catch { }
    }

    private async Task RefreshRoomMetaAsync(long targetRoomId)
    {
        try
        {
            var (ok, meta) = await api.GetLiveRoomInfoAsync(targetRoomId);
            if (!ok || meta is null) return;
            lock (gate)
            {
                roomSnapshot = new LiveRoomSnapshot(
                    meta.RoomId,
                    meta.AnchorName,
                    NormalizeHttpsUrl(meta.AnchorFace),
                    meta.AreaName,
                    meta.RoomTitle,
                    meta.LiveStartTime,
                    meta.WatchedText);
                var prev = signal;
                signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                prev.TrySetResult(true);
            }
        }
        catch { }
    }

    private static bool IsBlocked(string text, AppSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.DanmakuBlockKeywords)) return false;
        foreach (var raw in s.DanmakuBlockKeywords.Split(new[] { '\n', '\r', ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var rule = raw.Trim();
            if (rule.Length == 0) continue;
            if (rule.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
            {
                try { if (Regex.IsMatch(text, rule[3..], RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(50))) return true; }
                catch { }
            }
            else if (text.Contains(rule, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private void NotifyStateChanged()
    {
        lock (gate)
        {
            var prev = signal;
            signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult(true);
        }
    }

    private async Task WebSocketLoopAsync()
    {
        int backoffSec = 2;
        int hostIndex = 0;
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                statusMessage = "正在获取直播弹幕节点…";
                var (ok, err, info) = await api.GetLiveDanmuInfoAsync(roomId);
                if (!ok || info is null || info.Hosts.Count == 0)
                {
                    connected = false;
                    statusMessage = err ?? "获取直播弹幕节点失败";
                    NotifyStateChanged();
                    AppLogger.Warn("LiveDanmaku", $"getDanmuInfo failed roomId={roomId}: {statusMessage}");
                    await Task.Delay(TimeSpan.FromSeconds(backoffSec), cancel.Token);
                    backoffSec = Math.Min(15, backoffSec * 2);
                    continue;
                }

                Volatile.Write(ref realRoomId, info.RealRoomId);
                _ = RefreshRoomMetaAsync(info.RealRoomId);
                _ = PreloadEmoticonsAsync(info.RealRoomId);
                _ = LoadInitialSuperChatsAsync(info.RealRoomId);
                var host = info.Hosts[hostIndex % info.Hosts.Count];
                hostIndex++;
                var uri = new Uri($"wss://{host.Host}:{host.WssPort}/sub");

                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("User-Agent", HttpDefaults.UserAgent);
                ws.Options.SetRequestHeader("Origin", "https://live.bilibili.com");
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);

                statusMessage = "正在连接直播弹幕…";
                await ws.ConnectAsync(uri, cancel.Token);

                long uid = long.TryParse(SessionManager.Instance.Current.DedeUserID, out var parsedUid) ? parsedUid : 0;
                string buvid = SessionManager.Instance.Current.Buvid3 ?? "";
                var authObj = new
                {
                    uid,
                    roomid = info.RealRoomId,
                    protover = 3,
                    buvid,
                    platform = "web",
                    type = 2,
                    key = info.Token
                };
                var authBytes = EncodePacket(7, 1, JsonSerializer.SerializeToUtf8Bytes(authObj));
                await ws.SendAsync(authBytes, WebSocketMessageType.Binary, true, cancel.Token);

                connected = true;
                backoffSec = 2;
                statusMessage = "直播弹幕已连接";
                NotifyStateChanged();
                AppLogger.Info("LiveDanmaku", $"WS connected room={info.RealRoomId} host={host.Host} uid={uid} hasBuvid={!string.IsNullOrEmpty(buvid)} hasToken={!string.IsNullOrEmpty(info.Token)}");

                using var sessionCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                var hbTask = HeartbeatLoopAsync(ws, sessionCancel.Token);
                try
                {
                    await ReceiveLoopAsync(ws, sessionCancel.Token);
                }
                finally
                {
                    sessionCancel.Cancel();
                    try { await hbTask; } catch { }
                    connected = false;
                    NotifyStateChanged();
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                connected = false;
                statusMessage = "直播弹幕重连中：" + ex.Message;
                NotifyStateChanged();
                AppLogger.Warn("LiveDanmaku", $"WS reconnect roomId={roomId}: {ex.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSec), cancel.Token); }
                catch { break; }
                backoffSec = Math.Min(15, backoffSec * 2);
            }
        }
    }

    private static async Task HeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var hb = EncodePacket(2, 1, Encoding.UTF8.GetBytes("[object Object]"));
        await Task.Delay(TimeSpan.FromSeconds(1), ct);
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            await ws.SendAsync(hb, WebSocketMessageType.Binary, true, ct);
            await Task.Delay(TimeSpan.FromSeconds(28), ct);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var chunk = new byte[16384];
        using var message = new MemoryStream();
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(chunk, ct);
                if (result.MessageType == WebSocketMessageType.Close) return;
                if (result.Count > 0 && message.Length + result.Count <= 4 * 1024 * 1024)
                    message.Write(chunk, 0, result.Count);
            } while (!result.EndOfMessage);

            if (message.Length >= 16)
                ParsePackets(message.GetBuffer().AsSpan(0, (int)message.Length), depth: 0);
        }
    }

    private void ParsePackets(ReadOnlySpan<byte> data, int depth)
    {
        if (depth > 3) return;
        int offset = 0;
        while (offset + 16 <= data.Length)
        {
            int packetLen = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4));
            short headerLen = BinaryPrimitives.ReadInt16BigEndian(data.Slice(offset + 4, 2));
            short protoVer = BinaryPrimitives.ReadInt16BigEndian(data.Slice(offset + 6, 2));
            int op = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset + 8, 4));
            if (packetLen < headerLen || headerLen < 16 || offset + packetLen > data.Length) break;

            var body = data.Slice(offset + headerLen, packetLen - headerLen);
            if (protoVer == 2)
            {
                var inflated = DecompressZlib(body);
                if (inflated is not null) ParsePackets(inflated, depth + 1);
            }
            else if (protoVer == 3)
            {
                var inflated = DecompressBrotli(body);
                if (inflated is not null) ParsePackets(inflated, depth + 1);
            }
            else if (op == 8 && body.Length > 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(body.ToArray());
                    if (doc.RootElement.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number)
                    {
                        int authCode = codeEl.GetInt32();
                        if (authCode != 0)
                        {
                            AppLogger.Warn("LiveDanmaku", $"WS auth rejected room={realRoomId} code={authCode}");
                            throw new InvalidOperationException($"弹幕认证失败 ({authCode})");
                        }
                    }
                }
                catch (InvalidOperationException) { throw; }
                catch { }
            }
            else if (op == 5 && protoVer == 0 && body.Length > 0)
            {
                ParseCommandJson(body);
            }
            offset += packetLen;
        }
    }

    private void ParseCommandJson(ReadOnlySpan<byte> utf8)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8.ToArray());
            var root = doc.RootElement;
            if (!root.TryGetProperty("cmd", out var cmdEl) || cmdEl.ValueKind != JsonValueKind.String) return;
            var cmd = cmdEl.GetString() ?? "";

            if (cmd == "DANMU_MSG" || cmd.StartsWith("DANMU_MSG:", StringComparison.Ordinal))
            {
                if (!root.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Array || info.GetArrayLength() < 2)
                    return;
                var rawText = info[1].ValueKind == JsonValueKind.String ? info[1].GetString() : null;
                var text = rawText?.Trim() ?? "";

                int mode = 1;
                uint color = 0xFFFFFFu;
                bool isEmoticonMode = false;
                string? stickerUrl = null;
                int stickerWidth = 0;
                int stickerHeight = 0;
                string? emoticonUnique = null;
                Dictionary<string, LiveEmoteInfo>? emotes = null;

                if (info[0].ValueKind == JsonValueKind.Array)
                {
                    var meta = info[0];
                    int metaLen = meta.GetArrayLength();
                    if (metaLen > 1 && meta[1].ValueKind == JsonValueKind.Number)
                        mode = meta[1].GetInt32();
                    if (metaLen > 3 && meta[3].ValueKind == JsonValueKind.Number)
                        color = meta[3].GetUInt32();
                    if (metaLen > 12 && meta[12].ValueKind == JsonValueKind.Number && meta[12].GetInt32() == 1)
                        isEmoticonMode = true;

                    // info[0][13]: Big live sticker object (or JSON-encoded object string)
                    if (metaLen > 13)
                    {
                        TryExtractStickerObject(meta[13], ref stickerUrl, ref stickerWidth, ref stickerHeight, ref emoticonUnique);
                        if (!string.IsNullOrEmpty(stickerUrl)) isEmoticonMode = true;
                    }

                    // info[0][15].extra: JSON-encoded string (or object) carrying dm_type, emoticon_unique, and inline emots map
                    if (metaLen > 15 && meta[15].ValueKind == JsonValueKind.Object && meta[15].TryGetProperty("extra", out var extraEl))
                    {
                        TryExtractExtraEmotes(extraEl, ref isEmoticonMode, ref emoticonUnique, ref emotes);
                    }
                }

                // Fallback promotion & room-pack resolution when Bilibili omits URL in DANMU_MSG
                if (isEmoticonMode && string.IsNullOrEmpty(stickerUrl))
                {
                    if (emotes is { Count: > 0 })
                    {
                        LiveEmoteInfo? matched = null;
                        if (!string.IsNullOrEmpty(text) && emotes.TryGetValue(text, out var byText))
                            matched = byText;
                        else if (emotes.Count == 1)
                            matched = emotes.Values.First();
                        if (matched is not null)
                        {
                            stickerUrl = matched.url;
                            stickerWidth = matched.width;
                            stickerHeight = matched.height;
                        }
                    }
                    if (string.IsNullOrEmpty(stickerUrl))
                    {
                        LiveEmoteInfo? fallback = null;
                        lock (gate)
                        {
                            if (!string.IsNullOrEmpty(emoticonUnique))
                                fallbackStickersByUnique.TryGetValue(emoticonUnique, out fallback);
                            if (fallback is null && !string.IsNullOrEmpty(text))
                                fallbackStickersByText.TryGetValue(text, out fallback);
                        }
                        if (fallback is not null)
                        {
                            stickerUrl = fallback.url;
                            stickerWidth = fallback.width;
                            stickerHeight = fallback.height;
                        }
                    }
                }
                else if (string.IsNullOrEmpty(stickerUrl) && (emotes is null || emotes.Count == 0) && text.Contains('['))
                {
                    // Fallback match inline [xxx] tokens against room's preloaded emote pack
                    Dictionary<string, LiveEmoteInfo> snapshotMap;
                    lock (gate) { snapshotMap = fallbackInlineEmotes; }
                    if (snapshotMap.Count > 0)
                    {
                        foreach (var kv in snapshotMap)
                        {
                            if (text.Contains(kv.Key, StringComparison.Ordinal))
                            {
                                emotes ??= new Dictionary<string, LiveEmoteInfo>(StringComparer.Ordinal);
                                emotes[kv.Key] = kv.Value;
                            }
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(stickerUrl)) return;

                string? userName = null;
                if (info.GetArrayLength() > 2 && info[2].ValueKind == JsonValueKind.Array && info[2].GetArrayLength() > 1 && info[2][1].ValueKind == JsonValueKind.String)
                    userName = info[2][1].GetString();

                string? medalName = null;
                int medalLevel = 0;
                uint medalColor = 0;
                if (info.GetArrayLength() > 3 && info[3].ValueKind == JsonValueKind.Array && info[3].GetArrayLength() >= 2)
                {
                    if (info[3][0].ValueKind == JsonValueKind.Number) medalLevel = info[3][0].GetInt32();
                    if (info[3][1].ValueKind == JsonValueKind.String) medalName = info[3][1].GetString();
                    if (info[3].GetArrayLength() > 4 && info[3][4].ValueKind == JsonValueKind.Number) medalColor = info[3][4].GetUInt32();
                }

                Enqueue(
                    text,
                    mode,
                    color,
                    userName,
                    medalName,
                    medalLevel,
                    medalColor,
                    stickerUrl: stickerUrl,
                    stickerWidth: stickerWidth,
                    stickerHeight: stickerHeight,
                    emotes: emotes);
            }
            else if ((cmd == "SUPER_CHAT_MESSAGE" || cmd == "SUPER_CHAT_MESSAGE_JPN") && root.TryGetProperty("data", out var scData) && scData.ValueKind == JsonValueKind.Object)
            {
                long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var sc = ParseSuperChatElement(scData, nowUnix);
                if (sc is not null)
                {
                    lock (gate)
                    {
                        activeSuperChats.RemoveAll(existing => existing.id == sc.id);
                        activeSuperChats.Insert(0, sc);
                        activeSuperChats.RemoveAll(existing => existing.endTime <= nowUnix);
                        while (activeSuperChats.Count > 50) activeSuperChats.RemoveAt(activeSuperChats.Count - 1);
                    }
                    Enqueue(
                        sc.message,
                        5,
                        0xFFD54Fu,
                        sc.userName,
                        sc.medalName,
                        sc.medalLevel,
                        sc.medalColor,
                        isSuperChat: true,
                        superChatPrice: sc.price,
                        userFace: sc.userFace,
                        scBgColor: sc.bgColor,
                        scBgBottomColor: sc.bgBottomColor);
                }
            }
            else if (cmd == "SUPER_CHAT_MESSAGE_DELETE" && root.TryGetProperty("data", out var delData) && delData.ValueKind == JsonValueKind.Object)
            {
                if (delData.TryGetProperty("ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                {
                    var removeSet = new HashSet<long>();
                    foreach (var idEl in idsEl.EnumerateArray())
                    {
                        if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt64(out var idVal))
                            removeSet.Add(idVal);
                    }
                    if (removeSet.Count > 0)
                    {
                        bool removed;
                        lock (gate) { removed = activeSuperChats.RemoveAll(sc => removeSet.Contains(sc.id)) > 0; }
                        if (removed) NotifyStateChanged();
                    }
                }
            }
            else if (cmd == "WATCHED_CHANGE" && root.TryGetProperty("data", out var wd) && wd.ValueKind == JsonValueKind.Object)
            {
                string? watched = null;
                if (wd.TryGetProperty("text_large", out var tl) && tl.ValueKind == JsonValueKind.String) watched = tl.GetString();
                else if (wd.TryGetProperty("text_small", out var ts) && ts.ValueKind == JsonValueKind.String) watched = ts.GetString();
                if (!string.IsNullOrWhiteSpace(watched))
                {
                    lock (gate)
                    {
                        if (roomSnapshot is not null && roomSnapshot.watchedText != watched)
                            roomSnapshot = roomSnapshot with { watchedText = watched };
                    }
                }
            }
        }
        catch { /* ignore malformed command frames */ }
    }

    internal static LiveSuperChatItem? ParseSuperChatElement(JsonElement scData, long nowUnix)
    {
        if (!scData.TryGetProperty("message", out var msgEl) || msgEl.ValueKind != JsonValueKind.String)
            return null;
        var text = msgEl.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;

        long id = 0;
        if (scData.TryGetProperty("id", out var idEl))
        {
            if (idEl.ValueKind == JsonValueKind.Number) idEl.TryGetInt64(out id);
            else if (idEl.ValueKind == JsonValueKind.String) long.TryParse(idEl.GetString(), out id);
        }
        int price = scData.TryGetProperty("price", out var pr) && pr.ValueKind == JsonValueKind.Number ? pr.GetInt32() : 0;
        int duration = scData.TryGetProperty("time", out var tm) && tm.ValueKind == JsonValueKind.Number ? tm.GetInt32() : 60;
        if (duration <= 0) duration = 60;
        long startTime = scData.TryGetProperty("start_time", out var st) && st.ValueKind == JsonValueKind.Number && st.TryGetInt64(out var stv) && stv > 0 ? stv : nowUnix;
        long endTime = scData.TryGetProperty("end_time", out var et) && et.ValueKind == JsonValueKind.Number && et.TryGetInt64(out var etv) && etv > 0 ? etv : (startTime + duration);
        if (id <= 0) id = (startTime << 16) ^ (uint)text.GetHashCode();

        string userName = "";
        string userFace = "";
        if (scData.TryGetProperty("user_info", out var ui) && ui.ValueKind == JsonValueKind.Object)
        {
            if (ui.TryGetProperty("uname", out var un) && un.ValueKind == JsonValueKind.String)
                userName = un.GetString() ?? "";
            if (ui.TryGetProperty("face", out var fc) && fc.ValueKind == JsonValueKind.String)
                userFace = NormalizeHttpsUrl(fc.GetString());
        }

        string? medalName = null;
        int medalLevel = 0;
        uint medalColor = 0;
        if (scData.TryGetProperty("medal_info", out var mi) && mi.ValueKind == JsonValueKind.Object)
        {
            if (mi.TryGetProperty("medal_name", out var mn) && mn.ValueKind == JsonValueKind.String) medalName = mn.GetString();
            if (mi.TryGetProperty("medal_level", out var ml) && ml.ValueKind == JsonValueKind.Number) medalLevel = ml.GetInt32();
            if (mi.TryGetProperty("medal_color", out var mc) && mc.ValueKind == JsonValueKind.String)
            {
                var hex = mc.GetString()?.TrimStart('#');
                if (!string.IsNullOrEmpty(hex)) uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out medalColor);
            }
        }

        string bgColor = scData.TryGetProperty("background_color", out var bgEl) && bgEl.ValueKind == JsonValueKind.String
            ? (bgEl.GetString() ?? "") : "";
        string bgBottomColor = scData.TryGetProperty("background_bottom_color", out var bgbEl) && bgbEl.ValueKind == JsonValueKind.String
            ? (bgbEl.GetString() ?? "") : "";

        return new LiveSuperChatItem(
            id,
            userName,
            userFace,
            text,
            price,
            startTime,
            endTime,
            duration,
            bgColor,
            bgBottomColor,
            medalName,
            medalLevel,
            medalColor & 0xFFFFFFu);
    }

    private static string NormalizeHttpsUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim();
        if (s.StartsWith("//", StringComparison.Ordinal)) return "https:" + s;
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "https://" + s[7..];
        return s;
    }

    private static void TryExtractStickerObject(
        JsonElement el,
        ref string? stickerUrl,
        ref int stickerWidth,
        ref int stickerHeight,
        ref string? emoticonUnique)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            ReadStickerFields(el, ref stickerUrl, ref stickerWidth, ref stickerHeight, ref emoticonUnique);
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            var raw = el.GetString();
            if (!string.IsNullOrWhiteSpace(raw) && raw.Length > 2 && raw[0] == '{')
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        ReadStickerFields(doc.RootElement, ref stickerUrl, ref stickerWidth, ref stickerHeight, ref emoticonUnique);
                }
                catch { }
            }
        }
    }

    private static void ReadStickerFields(
        JsonElement obj,
        ref string? stickerUrl,
        ref int stickerWidth,
        ref int stickerHeight,
        ref string? emoticonUnique)
    {
        if (obj.TryGetProperty("url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
        {
            var url = NormalizeHttpsUrl(urlEl.GetString());
            if (!string.IsNullOrEmpty(url))
            {
                stickerUrl = url;
                if (obj.TryGetProperty("width", out var wEl) && wEl.ValueKind == JsonValueKind.Number)
                    stickerWidth = wEl.GetInt32();
                if (obj.TryGetProperty("height", out var hEl) && hEl.ValueKind == JsonValueKind.Number)
                    stickerHeight = hEl.GetInt32();
            }
        }
        if (string.IsNullOrEmpty(emoticonUnique) && obj.TryGetProperty("emoticon_unique", out var uqEl) && uqEl.ValueKind == JsonValueKind.String)
        {
            var uq = uqEl.GetString();
            if (!string.IsNullOrWhiteSpace(uq)) emoticonUnique = uq;
        }
    }

    private static void TryExtractExtraEmotes(
        JsonElement extraEl,
        ref bool isEmoticonMode,
        ref string? emoticonUnique,
        ref Dictionary<string, LiveEmoteInfo>? emotes)
    {
        if (extraEl.ValueKind == JsonValueKind.Object)
        {
            ReadExtraObject(extraEl, ref isEmoticonMode, ref emoticonUnique, ref emotes);
        }
        else if (extraEl.ValueKind == JsonValueKind.String)
        {
            var raw = extraEl.GetString();
            if (!string.IsNullOrWhiteSpace(raw) && raw.Length > 2 && raw[0] == '{')
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                        ReadExtraObject(doc.RootElement, ref isEmoticonMode, ref emoticonUnique, ref emotes);
                }
                catch { }
            }
        }
    }

    private static void ReadExtraObject(
        JsonElement obj,
        ref bool isEmoticonMode,
        ref string? emoticonUnique,
        ref Dictionary<string, LiveEmoteInfo>? emotes)
    {
        if (obj.TryGetProperty("dm_type", out var dtEl) && dtEl.ValueKind == JsonValueKind.Number && dtEl.GetInt32() == 1)
            isEmoticonMode = true;
        if (string.IsNullOrEmpty(emoticonUnique) && obj.TryGetProperty("emoticon_unique", out var uqEl) && uqEl.ValueKind == JsonValueKind.String)
        {
            var uq = uqEl.GetString();
            if (!string.IsNullOrWhiteSpace(uq)) emoticonUnique = uq;
        }
        if (obj.TryGetProperty("emots", out var emotsEl) && emotsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in emotsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                var val = prop.Value;
                if (!val.TryGetProperty("url", out var urlEl) || urlEl.ValueKind != JsonValueKind.String) continue;
                var url = NormalizeHttpsUrl(urlEl.GetString());
                if (string.IsNullOrEmpty(url)) continue;
                int w = val.TryGetProperty("width", out var wEl) && wEl.ValueKind == JsonValueKind.Number ? wEl.GetInt32() : 0;
                int h = val.TryGetProperty("height", out var hEl) && hEl.ValueKind == JsonValueKind.Number ? hEl.GetInt32() : 0;
                bool bulge = val.TryGetProperty("bulge_display", out var bEl) && bEl.ValueKind == JsonValueKind.Number && bEl.GetInt32() == 1;
                emotes ??= new Dictionary<string, LiveEmoteInfo>(StringComparer.Ordinal);
                emotes[prop.Name] = new LiveEmoteInfo(prop.Name, url, w, h, bulge);
            }
        }
    }

    private static byte[] EncodePacket(int op, short protoVer, byte[] body)
    {
        int total = 16 + body.Length;
        var packet = new byte[total];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), total);
        BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(4, 2), 16);
        BinaryPrimitives.WriteInt16BigEndian(packet.AsSpan(6, 2), protoVer);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8, 4), op);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(12, 4), 1);
        Buffer.BlockCopy(body, 0, packet, 16, body.Length);
        return packet;
    }

    private static byte[]? DecompressZlib(ReadOnlySpan<byte> compressed)
    {
        try
        {
            using var input = new MemoryStream(compressed.ToArray());
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            return ReadBounded(zlib, 4 * 1024 * 1024);
        }
        catch { return null; }
    }

    private static byte[]? DecompressBrotli(ReadOnlySpan<byte> compressed)
    {
        try
        {
            using var input = new MemoryStream(compressed.ToArray());
            using var brotli = new BrotliStream(input, CompressionMode.Decompress);
            return ReadBounded(brotli, 4 * 1024 * 1024);
        }
        catch { return null; }
    }

    private static byte[] ReadBounded(Stream stream, int maxBytes)
    {
        using var output = new MemoryStream();
        var buf = new byte[8192];
        int read;
        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
        {
            if (output.Length + read > maxBytes) break;
            output.Write(buf, 0, read);
        }
        return output.ToArray();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        cancel.Cancel();
        lock (gate) { signal.TrySetResult(false); }
        try { listener.Close(); } catch { }
        cancel.Dispose();
    }
}
