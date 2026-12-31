using System.Globalization;
using System.Xml.Linq;
using BiliDesk.Services;

namespace BiliDesk.Helpers;

public static class OfflineFiles
{
    public static string Stem(string video) => Path.Combine(Path.GetDirectoryName(video)!,Path.GetFileNameWithoutExtension(video));

    public static IEnumerable<string> Sidecars(string video)
    {
        string stem = Path.GetFileNameWithoutExtension(video);
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(video)!))
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith(stem + ".",StringComparison.Ordinal)) continue;
            var suffix = name[stem.Length..];
            // A dotted title such as movie.en.mp4 owns movie.en.srt itself.
            if (suffix.EndsWith(".srt") && suffix != ".srt" && File.Exists(Path.ChangeExtension(file,".mp4"))) continue;
            if (suffix is ".xml" or ".srt" ||
                System.Text.RegularExpressions.Regex.IsMatch(suffix, @"^\.(?:sub-[a-zA-Z0-9_-]+|(?:ai-)?[a-z]{2}(?:-[a-zA-Z]{2,4})?)\.srt$"))
                yield return file;
        }
    }

    public static void DeleteSidecars(string video)
    {
        foreach (var file in Sidecars(video)) File.Delete(file);
    }

    public static PlaybackDescriptor Open(string video, string title, string? audio = null, string? cover = null, string? author = null, bool? audioOnly = null)
    {
        string stem = Stem(video);
        bool isAudioFile = video.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase);
        // 纯音频文件(.m4a)本身就是主媒体流，不能被误当作自身的伴随音轨再挂一次。
        if (!isAudioFile && audio == null && File.Exists(stem + ".m4a") &&
            !string.Equals(stem + ".m4a", video, StringComparison.OrdinalIgnoreCase))
            audio = stem + ".m4a";
        var tracks = new List<SubtitleCuePayload>();
        var s = SettingsStore.Instance;
        DanmakuPayload? dm = null;
        if (!isAudioFile)
        {
            foreach (var file in Sidecars(video).Order())
            {
                try
                {
                    if (file.EndsWith(".srt"))
                    {
                        var cues = SubtitleService.ParseSrt(File.ReadAllText(file));
                        var label = Path.GetFileNameWithoutExtension(file)[Path.GetFileNameWithoutExtension(video).Length..].TrimStart('.');
                        if (cues.Count > 0) tracks.Add(new($"local-{tracks.Count}",label.Length == 0 ? "本地字幕" : label,cues));
                        continue;
                    }
                    var items = new List<RawDanmaku>();
                    foreach (var d in XDocument.Load(file).Descendants("d"))
                    {
                        var p = ((string?)d.Attribute("p") ?? "").Split(',');
                        if (p.Length >= 4 && double.TryParse(p[0],NumberStyles.Float,CultureInfo.InvariantCulture,out var t)
                            && double.IsFinite(t) && t >= 0 && int.TryParse(p[1],out int mode) && uint.TryParse(p[3],out uint color))
                            items.Add(new(t,d.Value,mode,color));
                    }
                    dm = new(0,DanmakuService.Filter(items.OrderBy(x => x.Time),s),new(s.DanmakuAreaPercent,s.DanmakuOpacityPercent,
                        s.DanmakuFontScalePercent,s.DanmakuSpeedLevel,s.DanmakuColorful,s.DanmakuTextEffect,s.DanmakuPillBackground));
                }
                catch (Exception ex) { CoreDiagnostics.ReportError(ex); }
            }
        }
        return new(title, new Uri(video).AbsoluteUri, audio == null ? null : new Uri(audio).AbsoluteUri, "", "",
            volume: s.PlayerVolume, fastForwardRate: s.FastForwardRate, danmakuAvailable: dm != null, danmakuEnabled: s.DanmakuEnabled,
            cover: cover ?? "", audioOnly: audioOnly ?? isAudioFile, chromeTheme: PlaybackSession.ResolveChromeTheme(),
            author: author ?? "", localDanmaku: dm, localSubtitles: tracks);
    }
}
