using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BiliDesk.Helpers;
using BiliDesk.Services;

namespace BiliDesk.Mac;

/// <summary>
/// Two-tier image loader: byte-budgeted LRU memory cache + MD5 disk cache in AppPaths.CacheDir +
/// in-flight request deduplication + high-quality DPI-aware decoding + zero-flicker cached hits.
/// </summary>
public static class CoverLoader
{
    private const long MaxMemoryBytes = 48L * 1024 * 1024;
    private const int MaxMemoryEntries = 500;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 12
    })
    { Timeout = TimeSpan.FromSeconds(15) };

    private static readonly SemaphoreSlim Slots = new(8);
    private static readonly object LruGate = new();
    private static readonly Dictionary<string, LinkedListNode<CacheEntry>> Map = new(StringComparer.Ordinal);
    private static readonly LinkedList<CacheEntry> Lru = new();
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> InFlight = new(StringComparer.Ordinal);
    private static long _memoryBytes;

    private sealed record CacheEntry(string Key, Bitmap Bitmap, long Bytes);

    private static string NormalizeUrl(string? url)
    {
        var u = (url ?? "").Trim();
        if (u.Length == 0) return "";
        if (u.StartsWith("//", StringComparison.Ordinal)) u = "https:" + u;
        return u;
    }

    private static int QuantizeWidth(int width) => width switch
    {
        <= 72 => 96,
        <= 144 => 192,
        <= 260 => 320,
        <= 420 => 480,
        <= 640 => 720,
        <= 960 => 960,
        _ => 1280
    };

    private static string DiskPath(string normalizedUrl)
    {
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(normalizedUrl))).ToLowerInvariant();
        return Path.Combine(AppPaths.CacheDir, hash + ".img");
    }

    public static Bitmap? TryGetCached(string? url, int decodeWidth = 480)
    {
        var norm = NormalizeUrl(url);
        if (norm.Length == 0) return null;
        int q = QuantizeWidth(decodeWidth);
        string key = $"{q}|{norm}";
        lock (LruGate)
        {
            if (Map.TryGetValue(key, out var node))
            {
                Lru.Remove(node);
                Lru.AddFirst(node);
                return node.Value.Bitmap;
            }
        }
        return null;
    }

    public static async Task<Bitmap?> LoadBitmapAsync(string? url, int decodeWidth = 480, CancellationToken token = default)
    {
        var norm = NormalizeUrl(url);
        if (norm.Length == 0) return null;
        if (!Uri.TryCreate(norm, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;

        int q = QuantizeWidth(decodeWidth);
        string key = $"{q}|{norm}";

        if (TryGetCached(norm, q) is { } hit) return hit;

        var task = InFlight.GetOrAdd(key, _ => FetchAndDecodeAsync(uri, norm, q, key));
        try
        {
            return token.CanBeCanceled ? await task.WaitAsync(token) : await task;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (task.IsCompleted) InFlight.TryRemove(key, out _);
        }
    }

    /// <summary>Loads an image into an Avalonia Image control with zero-flicker cache hit and smooth fade-in.</summary>
    public static async Task LoadAsync(string? url, Image target, int decodeWidth = 480, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        RenderOptions.SetBitmapInterpolationMode(target, BitmapInterpolationMode.HighQuality);

        if (TryGetCached(url, decodeWidth) is { } cached)
        {
            target.Opacity = 1;
            target.Source = cached;
            return;
        }

        var bitmap = await LoadBitmapAsync(url, decodeWidth, token);
        if (bitmap is null || token.IsCancellationRequested) return;

        void Apply()
        {
            if (token.IsCancellationRequested) return;
            if (!SettingsStore.Instance.MacReduceMotion)
            {
                target.Opacity = 0;
                target.Transitions ??= new Transitions
                {
                    new DoubleTransition { Property = Avalonia.Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) }
                };
            }
            target.Source = bitmap;
            target.Opacity = 1;
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private static async Task<Bitmap?> FetchAndDecodeAsync(Uri uri, string norm, int decodeWidth, string key)
    {
        string diskFile = DiskPath(norm);
        byte[]? bytes = null;

        try
        {
            if (File.Exists(diskFile))
            {
                bytes = await File.ReadAllBytesAsync(diskFile).ConfigureAwait(false);
                if (bytes.Length == 0) bytes = null;
            }
        }
        catch { bytes = null; }

        if (bytes is null)
        {
            await Slots.WaitAsync().ConfigureAwait(false);
            try
            {
                if (File.Exists(diskFile))
                {
                    try
                    {
                        var diskBytes = await File.ReadAllBytesAsync(diskFile).ConfigureAwait(false);
                        if (diskBytes.Length > 0) bytes = diskBytes;
                    }
                    catch { }
                }

                if (bytes is null)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                    req.Headers.UserAgent.ParseAdd(HttpDefaults.UserAgent);
                    req.Headers.Referrer = new Uri("https://www.bilibili.com/");
                    using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) return null;
                    if (resp.Content.Headers.ContentLength > 10_000_000) return null;
                    await using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    using var ms = new MemoryStream();
                    byte[] buf = new byte[16384];
                    int n;
                    while ((n = await stream.ReadAsync(buf).ConfigureAwait(false)) > 0)
                    {
                        if (ms.Length + n > 10_000_000) return null;
                        ms.Write(buf, 0, n);
                    }
                    bytes = ms.ToArray();
                    if (bytes.Length == 0) return null;

                    // Persist to AppPaths.CacheDir atomically (best-effort)
                    try
                    {
                        Directory.CreateDirectory(AppPaths.CacheDir);
                        string tmp = diskFile + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
                        await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
                        File.Move(tmp, diskFile, overwrite: true);
                    }
                    catch { /* memory decode still works if disk write fails */ }
                }
            }
            catch { return null; }
            finally { Slots.Release(); }
        }

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = decodeWidth > 0 ? Bitmap.DecodeToWidth(ms, decodeWidth) : new Bitmap(ms);
            long estBytes = Math.Max(4096, (long)bmp.PixelSize.Width * bmp.PixelSize.Height * 4);
            PutMemoryCache(key, bmp, estBytes);
            return bmp;
        }
        catch
        {
            // Remove corrupt disk cache file if decode failed
            try { if (File.Exists(diskFile)) File.Delete(diskFile); } catch { }
            return null;
        }
    }

    private static void PutMemoryCache(string key, Bitmap bitmap, long estBytes)
    {
        lock (LruGate)
        {
            if (Map.TryGetValue(key, out var existing))
            {
                Lru.Remove(existing);
                _memoryBytes -= existing.Value.Bytes;
            }
            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, bitmap, estBytes));
            Lru.AddFirst(node);
            Map[key] = node;
            _memoryBytes += estBytes;

            // Evict oldest entries; do NOT synchronously Dispose evicted bitmaps in case an Image still paints them —
            // let GC finalize safely after visual controls release their references.
            while ((_memoryBytes > MaxMemoryBytes || Map.Count > MaxMemoryEntries) && Lru.Last is { } oldest)
            {
                Lru.RemoveLast();
                Map.Remove(oldest.Value.Key);
                _memoryBytes -= oldest.Value.Bytes;
            }
        }
    }

    public static void ClearMemoryCache()
    {
        lock (LruGate)
        {
            Lru.Clear();
            Map.Clear();
            _memoryBytes = 0;
        }
    }

    public static long GetDiskCacheBytes()
    {
        try
        {
            if (!Directory.Exists(AppPaths.CacheDir)) return 0;
            return Directory.EnumerateFiles(AppPaths.CacheDir, "*", SearchOption.AllDirectories)
                .Sum(p => { try { return new FileInfo(p).Length; } catch { return 0L; } });
        }
        catch { return 0; }
    }

    public static void ClearDiskCache()
    {
        ClearMemoryCache();
        try
        {
            if (!Directory.Exists(AppPaths.CacheDir)) return;
            foreach (var f in Directory.EnumerateFiles(AppPaths.CacheDir, "*", SearchOption.AllDirectories))
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    public static async Task<byte[]?> FetchRawBytesAsync(string? url, CancellationToken token = default)
    {
        var norm = NormalizeUrl(url);
        if (norm.Length == 0 || !Uri.TryCreate(norm, UriKind.Absolute, out var uri)) return null;
        string disk = DiskPath(norm);
        if (File.Exists(disk))
        {
            try { var b = await File.ReadAllBytesAsync(disk, token); if (b.Length > 0) return b; } catch { }
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd(HttpDefaults.UserAgent);
        req.Headers.Referrer = new Uri("https://www.bilibili.com/");
        using var resp = await Http.SendAsync(req, token);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsByteArrayAsync(token);
    }

    public static async Task<(byte[]? bytes, bool tooLarge)> FetchRawBytesBoundedAsync(string? url, int maxBytes, CancellationToken token = default)
    {
        var norm = NormalizeUrl(url);
        if (norm.Length == 0 || !Uri.TryCreate(norm, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return (null, false);
        string disk = DiskPath(norm);
        if (File.Exists(disk))
        {
            try
            {
                var fi = new FileInfo(disk);
                if (fi.Length > maxBytes) return (null, true);
                var b = await File.ReadAllBytesAsync(disk, token);
                if (b.Length > 0) return (b, false);
            }
            catch { }
        }
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.UserAgent.ParseAdd(HttpDefaults.UserAgent);
        req.Headers.Referrer = new Uri("https://www.bilibili.com/");
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
        if (!resp.IsSuccessStatusCode) return (null, false);
        if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes) return (null, true);
        await using var stream = await resp.Content.ReadAsStreamAsync(token);
        using var ms = new MemoryStream();
        var buf = new byte[65536];
        int total = 0;
        while (true)
        {
            int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), token);
            if (n == 0) break;
            total += n;
            if (total > maxBytes) return (null, true);
            ms.Write(buf, 0, n);
        }
        return (ms.ToArray(), false);
    }

    public static async Task<string?> SaveImageWithPickerAsync(Window owner, string? url, string suggestedBaseName)
    {
        var bytes = await FetchRawBytesAsync(url);
        if (bytes is null || bytes.Length == 0) throw new InvalidOperationException("图片下载失败");
        string ext = ".jpg";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50) ext = ".png";
        else if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[8] == 0x57 && bytes[9] == 0x45) ext = ".webp";
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(suggestedBaseName.Select(c => invalid.Contains(c) || c == '/' ? '_' : c).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(safe)) safe = "bilibili_image";
        if (safe.Length > 80) safe = safe[..80];

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存图片",
            SuggestedFileName = safe + ext,
            DefaultExtension = ext.TrimStart('.')
        });
        var dest = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(dest)) return null;
        await File.WriteAllBytesAsync(dest, bytes);
        return dest;
    }
}
