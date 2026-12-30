using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

/// <summary>
/// 给音频 <c>covr</c> 标签准备封面字节：
/// JPEG / PNG 原样使用；B 站常见的 WebP 封面在 macOS 上经系统内置 ImageIO (<c>/usr/bin/sips</c>)
/// 转码为约 600px 的紧凑 JPEG 后嵌入。任何异常静默返回 null，绝不拖垮音频本体下载。
/// </summary>
public static class AudioTagCoverLoader
{
    public static async Task<byte[]?> LoadForTagAsync(HttpClient http, string? coverUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(coverUrl)) return null;
        try
        {
            var url = coverUrl.Trim();
            if (url.StartsWith("//", StringComparison.Ordinal)) url = "https:" + url;
            else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) url = "https://" + url[7..];
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            req.Headers.TryAddWithoutValidation("User-Agent", HttpDefaults.UserAgent);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            const int maxCoverBytes = 12 * 1024 * 1024;
            if (resp.Content.Headers.ContentLength is long contentLen && contentLen > maxCoverBytes)
                return null;

            await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[64 * 1024];
            int n;
            while ((n = await stream.ReadAsync(buf, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > maxCoverBytes) return null;
                ms.Write(buf, 0, n);
            }
            var raw = ms.ToArray();
            if (raw.Length < 8) return null;
            if (IsJpegOrPng(raw) && raw.Length <= 800 * 1024) return raw;

            return await Task.Run(() => ConvertToJpegViaMacImageIo(raw) ?? (IsJpegOrPng(raw) ? raw : null), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public static bool IsJpegOrPng(byte[] b) =>
        b.Length >= 8 &&
        ((b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) ||
         (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
          b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A));

    public static string? DetectCoverExtension(byte[]? b)
    {
        if (b == null || b.Length < 12) return null;
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
            b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A) return ".png";
        if (b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 &&
            b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50) return ".webp";
        return null;
    }

    private static byte[]? ConvertToJpegViaMacImageIo(byte[] raw)
    {
        if (!OperatingSystem.IsMacOS() || !File.Exists("/usr/bin/sips")) return null;
        var ext = DetectCoverExtension(raw) ?? ".img";
        var dir = Path.Combine(AppPaths.CacheDir, "cover-tags");
        string? src = null, dst = null;
        try
        {
            Directory.CreateDirectory(dir);
            var id = Guid.NewGuid().ToString("N");
            src = Path.Combine(dir, id + ext);
            dst = Path.Combine(dir, id + ".out.jpg");
            File.WriteAllBytes(src, raw);

            var psi = new ProcessStartInfo("/usr/bin/sips")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("format");
            psi.ArgumentList.Add("jpeg");
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("formatOptions");
            psi.ArgumentList.Add("88");
            psi.ArgumentList.Add("-Z");
            psi.ArgumentList.Add("600");
            psi.ArgumentList.Add(src);
            psi.ArgumentList.Add("--out");
            psi.ArgumentList.Add(dst);

            using var proc = Process.Start(psi);
            if (proc == null) return null;
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(); proc.WaitForExit(2000); } catch { }
                return null;
            }
            if (proc.ExitCode != 0 || !File.Exists(dst)) return null;
            var converted = File.ReadAllBytes(dst);
            return IsJpegOrPng(converted) ? converted : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (src != null && File.Exists(src)) File.Delete(src); } catch { }
            try { if (dst != null && File.Exists(dst)) File.Delete(dst); } catch { }
        }
    }
}
