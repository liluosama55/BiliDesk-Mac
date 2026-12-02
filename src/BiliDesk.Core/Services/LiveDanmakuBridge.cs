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

public sealed record LiveDanmakuItem(long id, string text, int mode, uint color);
public sealed record LiveDanmakuBatch(long nextSeq, bool connected, string status, List<LiveDanmakuItem> items, DanmakuOptions options);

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
                var context = await listener.GetContextAsync().WaitAsync(cancel.Token);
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

                await WriteJsonAsync(res, new LiveDanmakuBatch(nextSeq, connected, statusMessage, items, CurrentOptions()));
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
                var targetRoom = Volatile.Read(ref realRoomId);
                var (ok, err) = await api.SendLiveDanmakuAsync(targetRoom, text, mode, color);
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
            s.DanmakuColorful);
    }

    private void Enqueue(string text, int mode, uint color)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 300) return;
        var s = SettingsStore.Instance;
        if (mode is not (1 or 2 or 3 or 4 or 5 or 6)) mode = 1;
        if (mode is 1 or 2 or 3 or 6 && !s.DanmakuFilterScroll) return;
        if (mode is 4 or 5 && !s.DanmakuFilterFixed) return;
        if (color != 0xFFFFFF && !s.DanmakuFilterColorful) return;
        if (IsBlocked(text, s)) return;
        uint finalColor = s.DanmakuColorful ? (color & 0xFFFFFFu) : 0xFFFFFFu;

        lock (gate)
        {
            var item = new LiveDanmakuItem(++seq, text, mode, finalColor);
            buffer.Enqueue(item);
            while (buffer.Count > 300) buffer.Dequeue();
            var prev = signal;
            signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            prev.TrySetResult(true);
        }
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
                    await Task.Delay(TimeSpan.FromSeconds(backoffSec), cancel.Token);
                    backoffSec = Math.Min(15, backoffSec * 2);
                    continue;
                }

                Volatile.Write(ref realRoomId, info.RealRoomId);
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
                try { await Task.Delay(TimeSpan.FromSeconds(backoffSec), cancel.Token); }
                catch { break; }
                backoffSec = Math.Min(15, backoffSec * 2);
            }
        }
    }

    private static async Task HeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var hb = EncodePacket(2, 1, Encoding.UTF8.GetBytes("[object Object]"));
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            await Task.Delay(TimeSpan.FromSeconds(28), ct);
            if (ws.State != WebSocketState.Open) break;
            await ws.SendAsync(hb, WebSocketMessageType.Binary, true, ct);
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
                var text = info[1].ValueKind == JsonValueKind.String ? info[1].GetString() : null;
                if (string.IsNullOrWhiteSpace(text)) return;

                int mode = 1;
                uint color = 0xFFFFFFu;
                if (info[0].ValueKind == JsonValueKind.Array)
                {
                    if (info[0].GetArrayLength() > 1 && info[0][1].ValueKind == JsonValueKind.Number)
                        mode = info[0][1].GetInt32();
                    if (info[0].GetArrayLength() > 3 && info[0][3].ValueKind == JsonValueKind.Number)
                        color = info[0][3].GetUInt32();
                }
                Enqueue(text.Trim(), mode, color);
            }
            else if (cmd == "SUPER_CHAT_MESSAGE" && root.TryGetProperty("data", out var scData) && scData.ValueKind == JsonValueKind.Object)
            {
                if (scData.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String)
                {
                    var text = msgEl.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                        Enqueue("[SC] " + text, 5, 0xFFD54Fu);
                }
            }
        }
        catch { /* ignore malformed command frames */ }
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
