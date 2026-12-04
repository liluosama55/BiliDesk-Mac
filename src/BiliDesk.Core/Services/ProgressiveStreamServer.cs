using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;

namespace BiliDesk.Services;

/// <summary>Loopback, capability-protected HLS over indexed DASH byte ranges. Never transcodes.</summary>
public sealed class ProgressiveStreamServer : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentDictionary<string,Source> sources = new();
    private static readonly HttpClient client = new(new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None, PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxConnectionsPerServer = 16 }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly string root;
    private readonly SemaphoreSlim muxRequests = new(3);
    private const int MaxFragmentBytes = 32 * 1024 * 1024;
    private static bool UseMuxedHdr(PlaybackDescriptor d) => d.qualityQn == 125;
    private readonly Func<string, long, CancellationToken, Task<List<SubtitleTrackInfo>>>? subtitleTracks;
    private readonly Func<string, CancellationToken, Task<List<SubtitleCue>>>? subtitleCues;
    private sealed class Source {
        public PlaybackDescriptor Descriptor { get; }
        public Lazy<Task<List<SubtitleTrackInfo>>> Subtitles { get; }
        public Lazy<Task<byte[]>> MuxInit { get; }
        public volatile string? PreferredVideoUrl;
        public volatile string? PreferredAudioUrl;
        private readonly object indexLock = new();
        private Task<(Mp4Index Video, Mp4Index Audio)>? indexTask;
        private readonly Func<Source, Task<(Mp4Index Video, Mp4Index Audio)>> indexFactory;
        public Source(PlaybackDescriptor descriptor, Func<Source, Task<(Mp4Index Video, Mp4Index Audio)>> indexFactory,
            Lazy<Task<List<SubtitleTrackInfo>>> subtitles, Func<Source, Task<byte[]>> muxInitFactory) {
            Descriptor = descriptor; this.indexFactory = indexFactory; Subtitles = subtitles;
            MuxInit = new Lazy<Task<byte[]>>(() => muxInitFactory(this));
        }
        public Task<(Mp4Index Video, Mp4Index Audio)> GetIndexAsync() {
            lock (indexLock) {
                if (indexTask is null || indexTask.IsFaulted || indexTask.IsCanceled) {
                    indexTask = indexFactory(this);
                }
                return indexTask;
            }
        }
    }
    public ProgressiveStreamServer(
        Func<string, long, CancellationToken, Task<List<SubtitleTrackInfo>>>? subtitleTracks = null,
        Func<string, CancellationToken, Task<List<SubtitleCue>>>? subtitleCues = null) {
        this.subtitleTracks = subtitleTracks;
        this.subtitleCues = subtitleCues;
        for (int attempt=0;;attempt++) {
            var socket = new TcpListener(IPAddress.Loopback,0); socket.Start(); int port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
            root = $"http://127.0.0.1:{port}/"; listener.Prefixes.Clear(); listener.Prefixes.Add(root);
            try { listener.Start(); break; } catch (HttpListenerException) when (attempt < 5) { }
        }
        _ = Listen();
    }
    public (string MasterUrl, string VideoUrl, string AudioUrl)? AddWithDirect(PlaybackDescriptor d) {
        if (!Uri.TryCreate(d.videoUrl,UriKind.Absolute,out var v) || v.Scheme is not ("http" or "https") || !Uri.TryCreate(d.audioUrl,UriKind.Absolute,out var a) || a.Scheme is not ("http" or "https")) return null;
        if (sources.Count >= 16) sources.Clear();
        string id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        sources[id] = new(
            d,
            async s => {
                var video = ReadIndex(s, false); var audio = ReadIndex(s, true);
                await Task.WhenAll(video, audio); return (await video, await audio);
            },
            new Lazy<Task<List<SubtitleTrackInfo>>>(async () => {
                if (subtitleTracks is null || string.IsNullOrWhiteSpace(d.bvid) || d.cid <= 0) return new();
                try {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    timeout.CancelAfter(TimeSpan.FromMilliseconds(2500));
                    return (await subtitleTracks(d.bvid, d.cid, timeout.Token)).Take(8).ToList();
                } catch { return new(); }
            }), async s => {
                var tracks = await s.GetIndexAsync();
                var video = ReadExactRange(d, false, 0, tracks.Video.InitLength, stop.Token);
                var audio = ReadExactRange(d, true, 0, tracks.Audio.InitLength, stop.Token);
                await Task.WhenAll(video, audio);
                return FragmentedMp4Muxer.Initialization(await video, await audio);
            });
        return (root + id + (UseMuxedHdr(d) ? "/muxed.m3u8" : "/master.m3u8"), root + id + "/video.mp4", root + id + "/audio.mp4");
    }
    public string? Add(PlaybackDescriptor d) => AddWithDirect(d)?.MasterUrl;
    private async Task Listen() {
        while (!stop.IsCancellationRequested) try { var c = await listener.GetContextAsync(); _ = Handle(c); } catch (Exception) when (stop.IsCancellationRequested) { return; }
    }
    private static HttpRequestMessage Request(PlaybackDescriptor d,bool audio) {
        var r = new HttpRequestMessage(HttpMethod.Get,audio ? d.audioUrl : d.videoUrl);
        r.Headers.TryAddWithoutValidation("Referer",d.referer); r.Headers.TryAddWithoutValidation("User-Agent",d.userAgent); return r;
    }
    private static List<string> CandidateUrls(PlaybackDescriptor d, bool audio, string? preferred = null) {
        var list = new List<string>();
        if (!string.IsNullOrEmpty(preferred)) list.Add(preferred);
        var primary = audio ? d.audioUrl : d.videoUrl;
        if (!string.IsNullOrEmpty(primary)) list.Add(primary);
        var backups = audio ? d.audioBackupUrls : d.backupUrls;
        if (backups is { Count: > 0 }) list.AddRange(backups.Where(u => !string.IsNullOrEmpty(u)).Take(3));
        return list.Distinct(StringComparer.Ordinal).ToList();
    }
    private async Task<Mp4Index> ReadIndex(Source source, bool audio) {
        var d = source.Descriptor;
        var urls = CandidateUrls(d, audio, audio ? source.PreferredAudioUrl : source.PreferredVideoUrl);
        Exception? last = null;
        foreach (var url in urls) {
            var target = audio ? d with { audioUrl = url } : d with { videoUrl = url };
            try {
                // Fast path: 64 KiB covers most videos; long 4K/HDR documentaries (40+ min) can have larger moov+sidx up to 512 KiB.
                foreach (int probeSize in new[] { 65536, 524288 }) {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(urls.Count > 1 ? 5 : 10));
                    using var req = Request(target, audio); req.Headers.Range = new RangeHeaderValue(0, probeSize - 1);
                    using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token); res.EnsureSuccessStatusCode();
                    await using var stream = await res.Content.ReadAsStreamAsync(timeout.Token);
                    var bytes = new byte[probeSize]; int count = 0;
                    while (count < bytes.Length) { int n = await stream.ReadAsync(bytes.AsMemory(count), timeout.Token); if (n == 0) break; count += n; }
                    try {
                        var parsed = Mp4Index.Parse(bytes.AsSpan(0, count));
                        if (audio) source.PreferredAudioUrl = url; else source.PreferredVideoUrl = url;
                        return parsed;
                    }
                    catch (InvalidDataException) when (probeSize < 524288 && count == probeSize) { /* Retry with larger probe window. */ }
                }
            } catch (Exception ex) when (!stop.Token.IsCancellationRequested && ex is (HttpRequestException or IOException or OperationCanceledException or InvalidDataException)) {
                last = ex;
            }
        }
        throw last ?? new InvalidDataException("No supported MP4 segment index in first 512 KiB");
    }
    private static async Task<byte[]> ReadExactRange(PlaybackDescriptor d, bool audio, long start, long length, CancellationToken token) {
        if (length is <= 0 or > MaxFragmentBytes) throw new InvalidDataException("MP4 range exceeds fragment limit");
        long end = checked(start + length - 1);
        // A failed CDN range may be retried against the same representation's backup CDN.
        var urls = CandidateUrls(d, audio);
        Exception? last = null;
        foreach (var url in urls) {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(urls.Count > 1 ? 6 : 10));
            try {
                using var req = Request(audio ? d with { audioUrl = url } : d with { videoUrl = url }, audio);
                req.Headers.Range = new RangeHeaderValue(start, end);
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var range = res.Content.Headers.ContentRange;
                if (res.StatusCode != HttpStatusCode.PartialContent || range?.From != start || range.To != end ||
                    (res.Content.Headers.ContentLength is long n && n != length))
                    throw new InvalidDataException($"Unexpected upstream range response ({(int)res.StatusCode})");
                await using var body = await res.Content.ReadAsStreamAsync(timeout.Token);
                var bytes = new byte[(int)length];
                await body.ReadExactlyAsync(bytes, timeout.Token);
                return bytes;
            } catch (Exception ex) when (!token.IsCancellationRequested && ex is (HttpRequestException or InvalidDataException or IOException or OperationCanceledException)) { last = ex; }
        }
        throw new IOException("Media byte range unavailable", last);
    }

    private static string MuxPlaylist(Mp4Index video, Mp4Index audio) {
        if (video.Segments.Count != audio.Segments.Count) throw new InvalidDataException("HDR DASH tracks have different segment counts");
        double drift = 0;
        foreach (var (v, a) in video.Segments.Zip(audio.Segments)) {
            drift += v.Seconds - a.Seconds;
            if (Math.Abs(drift) > 0.5 || v.Length > MaxFragmentBytes || a.Length > MaxFragmentBytes)
                throw new InvalidDataException("HDR DASH tracks are not aligned or exceed fragment limit");
        }
        var s = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:");
        s.Append((int)Math.Ceiling(video.Segments.Max(v => v.Seconds))).Append("\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-MAP:URI=\"muxed-init.mp4\"\n");
        for (int i = 0; i < video.Segments.Count; i++) {
            s.Append("#EXTINF:").Append(video.Segments[i].Seconds.ToString("0.######", CultureInfo.InvariantCulture))
                .Append(",\nmuxed-").Append(i).Append(".m4s\n");
        }
        return s.Append("#EXT-X-ENDLIST\n").ToString();
    }

    private async Task ServeMux(HttpListenerContext c, Source source, string name) {
        var index = await source.GetIndexAsync();
        if (name == "muxed.m3u8" || name == "muxed-init.mp4") {
            bool playlist = name == "muxed.m3u8";
            var bytes = playlist ? Encoding.UTF8.GetBytes(MuxPlaylist(index.Video, index.Audio)) : await source.MuxInit.Value;
            c.Response.ContentType = playlist ? "application/vnd.apple.mpegurl" : "video/mp4";
            c.Response.ContentLength64 = bytes.Length;
            if (c.Request.HttpMethod != "HEAD") await c.Response.OutputStream.WriteAsync(bytes, stop.Token);
            return;
        }
        if (name.Length <= 10 || !name.EndsWith(".m4s", StringComparison.Ordinal) || !int.TryParse(name.AsSpan(6, name.Length - 10), out int i) ||
            i < 0 || i >= index.Video.Segments.Count || i >= index.Audio.Segments.Count) { c.Response.StatusCode = 404; return; }
        var v = index.Video.Segments[i]; var a = index.Audio.Segments[i];
        await muxRequests.WaitAsync(stop.Token);
        try {
            var video = ReadExactRange(source.Descriptor, false, v.Offset, v.Length, stop.Token);
            var audio = ReadExactRange(source.Descriptor, true, a.Offset, a.Length, stop.Token);
            await Task.WhenAll(video, audio);
            c.Response.ContentType = "video/mp4";
            await FragmentedMp4Muxer.WriteSegment(c.Request.HttpMethod == "HEAD" ? Stream.Null : c.Response.OutputStream,
                await video, await audio, i + 1, stop.Token, n => c.Response.ContentLength64 = n);
        } finally { muxRequests.Release(); }
    }

    private async Task Handle(HttpListenerContext c) {
        try {
            var parts = c.Request.Url!.AbsolutePath.Split('/',StringSplitOptions.RemoveEmptyEntries);
            if (Environment.GetEnvironmentVariable("BILIDESK_STREAM_TRACE")=="1") Console.Error.WriteLine($"stream incoming {c.Request.HttpMethod} {parts.LastOrDefault()} loopback={IPAddress.IsLoopback(c.Request.RemoteEndPoint!.Address)} origin={c.Request.Headers["Origin"] is not null}");
            if (!IPAddress.IsLoopback(c.Request.RemoteEndPoint!.Address) || c.Request.Headers["Origin"] is not null || c.Request.HttpMethod is not ("GET" or "HEAD") || parts.Length != 2 || !sources.TryGetValue(parts[0],out var source)) { c.Response.StatusCode=403; return; }
            if (Environment.GetEnvironmentVariable("BILIDESK_STREAM_TRACE")=="1") Console.Error.WriteLine("stream " + parts[1] + " " + c.Request.Headers["Range"]);
            c.Response.Headers["Cache-Control"]="no-store";
            if (UseMuxedHdr(source.Descriptor) && (parts[1] == "muxed.m3u8" || parts[1].StartsWith("muxed-", StringComparison.Ordinal))) {
                await ServeMux(c, source, parts[1]);
                return;
            }
            if (parts[1] is "video.mp4" or "audio.mp4") {
                bool isAudio = parts[1] == "audio.mp4";
                bool isHead = c.Request.HttpMethod == "HEAD";
                RangeHeaderValue? range = null;
                var rawRange = c.Request.Headers["Range"];
                if (!string.IsNullOrEmpty(rawRange)) {
                    if (!RangeHeaderValue.TryParse(rawRange, out range) || range.Ranges.Count != 1) { c.Response.StatusCode = 416; return; }
                }
                var urls = CandidateUrls(source.Descriptor, isAudio, isAudio ? source.PreferredAudioUrl : source.PreferredVideoUrl);
                HttpResponseMessage? upstream = null;
                foreach (var url in urls) {
                    using var headTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    headTimeout.CancelAfter(TimeSpan.FromSeconds(urls.Count > 1 ? 5 : 12));
                    try {
                        using var req = Request(isAudio ? source.Descriptor with { audioUrl = url } : source.Descriptor with { videoUrl = url }, isAudio);
                        if (isHead) req.Method = HttpMethod.Head;
                        if (range is not null) req.Headers.Range = range;
                        var candidate = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headTimeout.Token);
                        if (candidate.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.OK) {
                            upstream = candidate;
                            if (isAudio) source.PreferredAudioUrl = url; else source.PreferredVideoUrl = url;
                            break;
                        }
                        candidate.Dispose();
                    } catch (Exception ex) when (!stop.Token.IsCancellationRequested && ex is (HttpRequestException or IOException or OperationCanceledException)) {
                        // Retry against backup CDN URL when available.
                    }
                }
                if (upstream is null) { c.Response.StatusCode = 502; return; }
                using var res = upstream;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(60));
                c.Response.StatusCode = (int)res.StatusCode;
                c.Response.ContentType = "video/mp4";
                if (res.Content.Headers.ContentRange is not null) c.Response.Headers["Content-Range"] = res.Content.Headers.ContentRange.ToString();
                c.Response.Headers["Accept-Ranges"] = "bytes";
                if (res.Content.Headers.ContentLength is long n) c.Response.ContentLength64 = n;
                if (isHead) return;
                await using var stream = await res.Content.ReadAsStreamAsync(timeout.Token);
                // When serving from byte 0 of video.mp4 (MP4 moov init segment), rewrite hev1 -> hvc1 if hvcC is present
                // so Apple Silicon AVKit hardware-decodes Bilibili 10-bit HEVC HDR / 4K / 8K natively.
                long fromOffset = range?.Ranges.FirstOrDefault()?.From ?? 0;
                if (parts[1] == "video.mp4" && fromOffset == 0) {
                    var headBuf = new byte[65536];
                    int headCount = 0;
                    while (headCount < headBuf.Length) {
                        int read = await stream.ReadAsync(headBuf.AsMemory(headCount), timeout.Token);
                        if (read == 0) break;
                        headCount += read;
                    }
                    if (headCount > 0) {
                        var slice = headCount == headBuf.Length ? headBuf : headBuf[..headCount];
                        Mp4Index.RewriteHev1ToHvc1(slice);
                        await c.Response.OutputStream.WriteAsync(slice, timeout.Token);
                    }
                    if (headCount == headBuf.Length) {
                        await stream.CopyToAsync(c.Response.OutputStream, 65536, timeout.Token);
                    }
                } else {
                    await stream.CopyToAsync(c.Response.OutputStream, 65536, timeout.Token);
                }
                return;
            }
            if (parts[1].StartsWith("sub_", StringComparison.Ordinal) && parts[1].EndsWith(".vtt", StringComparison.Ordinal)) {
                if (!int.TryParse(parts[1][4..^4], out int idx) || subtitleCues is null) { c.Response.StatusCode = 404; return; }
                var subs = await source.Subtitles.Value;
                if (idx < 0 || idx >= subs.Count) { c.Response.StatusCode = 404; return; }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var cues = await subtitleCues(subs[idx].url, timeout.Token);
                var vtt = Encoding.UTF8.GetBytes(SubtitleService.ToWebVtt(cues));
                c.Response.ContentType = "text/vtt; charset=utf-8"; c.Response.ContentLength64 = vtt.Length;
                await c.Response.OutputStream.WriteAsync(vtt, stop.Token); return;
            }
            if (parts[1].StartsWith("sub_", StringComparison.Ordinal) && parts[1].EndsWith(".m3u8", StringComparison.Ordinal)) {
                if (!int.TryParse(parts[1][4..^5], out int idx)) { c.Response.StatusCode = 404; return; }
                var indexesSub = await source.GetIndexAsync();
                var subs = await source.Subtitles.Value;
                if (idx < 0 || idx >= subs.Count) { c.Response.StatusCode = 404; return; }
                double total = Math.Max(1, indexesSub.Video.Segments.Sum(s => s.Seconds));
                int target = (int)Math.Ceiling(total);
                string subPlaylist = $"#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:{target}\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXTINF:{total.ToString("0.###", CultureInfo.InvariantCulture)},\nsub_{idx}.vtt\n#EXT-X-ENDLIST\n";
                var subBytes = Encoding.UTF8.GetBytes(subPlaylist);
                c.Response.ContentType = "application/vnd.apple.mpegurl"; c.Response.ContentLength64 = subBytes.Length;
                await c.Response.OutputStream.WriteAsync(subBytes, stop.Token); return;
            }
            var indexes = await source.GetIndexAsync();
            string text;
            if (parts[1] == "master.m3u8") {
                var subs = await source.Subtitles.Value;
                var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"audio\",NAME=\"Audio\",DEFAULT=YES,AUTOSELECT=YES,URI=\"audio.m3u8\"\n");
                for (int i = 0; i < subs.Count; i++) {
                    var name = subs[i].label.Replace("\"", "'").Replace("\r", "").Replace("\n", "");
                    var lang = SubtitleService.HlsLanguageCode(subs[i].lan);
                    sb.Append($"#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"subs\",NAME=\"{name}\",LANGUAGE=\"{lang}\",DEFAULT=NO,AUTOSELECT=NO,URI=\"sub_{i}.m3u8\"\n");
                }
                string? vCodec = source.Descriptor.videoCodec;
                if (!string.IsNullOrWhiteSpace(vCodec)) {
                    if (vCodec.StartsWith("hev1", StringComparison.OrdinalIgnoreCase)) vCodec = "hvc1" + vCodec[4..];
                }
                string aCodec = string.IsNullOrWhiteSpace(source.Descriptor.audioCodec) ? "mp4a.40.2" : source.Descriptor.audioCodec!;
                string codecsAttr = !string.IsNullOrWhiteSpace(vCodec) ? $",CODECS=\"{vCodec},{aCodec}\"" : "";
                string subAttr = subs.Count > 0 ? ",SUBTITLES=\"subs\"" : "";
                sb.Append($"#EXT-X-STREAM-INF:BANDWIDTH=12000000,AUDIO=\"audio\"{codecsAttr}{subAttr}\nvideo.m3u8\n");
                text = sb.ToString();
            } else {
                text = parts[1] switch {
                    "video.m3u8" => indexes.Video.Playlist("video.mp4"),
                    "audio.m3u8" => indexes.Audio.Playlist("audio.mp4"),
                    _ => throw new InvalidDataException("Unknown stream resource")
                };
            }
            var data = Encoding.UTF8.GetBytes(text); c.Response.ContentType="application/vnd.apple.mpegurl"; c.Response.ContentLength64=data.Length; await c.Response.OutputStream.WriteAsync(data,stop.Token);
        } catch (Exception ex) { if (Environment.GetEnvironmentVariable("BILIDESK_STREAM_TRACE")=="1") Console.Error.WriteLine("stream error: " + ex.GetType().Name + " " + ex.Message); try { c.Response.StatusCode=502; } catch { } }
        finally { c.Response.Close(); }
    }
    public void Dispose() { stop.Cancel(); listener.Close(); sources.Clear(); }
}

public sealed record Mp4Segment(long Offset,long Length,double Seconds);
public sealed record Mp4Index(long InitLength,IReadOnlyList<Mp4Segment> Segments)
{
    public static Mp4Index Parse(ReadOnlySpan<byte> bytes) {
        long init=0; int p=0;
        while (p+8 <= bytes.Length) {
            long size = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(p,4)); int header=8;
            if (size==1) { if (p+16>bytes.Length) break; size=checked((long)BinaryPrimitives.ReadUInt64BigEndian(bytes.Slice(p+8,8))); header=16; }
            if (size<header || size>int.MaxValue || p+size>bytes.Length) break;
            string type = Encoding.ASCII.GetString(bytes.Slice(p+4,4));
            if (type=="moov") init=p+size;
            if (type=="sidx") {
                var b=bytes.Slice(p+header,(int)size-header); if (b.Length<24 || init==0) break;
                int version=b[0]; if (version is not (0 or 1)) break;
                uint scale=BinaryPrimitives.ReadUInt32BigEndian(b.Slice(8,4)); if(scale==0) break;
                int n = version==0 ? 20 : 28; if(b.Length<n+4) break;
                ulong first=version==0 ? BinaryPrimitives.ReadUInt32BigEndian(b.Slice(16,4)) : BinaryPrimitives.ReadUInt64BigEndian(b.Slice(20,8));
                int count=BinaryPrimitives.ReadUInt16BigEndian(b.Slice(n+2,2)); n+=4;
                if(count==0 || count>32768 || b.Length<n+count*12) break;
                long offset=checked(p+size+(long)first); var segments=new List<Mp4Segment>();
                for(int i=0;i<count;i++,n+=12) {
                    uint reference=BinaryPrimitives.ReadUInt32BigEndian(b.Slice(n,4)), duration=BinaryPrimitives.ReadUInt32BigEndian(b.Slice(n+4,4));
                    if((reference & 0x80000000)!=0 || reference==0 || duration==0) throw new InvalidDataException("Unsupported nested or empty sidx reference");
                    segments.Add(new(offset,reference,(double)duration/scale)); offset=checked(offset+reference);
                }
                return new(init,segments);
            }
            p+=(int)size;
        }
        throw new InvalidDataException("No supported MP4 segment index in first 64 KiB");
    }
    public string Playlist(string media) {
        var s=new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-TARGETDURATION:");
        s.Append((int)Math.Ceiling(Segments.Max(x=>x.Seconds))).Append("\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-MAP:URI=\"").Append(media).Append("\",BYTERANGE=\"").Append(InitLength).Append("@0\"\n");
        foreach(var v in Segments) s.Append("#EXTINF:").Append(v.Seconds.ToString("0.######",CultureInfo.InvariantCulture)).Append(",\n#EXT-X-BYTERANGE:").Append(v.Length).Append('@').Append(v.Offset).Append('\n').Append(media).Append('\n');
        return s.Append("#EXT-X-ENDLIST\n").ToString();
    }

    /// <summary>Losslessly rewrites MP4 sample-entry 4CC hev1 -> hvc1 in an init segment that carries hvcC.</summary>
    public static void RewriteHev1ToHvc1(byte[] initSegment) {
        ReadOnlySpan<byte> hvcC = "hvcC"u8;
        ReadOnlySpan<byte> hev1 = "hev1"u8;
        var span = initSegment.AsSpan();
        if (span.IndexOf(hvcC) < 0) return;
        int offset = 0;
        while (offset <= span.Length - 4) {
            int hit = span[offset..].IndexOf(hev1);
            if (hit < 0) break;
            int pos = offset + hit;
            // Verify it looks like an MP4 box header (4-byte big-endian size >= 8 precedes the 4CC).
            if (pos >= 4) {
                uint boxSize = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(pos - 4, 4));
                if (boxSize >= 86 && pos - 4 + boxSize <= span.Length) {
                    initSegment[pos] = (byte)'h';
                    initSegment[pos + 1] = (byte)'v';
                    initSegment[pos + 2] = (byte)'c';
                    initSegment[pos + 3] = (byte)'1';
                }
            }
            offset = pos + 4;
        }
    }
}
