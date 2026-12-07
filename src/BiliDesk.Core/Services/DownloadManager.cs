using System.Collections.Concurrent;
using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

public sealed record DownloadEntry(string Id, string Bvid, long Cid, string Title, int Quality, string Root,
    string State = "等待", long Received = 0, long Total = 0, bool HasAudio = false,
    bool ExactQuality = false, int ActualQuality = 0, string? Error = null, string? ExportPath = null, string? CoverUrl = null);

/// <summary>Private metadata contains IDs and local paths only, never signed URLs or cookies.</summary>
public sealed class DownloadManager
{
    private readonly object gate = new();
    private readonly List<DownloadEntry> entries = new();
    private readonly ConcurrentDictionary<string,CancellationTokenSource> running = new();
    private readonly SemaphoreSlim slots = new(2);
    private readonly Func<DownloadEntry,Task<PlaybackDescriptor>> resolve;
    private readonly HttpClient http;
    private readonly string store;
    public event Action? Changed;
    public DownloadManager(Func<DownloadEntry,Task<PlaybackDescriptor>> resolve, HttpClient? http = null, string? store = null)
    {
        this.resolve = resolve; this.http = http ?? new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.None, PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxConnectionsPerServer = 16 }) { Timeout = Timeout.InfiniteTimeSpan }; this.store = store ?? Path.Combine(AppPaths.DataDir,"downloads.json");
        if (File.Exists(this.store)) try {
            var saved = JsonSerializer.Deserialize<List<DownloadEntry>>(File.ReadAllText(this.store)) ?? new();
            foreach (var item in saved.Where(x => Guid.TryParseExact(x.Id,"N",out _) && Path.IsPathFullyQualified(x.Root)))
                entries.Add(item with { State = item.State == "已完成" && File.Exists(Path.Combine(item.Root,item.Id,"video.mp4")) ? "已完成" : "已中断" });
        } catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
    }
    public static async Task<IReadOnlyList<PlaybackQuality>> GetQualitiesAsync(ApiClient api, string bvid, long cid)
    {
        var r = await api.GetPlayUrlAsync(bvid, cid, QualityPreference.HighestQn, forDownload: true);
        if (!r.ok || string.IsNullOrWhiteSpace(r.url) || r.actualQn <= 0)
            throw new InvalidOperationException("当前没有可下载的完整视频，请检查登录状态或稍后重试。");
        // durl's advertised qualities are not guaranteed to contain a complete single-file source.
        if (r.remux is null) return new[] { new PlaybackQuality(r.actualQn, ApiClient.QnToLabel(r.actualQn)) };
        return r.qualities.Select(q => new PlaybackQuality(q.qn, q.label)).ToArray();
    }

    public static DownloadManager ForApi(ApiClient api) => new(async entry => {
        var r = await api.GetPlayUrlAsync(entry.Bvid,entry.Cid,entry.Quality,forDownload: true);
        if (!r.ok || string.IsNullOrWhiteSpace(r.url)) throw new DownloadUnavailableException("当前没有可下载的完整视频，请检查登录状态后重试。");
        return new PlaybackDescriptor(entry.Title,r.url,r.audioUrl,"https://www.bilibili.com/",Helpers.HttpDefaults.UserAgent,qualityQn:r.actualQn,backupUrls:r.backups);
    });

    private sealed class DownloadUnavailableException(string message) : Exception(message);
    public List<DownloadEntry> Snapshot() { lock (gate) return entries.ToList(); }
    private void Save() { lock (gate) PrivateFile.WriteAllText(store,JsonSerializer.Serialize(entries)); }
    private void Update(string id,Func<DownloadEntry,DownloadEntry> change,bool save = false)
    {
        lock (gate) { int at = entries.FindIndex(x => x.Id == id); if (at < 0) return; entries[at] = change(entries[at]); if (save) Save(); }
        Changed?.Invoke();
    }
    public string Add(string bvid,long cid,string title,int quality,bool exactQuality = false,string? coverUrl = null)
    {
        if (cid <= 0 || string.IsNullOrWhiteSpace(bvid)) throw new ArgumentException("缺少视频或分P编号");
        if (exactQuality && quality <= 0) throw new ArgumentException("请指定下载画质");
        string id = Guid.NewGuid().ToString("N"), root = Path.Combine(AppPaths.DownloadDir,"BiliDesk");
        lock (gate) { entries.Insert(0,new(id,bvid,cid,title,quality,root,ExactQuality:exactQuality,CoverUrl:coverUrl)); Save(); }
        Retry(id); return id;
    }
    public bool IsRunning(string id) => running.ContainsKey(id);
    public int ActiveCount => running.Count;
    public void Retry(string id)
    {
        var entry = Snapshot().FirstOrDefault(x => x.Id == id); if (entry is null || entry.State == "已完成") return;
        var cancel = new CancellationTokenSource(); if (!running.TryAdd(id,cancel)) { cancel.Dispose(); return; }
        _ = Task.Run(() => Run(entry,cancel));
    }
    public void Cancel(string id) { if (running.TryGetValue(id,out var cancel)) cancel.Cancel(); }
    public void CancelAll() { foreach (var cancel in running.Values) cancel.Cancel(); }
    public void RemoveRecord(string id)
    {
        if (running.ContainsKey(id)) throw new InvalidOperationException("请先取消任务，等待状态更新后移除记录");
        lock (gate) { entries.RemoveAll(x => x.Id == id); Save(); } Changed?.Invoke();
    }
    public string Folder(DownloadEntry entry) => Path.Combine(entry.Root,entry.Id);
    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) || c == '/' || c == ':' ? '_' : c).ToArray()).Trim();
        if (cleaned.Length > 100) cleaned = cleaned[..100].TrimEnd();
        return string.IsNullOrWhiteSpace(cleaned) ? "BiliDesk_Video" : cleaned;
    }
    public PlaybackDescriptor Offline(DownloadEntry entry)
    {
        string dir = Folder(entry), video = Path.Combine(dir,"video.mp4"), audio = Path.Combine(dir,"audio.m4a");
        if (entry.State != "已完成" || !File.Exists(video) || (entry.HasAudio && !File.Exists(audio))) throw new InvalidOperationException("本地媒体尚未完成或文件已移动");
        return new PlaybackDescriptor(entry.Title,new Uri(video).AbsoluteUri,entry.HasAudio ? new Uri(audio).AbsoluteUri : null,"","",volume: SettingsStore.Instance.PlayerVolume);
    }
    private async Task Run(DownloadEntry entry,CancellationTokenSource cancel)
    {
        bool acquired = false; string dir = Folder(entry);
        try {
            Update(entry.Id,x => x with { State = "等待", Received = 0, Total = 0, Error = null },true);
            await slots.WaitAsync(cancel.Token); acquired = true; cancel.Token.ThrowIfCancellationRequested();
            Update(entry.Id,x => x with { State = "解析地址" });
            var media = await resolve(entry).WaitAsync(cancel.Token);
            if (entry.ExactQuality && media.qualityQn != entry.Quality)
                throw new DownloadUnavailableException($"所选画质（{ApiClient.QnToLabel(entry.Quality)}）已不可用，未自动降级。请重新读取分P并选择画质。");
            bool audio = !string.IsNullOrWhiteSpace(media.audioUrl);
            if (File.Exists(Path.Combine(dir, "video.mp4")) && entry.ActualQuality > 0 &&
                (entry.ActualQuality != media.qualityQn || entry.HasAudio != audio))
                throw new DownloadUnavailableException("源文件已变化，请新建下载任务以免混用不同轨道。");
            Directory.CreateDirectory(dir);
            Update(entry.Id,x => x with { HasAudio = audio, ActualQuality = media.qualityQn, State = "下载视频" },true);
            await Transfer(media.videoUrl,Path.Combine(dir,"video.mp4"),media,entry.Id,"下载视频",cancel.Token);
            if (audio) await Transfer(media.audioUrl!,Path.Combine(dir,"audio.m4a"),media,entry.Id,"下载音频",cancel.Token);
            string? exported = null;
            try
            {
                string safeName = SanitizeFileName($"{entry.Title}_{entry.Bvid}");
                string exportTarget = Path.Combine(AppPaths.DownloadDir, safeName + ".mp4");
                if (File.Exists(exportTarget))
                    exportTarget = Path.Combine(AppPaths.DownloadDir, $"{safeName}_{entry.Id[..6]}.mp4");
                string videoFile = Path.Combine(dir, "video.mp4");
                string audioFile = Path.Combine(dir, "audio.m4a");
                if (audio)
                {
                    Update(entry.Id, x => x with { State = "合流导出" });
                    string tmp = exportTarget + ".part";
                    if (BiliDesk.Helpers.DashRemuxer.TryMerge(videoFile, audioFile, tmp, out _) && File.Exists(tmp))
                    {
                        File.Move(tmp, exportTarget, overwrite: true);
                        exported = exportTarget;
                    }
                    else if (File.Exists(tmp))
                    {
                        try { File.Delete(tmp); } catch { }
                    }
                }
                else if (File.Exists(videoFile))
                {
                    File.Copy(videoFile, exportTarget, overwrite: true);
                    exported = exportTarget;
                }
            }
            catch { /* Best-effort single-file export; raw tracks remain playable in BiliDeskPlayer. */ }
            long size = new FileInfo(Path.Combine(dir,"video.mp4")).Length +
                (audio ? new FileInfo(Path.Combine(dir,"audio.m4a")).Length : 0);
            Update(entry.Id,x => x with { State = "已完成", Received = size, Total = size, ExportPath = exported },true);
        } catch (OperationCanceledException) { Update(entry.Id,x => x with { State = "已取消" },true); }
        catch (DownloadUnavailableException ex) { Update(entry.Id,x => x with { State = "画质不可用", Error = ex.Message },true); }
        catch (Exception ex) { CoreDiagnostics.ReportError(new InvalidOperationException("下载任务失败：" + ex.GetType().Name)); Update(entry.Id,x => x with { State = "失败，可重试" },true); }
        finally { if (acquired) slots.Release(); running.TryRemove(entry.Id,out _); cancel.Dispose(); Changed?.Invoke(); }
    }
    private async Task Transfer(string address,string destination,PlaybackDescriptor media,string id,string label,CancellationToken token)
    {
        // Retry resolves fresh URLs. Complete tracks are reused; partial tracks restart from zero.
        if (File.Exists(destination) && new FileInfo(destination).Length > 0) return;
        var url = new Uri(address); if (url.Scheme != "http" && url.Scheme != "https") throw new InvalidOperationException("下载地址类型无效");
        string part = destination + ".part";
        try {
            // Probe size & Range support with a 1-byte Range request so we can download in parallel chunks (6 connections).
            long total = 0; bool supportsRange = false;
            try {
                using var probeReq = new HttpRequestMessage(HttpMethod.Get, url);
                probeReq.Headers.TryAddWithoutValidation("Referer", media.referer);
                probeReq.Headers.TryAddWithoutValidation("User-Agent", media.userAgent);
                probeReq.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
                using var probeResp = await http.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, token);
                if (probeResp.StatusCode == System.Net.HttpStatusCode.PartialContent && probeResp.Content.Headers.ContentRange?.Length is long len && len > 0) {
                    total = len; supportsRange = true;
                }
            } catch { /* Fall back to single-stream download below. */ }

            if (supportsRange && total >= 2L * 1024 * 1024) {
                if (total > 16L * 1024 * 1024 * 1024) throw new IOException("单轨超过16GB限制");
                const int workers = 6;
                const long chunkSize = 4L * 1024 * 1024; // 4 MiB chunks
                var chunks = new ConcurrentQueue<(long Start, long End)>();
                for (long pos = 0; pos < total; pos += chunkSize)
                    chunks.Enqueue((pos, Math.Min(total - 1, pos + chunkSize - 1)));

                long received = 0; long lastReportTicks = 0;
                using (var handle = File.OpenHandle(part, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.Asynchronous, preallocationSize: total)) {
                    var tasks = Enumerable.Range(0, Math.Min(workers, chunks.Count)).Select(_ => Task.Run(async () => {
                        byte[] buf = new byte[131072];
                        while (chunks.TryDequeue(out var range)) {
                            for (int attempt = 0; ; attempt++) {
                                long chunkWritten = 0;
                                try {
                                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                                    req.Headers.TryAddWithoutValidation("Referer", media.referer);
                                    req.Headers.TryAddWithoutValidation("User-Agent", media.userAgent);
                                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(range.Start, range.End);
                                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
                                    resp.EnsureSuccessStatusCode();
                                    await using var stream = await resp.Content.ReadAsStreamAsync(token);
                                    long writeOffset = range.Start;
                                    int n;
                                    while ((n = await stream.ReadAsync(buf, token)) > 0) {
                                        await RandomAccess.WriteAsync(handle, buf.AsMemory(0, n), writeOffset, token);
                                        writeOffset += n;
                                        chunkWritten += n;
                                        long cur = Interlocked.Add(ref received, n);
                                        long now = DateTime.UtcNow.Ticks;
                                        long prev = Volatile.Read(ref lastReportTicks);
                                        if (now - prev > TimeSpan.TicksPerMillisecond * 250 && Interlocked.CompareExchange(ref lastReportTicks, now, prev) == prev)
                                            Update(id, x => x with { State = label, Received = cur, Total = total });
                                    }
                                    if (chunkWritten != (range.End - range.Start + 1)) throw new IOException("分片不完整");
                                    break;
                                } catch when (attempt < 2 && !token.IsCancellationRequested) {
                                    if (chunkWritten > 0) Interlocked.Add(ref received, -chunkWritten);
                                    await Task.Delay(300 * (attempt + 1), token);
                                }
                            }
                        }
                    }, token)).ToArray();
                    await Task.WhenAll(tasks);
                    RandomAccess.FlushToDisk(handle);
                }
                if (received != total) throw new IOException("下载内容不完整");
                token.ThrowIfCancellationRequested(); File.Move(part, destination); Update(id, x => x with { Received = received, Total = total });
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get,url); request.Headers.TryAddWithoutValidation("Referer",media.referer); request.Headers.TryAddWithoutValidation("User-Agent",media.userAgent);
            using var response = await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token); response.EnsureSuccessStatusCode();
            total = response.Content.Headers.ContentLength ?? 0; long singleReceived = 0; if (total > 16L * 1024 * 1024 * 1024) throw new IOException("单轨超过16GB限制");
            await using var source = await response.Content.ReadAsStreamAsync(token); await using (var file = new FileStream(part,FileMode.Create,FileAccess.Write,FileShare.None,131072,true)) {
                byte[] buffer = new byte[131072]; var last = DateTime.MinValue; int count;
                while ((count = await source.ReadAsync(buffer,token)) > 0) {
                    singleReceived += count; if (singleReceived > 16L * 1024 * 1024 * 1024) throw new IOException("单轨超过16GB限制");
                    await file.WriteAsync(buffer.AsMemory(0,count),token);
                    if ((DateTime.UtcNow-last).TotalMilliseconds > 250) { last = DateTime.UtcNow; Update(id,x => x with { State = label, Received = singleReceived, Total = total }); }
                }
                if (singleReceived == 0 || (total > 0 && singleReceived != total)) throw new IOException("下载内容不完整");
                await file.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested(); File.Move(part,destination); Update(id,x => x with { Received = singleReceived, Total = total });
        } finally { if (File.Exists(part)) File.Delete(part); }
    }
}
