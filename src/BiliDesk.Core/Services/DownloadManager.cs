using BiliDesk.Helpers;
using System.Xml.Linq;
using System.Net.Http.Headers;
using System.Collections.Concurrent;
using System.Text.Json;
using BiliDesk.Models;

namespace BiliDesk.Services;

public sealed record DownloadEntry(string Id, string Bvid, long Cid, string Title, int Quality, string Root,
    string State = "等待", long Received = 0, long Total = 0, bool HasAudio = false,
    bool ExactQuality = false, int ActualQuality = 0, string? Error = null, string? ExportPath = null, string? CoverUrl = null,
    string? Codec = null, int AudioId = 0, string Format = "mp4", bool SaveDanmaku = true,
    bool SaveSubtitles = true, bool SaveCover = false, string? ExportAudioPath = null,
    string? OwnerName = null, long Pubdate = 0, int EpisodeIndex = 0, string? AlbumTitle = null, string? AudioLabel = null);

/// <summary>Private metadata contains IDs and local paths only, never signed URLs or cookies.</summary>
public sealed class DownloadManager
{
    private ApiClient? api;
    private readonly object exportGate = new();
    private readonly object gate = new();
    private readonly List<DownloadEntry> entries = new();
    private readonly ConcurrentDictionary<string,CancellationTokenSource> running = new();
    private readonly SemaphoreSlim slots = new(2);
    private readonly Func<DownloadEntry,CancellationToken,Task<PlaybackDescriptor>> resolve;
    private readonly HttpClient http;
    private readonly string store;
    public event Action? Changed;
    public DownloadManager(Func<DownloadEntry,Task<PlaybackDescriptor>> resolve, HttpClient? http = null, string? store = null)
        : this((entry, _) => resolve(entry), http, store) { }
    public DownloadManager(Func<DownloadEntry,CancellationToken,Task<PlaybackDescriptor>> resolve, HttpClient? http = null, string? store = null)
    {
        this.resolve = resolve; this.http = http ?? new HttpClient(new SocketsHttpHandler { AutomaticDecompression = System.Net.DecompressionMethods.None, PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxConnectionsPerServer = 16 }) { Timeout = Timeout.InfiniteTimeSpan }; this.store = store ?? Path.Combine(AppPaths.DataDir,"downloads.json");
        if (File.Exists(this.store)) try {
            var saved = JsonSerializer.Deserialize<List<DownloadEntry>>(File.ReadAllText(this.store)) ?? new();
            foreach (var item in saved.Where(x => Guid.TryParseExact(x.Id,"N",out _) && Path.IsPathFullyQualified(x.Root)))
            {
                string? sound = item.ExportAudioPath;
                if (item.Format == "split" && item.HasAudio && !File.Exists(sound))
                    sound = Path.ChangeExtension(item.ExportPath,".m4a");
                bool raw = item.Format switch
                {
                    "audio" => File.Exists(Path.Combine(Folder(item), "audio.m4a")),
                    "cover" => false,
                    _ => File.Exists(Path.Combine(Folder(item),"video.mp4")) &&
                         (!item.HasAudio || File.Exists(Path.Combine(Folder(item),"audio.m4a")))
                };
                bool exported = File.Exists(item.ExportPath) &&
                    (item.Format != "split" || !item.HasAudio || File.Exists(sound));
                string state = item.State switch {
                    "已完成" when raw || exported => "已完成",
                    "画质不可用" or "失败，可重试" => item.State,
                    _ => "暂停"
                };
                entries.Add(item with { State = state, ExportAudioPath = sound });
            }
            if (!entries.SequenceEqual(saved)) Save();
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

    public static DownloadManager ForApi(ApiClient api) => new(async (entry, ct) => {
        if (entry.Format == "cover")
            return new PlaybackDescriptor(entry.Title, "", null, "https://www.bilibili.com/", HttpDefaults.UserAgent);
        var options = await api.GetDownloadOptionsAsync(entry.Bvid, entry.Cid, entry.Quality > 0 ? entry.Quality : QualityPreference.HighestQn, ct);
        if (options.IsPreview) throw new DownloadUnavailableException("当前仅有试看片段。");
        if (entry.Format == "audio")
        {
            var onlyAudio = entry.AudioId > 0
                ? options.Audios.FirstOrDefault(a => a.Id == entry.AudioId)
                : options.Audios.FirstOrDefault();
            if (onlyAudio == null || string.IsNullOrWhiteSpace(onlyAudio.Url))
                throw new DownloadUnavailableException(entry.AudioId > 0
                    ? "所选音质已不可用，请重新读取分 P 后选择音质。"
                    : "这个视频没有可单独下载的 DASH 音轨，无法下载音频。");
            return new PlaybackDescriptor(entry.Title, "", onlyAudio.Url, "https://www.bilibili.com/", HttpDefaults.UserAgent,
                audioCodec: onlyAudio.Id.ToString(), navigationLabel: onlyAudio.Label);
        }
        var video = options.Videos.FirstOrDefault(v => (entry.Quality <= 0 || v.Id <= entry.Quality) &&
            (entry.Codec == null || v.Label == entry.Codec));
        var audio = options.Audios.FirstOrDefault(a => entry.AudioId == 0 || a.Id == entry.AudioId);
        if (video == null || (entry.AudioId != 0 && audio == null))
            throw new DownloadUnavailableException("所选画质、编码或音质不可用。");
        return new PlaybackDescriptor(entry.Title,video.Url,audio?.Url,"https://www.bilibili.com/",HttpDefaults.UserAgent,qualityQn:video.Id,
            videoCodec:video.Label,audioCodec:audio?.Id.ToString(),navigationLabel:audio?.Label ?? "");
    }) { api = api };

    private sealed class DownloadUnavailableException(string message) : Exception(message);
    public List<DownloadEntry> Snapshot() { lock (gate) return entries.ToList(); }
    private void Save() { lock (gate) PrivateFile.WriteAllText(store,JsonSerializer.Serialize(entries)); }
    private void Update(string id,Func<DownloadEntry,DownloadEntry> change,bool save = false)
    {
        lock (gate) { int at = entries.FindIndex(x => x.Id == id); if (at < 0) return; entries[at] = change(entries[at]); if (save) Save(); }
        Changed?.Invoke();
    }
    public string Add(string bvid,long cid,string title,int quality,bool exactQuality = false,string? coverUrl = null,
        string? codec = null,int audioId = 0,string? format = null,bool? saveDanmaku = null,bool? saveSubtitles = null,bool? saveCover = null,
        string? ownerName = null,long pubdate = 0,int episodeIndex = 0,string? albumTitle = null,string? audioLabel = null)
    {
        var settings = SettingsStore.Instance;
        var fmt = format ?? settings.DownloadSaveFormat;
        if (fmt is not ("split" or "audio" or "cover")) fmt = "mp4";
        if (string.IsNullOrWhiteSpace(bvid) || (fmt != "cover" && cid <= 0)) throw new ArgumentException("缺少视频或分P编号");
        if (exactQuality && quality <= 0 && fmt is not ("audio" or "cover")) throw new ArgumentException("请指定下载画质");
        string id = Guid.NewGuid().ToString("N"), root = Path.Combine(AppPaths.DownloadDir,"BiliDesk");
        bool isAudioOrCover = fmt is "audio" or "cover";
        lock (gate) { entries.Insert(0,new(id,bvid,cid,title,quality,root,ExactQuality:exactQuality && !isAudioOrCover,CoverUrl:coverUrl,
            Codec:isAudioOrCover ? null : codec,AudioId:fmt == "cover" ? 0 : audioId,Format:fmt,
            SaveDanmaku:!isAudioOrCover && (saveDanmaku ?? settings.DownloadSaveDanmaku),
            SaveSubtitles:!isAudioOrCover && (saveSubtitles ?? settings.DownloadSaveSubtitles),
            SaveCover:fmt != "cover" && (saveCover ?? settings.DownloadSaveCover),
            OwnerName:ownerName,Pubdate:pubdate,EpisodeIndex:episodeIndex,AlbumTitle:albumTitle,AudioLabel:audioLabel)); Save(); }
        Retry(id); return id;
    }
    public bool IsRunning(string id) => running.ContainsKey(id);
    public int ActiveCount => running.Count;
    public void Retry(string id)
    {
        lock (gate) {
        var entry = Snapshot().FirstOrDefault(x => x.Id == id); if (entry is null || entry.State == "已完成") return;
        var cancel = new CancellationTokenSource(); if (!running.TryAdd(id,cancel)) { cancel.Dispose(); return; }
        _ = Task.Run(() => Run(entry,cancel));
        }
    }
    public void Cancel(string id) { if (running.TryGetValue(id,out var cancel)) cancel.Cancel(); }
    public void CancelAll() { foreach (var cancel in running.Values) cancel.Cancel(); }
    public void Abandon(string id)
    {
        lock (gate)
        {
            var task = entries.FirstOrDefault(x => x.Id == id);
            if (task == null || task.State == "已完成" || running.ContainsKey(id)) return;
            var dir = Folder(task);
            if (Directory.Exists(dir))
            {
                try { Directory.Delete(dir, recursive: true); }
                catch
                {
                    foreach (var name in new[] { "video.mp4","audio.m4a","audio.id","video.mp4.part","audio.m4a.part","merge.part","cover.part" })
                    {
                        var path = Path.Combine(dir,name);
                        if (File.Exists(path)) try { File.Delete(path); } catch { }
                        if (File.Exists(path+".resume.part")) try { File.Delete(path+".resume.part"); } catch { }
                    }
                }
            }
            RemoveRecord(id);
        }
    }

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
        if (entry.State != "已完成") throw new InvalidOperationException("本地媒体尚未完成");
        if (entry.Format == "cover") throw new InvalidOperationException("仅封面任务不包含音视频流，请定位图片文件查看");
        if (entry.Format == "audio")
        {
            if (!string.IsNullOrEmpty(entry.ExportPath) && File.Exists(entry.ExportPath))
                return OfflineFiles.Open(entry.ExportPath, entry.Title, audio: null, cover: entry.CoverUrl, author: entry.OwnerName, audioOnly: true);
            if (File.Exists(audio))
                return OfflineFiles.Open(audio, entry.Title, audio: null, cover: entry.CoverUrl, author: entry.OwnerName, audioOnly: true);
            throw new InvalidOperationException("本地音频尚未完成或文件已移动");
        }
        if (File.Exists(entry.ExportPath) && (entry.Format != "split" || !entry.HasAudio ||
            File.Exists(entry.ExportAudioPath ?? Path.ChangeExtension(entry.ExportPath,".m4a"))))
            return OfflineFiles.Open(entry.ExportPath,entry.Title,entry.Format == "split" && entry.HasAudio
                ? entry.ExportAudioPath ?? Path.ChangeExtension(entry.ExportPath,".m4a") : null,
                cover: entry.CoverUrl, author: entry.OwnerName);
        if (!File.Exists(video) || (entry.HasAudio && !File.Exists(audio)))
            throw new InvalidOperationException("本地媒体尚未完成或文件已移动");
        return OfflineFiles.Open(video,entry.Title,entry.HasAudio ? audio : null, cover: entry.CoverUrl, author: entry.OwnerName);
    }
    private async Task Run(DownloadEntry entry,CancellationTokenSource cancel)
    {
        bool acquired = false; string dir = Folder(entry);
        try {
            Update(entry.Id,x => x with { State = "等待", Received = 0, Total = 0, Error = null },true);
            await slots.WaitAsync(cancel.Token); acquired = true; cancel.Token.ThrowIfCancellationRequested();

            if (entry.Format == "cover")
            {
                await RunCoverOnlyAsync(entry, dir, cancel.Token);
                return;
            }
            if (entry.Format == "audio")
            {
                await RunAudioOnlyAsync(entry, dir, cancel.Token);
                return;
            }

            Update(entry.Id,x => x with { State = "解析地址" });
            var media = await resolve(entry, cancel.Token).WaitAsync(cancel.Token);
            if (entry.ExactQuality && media.qualityQn != entry.Quality)
                throw new DownloadUnavailableException($"所选画质（{ApiClient.QnToLabel(entry.Quality)}）已不可用，未自动降级。请重新读取分P并选择画质。");
            bool audio = !string.IsNullOrWhiteSpace(media.audioUrl);
            if (entry.ActualQuality > 0 &&
                (entry.ActualQuality != media.qualityQn || entry.HasAudio != audio))
                throw new DownloadUnavailableException("源文件已变化，请新建下载任务以免混用不同轨道。");
            Directory.CreateDirectory(dir);
            Update(entry.Id,x => x with { Codec = media.videoCodec ?? entry.Codec, AudioId = int.TryParse(media.audioCodec,out var aid) ? aid : entry.AudioId, AudioLabel = string.IsNullOrWhiteSpace(media.navigationLabel) ? entry.AudioLabel : media.navigationLabel, HasAudio = audio, ActualQuality = media.qualityQn, State = "下载视频" },true);
            await Transfer(media.videoUrl,Path.Combine(dir,"video.mp4"),media,entry.Id,"下载视频",cancel.Token);
            if (audio) await Transfer(media.audioUrl!,Path.Combine(dir,"audio.m4a"),media,entry.Id,"下载音频",cancel.Token);
            string? exported = entry.ExportPath, sound = entry.ExportAudioPath, warning = null;
            string video = Path.Combine(dir,"video.mp4"), track = Path.Combine(dir,"audio.m4a");
            string tmp = Path.Combine(dir,"merge.part");
            bool split = entry.Format == "split";
            bool alreadyExported = !string.IsNullOrEmpty(exported) && File.Exists(exported) &&
                (!split || !audio || (!string.IsNullOrEmpty(sound) && File.Exists(sound)));
            if (!alreadyExported)
            {
                try
                {
                    if (audio && !split)
                    {
                        Update(entry.Id,x => x with { State = "合流导出" });
                        File.Delete(tmp);
                        if (!DashRemuxer.TryMerge(video,track,tmp,out _)) throw new IOException("合流失败");
                    }
                    cancel.Token.ThrowIfCancellationRequested();
                    lock (exportGate)
                    {
                        string name = Path.Combine(Path.GetDirectoryName(entry.Root)!,SanitizeFileName($"{entry.Title}_{entry.Bvid}"));
                        string stem = NextUniqueExportStem(name);
                        if (split && audio) { File.Copy(track,stem+".m4a"); sound = stem+".m4a"; }
                        if (audio && !split) File.Move(tmp,stem+".mp4");
                        else File.Copy(video,stem+".mp4");
                        exported = stem+".mp4";
                    }
                    Update(entry.Id, x => x with { ExportPath = exported, ExportAudioPath = sound }, true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { warning = "导出失败，已保留内置离线轨道。"; }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
            if (api != null && !await SaveExtras(entry,video,exported,cancel.Token)) warning += "部分附属文件未保存。";
            long size = new FileInfo(Path.Combine(dir,"video.mp4")).Length +
                (audio ? new FileInfo(Path.Combine(dir,"audio.m4a")).Length : 0);
            Update(entry.Id,x => x with { State = "已完成", Received = size, Total = size, ExportPath = exported, ExportAudioPath = sound, Error = warning },true);
        } catch (OperationCanceledException) when (cancel.IsCancellationRequested) { Update(entry.Id,x => x with { State = "暂停" },true); }
        catch (DownloadUnavailableException ex) { Update(entry.Id,x => x with { State = "画质不可用", Error = ex.Message },true); }
        catch (Exception ex) { CoreDiagnostics.ReportError(new InvalidOperationException("下载任务失败：" + ex.GetType().Name)); Update(entry.Id,x => x with { State = "失败，可重试" },true); }
        finally { if (acquired) slots.Release(); running.TryRemove(entry.Id,out _); cancel.Dispose(); Changed?.Invoke(); }
    }

    private static string NextUniqueExportStem(string baseName)
    {
        string stem = baseName;
        for (int i = 2; File.Exists(stem + ".mp4") || File.Exists(stem + ".m4a") ||
                        File.Exists(stem + ".jpg") || File.Exists(stem + ".png") || File.Exists(stem + ".webp") ||
                        OfflineFiles.Sidecars(stem + ".mp4").Any(); i++)
            stem = $"{baseName} ({i})";
        return stem;
    }

    private async Task<(string Owner, string CoverUrl, long Pubdate, string Album)> LoadTagMetadataAsync(DownloadEntry entry, CancellationToken ct)
    {
        string owner = entry.OwnerName ?? "";
        string coverUrl = entry.CoverUrl ?? "";
        long pubdate = entry.Pubdate;
        string album = string.IsNullOrWhiteSpace(entry.AlbumTitle) ? entry.Title : entry.AlbumTitle;

        if ((!string.IsNullOrWhiteSpace(owner) && !string.IsNullOrWhiteSpace(coverUrl) && pubdate > 0) || api == null)
            return (owner, coverUrl, pubdate, album);
        try
        {
            var (ok, _, detail) = await api.GetVideoAsync(entry.Bvid, ct).ConfigureAwait(false);
            if (ok && detail != null)
            {
                if (string.IsNullOrWhiteSpace(owner)) owner = detail.Owner;
                if (string.IsNullOrWhiteSpace(coverUrl)) coverUrl = detail.Pic;
                if (pubdate <= 0) pubdate = detail.Pubdate;
                if (string.IsNullOrWhiteSpace(entry.AlbumTitle) && !string.IsNullOrWhiteSpace(detail.Title))
                    album = detail.Title;
            }
        }
        catch { /* 标签元数据补查失败不影响音频本体下载 */ }
        ct.ThrowIfCancellationRequested();
        return (owner, coverUrl, pubdate, album);
    }

    private async Task RunAudioOnlyAsync(DownloadEntry entry, string dir, CancellationToken ct)
    {
        string track = Path.Combine(dir, "audio.m4a");
        string audioIdFile = Path.Combine(dir, "audio.id");
        string? exported = entry.ExportPath;
        string? warning = null;
        string owner = entry.OwnerName ?? "";
        string coverUrl = entry.CoverUrl ?? "";
        long pubdate = entry.Pubdate;
        string album = string.IsNullOrWhiteSpace(entry.AlbumTitle) ? entry.Title : entry.AlbumTitle;

        if (string.IsNullOrEmpty(exported) || !File.Exists(exported))
        {
            Update(entry.Id, x => x with { State = "解析地址" });
            var media = await resolve(entry, ct).WaitAsync(ct);
            if (string.IsNullOrWhiteSpace(media.audioUrl))
                throw new DownloadUnavailableException("这个视频没有可单独下载的 DASH 音轨，无法下载音频。");

            int resolvedAudioId = int.TryParse(media.audioCodec, out var aid) ? aid : entry.AudioId;
            bool hasExistingAudio = File.Exists(track) || File.Exists(track + ".part");
            int recordedAudioId = File.Exists(audioIdFile) && int.TryParse(File.ReadAllText(audioIdFile).Trim(), out var rid) ? rid : entry.AudioId;
            if (hasExistingAudio && recordedAudioId > 0 && resolvedAudioId > 0 && recordedAudioId != resolvedAudioId)
                throw new DownloadUnavailableException("音轨源已变化，请放弃当前任务后重新添加下载。");

            Directory.CreateDirectory(dir);
            if (resolvedAudioId > 0) PrivateFile.WriteAllText(audioIdFile, resolvedAudioId.ToString());
            string audioLabel = !string.IsNullOrWhiteSpace(media.navigationLabel) ? media.navigationLabel : (entry.AudioLabel ?? "");
            Update(entry.Id, x => x with { AudioId = resolvedAudioId, AudioLabel = audioLabel, HasAudio = true, State = "下载音频" }, true);

            var metaTask = LoadTagMetadataAsync(entry, ct);
            var initialCoverTask = !string.IsNullOrWhiteSpace(entry.CoverUrl)
                ? AudioTagCoverLoader.LoadForTagAsync(http, entry.CoverUrl, ct)
                : Task.FromResult<byte[]?>(null);

            await Transfer(media.audioUrl!, track, media, entry.Id, "下载音频", ct);
            ct.ThrowIfCancellationRequested();

            Update(entry.Id, x => x with { State = "合流导出" });
            (owner, coverUrl, pubdate, album) = await metaTask;
            byte[]? coverBytes = await initialCoverTask;
            if (coverBytes == null && !string.IsNullOrWhiteSpace(coverUrl))
                coverBytes = await AudioTagCoverLoader.LoadForTagAsync(http, coverUrl, ct);

            string year = "";
            if (pubdate > 0)
            {
                try { year = DateTimeOffset.FromUnixTimeSeconds(pubdate).LocalDateTime.ToString("yyyy"); }
                catch { }
            }
            string comment = $"https://www.bilibili.com/video/{entry.Bvid}" +
                             (entry.EpisodeIndex > 1 ? $"?p={entry.EpisodeIndex}" : "");
            var tagsUdta = Mp4AudioTagWriter.BuildMetadataUdta(new Mp4AudioTags
            {
                Title = entry.Title,
                Artist = owner,
                Album = album,
                Year = year,
                Comment = comment,
                TrackNumber = entry.EpisodeIndex > 0 ? entry.EpisodeIndex : 0,
                CoverBytes = coverBytes
            });

            string tmp = Path.Combine(dir, "merge.part");
            try
            {
                File.Delete(tmp);
                if (!DashRemuxer.TryRemuxAudio(track, tmp, out var remuxErr, tagsUdta) &&
                    !DashRemuxer.TryRemuxAudio(track, tmp, out remuxErr))
                {
                    throw new IOException("音频封装失败：" + (remuxErr ?? "未知错误"));
                }
                ct.ThrowIfCancellationRequested();
                lock (exportGate)
                {
                    string suffixLabel = string.IsNullOrWhiteSpace(audioLabel) ? "" : $" ({audioLabel})";
                    string name = Path.Combine(Path.GetDirectoryName(entry.Root)!, SanitizeFileName($"{entry.Title}{suffixLabel}_{entry.Bvid}"));
                    string stem = NextUniqueExportStem(name);
                    exported = stem + ".m4a";
                    // 先落盘预期导出路径再移动文件，避免 File.Move 后进程崩溃导致恢复时重复导出副本
                    Update(entry.Id, x => x with { ExportPath = exported }, true);
                    File.Move(tmp, exported);
                }
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
        else
        {
            (owner, coverUrl, pubdate, album) = await LoadTagMetadataAsync(entry, ct);
        }

        // 仅音频模式不保存弹幕与字幕，但若勾选了「保存封面」仍随包写同名封面图片
        var updatedEntry = entry with
        {
            CoverUrl = string.IsNullOrWhiteSpace(entry.CoverUrl) ? coverUrl : entry.CoverUrl,
            OwnerName = string.IsNullOrWhiteSpace(entry.OwnerName) ? owner : entry.OwnerName,
            Pubdate = entry.Pubdate > 0 ? entry.Pubdate : pubdate,
            SaveDanmaku = false,
            SaveSubtitles = false
        };
        if (api != null && updatedEntry.SaveCover && !string.IsNullOrWhiteSpace(updatedEntry.CoverUrl))
        {
            if (!await SaveExtras(updatedEntry, track, exported, ct))
                warning = "封面图片未能额外导出（音频内嵌标签不受影响）。";
        }
        long size = exported != null && File.Exists(exported)
            ? new FileInfo(exported).Length
            : new FileInfo(track).Length;
        Update(entry.Id, x => x with
        {
            State = "已完成",
            Received = size,
            Total = size,
            ExportPath = exported,
            CoverUrl = updatedEntry.CoverUrl,
            OwnerName = updatedEntry.OwnerName,
            Pubdate = updatedEntry.Pubdate,
            Error = warning
        }, true);
    }

    private async Task RunCoverOnlyAsync(DownloadEntry entry, string dir, CancellationToken ct)
    {
        Update(entry.Id, x => x with { State = "下载封面" });
        var (owner, coverUrl, pubdate, album) = await LoadTagMetadataAsync(entry, ct);
        if (string.IsNullOrWhiteSpace(coverUrl))
            throw new DownloadUnavailableException("未找到可保存的封面地址。");

        var url = coverUrl.Trim();
        if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[7..];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        req.Headers.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        resp.EnsureSuccessStatusCode();
        var bytes = await resp.Content.ReadAsByteArrayAsync(timeout.Token);
        var ext = AudioTagCoverLoader.DetectCoverExtension(bytes)
                  ?? throw new IOException("封面图片格式无法识别");

        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, "cover.part");
        string exported;
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, ct);
            lock (exportGate)
            {
                string titleForCover = string.IsNullOrWhiteSpace(album) ? entry.Title : album;
                string name = Path.Combine(Path.GetDirectoryName(entry.Root)!, SanitizeFileName($"{titleForCover}_{entry.Bvid}"));
                string stem = NextUniqueExportStem(name);
                exported = stem + ext;
                File.Move(tmp, exported);
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }

        Update(entry.Id, x => x with
        {
            State = "已完成",
            Received = bytes.Length,
            Total = bytes.Length,
            ExportPath = exported,
            CoverUrl = coverUrl,
            OwnerName = string.IsNullOrWhiteSpace(entry.OwnerName) ? owner : entry.OwnerName,
            Pubdate = entry.Pubdate > 0 ? entry.Pubdate : pubdate,
            Error = null
        }, true);
    }
    private async Task Transfer(string address,string destination,PlaybackDescriptor media,string id,string label,CancellationToken token)
    {
        if (File.Exists(destination) && new FileInfo(destination).Length > 0) return;
        if (!Uri.TryCreate(address,UriKind.Absolute,out var url) || url.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("下载地址类型无效");
        const long limit = 16L << 30;
        const int chunk = 4 << 20;
        string part = destination+".part", meta = part+".resume.part";
        var previous = File.Exists(meta) ? File.ReadAllLines(meta) : [];
        long offset = File.Exists(part) ? new FileInfo(part).Length : 0;
        long expected = long.TryParse(previous.FirstOrDefault(),out long n) ? n : 0;
        string? validator = previous.ElementAtOrDefault(1);
        async Task<HttpResponseMessage> Request(long start,long? end,bool range = true)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,address);
            req.Headers.TryAddWithoutValidation("Referer",media.referer);
            req.Headers.TryAddWithoutValidation("User-Agent",media.userAgent);
            if (range)
            {
                req.Headers.Range = new RangeHeaderValue(start,end);
                if (start > 0 && RangeConditionHeaderValue.TryParse(validator,out var condition)) req.Headers.IfRange = condition;
            }
            return await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,token);
        }
        static string? Tag(HttpResponseMessage r) => r.Headers.ETag is { IsWeak:false } tag ? tag.ToString()
            : r.Content.Headers.LastModified?.ToString("R");
        long Validate(HttpResponseMessage r,long start,long? end)
        {
            var cr = r.Content.Headers.ContentRange;
            if (cr?.Unit != "bytes" || cr.From != start || cr.Length is not long size || size <= start ||
                cr.To is not long last || last >= size || (end.HasValue && last != end) ||
                (expected > 0 && expected != size) || (!string.IsNullOrEmpty(validator) && Tag(r) is string t && t != validator))
                throw new IOException("服务器续传范围或版本不一致");
            return size;
        }
        using var response = await Request(offset,offset == 0 ? chunk-1 : null);
        if ((int)response.StatusCode == 416 && offset > 0 && offset <= limit &&
            response.Content.Headers.ContentRange is { Unit:"bytes", From:null, Length:long length } && length == offset &&
            (string.IsNullOrEmpty(validator) || Tag(response) == null || validator == Tag(response)) &&
            (expected == 0 || expected == offset))
        {
            File.Move(part,destination); File.Delete(meta); return;
        }
        response.EnsureSuccessStatusCode();
        bool partial = (int)response.StatusCode == 206;
        if (!partial && (int)response.StatusCode != 200) throw new IOException("无效的下载响应");
        if (!partial) offset = 0;
        long total = partial ? Validate(response,offset,null) : response.Content.Headers.ContentLength ?? 0;
        if (total > limit) throw new IOException("单轨超过16GB限制");
        validator = Tag(response) ?? (partial ? validator : null);
        expected = total;
        long received = offset;
        bool restart = false;
        await using (var file = new FileStream(part,offset == 0 ? FileMode.Create : FileMode.Append,FileAccess.Write,FileShare.None,131072,true))
        {
            PrivateFile.WriteAllText(meta,$"{total}\n{validator}");
            long end = partial ? response.Content.Headers.ContentRange!.To!.Value+1 : total;
            await using var source = await response.Content.ReadAsStreamAsync(token);
            var buf = new byte[131072];
            var last = DateTime.MinValue;
            int count;
            while ((count = await source.ReadAsync(buf,token)) > 0)
            {
                received += count;
                if (received > limit || (end > 0 && received > end)) throw new IOException("响应超长");
                await file.WriteAsync(buf.AsMemory(0,count),token);
                if ((DateTime.UtcNow-last).TotalMilliseconds > 250)
                {
                    last = DateTime.UtcNow;
                    Update(id,x => x with { Received = received, Total = total });
                }
            }
            if (received == 0 || (end > 0 && received != end)) throw new IOException("下载内容不完整");
            // Commit concurrent ranges in order: the part file is always a contiguous prefix.
            async Task<byte[]?> Fetch(long start)
            {
                long stop = Math.Min(start+chunk,total)-1;
                for (int attempt = 0;;attempt++)
                {
                    try
                    {
                        using var r = await Request(start,stop);
                        if ((int)r.StatusCode == 200) return null;
                        if ((int)r.StatusCode != 206) throw new IOException("分段响应无效");
                        Validate(r,start,stop);
                        var bytes = new byte[stop-start+1];
                        await using var stream = await r.Content.ReadAsStreamAsync(token);
                        await stream.ReadExactlyAsync(bytes,token);
                        return bytes;
                    }
                    catch when (attempt < 2 && !token.IsCancellationRequested) { await Task.Delay(300*(attempt+1),token); }
                }
            }
            while (received < total)
            {
                var batch = await Task.WhenAll(Enumerable.Range(0,6).Select(i => received+i*chunk).TakeWhile(p => p < total).Select(Fetch));
                if (batch.Any(x => x == null)) { restart = true; break; }
                foreach (var bytes in batch)
                {
                    await file.WriteAsync(bytes!,token);
                    received += bytes!.Length;
                    Update(id,x => x with { Received = received, Total = total });
                }
            }
            await file.FlushAsync(token);
        }
        if (restart)
        {
            // A server ignoring a subsequent Range must supply a full body.
            using var full = await Request(0,null,false);
            if ((int)full.StatusCode != 200 || full.Content.Headers.ContentLength != total) throw new IOException("无法重新下载完整文件");
            await using var output = File.Create(part);
            PrivateFile.WriteAllText(meta,$"{total}\n{Tag(full)}");
            await full.Content.CopyToAsync(output,token);
            if (output.Length != total) throw new IOException("下载内容不完整");
        }
        token.ThrowIfCancellationRequested();
        File.Move(part,destination);
        File.Delete(meta);
    }

    private async Task<bool> SaveExtras(DownloadEntry e,string video,string? export,CancellationToken token)
    {
        bool ok = true;
        async Task Attempt(Func<Task> save)
        {
            try { await save(); }
            catch (Exception ex) when (!token.IsCancellationRequested) { CoreDiagnostics.ReportError(new IOException(ex.GetType().Name)); ok = false; }
        }
        void Write(string suffix,byte[] data)
        {
            foreach (var path in new[] { video,export }.OfType<string>())
            {
                var target = OfflineFiles.Stem(path)+suffix;
                if (File.Exists(target)) continue;
                var temp = target+"."+e.Id+".part";
                try { File.WriteAllBytes(temp,data); File.Move(temp,target,overwrite:false); }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
        }
        if (e.SaveDanmaku) await Attempt(async () => {
            var items = await api!.GetDanmakuAsync(e.Cid,0,10000).WaitAsync(token);
            var xml = new XElement("i",new XElement("chatid",e.Cid),items.Select(d =>
                new XElement("d",new XAttribute("p",FormattableString.Invariant($"{d.Time:0.###},{d.Mode},25,{d.Color},0,0,0,{d.Dmid}")),d.Text)));
            Write(".xml",System.Text.Encoding.UTF8.GetBytes(xml.ToString()));
        });
        if (e.SaveSubtitles) await Attempt(async () => {
            foreach (var track in await api!.GetSubtitlesAsync(e.Bvid,e.Cid,token))
                await Attempt(async () => {
                    string lan = new(track.lan.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
                    string text = SubtitleService.ToSrt(await api.DownloadSubtitleCuesAsync(track.url,token));
                    if (lan.Length > 0 && text.Length > 0) Write(".sub-"+lan+".srt",System.Text.Encoding.UTF8.GetBytes(text));
                });
        });
        if (e.SaveCover && !string.IsNullOrEmpty(e.CoverUrl)) await Attempt(async () => {
            var url = e.CoverUrl.StartsWith("//") ? "https:"+e.CoverUrl : e.CoverUrl;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            resp.EnsureSuccessStatusCode();
            var bytes = await resp.Content.ReadAsByteArrayAsync(timeout.Token);
            var ext = AudioTagCoverLoader.DetectCoverExtension(bytes) ?? throw new IOException("封面数据无效");
            Write(ext, bytes);
        });
        return ok;
    }
}
